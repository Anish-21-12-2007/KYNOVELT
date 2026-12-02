using System.Text.Json;

namespace ProcessFixture;

internal static class CodexRpcFixture
{
    private const string LoginId = "8419a8cb-aa73-48ff-9ef5-c8039cb08879";
    private const string ThreadId = "offline-thread";
    private const string TurnId = "offline-turn";

    internal static int Run(string? scenario)
    {
        (JsonElement Id, string Method)? held = null;
        bool connected = false;
        string home = Environment.GetEnvironmentVariable("CODEX_HOME")!;
        while (Console.ReadLine() is { } line)
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (!root.TryGetProperty("method", out var name))
            {
                if (root.GetProperty("id").GetString() == "fixture-server-request" && root.GetProperty("error").GetProperty("code").GetInt32() == -32601)
                    Notify("fixture/denialObserved", new { denied = true });
                continue;
            }
            string method = name.GetString()!;
            if (!root.TryGetProperty("id", out var id)) continue;
            switch (method)
            {
                case "initialize":
                    if (scenario == "malformed") { Console.WriteLine("{invalid"); break; }
                    if (scenario == "oversized") { Console.Write(new string('x', 262145)); break; }
                    if (scenario == "partial") { Console.Write(JsonSerializer.Serialize(new { id, result = new { } })); return 0; }
                    if (scenario == "crash") return 17;
                    if (scenario == "silent") break;
                    if (scenario == "duplicate") { Console.WriteLine($$$"""{"id":{{{id}}},"id":{{{id}}},"result":{}}"""); break; }
                    if (scenario == "duplicateNested") { Console.WriteLine($$$"""{"id":{{{id}}},"result":{"ready":true,"ready":false}}"""); break; }
                    if (root.GetProperty("params").GetProperty("capabilities").GetProperty("experimentalApi").GetBoolean()) return 21;
                    Reply(id, new { codexHome = scenario == "wrongHome" ? "wrong" : home, platformOs = "windows" });
                    break;
                case "configRequirements/read":
                    Reply(id, new { requirements = scenario == "managedFile" ? new { cliAuthCredentialsStore = "file" } : null });
                    break;
                case "config/read":
                    Reply(id, new
                    {
                        config = new
                        {
                            cli_auth_credentials_store = "ephemeral", model_provider = scenario == "fallback" ? "api" : "openai",
                            chatgpt_base_url = "https://chatgpt.com/backend-api/",
                            analytics = new { enabled = false }, feedback = new { enabled = false },
                            features = new { remote_models = false, apps = false, plugins = false },
                            mcp_servers = scenario == "mcp" ? (object)new { fixture = true } : new { }
                        }
                    });
                    break;
                case "account/read":
                    Reply(id, new { requiresOpenaiAuth = true, account = connected ? new { type = "chatgpt", planType = "fixture" } : null });
                    break;
                case "account/login/start":
                    if (root.GetProperty("params").GetProperty("type").GetString() != "chatgptDeviceCode") return 22;
                    Reply(id, new
                    {
                        type = "chatgptDeviceCode", loginId = LoginId, userCode = "FIXTURE-8123",
                        verificationUrl = scenario == "invalidLogin" ? "https://example.invalid" : "https://auth.openai.com/codex/device"
                    });
                    Notify("account/login/completed", new { loginId = Guid.Empty, success = false });
                    if (scenario == "waitLogin") break;
                    connected = true;
                    Notify("account/login/completed", new { loginId = LoginId, success = true });
                    break;
                case "account/login/cancel":
                    if (root.GetProperty("params").GetProperty("loginId").GetString() != LoginId) return 23;
                    Reply(id, new { status = "canceled" });
                    Notify("account/login/completed", new { loginId = LoginId, success = false });
                    break;
                case "account/logout":
                    connected = false;
                    Reply(id, new { });
                    break;
                case "account/rateLimits/read":
                    Reply(id, new
                    {
                        ordinaryUsageAllowed = false,
                        rateLimits = new { rateLimitReachedType = "codex", primary = new { usedPercent = 100 } }
                    });
                    break;
                case "model/list":
                    var cursor = root.GetProperty("params").GetProperty("cursor");
                    bool second = cursor.ValueKind == JsonValueKind.String;
                    Reply(id, new
                    {
                        data = new[]
                        {
                            Model(second ? "offline-secondary" : "offline-coding", hidden: false),
                            Model("offline-hidden", hidden: true)
                        },
                        nextCursor = second && scenario != "repeatCursor" ? null : "fixture-page-2"
                    });
                    break;
                case "fixture/hold":
                    held = (id.Clone(), method);
                    break;
                case "fixture/second":
                    Reply(id, new { value = method });
                    if (held is { } first) Reply(first.Id, new { value = first.Method });
                    break;
                case "fixture/serverRequest":
                    Send(new { id = "fixture-server-request", method = "item/commandExecution/requestApproval", @params = new { command = "fixture only" } });
                    Reply(id, new { });
                    break;
                case "fixture/env":
                    Reply(id, new { home, workingDirectory = Environment.CurrentDirectory,
                        inherited = Environment.GetEnvironmentVariable("AURA_FIXTURE_PARENT_SENTINEL") != null });
                    break;
                case "thread/start":
                    Reply(id, new { thread = new { id = ThreadId } });
                    break;
                case "turn/start":
                    var input = root.GetProperty("params");
                    Reply(id, new { turn = new { id = TurnId, status = "inProgress" } });
                    Notify("item/agentMessage/delta", new { threadId = ThreadId, turnId = TurnId, delta = "Offline fixture proposes one reviewed change." });
                    if (input.GetProperty("hold").GetBoolean()) break;
                    Notify("item/completed", new
                    {
                        threadId = ThreadId, turnId = TurnId,
                        item = new { type = "agentMessage", text = JsonSerializer.Serialize(new
                        {
                            path = "Calculator.cs", sha256 = input.GetProperty("sha256").GetString(), oldText = "return 1;", replacement = "return 2;"
                        }) }
                    });
                    Notify("turn/completed", new { threadId = ThreadId, turn = new { id = TurnId, status = "completed" } });
                    break;
                case "turn/interrupt":
                    Reply(id, new { });
                    Notify("turn/completed", new { threadId = ThreadId, turn = new { id = TurnId, status = "interrupted" } });
                    break;
                case "thread/unsubscribe":
                    Reply(id, new { status = "unsubscribed" });
                    break;
                default:
                    Send(new { id, error = new { code = -32601, message = "Synthetic unsupported method." } });
                    break;
            }
        }
        return 0;
    }

    private static object Model(string model, bool hidden) => new
    {
        id = model, model, displayName = model == "offline-coding" ? "Offline fixture model" : model, hidden,
        supportedReasoningEfforts = new[] { new { reasoningEffort = "low" }, new { reasoningEffort = "high" } }, defaultReasoningEffort = "high"
    };

    private static void Reply(JsonElement id, object result) => Send(new { id, result });
    private static void Notify(string method, object data) => Send(new { method, @params = data });
    private static void Send(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
}
