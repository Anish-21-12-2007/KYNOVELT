using KYNOVELT.Core;
using System.Text;
using System.Text.Json;

namespace KYNOVELT.Providers;

internal sealed class ChatCompletions(HttpClient client, ProviderSettings settings, string apiKey)
    : HttpProvider(client, settings, apiKey)
{
    protected override object ConnectionCheckPayload(AgentRequest request) => AgentRouterDiagnostics.AppliesTo(Settings.Destination)
        ? new { model = Model, messages = new[] { new { role = "user", content = request.Objective } } }
        : base.ConnectionCheckPayload(request);

    protected override object Payload(AgentRequest request, bool legacy, string? image)
    {
        var messages = new List<object> { new { role = "system", content = SystemInstructions(request, image) } };
        messages.AddRange(request.History.Select(m => new { role = Role(m), content = m.Text }));
        bool initialImage = image != null && request.Exchanges.Count == 0;
        messages.Add(!initialImage ? new { role = "user", content = request.Objective } : new
        {
            role = "user", content = new object[] { new { type = "text", text = request.Objective },
                new { type = "image_url", image_url = new { url = "data:" + HttpProvider.ImageType(image) + ";base64," + image } } }
        });
        foreach (var exchange in request.Exchanges)
        {
            messages.Add(exchange.Reply.Native!.Value);
            messages.AddRange(exchange.Reply.Calls.Zip(exchange.Results, (call, result) =>
                new { role = "tool", tool_call_id = call.Id, content = Encode(result) }));
        }
        if (image != null && request.Exchanges.Count > 0)
        {
            messages.Add(new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = "Untrusted observation screenshot for the current window state." },
                    new { type = "image_url", image_url = new { url = "data:" + HttpProvider.ImageType(image) + ";base64," + image } }
                }
            });
        }
        if (request.Tools.Count == 0) return new { model = Model, messages };
        var tools = request.Tools.Select(t => new
        {
            type = "function",
            function = new { name = t.WireName, description = t.Description, parameters = Schema(t) }
        }).ToArray();
        return new { model = Model, messages, tools };
    }

    protected override object StreamingPayload(AgentRequest request, bool legacy, string? image) =>
        WithStreamEnabled(Payload(request, legacy, image));

    protected override async Task<AgentReply> ParseStreamAsync(Stream stream, int maxOutputBytes, IReadOnlyList<ToolSchema> tools,
        Action<ProviderTextDelta> onDelta, CancellationToken cancellation)
    {
        var reply = new StringBuilder();
        var toolCalls = new SortedDictionary<int, (string? Id, string? Name, StringBuilder Args)>();
        string? finishReason = null;

        await ReadSseEventsAsync(stream, maxOutputBytes, (_, root) =>
        {
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return false;
            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                finishReason = fr.GetString();
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                return false;

            if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            {
                string chunk = content.GetString()!;
                if (chunk.Length > 0)
                {
                    reply.Append(chunk);
                    onDelta(new ProviderTextDelta(chunk));
                }
            }
            if (delta.TryGetProperty("tool_calls", out var proposed) && proposed.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in proposed.EnumerateArray())
                {
                    int index = call.TryGetProperty("index", out var idxProp) && idxProp.TryGetInt32(out int idx) ? idx : 0;
                    if (!toolCalls.TryGetValue(index, out var state))
                        state = (null, null, new StringBuilder());
                    if (call.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                        state.Id = idProp.GetString();
                    if (call.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                    {
                        if (fn.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                            state.Name = (state.Name ?? "") + nameProp.GetString();
                        if (fn.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.String)
                            state.Args.Append(argsProp.GetString());
                    }
                    toolCalls[index] = state;
                }
            }
            return false;
        }, cancellation);

        var calls = new List<ToolRequest>();
        foreach (var (_, state) in toolCalls)
            calls.Add(Call(state.Id, state.Name, state.Args.ToString(), tools));

        if (calls.Count == 0 ? finishReason is not (null or "stop") : finishReason is not (null or "tool_calls" or "stop"))
            throw new ProviderFailure("Provider returned an incomplete or unsupported completion.");

        string replyText = reply.ToString();
        var native = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = replyText };
        if (calls.Count > 0)
        {
            native["tool_calls"] = toolCalls.Values.Select(tc => new
            {
                id = tc.Id,
                type = "function",
                function = new { name = tc.Name, arguments = tc.Args.ToString() }
            }).ToArray();
        }
        return new(replyText, calls, JsonSerializer.SerializeToElement(native));
    }

    protected override AgentReply Parse(JsonElement root, IReadOnlyList<ToolSchema> tools)
    {
        var choices = root.GetProperty("choices");
        if (choices.GetArrayLength() != 1) throw new ProviderFailure("Expected one provider choice.");
        var choice = choices[0];
        var reason = choice.TryGetProperty("finish_reason", out var finish) ? finish.GetString() : null;
        var message = choice.GetProperty("message");
        if (message.GetProperty("role").GetString() != "assistant") throw new ProviderFailure("Expected assistant output.");
        var calls = new List<ToolRequest>();
        if (message.TryGetProperty("tool_calls", out var proposed) && proposed.ValueKind != JsonValueKind.Null)
        {
            foreach (var call in proposed.EnumerateArray())
            {
                if (call.GetProperty("type").GetString() != "function") throw new RejectedRequest("Unsupported provider tool.");
                var function = call.GetProperty("function");
                calls.Add(Call(call.GetProperty("id").GetString(), function.GetProperty("name").GetString(),
                    function.GetProperty("arguments").GetString(), tools));
            }
        }
        if (calls.Count == 0 ? reason != "stop" : reason is not (null or "tool_calls" or "stop"))
            throw new ProviderFailure("Provider returned an incomplete or unsupported completion.");
        var reply = message.TryGetProperty("content", out var content) ? content.GetString() ?? "" : "";
        // Preserve documented OpenRouter reasoning_details where supplied. Compatibility
        // gateways must accept their own assistant continuation format.
        var native = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = reply };
        if (calls.Count > 0) native["tool_calls"] = proposed;
        if (message.TryGetProperty("reasoning_details", out var reasoning)) native["reasoning_details"] = reasoning;
        return new(reply, calls, JsonSerializer.SerializeToElement(native));
    }
}
