using System.Text;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Providers;

internal sealed class AnthropicMessages(HttpClient client, ProviderSettings settings, string apiKey)
    : HttpProvider(client, settings, apiKey)
{
    private static object Message(string role, string text) => new { role, content = new[] { new { type = "text", text } } };

    protected override object Payload(AgentRequest request, bool legacy, string? image)
    {
        var messages = request.History.Select(m => Message(Role(m), m.Text)).ToList();
        messages.Add(image == null ? Message("user", request.Objective) : new
        {
            role = "user", content = new object[] { new { type = "image", source = new { type = "base64", media_type = "image/png", data = image } },
                new { type = "text", text = request.Objective } }
        });
        foreach (var exchange in request.Exchanges)
        {
            messages.Add(new { role = "assistant", content = exchange.Reply.Native!.Value });
            messages.Add(new
            {
                role = "user",
                content = exchange.Reply.Calls.Zip(exchange.Results, (call, result) => new
                {
                    type = "tool_result", tool_use_id = call.Id, content = Encode(result), is_error = !result.Verified
                }).ToArray()
            });
        }
        var payload = new Dictionary<string, object>
        {
            ["model"] = Model, ["max_tokens"] = Settings.AnthropicMaxTokens ?? 4096,
            ["system"] = image == null ? Instructions : Instructions + ImageInstructions, ["messages"] = messages
        };
        if (request.Tools.Count > 0)
        {
            payload["tools"] = request.Tools.Select(t => new { name = t.WireName, description = t.Description, input_schema = Schema(t) }).ToArray();
            if (legacy) payload["tool_choice"] = new { type = "auto", disable_parallel_tool_use = true };
        }
        return payload;
    }

    protected override AgentReply Parse(JsonElement root, IReadOnlyList<ToolSchema> tools)
    {
        var stop = root.GetProperty("stop_reason").GetString();
        if (root.GetProperty("type").GetString() != "message" ||
            root.GetProperty("role").GetString() != "assistant" ||
            stop is not ("end_turn" or "tool_use" or "refusal"))
            throw new ProviderFailure("Anthropic did not return a completed message.");

        var reply = new StringBuilder();
        var calls = new List<ToolRequest>();
        var content = root.GetProperty("content");
        foreach (var part in content.EnumerateArray())
        {
            switch (part.GetProperty("type").GetString())
            {
                case "text":
                    reply.Append(part.GetProperty("text").GetString());
                    break;
                case "thinking":
                case "redacted_thinking":
                    break;
                case "tool_use" when stop == "tool_use":
                    calls.Add(Call(part.GetProperty("id").GetString(), part.GetProperty("name").GetString(),
                        part.GetProperty("input").GetRawText(), tools));
                    break;
                default:
                    throw new ProviderFailure("Unsupported Anthropic content block.");
            }
        }
        if (stop == "tool_use" && calls.Count == 0) throw new ProviderFailure("Missing Anthropic tool-use block.");
        return new(reply.ToString(), calls, content.Clone());
    }
}
