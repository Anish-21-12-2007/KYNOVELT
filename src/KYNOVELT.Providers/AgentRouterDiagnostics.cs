using System.Globalization;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Providers;

internal static class AgentRouterDiagnostics
{
    private const int MaxErrorBytes = 16 * 1024;

    internal static bool IsHost(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.IdnHost is "agentrouter.org" or "co.agentrouter.org";

    internal static bool AppliesTo(Uri destination) => IsHost(destination) &&
        destination.AbsolutePath is "/v1/chat/completions" or "/v1/responses";

    internal static ProviderFailure Create(HttpResponseMessage response, byte[] body, string key, bool connectionCheck)
    {
        var status = (int)response.StatusCode;
        if (body.Length > MaxErrorBytes) body = [];
        var error = ReadError(status, body);
        var hint = error switch
        {
            Error.UnauthorizedClient => "Agent Router rejected this client. Ask Agent Router whether KYNOVELT is authorized for this host and account.",
            Error.InvalidCredential => "Agent Router reported an invalid API key. Check that the key was issued for this host and remains active.",
            Error.AccountRestricted => "Agent Router reported an account or key permission restriction. Check account status and the assigned resource pool.",
            Error.ModelUnavailable => "Agent Router reported that the model is unavailable. Verify the exact model ID and its assigned resource pool.",
            Error.Quota => "Agent Router reported insufficient quota. Review the account or resource pool balance.",
            Error.RateLimit => "Agent Router reported a rate limit. Check the limits for this account and model before retrying.",
            Error.Protocol => "Agent Router rejected the API route or protocol. Check the host and protocol authorized for this account and model.",
            _ when status == 401 => "Agent Router returned an unclassified authentication rejection. The status alone cannot distinguish the API key, account scope and client authorization.",
            _ => null
        };
        var fallback = hint == null ? HttpProvider.Diagnostics(status, body) : null;
        var message = fallback?.Message ?? $"HTTP {status}. {hint}";
        var kind = fallback?.Kind ?? (error is Error.ModelUnavailable or Error.Protocol ? FailureKind.Capability : FailureKind.Provider);
        string? reference = connectionCheck ? RequestId(response, key) : null;
        return new ProviderFailure(reference == null ? message : $"{message} Request ID: {reference}.", kind);
    }

    private enum Error { Unknown, UnauthorizedClient, InvalidCredential, AccountRestricted, ModelUnavailable, Quota, RateLimit, Protocol }

    private static Error ReadError(int status, byte[] body)
    {
        if (status == 402) return Error.Quota;
        if (status == 405) return Error.Protocol;
        try
        {
            using var doc = JsonDocument.Parse(body, FileCreationSchema.JsonOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Error.Unknown;
            var nested = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? error : default;
            // The public gateway can put the error type beside an error object containing only a message.
            var categories = new[] { Field(root, "code"), Field(root, "type"), Field(nested, "code"), Field(nested, "type") }
                .Select(field => Classify(status, field)).Where(category => category != Error.Unknown).Distinct().ToArray();
            if (categories.Length != 0) return categories.Length == 1 ? categories[0] : Error.Unknown;
            return status == 401 && string.Equals(Field(nested.ValueKind == JsonValueKind.Object ? nested : root, "message"),
                "Invalid API Key", StringComparison.OrdinalIgnoreCase)
                ? Error.InvalidCredential : Error.Unknown;
        }
        catch (JsonException) { return Error.Unknown; }
    }

    private static Error Classify(int status, string? token) => (status, token) switch
    {
        (401 or 403, "unauthorized_client_error" or "unauthorized_client") => Error.UnauthorizedClient,
        (401, "invalid_api_key" or "invalid_token") => Error.InvalidCredential,
        (401 or 403, "account_disabled" or "account_suspended" or "insufficient_scope") => Error.AccountRestricted,
        (400 or 403 or 404 or 422, "model_not_found" or "unsupported_model") => Error.ModelUnavailable,
        (403 or 429, "insufficient_quota" or "quota_exceeded" or "insufficient_balance") => Error.Quota,
        (429, "rate_limit_exceeded" or "rate_limit_error") => Error.RateLimit,
        (400 or 404 or 422, "unsupported_protocol" or "unsupported_endpoint") => Error.Protocol,
        _ => Error.Unknown
    };

    private static string? Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    // The gateway has emitted timestamp-prefixed, 36-character references. Omit other formats and ambiguous values.
    private static string? RequestId(HttpResponseMessage response, string key)
    {
        if (!response.Headers.TryGetValues("X-Oneapi-Request-Id", out var values) &&
            !response.Headers.TryGetValues("Request-Id", out values)) return null;
        using var entries = values.GetEnumerator();
        if (!entries.MoveNext()) return null;
        var id = entries.Current;
        return !entries.MoveNext() && id.Length == 36 && id.All(char.IsAsciiLetterOrDigit) &&
            !id.Contains(key, StringComparison.OrdinalIgnoreCase) &&
            DateTime.TryParseExact(id.AsSpan(0, 14), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? id : null;
    }
}
