using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using KYNOVELT.Core;
using KYNOVELT.Providers;

namespace KYNOVELT.Desktop;

internal sealed class ChatGptRegistration : Observable
{
    private ChatGptStatus status;
    public ChatGptRegistration(ChatGptAccount account, bool remember)
    {
        Account = account;
        Remember = remember;
        status = InitialStatus(account);
    }

    internal ChatGptAccount Account { get; private set; }
    internal bool Remember { get; private set; }
    internal string? VerifiedModel { get; set; }
    internal SemaphoreSlim Renewal { get; } = new(1);
    public string Label => $"{Account.Email ?? "ChatGPT account"} · {Account.ClientId[^6..]}";
    public ChatGptStatus Status
    {
        get => status;
        set
        {
            if (Set(ref status, value)) Changed(nameof(StateLabel));
        }
    }
    public string StateLabel => StateFor(null);
    public string StateFor(string? model) => Status switch
    {
        ChatGptStatus.NotConnected => "Not connected",
        ChatGptStatus.SigningIn => "Signing in",
        ChatGptStatus.IdentityOnly => "Plan usage permission required",
        ChatGptStatus.Authorized or ChatGptStatus.Connected => "Connected",
        ChatGptStatus.ModelAvailable or ChatGptStatus.Verified => "Model available",
        ChatGptStatus.LimitReached => "Usage limit reached",
        ChatGptStatus.RateLimited => "Temporarily rate limited",
        ChatGptStatus.Expired => "Session expired",
        ChatGptStatus.Ineligible => "Account ineligible",
        ChatGptStatus.ConnectionFailed or ChatGptStatus.Unavailable => "Connection failed",
        ChatGptStatus.Revoked => "ChatGPT permission revoked",
        ChatGptStatus.ConsentDeclined => "Consent declined",
        ChatGptStatus.Unsupported => "Operation unsupported",
        ChatGptStatus.InvalidResponse => "Invalid ChatGPT response",
        _ => "Connection failed"
    };
    public bool CanAccess => Account.Tokens?.AllowsPlan == true &&
        Status is not (ChatGptStatus.NotConnected or ChatGptStatus.SigningIn or ChatGptStatus.Expired or ChatGptStatus.Revoked or ChatGptStatus.Ineligible);
    public bool CanGenerate => CanAccess && Status != ChatGptStatus.LimitReached;
    public void Replace(ChatGptAccount account, bool remember, ChatGptStatus next)
    {
        Account = account; Remember = remember;
        if (next != ChatGptStatus.Verified) VerifiedModel = null;
        Status = next;
        Changed(nameof(Label));
    }
    private static ChatGptStatus InitialStatus(ChatGptAccount a) =>
        a.Tokens == null ? ChatGptStatus.NotConnected : !a.Tokens.AllowsPlan ? ChatGptStatus.IdentityOnly :
        a.Tokens.ExpiresAt <= DateTimeOffset.UtcNow && a.Tokens.RefreshToken == null ? ChatGptStatus.Expired : ChatGptStatus.Connected;
}

internal sealed class ChatGptConnection(ChatGptRegistration registration, ChatGptModel model,
    ChatGptPlanClient client,
    Func<Func<ChatGptTokens, CancellationToken, Task<AgentReply>>, CancellationToken, Task<AgentReply>> execute,
    Func<ChatGptStatus, ChatGptFailure?, Task> setStatus,
    ImageRoute? imageRoute = null) : IDesktopConnection, IStreamingAgentProvider
{
    public bool CanGenerate => registration.CanGenerate;
    public bool IsFor(ChatGptRegistration other) => ReferenceEquals(registration, other);
    public string StateLabel => registration.StateFor(model.Slug);
    public bool ContainsSecret(string text) => registration.Account.Tokens?.ContainsSecret(text) == true;

    public async Task CheckAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        var checkedReply = await ExecuteAsync((tokens, ct) => client.CheckAsync(tokens, model, ct), deadline.Token);
        if (checkedReply.Calls.Count != 0 || string.IsNullOrWhiteSpace(checkedReply.Text)) throw ChatGptOAuthError();
    }

    public async Task<ProviderReply> RequestAsync(string instruction, CancellationToken token)
    {
        var reply = await ContinueAsync(new(instruction, [], [], [],
            AgentLimits.Default.MaxContextBytes, AgentLimits.Default.MaxOutputBytes), token);
        return new Conversation(reply.Text);
    }

    public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token) =>
        ExecuteAsync((tokens, ct) => client.ContinueAsync(tokens, model, request, imageRoute, ct), token);

    public Task<AgentReply> ContinueStreamingAsync(AgentRequest request, Action<ProviderTextDelta> onDelta, CancellationToken token) =>
        ExecuteAsync((tokens, ct) => client.ContinueStreamingAsync(tokens, model, request, onDelta, imageRoute, ct), token);

    private async Task<AgentReply> ExecuteAsync(Func<ChatGptTokens, CancellationToken, Task<AgentReply>> action,
        CancellationToken token)
    {
        try
        {
            var reply = await execute(action, token);
            token.ThrowIfCancellationRequested();
            if (reply.Calls.Count == 0 && string.IsNullOrWhiteSpace(reply.Text)) throw ChatGptOAuthError();
            await setStatus(ChatGptStatus.Verified, null);
            return reply;
        }
        catch (ChatGptFailure error)
        {
            await setStatus(error.Status, error);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException or CryptographicException or UnauthorizedAccessException)
        {
            var failure = new ChatGptFailure(ChatGptStatus.ConnectionFailed, "Could not connect to ChatGPT. Check your network connection.");
            await setStatus(ChatGptStatus.ConnectionFailed, failure);
            throw failure;
        }
    }

    private static ChatGptFailure ChatGptOAuthError() => new(ChatGptStatus.InvalidResponse, "The ChatGPT connection test returned no text.");
    public void Dispose() { }
}
