using System.Diagnostics;

namespace KYNOVELT.Providers;

public enum ChatGptStage
{
    LocalRegistration, LoopbackListener, BrowserLaunch, BrowserCallback, TokenExchange,
    TokenGrant, SigningKeys, IdentityValidation, RegistrationBinding, AccountStorage,
    TokenRefresh, ModelRequest, ModelCatalog, ModelPicker, Inference
}

// The report is built entirely from local constants, numeric measurements and booleans.
// Never accept a URL, provider message, account label, request payload or token as a log entry.
public sealed class ChatGptDiagnostics
{
    private readonly Queue<string> entries = new();
    private readonly object gate = new();
    private long started = Stopwatch.GetTimestamp();
    private const int Capacity = 80;

    public void Reset()
    {
        lock (gate)
        {
            entries.Clear();
            started = Stopwatch.GetTimestamp();
        }
    }

    private void Add(string value)
    {
        lock (gate)
        {
            if (entries.Count == Capacity) entries.Dequeue();
            entries.Enqueue($"{DateTimeOffset.UtcNow:O} +{Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}ms {value}");
        }
    }

    public string Report()
    {
        lock (gate)
            return $"KYNOVELT · provider build {typeof(ChatGptDiagnostics).Module.ModuleVersionId:D}\n" +
                (entries.Count == 0 ? "No connection steps recorded in this session." : string.Join("\n", entries));
    }

    private void Failed(ChatGptStage stage, Exception failure)
    {
        string reason = failure switch
        {
            ChatGptFailure e => e.Status.ToString(),
            OperationCanceledException => "CancelledOrTimedOut",
            HttpRequestException => "Network",
            System.Net.Sockets.SocketException => "Socket",
            UnauthorizedAccessException => "AccessDenied",
            _ => "OperationFailed"
        };
        Add($"{stage} failed ({reason})");
    }

    public T Run<T>(ChatGptStage stage, Func<T> action)
    {
        Add($"{stage} started");
        try { var result = action(); Add($"{stage} completed"); return result; }
        catch (Exception e) { Failed(stage, e); throw; }
    }

    public async Task<T> RunAsync<T>(ChatGptStage stage, Func<Task<T>> action)
    {
        Add($"{stage} started");
        try { var result = await action(); Add($"{stage} completed"); return result; }
        catch (Exception e) { Failed(stage, e); throw; }
    }

    internal void Http(ChatGptStage stage, HttpResponseMessage response) =>
        Add($"{stage} HTTP {(int)response.StatusCode}");

    internal static string? KnownOAuthError(string? code) => code is "invalid_client" or "invalid_request"
        or "unauthorized_client" or "invalid_grant" or "access_denied" or "unsupported_grant_type"
        or "invalid_scope" or "invalid_target" or "server_error" or "temporarily_unavailable"
        or "invalid_refresh_token" or "token_expired" or "refresh_token_expired" or "refresh_token_invalidated"
        or "refresh_token_reused" ? code : null;

    internal void OAuthError(string? code) => Add($"OAuth error {KnownOAuthError(code) ?? "unclassified"}");
    internal void Permissions(ChatGptTokens grant) =>
        Add($"Grant openid={grant.Scopes.Contains("openid")} resource.invoke={grant.Scopes.Contains("resource.invoke")} " +
            $"plan={grant.Scopes.Contains(ChatGptOAuth.PlanScope)} accessPresent={grant.AccessToken != null}");
    internal void Catalog(int received, int listed) => Add($"ModelCatalog received={received} listed={listed}");
    internal void ModelBodyRead(long bytes, int limit) => Add($"ModelRequest bodyBytes={bytes} limitBytes={limit}");
    internal void ModelBodyTooLarge(int limit) => Add($"ModelRequest body exceeded limitBytes={limit}");
    internal void ModelBodyInvalidJson() => Add("ModelRequest body rejected by strict JSON validation");
    public void Picker(int count, bool selected) => Add($"ModelPicker published={count} selected={selected}");
    internal void InferenceRequest(int bytes, int tools, bool minimal) =>
        Add($"Inference requestBytes={bytes} tools={tools} minimal={minimal}");

    internal void InferenceResponse(HttpResponseMessage response)
    {
        var headers = response.Content.Headers;
        string media = headers.ContentType?.MediaType?.ToLowerInvariant() switch
        {
            "text/event-stream" => "text/event-stream",
            "application/json" => "application/json",
            "text/plain" => "text/plain",
            "text/html" => "text/html",
            null => headers.NonValidated.Contains("Content-Type") ? "invalid" : "absent",
            _ => "other"
        };
        string encoding = headers.ContentEncoding.Count == 0 ? "absent" :
            string.Join(",", headers.ContentEncoding.Take(4).Select(x => x.ToLowerInvariant() switch
            {
                "identity" => "identity", "gzip" => "gzip", "deflate" => "deflate", "br" => "br",
                "zstd" => "zstd", _ => "other"
            }));
        Add($"Inference responseMedia={media} contentEncoding={encoding} declaredBytes={headers.ContentLength?.ToString() ?? "unknown"}");
    }

    internal static string InferenceEventType(string? type) => type switch
    {
        "response.created" or "response.in_progress" or "response.output_item.added" or "response.output_item.done"
            or "response.content_part.added" or "response.content_part.done" or "response.output_text.delta"
            or "response.output_text.done" or "response.function_call_arguments.delta" or "response.function_call_arguments.done"
            or "response.completed" or "response.failed" or "response.incomplete" or "response.cancelled" or "error" => type,
        null => "missing",
        _ => "other"
    };

    internal static string? KnownInferenceError(string? code) => code?.ToLowerInvariant() switch
    {
        "server_error" or "model_error" or "invalid_request_error" or "context_length_exceeded"
            or "previous_response_not_found" or "rate_limit_exceeded" or "slow_down" or "rate_limit_error"
            or "too_many_requests" or "insufficient_quota" or "usage_limit" or "usage_limit_reached"
            or "usage_limit_exceeded" or "quota_exceeded" or "billing_hard_limit_reached"
            or "subscription_sharing_usage_limit_exceeded" or "subscription_sharing_usage_unavailable"
            or "subscription_sharing_user_not_eligible" or "subscription_sharing_unsupported_capability"
            or "subscription_sharing_route_not_supported" or "chatpass_v2_scope_not_authorized"
            or "chatpass_v2_invalid_authorization_context" or "unsupported_capability" or "route_not_supported"
            or "model_not_found" or "unsupported_model" or "unsupported_tools" or "tool_use_not_supported"
            or "max_output_tokens" or "max_tokens" or "content_filter" or "not_eligible" or "ineligible"
            or "workspace_not_eligible" or "user_not_eligible" or "subscription_required" => code.ToLowerInvariant(),
        _ => null
    };

    internal void InferenceFailure(int? httpStatus, string? code, string? type, string? incompleteReason = null)
    {
        string safeCode = KnownInferenceError(code) ?? KnownInferenceError(type) ?? KnownInferenceError(incompleteReason) ?? "unclassified";
        string source = httpStatus is { } http ? $"http={http}" : "sse";
        Add($"Inference error {source} code={safeCode}");
    }

    internal void InferenceEvent(string safeType, long bytes) => Add($"Inference event={safeType} eventBytes={bytes}");
    internal void InferenceStream(int bytes, int events, long maxEventBytes) =>
        Add($"Inference streamBytes={bytes} events={events} maxEventBytes={maxEventBytes}");
    internal void InferenceRejected(ChatGptInferenceRejection reason) => Add($"Inference rejection={reason}");
    internal void RejectedCallback(bool exactRoute) =>
        Add(exactRoute ? "BrowserCallback rejected transaction" : "BrowserCallback rejected request route");
}

internal enum ChatGptInferenceRejection
{
    ContentType, InvalidUtf8, InvalidJson, EventType, TerminalShape, TerminalStatus, MissingCompletion, OutputShape,
    WireLimit, LineLimit, EventLimit
}
