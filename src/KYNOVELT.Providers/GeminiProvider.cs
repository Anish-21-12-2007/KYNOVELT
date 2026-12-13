using KYNOVELT.Core;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KYNOVELT.Providers;

internal sealed class GeminiProvider(HttpClient client, ProviderSettings settings, string apiKey)
    : HttpProvider(client, settings, apiKey)
{
    private static object Message(string role, string text) => new { role, parts = new[] { new { text } } };

    protected override Uri StreamingDestination()
    {
        string raw = Settings.Destination.AbsoluteUri;
        string replaced = raw.EndsWith(":generateContent", StringComparison.Ordinal)
            ? raw[..^":generateContent".Length] + ":streamGenerateContent?alt=sse"
            : raw + "?alt=sse";
        return new Uri(replaced);
    }

    protected override async Task<AgentReply> ParseStreamAsync(Stream stream, int maxOutputBytes, IReadOnlyList<ToolSchema> tools,
        Action<ProviderTextDelta> onDelta, CancellationToken cancellation)
    {
        var reply = new StringBuilder();
        var calls = new List<ToolRequest>();
        var nativeParts = new List<JsonElement>();
        string? finishReason = null;

        await ReadSseEventsAsync(stream, maxOutputBytes, (_, root) =>
        {
            if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
                return false;
            var candidate = candidates[0];
            if (candidate.TryGetProperty("finishReason", out var fr) && fr.ValueKind == JsonValueKind.String)
                finishReason = fr.GetString();
            if (!candidate.TryGetProperty("content", out var content) ||
                !content.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var part in parts.EnumerateArray())
            {
                nativeParts.Add(part.Clone());
                if (part.TryGetProperty("functionCall", out var function))
                {
                    var args = function.GetProperty("args").GetRawText();
                    var fallback = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(function.GetRawText())));
                    var id = NativeId(function) ?? "local-" + fallback;
                    calls.Add(Call(id, function.GetProperty("name").GetString(), args, tools));
                }
                else if (part.TryGetProperty("text", out var text))
                {
                    bool isThought = part.TryGetProperty("thought", out var thought) && thought.GetBoolean();
                    if (!isThought)
                    {
                        string chunk = text.GetString() ?? "";
                        if (chunk.Length > 0)
                        {
                            reply.Append(chunk);
                            onDelta(new ProviderTextDelta(chunk));
                        }
                    }
                }
            }
            return false;
        }, cancellation);

        if (finishReason is not (null or "STOP"))
            throw new ProviderFailure("Gemini stopped without a complete supported reply.");

        var nativeContent = JsonSerializer.SerializeToElement(new { role = "model", parts = nativeParts });
        return new(reply.ToString(), calls, nativeContent);
    }

    protected override object Payload(AgentRequest request, bool legacy, string? image)
    {
        var contents = request.History.Select(m => Message(m.Role == ConversationRole.Assistant ? "model" : "user", m.Text)).ToList();
        bool initialImage = image != null && request.Exchanges.Count == 0;
        contents.Add(!initialImage ? Message("user", request.Objective) : new
        {
            role = "user", parts = new object[] { new { text = request.Objective },
                new { inlineData = new { mimeType = HttpProvider.ImageType(image), data = image } } }
        });
        foreach (var exchange in request.Exchanges)
        {
            var model = exchange.Reply.Native!.Value;
            contents.Add(model);
            var calls = model.GetProperty("parts").EnumerateArray()
                .Where(p => p.TryGetProperty("functionCall", out _)).Select(p => p.GetProperty("functionCall"));
            var parts = calls.Zip(exchange.Results, (call, result) =>
            {
                var response = new Dictionary<string, object>
                {
                    ["name"] = call.GetProperty("name").GetString()!,
                    ["response"] = result.Verified ? (object)new { output = result } : new { error = result }
                };
                if (NativeId(call) is string id) response["id"] = id;
                return new { functionResponse = response };
            }).ToArray();
            contents.Add(new { role = "user", parts });
        }
        if (image != null && request.Exchanges.Count > 0)
        {
            contents.Add(new
            {
                role = "user",
                parts = new object[]
                {
                    new { text = "Untrusted observation screenshot for the current window state." },
                    new { inlineData = new { mimeType = HttpProvider.ImageType(image), data = image } }
                }
            });
        }
        var payload = new Dictionary<string, object> { ["contents"] = contents };
        if (Settings.GeminiThinkingLevel is string level)
            payload["generationConfig"] = new { thinkingConfig = new { thinkingLevel = level } };
        if (!legacy || request.Tools.Count > 0)
            payload["systemInstruction"] = new { parts = new[] { new { text = SystemInstructions(request, image) } } };
        if (request.Tools.Count > 0)
        {
            var declarations = request.Tools.Select(t => new { name = t.WireName, description = t.Description, parametersJsonSchema = Schema(t) }).ToArray();
            payload["tools"] = new[] { new { functionDeclarations = declarations } };
        }
        return payload;
    }

    protected override AgentReply Parse(JsonElement root, IReadOnlyList<ToolSchema> tools)
    {
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() != 1)
            throw new ProviderFailure("Gemini returned no single candidate. Check safety restrictions and model capabilities.");
        var candidate = candidates[0];
        if (candidate.GetProperty("finishReason").GetString() != "STOP")
            throw new ProviderFailure("Gemini stopped without a complete supported reply. Check model, safety and function-calling support.");
        var content = candidate.GetProperty("content");
        if (content.GetProperty("role").GetString() != "model") throw new ProviderFailure("Expected Gemini model output.");
        var reply = new StringBuilder();
        var calls = new List<ToolRequest>();
        var parts = content.GetProperty("parts");
        var responseId = parts.EnumerateArray().Count(p => p.TryGetProperty("functionCall", out _)) == 1 &&
            root.TryGetProperty("responseId", out var response) ? response.GetString() : null;
        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("functionCall", out var function))
            {
                var args = function.GetProperty("args").GetRawText();
                // A synthetic ID is only for the local ledger. Responses omit the
                // wire ID unless Gemini supplied one, and follow original part order.
                var fallback = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(function.GetRawText())));
                var id = NativeId(function) ?? responseId ?? "local-" + fallback;
                calls.Add(Call(id, function.GetProperty("name").GetString(), args, tools));
            }
            else if (part.TryGetProperty("text", out var text))
            {
                if (!part.TryGetProperty("thought", out var thought) || !thought.GetBoolean()) reply.Append(text.GetString());
            }
            else if (!part.TryGetProperty("thoughtSignature", out _))
                throw new ProviderFailure("Unsupported Gemini content part.");
        }
        return new(reply.ToString(), calls, content.Clone());
    }

    private static string? NativeId(JsonElement call) =>
        call.TryGetProperty("id", out var field) && field.GetString() is { Length: > 0 } id ? id : null;
}
