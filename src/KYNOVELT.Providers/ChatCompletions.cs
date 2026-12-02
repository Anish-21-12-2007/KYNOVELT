using KYNOVELT.Core;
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
        var messages = new List<object> { new { role = "system", content = image == null ? Instructions : Instructions + ImageInstructions } };
        messages.AddRange(request.History.Select(m => new { role = Role(m), content = m.Text }));
        messages.Add(image == null ? new { role = "user", content = request.Objective } : new
        {
            role = "user", content = new object[] { new { type = "text", text = request.Objective },
                new { type = "image_url", image_url = new { url = "data:image/png;base64," + image } } }
        });
        foreach (var exchange in request.Exchanges)
        {
            messages.Add(exchange.Reply.Native!.Value);
            messages.AddRange(exchange.Reply.Calls.Zip(exchange.Results, (call, result) =>
                new { role = "tool", tool_call_id = call.Id, content = Encode(result) }));
        }
        if (request.Tools.Count == 0) return new { model = Model, messages };
        var tools = request.Tools.Select(t => new
        {
            type = "function",
            function = new { name = t.WireName, description = t.Description, parameters = Schema(t) }
        }).ToArray();
        return new { model = Model, messages, tools };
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
