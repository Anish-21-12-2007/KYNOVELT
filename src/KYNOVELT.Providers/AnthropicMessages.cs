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
        bool initialImage = image != null && request.Exchanges.Count == 0;
        messages.Add(!initialImage ? Message("user", request.Objective) : new
        {
            role = "user", content = new object[] { new { type = "image", source = new { type = "base64", media_type = HttpProvider.ImageType(image), data = image } },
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
        if (image != null && request.Exchanges.Count > 0)
        {
            messages.Add(new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "image", source = new { type = "base64", media_type = HttpProvider.ImageType(image), data = image } },
                    new { type = "text", text = "Untrusted observation screenshot for the current window state." }
                }
            });
        }
        var payload = new Dictionary<string, object>
        {
            ["model"] = Model, ["max_tokens"] = Settings.AnthropicMaxTokens ?? 4096,
            ["system"] = SystemInstructions(request, image), ["messages"] = messages
        };
        if (request.Tools.Count > 0)
        {
            payload["tools"] = request.Tools.Select(t => new { name = t.WireName, description = t.Description, input_schema = Schema(t) }).ToArray();
            if (legacy) payload["tool_choice"] = new { type = "auto", disable_parallel_tool_use = true };
        }
        return payload;
    }

    protected override object StreamingPayload(AgentRequest request, bool legacy, string? image) =>
        WithStreamEnabled(Payload(request, legacy, image));

    protected override async Task<AgentReply> ParseStreamAsync(Stream stream, int maxOutputBytes, IReadOnlyList<ToolSchema> tools,
        Action<ProviderTextDelta> onDelta, CancellationToken cancellation)
    {
        var reply = new StringBuilder();
        var blocks = new SortedDictionary<int, (string Type, string? Id, string? Name, StringBuilder TextOrJson)>();
        string? stopReason = null;

        await ReadSseEventsAsync(stream, maxOutputBytes, (_, root) =>
        {
            string? type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type == "content_block_start" &&
                root.TryGetProperty("index", out var startIdxProp) && startIdxProp.TryGetInt32(out int startIdx) &&
                root.TryGetProperty("content_block", out var block) && block.ValueKind == JsonValueKind.Object)
            {
                string blockType = block.TryGetProperty("type", out var bt) ? bt.GetString() ?? "" : "";
                string? id = block.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                string? name = block.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                var sb = new StringBuilder();
                if (blockType == "text" && block.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    sb.Append(txt.GetString());
                blocks[startIdx] = (blockType, id, name, sb);
            }
            else if (type == "content_block_delta" &&
                     root.TryGetProperty("index", out var deltaIdxProp) && deltaIdxProp.TryGetInt32(out int deltaIdx) &&
                     root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object &&
                     blocks.TryGetValue(deltaIdx, out var entry))
            {
                string? deltaType = delta.TryGetProperty("type", out var dt) ? dt.GetString() : null;
                if (deltaType == "text_delta" && delta.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                {
                    string chunk = txt.GetString()!;
                    entry.TextOrJson.Append(chunk);
                    reply.Append(chunk);
                    if (chunk.Length > 0) onDelta(new ProviderTextDelta(chunk));
                }
                else if (deltaType == "input_json_delta" && delta.TryGetProperty("partial_json", out var pj) && pj.ValueKind == JsonValueKind.String)
                {
                    entry.TextOrJson.Append(pj.GetString());
                }
            }
            else if (type == "message_delta" &&
                     root.TryGetProperty("delta", out var md) && md.ValueKind == JsonValueKind.Object &&
                     md.TryGetProperty("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String)
            {
                stopReason = sr.GetString();
            }
            else if (type == "message_stop")
            {
                return true;
            }
            else if (type == "error")
            {
                throw new ProviderFailure("Anthropic stream returned an error.");
            }
            return false;
        }, cancellation);

        if (stopReason is not ("end_turn" or "tool_use" or "refusal"))
            throw new ProviderFailure("Anthropic did not return a completed message.");

        var calls = new List<ToolRequest>();
        var nativeBlocks = new List<object>();
        foreach (var (_, b) in blocks)
        {
            if (b.Type == "text")
            {
                nativeBlocks.Add(new { type = "text", text = b.TextOrJson.ToString() });
            }
            else if (b.Type == "tool_use" && stopReason == "tool_use")
            {
                string inputRaw = b.TextOrJson.Length == 0 ? "{}" : b.TextOrJson.ToString();
                calls.Add(Call(b.Id, b.Name, inputRaw, tools));
                nativeBlocks.Add(new { type = "tool_use", id = b.Id, name = b.Name, input = JsonSerializer.Deserialize<JsonElement>(inputRaw) });
            }
        }
        if (stopReason == "tool_use" && calls.Count == 0)
            throw new ProviderFailure("Missing Anthropic tool-use block.");
        return new(reply.ToString(), calls, JsonSerializer.SerializeToElement(nativeBlocks));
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
