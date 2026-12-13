using KYNOVELT.Core;
using System.Text;
using System.Text.Json;

namespace KYNOVELT.Providers;

internal sealed class ResponsesProvider(HttpClient client, ProviderSettings settings, string apiKey)
    : HttpProvider(client, settings, apiKey)
{
    protected override object Payload(AgentRequest request, bool legacy, string? image) => BuildPayload(Model, request, legacy, plan: false, image);
    protected override object StreamingPayload(AgentRequest request, bool legacy, string? image) => WithStreamEnabled(Payload(request, legacy, image));

    protected override async Task<AgentReply> ParseStreamAsync(Stream stream, int maxOutputBytes, IReadOnlyList<ToolSchema> tools,
        Action<ProviderTextDelta> onDelta, CancellationToken cancellation)
    {
        JsonElement? completed = null;
        bool sawTextDelta = false;
        await ReadSseEventsAsync(stream, maxOutputBytes, (_, root) =>
        {
            string? type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type is "response.output_text.delta" or "response.reasoning_summary_text.delta" or "response.reasoning_text.delta" &&
                root.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.String)
            {
                string text = d.GetString()!;
                bool isReasoning = type != "response.output_text.delta";
                if (text.Length > 0)
                {
                    if (!isReasoning) sawTextDelta = true;
                    onDelta(new ProviderTextDelta(text, IsReasoning: isReasoning));
                }
            }
            else if (type == "response.completed" && root.TryGetProperty("response", out var resp))
            {
                completed = resp.Clone();
                return true;
            }
            else if (type is "response.failed" or "response.incomplete" or "response.cancelled" or "error")
            {
                throw new ProviderFailure("Responses stream ended without completed output.");
            }
            return false;
        }, cancellation);
        if (completed is not { } terminal)
            throw new ProviderFailure("Responses stream ended before completion.");
        var reply = Parse(terminal, tools);
        if (!sawTextDelta && !string.IsNullOrEmpty(reply.Text))
            onDelta(new ProviderTextDelta(reply.Text));
        return reply;
    }

    internal static Dictionary<string, object> BuildPayload(string model, AgentRequest request, bool legacy, bool plan, string? image = null)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["store"] = false,
            ["input"] = request.Objective
        };
        if (!legacy)
        {
            var items = new List<object>();
            items.AddRange(request.History.Select(m => new { role = Role(m), content = m.Text }));
            bool initialImage = image != null && request.Exchanges.Count == 0;
            items.Add(!initialImage ? new { role = "user", content = request.Objective } : new
            {
                role = "user", content = new object[] { new { type = "input_text", text = request.Objective },
                    new { type = "input_image", image_url = "data:" + HttpProvider.ImageType(image) + ";base64," + image, detail = "auto" } }
            });
            foreach (var exchange in request.Exchanges)
            {
                items.AddRange(exchange.Reply.Native!.Value.EnumerateArray().Select(x => (object)x));
                items.AddRange(exchange.Reply.Calls.Zip(exchange.Results, (call, result) =>
                    new { type = "function_call_output", call_id = call.Id, output = Encode(result) }));
            }
            if (image != null && request.Exchanges.Count > 0)
            {
                items.Add(new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "input_text", text = "Untrusted observation screenshot for the current window state." },
                        new { type = "input_image", image_url = "data:" + HttpProvider.ImageType(image) + ";base64," + image, detail = "auto" }
                    }
                });
            }
            payload["input"] = items;
            payload["include"] = new[] { "reasoning.encrypted_content" };
        }
        if (!legacy || request.Tools.Count > 0) payload["instructions"] = SystemInstructions(request, image);
        if (!string.IsNullOrWhiteSpace(request.ReasoningEffort)) payload["reasoning"] = new { effort = request.ReasoningEffort.Trim() };
        if (plan) payload["stream"] = true;
        if (request.Tools.Count > 0)
        {
            var declarations = request.Tools.Select(t => new
            {
                type = "function", name = t.WireName, description = t.Description,
                parameters = Schema(t), strict = legacy
            }).ToArray();
            payload["tools"] = plan ? new[] { new
            {
                type = "namespace", name = "kynovelt", description = "Actions validated and executed by KYNOVELT.",
                tools = declarations
            } } : (object)declarations;
        }
        return payload;
    }

    protected override AgentReply Parse(JsonElement root, IReadOnlyList<ToolSchema> tools) =>
        ParseCompleted(root, (id, name, arguments) => Call(id, name, arguments, tools));

    internal static AgentReply ParseCompleted(JsonElement root, Func<string?, string?, string?, ToolRequest> call,
        bool plan = false)
    {
        if (root.GetProperty("status").GetString() != "completed")
            throw new ProviderFailure("Responses API did not return a completed response.");
        var output = root.GetProperty("output");
        var calls = new List<ToolRequest>();
        var reply = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            if (item.TryGetProperty("status", out var status) && status.ValueKind != JsonValueKind.Null &&
                status.GetString() != "completed")
                throw new ProviderFailure("Incomplete Responses output item.");
            switch (item.GetProperty("type").GetString())
            {
                case "reasoning":
                    break;
                case "function_call":
                    if (plan && (!item.TryGetProperty("namespace", out var ns) || ns.GetString() != "kynovelt"))
                        throw new ProviderFailure("Incomplete or unsupported ChatGPT tool call.");
                    calls.Add(call(item.GetProperty("call_id").GetString(), item.GetProperty("name").GetString(),
                        item.GetProperty("arguments").GetString()));
                    break;
                case "message":
                    if (item.GetProperty("role").GetString() != "assistant") throw new ProviderFailure("Expected assistant output.");
                    foreach (var part in item.GetProperty("content").EnumerateArray())
                    {
                        string field = part.GetProperty("type").GetString() switch
                        {
                            "output_text" => "text",
                            "refusal" => "refusal",
                            _ => throw new ProviderFailure("Unsupported Responses message content.")
                        };
                        reply.Append(part.GetProperty(field).GetString());
                    }
                    break;
                default:
                    throw new ProviderFailure("Unsupported Responses output item.");
            }
        }
        return new(reply.ToString(), calls, output.Clone());
    }
}
