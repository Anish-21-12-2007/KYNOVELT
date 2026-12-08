using System.Text.Json;
using System.Threading.Channels;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal sealed record CodexModel(string Id, string DisplayName, IReadOnlyList<string> Efforts, string? DefaultEffort);
internal sealed record CodexAccount(bool Connected, string? Plan);
internal sealed record CodexDeviceLogin(Guid Id, string UserCode);
internal sealed record CodexUsage(bool? OrdinaryUsageAllowed, bool LimitReached, int? PrimaryPercent, int? SecondaryPercent);

// Deliberately exposes no thread, turn, project, command or filesystem RPCs in production.
internal sealed class CodexAppServer : IAsyncDisposable
{
    internal const string DeviceVerificationUrl = "https://auth.openai.com/codex/device";
    private const string ChatGptBaseUrl = "https://chatgpt.com/backend-api/";
    private static readonly string[] Arguments =
    [
        "app-server", "--listen", "stdio://", "--strict-config",
        "-c", "cli_auth_credentials_store=\"ephemeral\"",
        "-c", "model_provider=\"openai\"",
        "-c", $"chatgpt_base_url=\"{ChatGptBaseUrl}\"",
        "-c", "check_for_update_on_startup=false",
        "-c", "analytics.enabled=false",
        "-c", "feedback.enabled=false",
        "-c", "features.remote_models=false",
        "-c", "features.apps=false",
        "-c", "features.plugins=false",
        "-c", "mcp_servers={}"
    ];

    private readonly CodexRpc rpc;
    private readonly Func<ValueTask> shutdown;
    private readonly Channel<(Guid Id, bool Success)> loginEvents = Channel.CreateBounded<(Guid, bool)>(8);
    private int disposed;

    internal CodexAppServer(CodexRpc rpc, Func<ValueTask> shutdown)
    {
        this.rpc = rpc;
        this.shutdown = shutdown;
        rpc.Notification += ReceiveNotification;
    }

    internal bool Closed => rpc.Closed || Volatile.Read(ref disposed) != 0;
    internal Task TransportCompletion => rpc.Reader;
    internal void StopImmediately() => rpc.Stop();

    internal static async Task<CodexAppServer> StartAsync(PinnedExecutable executable, string dataRoot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CodexInstallation.RequireSupported(executable);
        var process = CodexOwnedProcess.Start(executable, dataRoot, Arguments, token);
        var rpc = new CodexRpc(process.Input, process.Output, process.Abort);
        var session = new CodexAppServer(rpc, process.DisposeAsync);
        try
        {
            await session.InitializeAsync(process.Home, token).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task InitializeAsync(string expectedHome, CancellationToken token)
    {
        var result = await CallAsync("initialize", new
        {
            clientInfo = new { name = "kynovelt", title = "KYNOVELT", version = typeof(CodexAppServer).Assembly.GetName().Version!.ToString(3) },
            capabilities = new { experimentalApi = false }
        }, token).ConfigureAwait(false);
        if (Text(result, "platformOs") != "windows" ||
            !string.Equals(Text(result, "codexHome"), expectedHome, StringComparison.OrdinalIgnoreCase))
            throw new CodexRpcException("Codex did not confirm KYNOVELT’s isolated Windows session directory.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        await rpc.InitializedAsync(deadline.Token).ConfigureAwait(false);
        await CheckConfigurationAsync(token).ConfigureAwait(false);
    }

    private async Task CheckConfigurationAsync(CancellationToken token)
    {
        var requirements = Property(await CallAsync("configRequirements/read", null, token).ConfigureAwait(false), "requirements");
        if (requirements.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object) ||
            !UnsetOrEqual(requirements, "cliAuthCredentialsStore", "ephemeral") ||
            !UnsetOrEqual(requirements, "chatgptBaseUrl", ChatGptBaseUrl))
            throw new CodexRpcException("Managed Codex settings conflict with KYNOVELT’s session or account boundary.");

        var config = Property(await CallAsync("config/read", new { includeLayers = false }, token).ConfigureAwait(false), "config");
        var features = Property(config, "features");
        var mcp = Property(config, "mcp_servers");
        if (Text(config, "cli_auth_credentials_store") != "ephemeral" ||
            Text(config, "model_provider") != "openai" || Text(config, "chatgpt_base_url") != ChatGptBaseUrl ||
            Property(Property(config, "analytics"), "enabled").ValueKind != JsonValueKind.False ||
            Property(Property(config, "feedback"), "enabled").ValueKind != JsonValueKind.False ||
            Property(features, "remote_models").ValueKind != JsonValueKind.False ||
            Property(features, "apps").ValueKind != JsonValueKind.False ||
            Property(features, "plugins").ValueKind != JsonValueKind.False ||
            mcp.ValueKind != JsonValueKind.Object || mcp.EnumerateObject().Any())
            throw new CodexRpcException("Codex did not confirm the required session configuration.");
    }

    internal async Task<CodexAccount> ReadAccountAsync(CancellationToken token)
    {
        var result = await CallAsync("account/read", new { refreshToken = false }, token).ConfigureAwait(false);
        var account = Property(result, "account");
        if (Property(result, "requiresOpenaiAuth").ValueKind != JsonValueKind.True ||
            account.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
            throw new CodexRpcException("Codex returned an unsupported account configuration.");
        if (account.ValueKind == JsonValueKind.Null) return new CodexAccount(false, null);
        if (Text(account, "type") != "chatgpt")
            throw new CodexRpcException("This Codex integration accepts only an explicitly connected ChatGPT account.");
        return new CodexAccount(true, Slug(Text(account, "planType"), 32));
    }

    internal async Task<CodexDeviceLogin> StartLoginAsync(CancellationToken token)
    {
        await CheckConfigurationAsync(token).ConfigureAwait(false);
        if ((await ReadAccountAsync(token).ConfigureAwait(false)).Connected)
            throw new CodexRpcException("Disconnect the current Codex account before starting another sign-in.");
        var result = await CallAsync("account/login/start", new { type = "chatgptDeviceCode" }, token).ConfigureAwait(false);
        string? code = Text(result, "userCode");
        if (Text(result, "type") != "chatgptDeviceCode" || Text(result, "verificationUrl") != DeviceVerificationUrl ||
            !Guid.TryParseExact(Text(result, "loginId"), "D", out var id) || id == Guid.Empty ||
            code is not { Length: >= 5 and <= 32 } || code.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new CodexRpcException("Codex supplied an invalid browser sign-in challenge.");
        return new CodexDeviceLogin(id, code);
    }

    internal async Task<bool> WaitForLoginAsync(CodexDeviceLogin login, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        for (;;)
        {
            var ready = loginEvents.Reader.WaitToReadAsync(deadline.Token).AsTask();
            if (await Task.WhenAny(ready, rpc.Reader).ConfigureAwait(false) == rpc.Reader || !await ready.ConfigureAwait(false))
                throw new CodexRpcException("Codex disconnected during sign-in.");
            while (loginEvents.Reader.TryRead(out var completion))
                if (completion.Id == login.Id) return completion.Success;
        }
    }

    internal Task CancelLoginAsync(CodexDeviceLogin login, CancellationToken token) =>
        CallAsync("account/login/cancel", new { loginId = login.Id }, token);

    internal Task LogoutAsync(CancellationToken token) => CallAsync("account/logout", null, token);

    internal async Task<IReadOnlyList<CodexModel>> ListModelsAsync(CancellationToken token)
    {
        var models = new List<CodexModel>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (int page = 0; page < 8; page++)
        {
            var result = await CallAsync("model/list", new { cursor, limit = 25, includeHidden = false }, token).ConfigureAwait(false);
            var data = Property(result, "data");
            if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 25) break;
            foreach (var item in data.EnumerateArray())
            {
                if (Property(item, "hidden").ValueKind != JsonValueKind.False) continue;
                string? model = Slug(Text(item, "model"), 128);
                if (model == null || !ids.Add(model)) continue;
                var values = Property(item, "supportedReasoningEfforts");
                string[] efforts = values.ValueKind == JsonValueKind.Array && values.GetArrayLength() <= 16
                    ? values.EnumerateArray().Select(x => Slug(Text(x, "reasoningEffort"), 24)).OfType<string>().Distinct().ToArray()
                    : [];
                string? selected = Text(item, "defaultReasoningEffort");
                string? name = Text(item, "displayName");
                if (name is not { Length: > 0 and <= 100 } || name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
                    name = model;
                models.Add(new CodexModel(model, name, Array.AsReadOnly(efforts), efforts.Contains(selected) ? selected : null));
            }
            if (Property(result, "nextCursor").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return models.AsReadOnly();
            cursor = Text(result, "nextCursor");
            if (cursor is not { Length: > 0 and <= 512 } || !cursors.Add(cursor)) break;
        }
        throw new CodexRpcException("Codex returned an invalid or oversized model catalog.");
    }

    internal async Task<CodexUsage> ReadUsageAsync(CancellationToken token)
    {
        if (!(await ReadAccountAsync(token).ConfigureAwait(false)).Connected)
            throw new CodexRpcException("Connect a ChatGPT account to check Codex usage.");
        var result = await CallAsync("account/rateLimits/read", null, token).ConfigureAwait(false);
        var limits = Property(result, "rateLimits");
        if (limits.ValueKind != JsonValueKind.Object) throw new CodexRpcException("Codex usage information is unavailable.");
        bool? allowed = Property(result, "ordinaryUsageAllowed").ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
        return new CodexUsage(allowed, Text(limits, "rateLimitReachedType") is { Length: > 0 },
            Percent(Property(limits, "primary")), Percent(Property(limits, "secondary")));
    }

    private static int? Percent(JsonElement window) => Property(window, "usedPercent") is { ValueKind: JsonValueKind.Number } percent &&
        percent.TryGetInt32(out int number) && number is >= 0 and <= 100 ? number : null;

    private async Task<JsonElement> CallAsync(string method, object? parameters, CancellationToken token)
    {
        var result = await rpc.RequestAsync(method, parameters, token).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Object ? result : throw new CodexRpcException("Codex returned an invalid result.");
    }

    private void ReceiveNotification(string method, JsonElement payload)
    {
        if (method == "account/login/completed" && Guid.TryParseExact(Text(payload, "loginId"), "D", out var id) &&
            Property(payload, "success").ValueKind is JsonValueKind.True or JsonValueKind.False)
            loginEvents.Writer.TryWrite((id, Property(payload, "success").GetBoolean()));
    }

    private static string? Slug(string? text, int max) => text is { Length: > 0 } && text.Length <= max &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? text : null;

    private static JsonElement Property(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.String } property
        ? property.GetString() : null;

    private static bool UnsetOrEqual(JsonElement element, string name, string expected) =>
        Property(element, name).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined || Text(element, name) == expected;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        rpc.Notification -= ReceiveNotification;
        loginEvents.Writer.TryComplete();
        await shutdown().ConfigureAwait(false);
    }
}
