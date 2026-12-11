using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KYNOVELT.Core;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace KYNOVELT.Providers;

public enum ChatGptStatus
{
    NotConnected,
    ConsentDeclined,
    IdentityOnly,
    Authorized,
    Verified,
    LimitReached,
    Ineligible,
    Revoked,
    Expired,
    Unavailable,
    Unsupported,
    InvalidResponse,
    SigningIn,
    Connected,
    ModelAvailable,
    RateLimited,
    ConnectionFailed
}

public sealed class ChatGptFailure(ChatGptStatus status, string message, int? httpStatus = null, string? requestId = null, int? retryAfterSeconds = null)
    : ProviderFailure(message, MapFailureKind(status))
{
    public ChatGptStatus Status { get; } = status;
    public override int? HttpStatus { get; init; } = httpStatus;
    public string? RequestId { get; } = requestId;
    public override int? RetryAfterSeconds { get; init; } = retryAfterSeconds;
    internal string? SafeCode { get; init; }
    internal string? SafeType { get; init; }

    private static FailureKind MapFailureKind(ChatGptStatus status) => status switch
    {
        ChatGptStatus.LimitReached => FailureKind.Budget,
        ChatGptStatus.Unsupported => FailureKind.Capability,
        ChatGptStatus.Ineligible or ChatGptStatus.Revoked or ChatGptStatus.Expired or ChatGptStatus.ConsentDeclined => FailureKind.ScopeOrPermission,
        ChatGptStatus.ConnectionFailed => FailureKind.Network,
        _ => FailureKind.Provider
    };
}

public sealed record ChatGptTokens(string? IdToken, string? AccessToken, string? RefreshToken,
    DateTimeOffset ExpiresAt, string[] Scopes)
{
    public bool AllowsPlan => Scopes.Contains(ChatGptOAuth.PlanScope, StringComparer.Ordinal) &&
        Scopes.Contains("resource.invoke", StringComparer.Ordinal);
    public bool ContainsSecret(string value) => new[] { IdToken, AccessToken, RefreshToken }
        .Any(secret => !string.IsNullOrEmpty(secret) && value.Contains(secret, StringComparison.Ordinal));
    public override string ToString() => "Protected ChatGPT credentials";
}

public sealed record ChatGptAccount(string ClientId, string Subject, string? Email, ChatGptTokens? Tokens, bool PlanNoticeSeen)
{
    public override string ToString() => "ChatGPT account registration";
}

internal sealed class ChatGptAttempt(Uri redirect, Guid host, string? clientId)
{
    private const string Entrypoint = "dynamic_agent_client";
    private int consumed;
    public string State { get; } = RandomValue();
    public string Nonce { get; } = RandomValue();
    public string Verifier { get; } = RandomValue();
    public Uri Redirect { get; } = redirect;
    public string Challenge => Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));
    private static string RandomValue() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    public Uri Authorize(bool promptConsent, string? idTokenHint = null)
    {
        bool initial = string.IsNullOrWhiteSpace(clientId);
        var parameters = new Dictionary<string, string>
        {
            ["client_id"] = initial ? Entrypoint : clientId!, ["ext_agent_host_id"] = $"urn:uuid:{host:D}",
            ["response_type"] = "code", ["redirect_uri"] = Redirect.AbsoluteUri,
            ["resource"] = ChatGptOAuth.Resource, ["scope"] = ChatGptOAuth.Scope, ["state"] = State, ["nonce"] = Nonce,
            ["code_challenge"] = Challenge, ["code_challenge_method"] = "S256"
        };
        if (initial) parameters["agent_name_hint"] = "KYNOVELT";
        else if (!string.IsNullOrWhiteSpace(idTokenHint)) parameters["id_token_hint"] = idTokenHint;
        if (promptConsent) parameters["prompt"] = "consent";
        return new(ChatGptOAuth.Issuer + "/api/accounts/authorize?" +
            string.Join("&", parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value))));
    }

    internal Uri AuthorizeUrl(bool promptConsent, string? idTokenHint = null) => Authorize(promptConsent, idTokenHint);

    public (string Code, string Client)? Accept(string query)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = field.Split('=', 2);
            if (parts.Length != 2 || !fields.TryAdd(Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1].Replace('+', ' '))))
                return null;
        }
        if (!fields.TryGetValue("state", out var state) || !Match(State, state) ||
            Interlocked.Exchange(ref consumed, 1) != 0) return null;
        if (fields.TryGetValue("error", out var error))
            throw new ChatGptFailure(error == "access_denied" ? ChatGptStatus.ConsentDeclined : ChatGptStatus.Unavailable,
                error == "access_denied" ? "ChatGPT sign-in or consent was declined." : "OpenAI did not complete authorization.");
        string? issued = fields.GetValueOrDefault("client_id") ?? clientId;
        if (!IsIssuedClient(issued) || (clientId != null && issued != clientId) ||
            !fields.TryGetValue("code", out var code) || code.Length is < 1 or > 4096 || code.Any(char.IsControl))
            throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "The authorization callback was incomplete or did not match this account.");
        return (code, issued!);
    }

    internal static bool IsIssuedClient(string? client) => client is { Length: > 7 and <= 256 } &&
        client.StartsWith("oaiapp_", StringComparison.Ordinal) && client.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static bool Match(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}

public sealed class ChatGptOAuth : IDisposable
{
    internal const string Issuer = "https://auth.openai.com";
    public const string Resource = "https://api.openai.com/v1";
    public const string Usage = "https://chatgpt.com/settings/usage";
    internal const string PlanScope = "chatgpt.tokens.use.direct";
    internal const string Scope = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    private const string TokenEndpoint = Issuer + "/api/accounts/oauth/token";
    private const int MaxExpiresInSeconds = 31_536_000;
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(20);
    private readonly HttpClient http;

    public ChatGptDiagnostics Diagnostics { get; } = new();

    public ChatGptOAuth() : this(null) { }
    internal ChatGptOAuth(HttpMessageHandler? handler) => http = handler == null ? HttpProvider.CreateClient() : new(handler);

    public Task<ChatGptAccount> SignInAsync(Guid host, ChatGptAccount? account, bool promptConsent,
        Action<Uri> openBrowser, CancellationToken token) =>
        SignInAsync(host, account, promptConsent, openBrowser, null, token);

    public Task<ChatGptAccount> SignInAsync(Guid host, ChatGptAccount? account, bool promptConsent,
        Action<Uri> openBrowser, Action<string>? progress, CancellationToken token) =>
        SignInAsync(host, account, promptConsent, openBrowser, progress, null, token);

    public async Task<ChatGptAccount> SignInAsync(Guid host, ChatGptAccount? account, bool promptConsent,
        Action<Uri> openBrowser, Action<string>? progress, Action<Uri?>? pendingLink, CancellationToken token)
    {
        if (host == Guid.Empty || account != null && !ChatGptAttempt.IsIssuedClient(account.ClientId))
            throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "The local ChatGPT registration is invalid.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(5));
        progress?.Invoke("Starting local callback listener and opening auth.openai.com…");
        ChatGptAttempt attempt;
        (string Code, string Client) callback;
        using (var loopback = Diagnostics.Run(ChatGptStage.LoopbackListener, () => new ChatGptLoopback()))
        {
            attempt = new ChatGptAttempt(loopback.Redirect, host, account?.ClientId);
            try
            {
                lifetime.Token.ThrowIfCancellationRequested();
                Uri url = attempt.Authorize(promptConsent, account?.Tokens?.IdToken);
                pendingLink?.Invoke(url);
                Diagnostics.Run(ChatGptStage.BrowserLaunch, () =>
                {
                    openBrowser(url);
                    return true;
                });
                progress?.Invoke("Waiting for browser authorization callback from auth.openai.com…");
                callback = await Diagnostics.RunAsync(ChatGptStage.BrowserCallback,
                    () => loopback.ReceiveAsync(attempt, lifetime.Token, Diagnostics));
            }
            finally
            {
                pendingLink?.Invoke(null);
            }
        }
        progress?.Invoke("Authorization callback received. Exchanging code for tokens…");
        return await ExchangeAsync(attempt, callback, account, progress, lifetime.Token);
    }

    internal Task<ChatGptAccount> ExchangeAsync(ChatGptAttempt attempt, (string Code, string Client) callback,
        ChatGptAccount? selected, CancellationToken token) =>
        ExchangeAsync(attempt, callback, selected, null, token);

    internal async Task<ChatGptAccount> ExchangeAsync(ChatGptAttempt attempt, (string Code, string Client) callback,
        ChatGptAccount? selected, Action<string>? progress, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(HttpTimeout);
        try
        {
            using var response = await Diagnostics.RunAsync(ChatGptStage.TokenExchange, () => PostAsync(TokenEndpoint, new()
            {
                ["grant_type"] = "authorization_code", ["code"] = callback.Code, ["client_id"] = callback.Client,
                ["code_verifier"] = attempt.Verifier, ["redirect_uri"] = attempt.Redirect.AbsoluteUri, ["resource"] = Resource
            }, budget.Token));
            var tokens = Diagnostics.Run(ChatGptStage.TokenGrant, () => ReadTokens(response.RootElement, null, refresh: false));
            Diagnostics.Permissions(tokens);
            progress?.Invoke("Token grant received. Validating OpenAI identity…");
            var identity = await IdentityAsync(tokens.IdToken, callback.Client, attempt.Nonce, budget.Token);
            Diagnostics.Run(ChatGptStage.RegistrationBinding, () =>
                selected == null || selected.ClientId == callback.Client && selected.Subject == identity.Subject ? true : throw InvalidIdentity());
            var email = identity.Email != null && !tokens.ContainsSecret(identity.Email) ? identity.Email : null;
            progress?.Invoke(tokens.AllowsPlan
                ? "OpenAI identity and ChatGPT plan permission verified."
                : "OpenAI identity verified (plan usage permission not granted).");
            return new(callback.Client, identity.Subject, email, tokens, selected?.PlanNoticeSeen == true);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw ConnectionFailed("ChatGPT token exchange timed out."); }
    }

    public async Task<ChatGptAccount> RefreshAsync(ChatGptAccount account, CancellationToken token)
    {
        var prior = account.Tokens;
        if (prior?.RefreshToken == null) throw new ChatGptFailure(ChatGptStatus.Expired, "ChatGPT authentication expired. Sign in again.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(HttpTimeout);
        try
        {
            using var response = await Diagnostics.RunAsync(ChatGptStage.TokenRefresh, () => PostAsync(TokenEndpoint, new()
            {
                ["grant_type"] = "refresh_token", ["client_id"] = account.ClientId,
                ["refresh_token"] = prior.RefreshToken, ["resource"] = Resource
            }, budget.Token, refresh: true));
            var updated = ReadTokens(response.RootElement, prior, refresh: true);
            if (updated.IdToken != prior.IdToken)
            {
                var identity = await IdentityAsync(updated.IdToken, account.ClientId, null, budget.Token);
                if (identity.Subject != account.Subject) throw InvalidIdentity();
            }
            return account with { Tokens = updated };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw ConnectionFailed("ChatGPT session refresh timed out."); }
    }

    public async Task RevokeAsync(ChatGptAccount account, CancellationToken token)
    {
        if (account.Tokens?.RefreshToken is not { } refresh) return;
        for (int attempt = 0; ; attempt++)
        {
            try { await RevokeOnceAsync(account.ClientId, refresh, token); return; }
            catch (HttpRequestException) when (attempt == 0) { }
            catch (HttpRequestException) { throw ConnectionFailed("Could not connect to ChatGPT to revoke the session."); }
            await Task.Delay(TimeSpan.FromMilliseconds(400), token);
        }
    }

    internal async Task<Uri> DiscoveryAsync(CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(HttpTimeout);
        try
        {
            using var request = await http.GetAsync(Issuer + "/.well-known/openid-configuration", budget.Token);
            if ((int)request.StatusCode >= 500) throw new HttpRequestException("OpenID discovery is temporarily unavailable.");
            if (!request.IsSuccessStatusCode) throw Unavailable();
            using var discovery = await ReadJsonAsync(request, 256 * 1024, budget.Token);
            if (Text(discovery.RootElement, "issuer") != Issuer ||
                !Uri.TryCreate(Text(discovery.RootElement, "revocation_endpoint"), UriKind.Absolute, out var endpoint) ||
                endpoint.GetLeftPart(UriPartial.Authority) != Issuer || endpoint.UserInfo.Length != 0 ||
                endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
                throw Unavailable();
            return endpoint;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw ConnectionFailed("ChatGPT OpenID discovery timed out."); }
    }

    private async Task RevokeOnceAsync(string client, string refresh, CancellationToken token)
    {
        var endpoint = await DiscoveryAsync(token);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(HttpTimeout);
        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = refresh, ["token_type_hint"] = "refresh_token", ["client_id"] = client
            });
            using var result = await http.PostAsync(endpoint, content, budget.Token);
            if ((int)result.StatusCode >= 500) throw new HttpRequestException("Session revocation is temporarily unavailable.");
            if (!result.IsSuccessStatusCode) throw Unavailable();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw ConnectionFailed("ChatGPT session revocation timed out."); }
    }

    private async Task<JsonDocument> PostAsync(string endpoint, Dictionary<string, string> fields, CancellationToken token, bool refresh = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(HttpTimeout);
        try
        {
            using var content = new FormUrlEncodedContent(fields);
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            Diagnostics.Http(refresh ? ChatGptStage.TokenRefresh : ChatGptStage.TokenExchange, response);
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                string? error = null;
                try
                {
                    using var errBody = await ReadJsonAsync(response, 64 * 1024, budget.Token);
                    error = Text(errBody.RootElement, "error");
                }
                catch (ChatGptFailure ex) when (ex.Status == ChatGptStatus.InvalidResponse) { }
                Diagnostics.OAuthError(error);
                if (refresh && error is "invalid_grant" or "invalid_refresh_token" or "token_expired" or
                    "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused")
                    throw new ChatGptFailure(ChatGptStatus.Revoked, $"The ChatGPT session was revoked or expired ({error}, HTTP {status}). Sign in again.", status);
                if (!refresh && error == "invalid_grant")
                    throw new ChatGptFailure(ChatGptStatus.Expired, $"The authorization code expired (HTTP {status}). Start a fresh sign-in.", status);
                string safeError = ChatGptDiagnostics.KnownOAuthError(error) != null
                    ? $"{error}, HTTP {status}"
                    : $"HTTP {status}";
                throw new ChatGptFailure(ChatGptStatus.Unavailable, $"ChatGPT token request failed ({safeError}).", status);
            }
            using var body = await ReadJsonAsync(response, 256 * 1024, budget.Token);
            return JsonDocument.Parse(body.RootElement.GetRawText(), FileCreationSchema.JsonOptions);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw ConnectionFailed("ChatGPT authentication request timed out."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        { throw ConnectionFailed("Could not connect to the ChatGPT authentication service."); }
    }

    internal static ChatGptTokens ReadTokens(JsonElement body, ChatGptTokens? prior, bool refresh)
    {
        var id = Text(body, "id_token") ?? (refresh ? prior?.IdToken : null);
        var scope = Text(body, "scope");
        var scopes = scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? (refresh ? prior?.Scopes : null) ?? [];
        var access = Text(body, "access_token");
        var renewal = Text(body, "refresh_token") ?? (refresh ? prior?.RefreshToken : null);
        var expiration = DateTimeOffset.UtcNow;
        bool plan = scopes.Contains(PlanScope, StringComparer.Ordinal) && scopes.Contains("resource.invoke", StringComparer.Ordinal);
        if (refresh && (prior == null || scopes.Any(s => !prior.Scopes.Contains(s, StringComparer.Ordinal))))
            throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "The refresh grant changed authorization unexpectedly.");
        if (!ValidArtifact(id) || (!refresh && !scopes.Contains("openid", StringComparer.Ordinal)) ||
            (plan && (!ValidArtifact(access) || !ValidArtifact(renewal) ||
            !string.Equals(Text(body, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase) ||
            !body.TryGetProperty("expires_in", out var expires) || !expires.TryGetInt32(out int seconds) || seconds is <= 0 or > MaxExpiresInSeconds)))
            throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "OpenAI returned an incomplete token grant.");
        if (body.TryGetProperty("expires_in", out var lifetime) && lifetime.TryGetInt32(out var ttl) && ttl is > 0 and <= MaxExpiresInSeconds)
            expiration = expiration.AddSeconds(ttl);
        // Identity-only connections never retain an access credential for inference.
        return new(id, plan ? access : null, ValidArtifact(renewal) ? renewal : null, expiration, scopes);
    }

    internal static bool ValidArtifact(string? value) => value is { Length: > 0 and <= 32768 } &&
        value.All(c => c is >= '!' and <= '~');

    private async Task<(string Subject, string? Email)> IdentityAsync(string? id, string client, string? nonce, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(HttpTimeout);
        try
        {
            var jwks = await Diagnostics.RunAsync(ChatGptStage.SigningKeys, async () =>
            {
                using var response = await http.GetAsync(Issuer + "/.well-known/jwks.json", HttpCompletionOption.ResponseHeadersRead, budget.Token);
                Diagnostics.Http(ChatGptStage.SigningKeys, response);
                if (!response.IsSuccessStatusCode)
                    throw new ChatGptFailure(ChatGptStatus.Unavailable, $"Could not fetch OpenAI signing keys (HTTP {(int)response.StatusCode}).", (int)response.StatusCode);
                using var keys = await ReadJsonAsync(response, 256 * 1024, budget.Token);
                return keys.RootElement.GetRawText();
            });
            return await Diagnostics.RunAsync(ChatGptStage.IdentityValidation, () => ValidateIdentityAsync(id, client, nonce, jwks));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw ConnectionFailed("ChatGPT identity key lookup timed out."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        { throw ConnectionFailed("Could not connect to ChatGPT to verify identity."); }
    }

    internal static async Task<(string Subject, string? Email)> ValidateIdentityAsync(string? id, string client, string? nonce, string jwks)
    {
        if (!ValidArtifact(id)) throw InvalidIdentity();
        try
        {
            var handler = new JsonWebTokenHandler { MapInboundClaims = false, MaximumTokenSizeInBytes = 32768 };
            var validated = await handler.ValidateTokenAsync(id!, new TokenValidationParameters
            {
                ValidIssuer = Issuer, ValidAudience = client, IgnoreTrailingSlashWhenValidatingAudience = false,
                ValidateIssuer = true, ValidateAudience = true, ValidateIssuerSigningKey = true,
                RequireSignedTokens = true, RequireExpirationTime = true, ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(15), ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                IssuerSigningKeys = new JsonWebKeySet(jwks).GetSigningKeys(), TryAllIssuerSigningKeys = false,
                IncludeTokenOnFailedValidation = false, LogValidationExceptions = false
            });
            if (!validated.IsValid || validated.SecurityToken is not JsonWebToken jwt ||
                string.IsNullOrWhiteSpace(jwt.Subject) || jwt.Subject.Length > 256 || jwt.Subject.Any(char.IsControl) ||
                jwt.Audiences.Count() != 1 || !jwt.TryGetPayloadValue<long>("iat", out long issued) ||
                issued <= 0 || issued > DateTimeOffset.UtcNow.AddSeconds(15).ToUnixTimeSeconds() ||
                (nonce != null && (!jwt.TryGetPayloadValue<string>("nonce", out var claim) || claim == null ||
                   !ChatGptAttempt.Match(nonce, claim))))
                throw InvalidIdentity();
            string? email = jwt.TryGetPayloadValue<bool>("email_verified", out var verified) && verified &&
                jwt.TryGetPayloadValue<string>("email", out var value) && value is { Length: <= 200 } &&
                value.Contains('@') && !value.Any(char.IsControl) ? value : null;
            return (jwt.Subject, email);
        }
        catch (Exception ex) when (ex is ArgumentException or SecurityTokenException or JsonException)
        { throw InvalidIdentity(); }
    }

    internal static string? Text(JsonElement body, string field) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, int limit, CancellationToken token,
        ChatGptDiagnostics? modelDiagnostics = null)
    {
        await using var source = await response.Content.ReadAsStreamAsync(token);
        using var bytes = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await source.ReadAsync(buffer, token)) != 0)
        {
            if (bytes.Length + read > limit)
            {
                if (modelDiagnostics == null) throw InvalidResponse();
                modelDiagnostics.ModelBodyTooLarge(limit);
                throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "The ChatGPT model catalog exceeded the response size limit.");
            }
            bytes.Write(buffer, 0, read);
        }
        modelDiagnostics?.ModelBodyRead(bytes.Length, limit);
        try { return JsonDocument.Parse(bytes.ToArray(), FileCreationSchema.JsonOptions); }
        catch (JsonException)
        {
            if (modelDiagnostics == null) throw InvalidResponse();
            modelDiagnostics.ModelBodyInvalidJson();
            throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "The ChatGPT model catalog did not pass JSON validation.");
        }
    }

    internal static ChatGptFailure InvalidResponse() => new(ChatGptStatus.InvalidResponse, "OpenAI returned an invalid or oversized response.");
    private static ChatGptFailure InvalidIdentity() => new(ChatGptStatus.InvalidResponse, "OpenAI identity verification failed.");
    internal static ChatGptFailure Unavailable() => new(ChatGptStatus.Unavailable, "The ChatGPT provider is unavailable. Try again later.");
    internal static ChatGptFailure ConnectionFailed(string message = "Could not connect to ChatGPT. Check your network connection.") =>
        new(ChatGptStatus.ConnectionFailed, message);
    public void Dispose() => http.Dispose();
}
