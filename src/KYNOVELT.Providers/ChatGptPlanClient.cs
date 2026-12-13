using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Providers;

public sealed record ChatGptModel(
    string Slug,
    string DisplayName,
    IReadOnlyList<string>? SupportedEfforts = null,
    string? DefaultEffort = null,
    IReadOnlyList<string>? InputModalities = null)
{
    public bool SupportsVision => InputModalities == null || InputModalities.Count == 0 ||
        InputModalities.Contains("image", StringComparer.OrdinalIgnoreCase);

    public override string ToString() => DisplayName;
}

public sealed class ChatGptPlanClient : IDisposable
{
    public const string ModelsDestination = ChatGptOAuth.Resource + "/models";
    public const string ResponsesDestination = ChatGptOAuth.Resource + "/responses";
    public static readonly Guid PlanImageCredentialId = new("4B594E4F-5645-4C54-504C-414E494D4147");

    public static ImageRoute CreateImageRoute(string modelSlug, Guid? credentialId = null) =>
        new(credentialId ?? PlanImageCredentialId, "ChatGPT plan", modelSlug, ResponsesDestination);
    private const int ModelCatalogByteLimit = 2 * 1024 * 1024;
    private const int EncryptedReasoningEventLimit = 256 * 1024;
    private static readonly TimeSpan ModelsTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ResponsesTimeout = TimeSpan.FromSeconds(120);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http;

    public ChatGptDiagnostics Diagnostics { get; set; } = new();

    public ChatGptPlanClient() : this(null) { }
    internal ChatGptPlanClient(HttpMessageHandler? handler) => http = handler == null ? HttpProvider.CreateClient() : new(handler);

    public async Task<IReadOnlyList<ChatGptModel>> ModelsAsync(ChatGptTokens tokens, CancellationToken token)
    {
        using var request = Authenticated(HttpMethod.Get, ModelsDestination, tokens);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(ModelsTimeout);
        try
        {
            using var body = await Diagnostics.RunAsync(ChatGptStage.ModelRequest, async () =>
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                Diagnostics.Http(ChatGptStage.ModelRequest, response);
                await CheckStatusAndLogAsync(response, tokens, budget.Token);
                return await ChatGptOAuth.ReadJsonAsync(response, ModelCatalogByteLimit, budget.Token, Diagnostics);
            });
            return Diagnostics.Run(ChatGptStage.ModelCatalog, () =>
            {
                var models = new List<ChatGptModel>();
                if (body.RootElement.ValueKind != JsonValueKind.Object ||
                    !body.RootElement.TryGetProperty("models", out var list) || list.ValueKind != JsonValueKind.Array)
                    throw ChatGptOAuth.InvalidResponse();

                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (ChatGptOAuth.Text(item, "visibility") != "list") continue;
                    var slug = ChatGptOAuth.Text(item, "slug");
                    var name = ChatGptOAuth.Text(item, "display_name") ?? slug;
                    if (slug is { Length: > 0 and <= 128 } &&
                        slug.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/') &&
                        name is { Length: > 0 and <= 180 } && !name.Any(char.IsControl) &&
                        !tokens.ContainsSecret(slug) && !tokens.ContainsSecret(name) && models.All(m => m.Slug != slug))
                    {
                        var efforts = ParseSupportedEfforts(item, tokens);
                        var defaultEffort = ParseDefaultEffort(item, efforts, tokens);
                        var modalities = ParseInputModalities(item, tokens);
                        models.Add(new(slug, name, efforts, defaultEffort, modalities));
                    }
                }
                Diagnostics.Catalog(list.GetArrayLength(), models.Count);
                return models.AsReadOnly();
            });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw ChatGptOAuth.ConnectionFailed("Loading ChatGPT models timed out."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        { throw ChatGptOAuth.ConnectionFailed("Could not connect to ChatGPT to load models."); }
    }

    public Task<AgentReply> ContinueAsync(ChatGptTokens tokens, ChatGptModel model, AgentRequest turn, CancellationToken token) =>
        ContinueAsync(tokens, model, turn, imageRoute: null, token);

    public Task<AgentReply> ContinueAsync(ChatGptTokens tokens, ChatGptModel model, AgentRequest turn,
        ImageRoute? imageRoute, CancellationToken token) =>
        Diagnostics.RunAsync(ChatGptStage.Inference, () => RequestTurnAsync(tokens, model, turn, token, imageRoute: imageRoute));

    public Task<AgentReply> ContinueStreamingAsync(ChatGptTokens tokens, ChatGptModel model, AgentRequest turn,
        Action<ProviderTextDelta> onDelta, CancellationToken token) =>
        ContinueStreamingAsync(tokens, model, turn, onDelta, imageRoute: null, token);

    public Task<AgentReply> ContinueStreamingAsync(ChatGptTokens tokens, ChatGptModel model, AgentRequest turn,
        Action<ProviderTextDelta> onDelta, ImageRoute? imageRoute, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(onDelta);
        return Diagnostics.RunAsync(ChatGptStage.Inference, () => RequestTurnAsync(tokens, model, turn, token, minimal: false, onDelta, imageRoute));
    }

    public Task<AgentReply> CheckAsync(ChatGptTokens tokens, ChatGptModel model, CancellationToken token) =>
        Diagnostics.RunAsync(ChatGptStage.Inference, () => RequestTurnAsync(tokens, model,
            new("Reply with a short greeting.", [], [], [], AgentLimits.Default.MaxContextBytes, AgentLimits.Default.MaxOutputBytes),
            token, minimal: true));

    private async Task<AgentReply> RequestTurnAsync(ChatGptTokens tokens, ChatGptModel model, AgentRequest turn,
        CancellationToken token, bool minimal = false, Action<ProviderTextDelta>? onDelta = null, ImageRoute? imageRoute = null)
    {
        if (turn.Image != null && !model.SupportsVision)
            throw new ProviderFailure($"Model '{model.DisplayName}' does not advertise image input.", FailureKind.Capability);
        if (turn.Exchanges.Any(x => x.Reply.Native == null || x.Reply.Calls.Count == 0 || x.Reply.Calls.Count != x.Results.Count))
            throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "Continuation requires a complete result for each native call.");
        using var request = Authenticated(HttpMethod.Post, ResponsesDestination, tokens);
        string? image = turn.Image == null ? null : turn.Image.ConsumeForTransport(imageRoute ?? CreateImageRoute(model.Slug), turn);
        string? requestedEffort = turn.ReasoningEffort?.Trim();
        string? supportedEffort = model.SupportedEfforts?.FirstOrDefault(e =>
            string.Equals(e, requestedEffort, StringComparison.OrdinalIgnoreCase));
        var payload = ResponsesProvider.BuildPayload(model.Slug, turn with { ReasoningEffort = supportedEffort }, legacy: false, plan: true, image: image);
        if (minimal)
        {
            // The documented connectivity request needs only model, input, store and stream.
            payload.Remove("instructions");
            payload.Remove("include");
            payload.Remove("reasoning");
        }
        var requestBody = JsonSerializer.SerializeToUtf8Bytes(payload, Wire);
        HttpProvider.TraceVision(turn.Image?.ByteCount ?? 0, image);
        int imageBytes = image == null ? 0 : JsonEncodedText.Encode(image).EncodedUtf8Bytes.Length;
        if (requestBody.Length - imageBytes > turn.MaxContextBytes) throw new AgentLimitException("Serialized ChatGPT request exceeded the context limit.");
        using (var json = JsonDocument.Parse(requestBody))
        {
            Protect(json.RootElement, tokens);
            HttpProvider.VerifyImageAttachment(json.RootElement, ApiProtocol.Responses, image);
        }
        request.Content = new ByteArrayContent(requestBody);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        Diagnostics.InferenceRequest(requestBody.Length, turn.Tools.Count, minimal);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(ResponsesTimeout);
        JsonElement terminal;
        bool sawOutputDelta = false;
        Action<ProviderTextDelta>? wrappedDelta = onDelta == null ? null : delta =>
        {
            if (!delta.IsReasoning && !string.IsNullOrEmpty(delta.TextDelta))
                sawOutputDelta = true;
            onDelta(delta);
        };
        try
        {
            turn.Image?.BeginTransport(budget.Token);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            Diagnostics.Http(ChatGptStage.Inference, response);
            Diagnostics.InferenceResponse(response);
            await CheckStatusAndLogAsync(response, tokens, budget.Token);
            var headers = response.Content.Headers;
            // The direct plan endpoint can omit Content-Type. In that case the bounded SSE parser
            // still requires a valid completed event before it yields any output or tool call.
            if (headers.NonValidated.Contains("Content-Type") &&
                !string.Equals(headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                throw RejectInference(ChatGptInferenceRejection.ContentType);
            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            terminal = await ReadCompletedAsync(stream, turn.MaxOutputBytes, tokens, wrappedDelta, budget.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw ChatGptOAuth.ConnectionFailed("The ChatGPT request timed out."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        { throw ChatGptOAuth.ConnectionFailed("Could not connect to the ChatGPT service."); }
        try
        {
            var reply = ResponsesProvider.ParseCompleted(terminal, (id, name, arguments) =>
            {
                if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || string.IsNullOrWhiteSpace(name) || arguments == null ||
                    Encoding.UTF8.GetByteCount(arguments) > FileCreationSchema.MaxArgumentsBytes || tokens.ContainsSecret(arguments))
                    throw ChatGptOAuth.InvalidResponse();
                using var args = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
                if (args.RootElement.ValueKind != JsonValueKind.Object) throw ChatGptOAuth.InvalidResponse();
                Protect(args.RootElement, tokens);
                var local = turn.Tools.FirstOrDefault(t => t.WireName == name);
                if (local == null) throw new ChatGptFailure(ChatGptStatus.Unsupported, "ChatGPT requested an undeclared tool.");
                return new(id, local.Name, arguments);
            }, plan: true);
            if (onDelta != null && !sawOutputDelta && !string.IsNullOrEmpty(reply.Text))
                onDelta(new ProviderTextDelta(reply.Text));
            return reply;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException ||
            ex is ProviderFailure and not ChatGptFailure)
        { throw RejectInference(ChatGptInferenceRejection.OutputShape); }
    }

    private ChatGptFailure RejectInference(ChatGptInferenceRejection reason)
    {
        Diagnostics.InferenceRejected(reason);
        return ChatGptOAuth.InvalidResponse();
    }

    private AgentLimitException RejectInferenceLimit(ChatGptInferenceRejection reason, string message)
    {
        Diagnostics.InferenceRejected(reason);
        return new AgentLimitException(message);
    }

    private static HttpRequestMessage Authenticated(HttpMethod method, string destination, ChatGptTokens tokens)
    {
        if (!tokens.AllowsPlan)
            throw new ChatGptFailure(ChatGptStatus.IdentityOnly, "Authorize ChatGPT plan use before sending requests.");
        if (tokens.ExpiresAt <= DateTimeOffset.UtcNow || !ChatGptOAuth.ValidArtifact(tokens.AccessToken))
            throw new ChatGptFailure(ChatGptStatus.Expired, "ChatGPT authentication expired. Sign in again.");
        var request = new HttpRequestMessage(method, destination);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        return request;
    }

    private async Task CheckStatusAndLogAsync(HttpResponseMessage response, ChatGptTokens tokens, CancellationToken token)
    {
        try { await CheckStatusAsync(response, tokens, token); }
        catch (ChatGptFailure ex)
        {
            Diagnostics.InferenceFailure(ex.HttpStatus, ex.SafeCode, ex.SafeType);
            throw;
        }
    }

    private static async Task CheckStatusAsync(HttpResponseMessage response, ChatGptTokens tokens, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        int status = (int)response.StatusCode;
        int? retryAfter = ExtractRetryAfter(response);
        string? requestId = SafeRequestId(response, tokens);
        JsonDocument? body = null;
        try { body = await ChatGptOAuth.ReadJsonAsync(response, 64 * 1024, token); }
        catch (ChatGptFailure error) when (error.Status == ChatGptStatus.InvalidResponse) { }
        using (body)
        {
            throw body != null
                ? ParseFailure(status, body.RootElement, retryAfter, requestId)
                : ParseFailure(status, null, null, null, retryAfter, requestId);
        }
    }

    internal static int? ExtractRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                double seconds = delta.TotalSeconds;
                if (seconds >= 0) return (int)Math.Min(Math.Ceiling(seconds), 86400);
            }
            if (retryAfter.Date is { } date)
            {
                double seconds = (date - DateTimeOffset.UtcNow).TotalSeconds;
                if (seconds >= 0) return (int)Math.Min(Math.Ceiling(seconds), 86400);
            }
        }
        if (response.Headers.TryGetValues("Retry-After", out var values))
        {
            var raw = values.FirstOrDefault()?.Trim();
            if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds))
                return Math.Min(seconds, 86400);
        }
        return null;
    }

    private static string? SafeRequestId(HttpResponseMessage response, ChatGptTokens tokens)
    {
        foreach (var header in new[] { "x-request-id", "openai-request-id" })
            if (response.Headers.TryGetValues(header, out var values) && values.FirstOrDefault() is { Length: > 0 and <= 80 } id &&
                id.StartsWith("req_", StringComparison.Ordinal) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') &&
                !tokens.ContainsSecret(id)) return id;
        return null;
    }

    internal static ChatGptFailure ParseFailure(int? httpStatus, JsonElement root, int? retryAfterSeconds = null, string? requestId = null)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return ParseFailure(httpStatus, null, null, null, retryAfterSeconds, requestId);
        var errorObj = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : (JsonElement?)null;
        var detailObj = root.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.Object ? d : (JsonElement?)null;
        string? code = (errorObj is { } err ? ChatGptOAuth.Text(err, "code") : null)
            ?? (detailObj is { } det ? ChatGptOAuth.Text(det, "code") : null)
            ?? ChatGptOAuth.Text(root, "code");
        string? type = (errorObj is { } err2 ? ChatGptOAuth.Text(err2, "type") : null)
            ?? (detailObj is { } det2 ? ChatGptOAuth.Text(det2, "type") : null)
            ?? ChatGptOAuth.Text(root, "type");
        string? detail = ChatGptOAuth.Text(root, "detail")
            ?? (errorObj is { } err3 ? ChatGptOAuth.Text(err3, "message") ?? ChatGptOAuth.Text(err3, "detail") : null)
            ?? (detailObj is { } det3 ? ChatGptOAuth.Text(det3, "message") ?? ChatGptOAuth.Text(det3, "detail") : null)
            ?? ChatGptOAuth.Text(root, "message");
        return ParseFailure(httpStatus, code, type, detail, retryAfterSeconds, requestId);
    }

    internal static ChatGptFailure Diagnosed(int? httpStatus, string? code, string? requestId = null) =>
        ParseFailure(httpStatus, code, null, null, null, requestId);

    internal static ChatGptFailure ParseFailure(int? httpStatus, string? code, string? type = null, string? detail = null,
        int? retryAfterSeconds = null, string? requestId = null)
    {
        static bool EqualsAny(string? value, params string[] candidates) =>
            value != null && candidates.Any(c => string.Equals(value, c, StringComparison.OrdinalIgnoreCase));
        static bool StartsWithAny(string? value, params string[] prefixes) =>
            value != null && prefixes.Any(p => value.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        static bool ContainsAny(string? value, params string[] markers) =>
            value != null && markers.Any(m => value.Contains(m, StringComparison.OrdinalIgnoreCase));

        bool isUsageLimit =
            EqualsAny(code, "subscription_sharing_usage_limit_exceeded", "insufficient_quota", "usage_limit", "usage_limit_reached", "usage_limit_exceeded", "quota_exceeded", "billing_hard_limit_reached") ||
            EqualsAny(type, "subscription_sharing_usage_limit_exceeded", "insufficient_quota", "usage_limit", "usage_limit_reached", "usage_limit_exceeded", "quota_exceeded", "billing_hard_limit_reached") ||
            ((httpStatus is null or 429) && ContainsAny(detail, "subscription_sharing_usage_limit_exceeded", "insufficient_quota", "usage_limit_reached", "usage_limit_exceeded", "usage_limit", "usage limit", "quota exceeded"));

        bool isRevoked =
            EqualsAny(code, "chatpass_v2_scope_not_authorized", "chatpass_v2_invalid_authorization_context") ||
            EqualsAny(type, "chatpass_v2_scope_not_authorized", "chatpass_v2_invalid_authorization_context") ||
            ContainsAny(detail, "chatpass_v2_scope_not_authorized", "chatpass_v2_invalid_authorization_context");

        bool isUnsupported =
            EqualsAny(code, "subscription_sharing_unsupported_capability", "subscription_sharing_route_not_supported", "unsupported_capability", "route_not_supported", "model_not_found", "unsupported_model") ||
            EqualsAny(type, "subscription_sharing_unsupported_capability", "subscription_sharing_route_not_supported", "unsupported_capability", "route_not_supported", "model_not_found", "unsupported_model");

        bool isUsageUnavailable =
            EqualsAny(code, "subscription_sharing_usage_unavailable") ||
            EqualsAny(type, "subscription_sharing_usage_unavailable");

        bool isIneligible =
            EqualsAny(code, "subscription_sharing_user_not_eligible", "not_eligible", "ineligible", "workspace_not_eligible", "user_not_eligible", "subscription_required") ||
            EqualsAny(type, "subscription_sharing_user_not_eligible", "not_eligible", "ineligible", "workspace_not_eligible", "user_not_eligible", "subscription_required") ||
            StartsWithAny(code, "subscription_sharing_", "chatpass_v2_") ||
            StartsWithAny(type, "subscription_sharing_", "chatpass_v2_") ||
            (httpStatus == 403 && (
                StartsWithAny(code, "workspace_", "entitlement_", "plan_", "account_") ||
                StartsWithAny(type, "workspace_", "entitlement_", "plan_", "account_") ||
                ContainsAny(detail, "subscription_sharing_", "chatpass_v2_", "not eligible", "ineligible", "entitlement")));

        bool isContextLimit =
            httpStatus == 413 ||
            EqualsAny(code, "context_length_exceeded") ||
            EqualsAny(type, "context_length_exceeded") ||
            ContainsAny(detail, "context_length_exceeded", "maximum context length");

        bool isMaxOutputTokens =
            EqualsAny(code, "max_output_tokens", "max_tokens") ||
            EqualsAny(type, "max_output_tokens", "max_tokens");

        bool isContentFilter =
            EqualsAny(code, "content_filter") ||
            EqualsAny(type, "content_filter");

        bool isInvalidRequest =
            EqualsAny(code, "invalid_request_error", "previous_response_not_found") ||
            EqualsAny(type, "invalid_request_error", "previous_response_not_found");

        bool isServerError =
            EqualsAny(code, "server_error", "model_error") ||
            EqualsAny(type, "server_error", "model_error");

        bool isRateLimited =
            EqualsAny(code, "rate_limit_exceeded", "slow_down", "rate_limit_error", "too_many_requests") ||
            EqualsAny(type, "rate_limit_exceeded", "slow_down", "rate_limit_error", "too_many_requests") ||
            httpStatus == 429;

        var (status, message) = true switch
        {
            _ when isUsageLimit => (ChatGptStatus.LimitReached, "ChatGPT usage limit reached. Review the applicable limit in Manage usage. No automatic fallback to paid API keys will occur."),
            _ when isRevoked => (ChatGptStatus.Revoked, "OpenAI rejected this plan permission. Review the grant or sign in again."),
            _ when isUnsupported => (ChatGptStatus.Unsupported, "The selected ChatGPT model or route does not support this operation. No automatic fallback to paid API keys will occur."),
            _ when isUsageUnavailable => (ChatGptStatus.Unavailable, "ChatGPT could not authorize usage for this request. Review Manage usage or try again later."),
            _ when isIneligible => (ChatGptStatus.Ineligible, "The selected account or workspace is ineligible for ChatGPT plan inference."),
            _ when httpStatus == 401 => (ChatGptStatus.Expired, "OpenAI rejected the ChatGPT authentication. Sign in again."),
            _ when isRateLimited => (ChatGptStatus.RateLimited, retryAfterSeconds is > 0
                ? $"OpenAI rate-limited this request. Try again in {retryAfterSeconds}s."
                : "OpenAI rate-limited this request. Try again shortly."),
            _ when isContextLimit => (ChatGptStatus.InvalidResponse, "The ChatGPT request exceeded the model's context length limit."),
            _ when isMaxOutputTokens => (ChatGptStatus.InvalidResponse, "The ChatGPT response reached the maximum output token limit."),
            _ when isContentFilter => (ChatGptStatus.Unavailable, "OpenAI content policy filtered the ChatGPT response."),
            _ when isInvalidRequest => (ChatGptStatus.Unsupported, "OpenAI rejected the ChatGPT request parameters or tool format."),
            _ when isServerError => (ChatGptStatus.Unavailable, "OpenAI reported a temporary server error while processing the ChatGPT request."),
            _ when httpStatus == 403 => (ChatGptStatus.Unavailable, "OpenAI policy prevented this ChatGPT request."),
            _ => (ChatGptStatus.Unavailable, "The ChatGPT request could not complete.")
        };
        string details = httpStatus is { } http ? $" (HTTP {http})" : "";
        if (requestId != null) details += $" Request {requestId}.";
        var safeCode = ChatGptDiagnostics.KnownInferenceError(code) ?? (isContextLimit ? "context_length_exceeded" : null);
        return new(status, message + details, httpStatus, requestId, retryAfterSeconds)
        {
            SafeCode = safeCode,
            SafeType = ChatGptDiagnostics.KnownInferenceError(type),
            ErrorCode = safeCode,
            IsQuotaExhausted = isUsageLimit
        };
    }

    private static string TrimSingleLeadingSpace(string value) =>
        value.Length > 0 && value[0] == ' ' ? value[1..] : value;

    private static bool HasEncryptedReasoning(JsonElement root)
    {
        if (!root.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var item in output.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                ChatGptOAuth.Text(item, "type") == "reasoning" &&
                item.TryGetProperty("encrypted_content", out var encrypted) &&
                encrypted.ValueKind == JsonValueKind.String &&
                encrypted.GetString() is { Length: > 0 })
                return true;
        }
        return false;
    }

    private async Task<JsonElement> ReadCompletedAsync(Stream stream, int outputLimit, ChatGptTokens tokens,
        Action<ProviderTextDelta>? onDelta, CancellationToken token)
    {
        var buffer = new byte[4096];
        int total = 0;
        int events = 0;
        long maxEventBytes = 0;
        var reportedTypes = new HashSet<string>(StringComparer.Ordinal);
        int maxEventLimit = Math.Max(outputLimit, EncryptedReasoningEventLimit);
        int maxWire = Math.Clamp(maxEventLimit * 8, 8192, 2 * 1024 * 1024);
        using var line = new MemoryStream();
        using var data = new MemoryStream();
        var utf8 = new UTF8Encoding(false, true);
        string? eventName = null;
        int read;
        try
        {
            while ((read = await stream.ReadAsync(buffer, token)) > 0)
            {
                total += read;
                if (total > maxWire) throw RejectInferenceLimit(ChatGptInferenceRejection.WireLimit, "ChatGPT stream exceeded its wire budget.");
                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] != '\n')
                    {
                        if (line.Length >= maxEventLimit) throw RejectInferenceLimit(ChatGptInferenceRejection.LineLimit, "ChatGPT stream line exceeded its output budget.");
                        line.WriteByte(buffer[i]);
                        continue;
                    }
                    string field = utf8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
                    line.SetLength(0);
                    if (field.StartsWith("event:", StringComparison.Ordinal))
                        eventName = TrimSingleLeadingSpace(field[6..]);
                    else if (field.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var value = Encoding.UTF8.GetBytes(TrimSingleLeadingSpace(field[5..]));
                        if (data.Length + value.Length + 1 > maxEventLimit)
                            throw RejectInferenceLimit(ChatGptInferenceRejection.EventLimit, "ChatGPT stream event exceeded its output budget.");
                        if (data.Length > 0) data.WriteByte((byte)'\n');
                        data.Write(value);
                    }
                    else if (field.Length == 0)
                    {
                        if (data.Length > 0)
                        {
                            if (data.GetBuffer().AsSpan(0, (int)data.Length).SequenceEqual("[DONE]"u8))
                            {
                                data.SetLength(0);
                                eventName = null;
                                continue;
                            }
                            long eventBytes = data.Length;
                            events++;
                            maxEventBytes = Math.Max(maxEventBytes, eventBytes);
                            using var json = JsonDocument.Parse(data.ToArray(), FileCreationSchema.JsonOptions);
                            data.SetLength(0);
                            var root = json.RootElement;
                            var type = ChatGptOAuth.Text(root, "type");
                            var safeType = ChatGptDiagnostics.InferenceEventType(type);
                            if (reportedTypes.Add(safeType)) Diagnostics.InferenceEvent(safeType, eventBytes);
                            if (type == null || (eventName != null && eventName != type)) throw RejectInference(ChatGptInferenceRejection.EventType);
                            if (eventBytes > outputLimit && !(type == "response.completed" && HasEncryptedReasoning(root)))
                                throw RejectInferenceLimit(ChatGptInferenceRejection.EventLimit, "ChatGPT stream event exceeded its output budget.");
                            if (type is "response.output_text.delta" or "response.reasoning_summary_text.delta" or "response.reasoning_text.delta" &&
                                onDelta != null &&
                                root.TryGetProperty("delta", out var deltaProp) && deltaProp.ValueKind == JsonValueKind.String)
                            {
                                string deltaText = deltaProp.GetString()!;
                                if (tokens.ContainsSecret(deltaText))
                                    throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "ChatGPT authentication material was detected in model data.");
                                if (deltaText.Length > 0)
                                    onDelta(new ProviderTextDelta(deltaText, IsReasoning: type != "response.output_text.delta"));
                            }
                            if (type is "response.completed" or "response.failed" or "response.incomplete" or "response.cancelled")
                            {
                                Protect(root, tokens);
                                var result = root.GetProperty("response");
                                if (type == "response.completed" && ChatGptOAuth.Text(result, "status") == "completed") return result.Clone();
                                if (result.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                                {
                                    string? errCode = ChatGptOAuth.Text(error, "code");
                                    string? errType = ChatGptOAuth.Text(error, "type");
                                    string? errMsg = ChatGptOAuth.Text(error, "message") ?? ChatGptOAuth.Text(error, "detail");
                                    var failure = ParseFailure(null, errCode, errType, errMsg);
                                    Diagnostics.InferenceFailure(null, failure.SafeCode ?? errCode, failure.SafeType ?? errType);
                                    throw failure;
                                }
                                string? incompleteReason = result.TryGetProperty("incomplete_details", out var inc) && inc.ValueKind == JsonValueKind.Object
                                    ? ChatGptOAuth.Text(inc, "reason") : null;
                                if (type == "response.incomplete" && incompleteReason != null &&
                                    (string.Equals(incompleteReason, "max_output_tokens", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(incompleteReason, "max_tokens", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(incompleteReason, "content_filter", StringComparison.OrdinalIgnoreCase)))
                                {
                                    Diagnostics.InferenceFailure(null, incompleteReason, null, incompleteReason);
                                    throw ParseFailure(null, incompleteReason, null, incompleteReason);
                                }
                                Diagnostics.InferenceFailure(null, null, null, incompleteReason);
                                Diagnostics.InferenceRejected(ChatGptInferenceRejection.TerminalStatus);
                                throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "ChatGPT inference ended without completed output.");
                            }
                            if (type == "error")
                            {
                                Protect(root, tokens);
                                var errObj = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : (JsonElement?)null;
                                string? errCode = (errObj is { } eo ? ChatGptOAuth.Text(eo, "code") : null) ?? ChatGptOAuth.Text(root, "code");
                                string? errType = (errObj is { } eo2 ? ChatGptOAuth.Text(eo2, "type") : null) ?? ChatGptOAuth.Text(root, "type");
                                string? errMsg = (errObj is { } eo3 ? ChatGptOAuth.Text(eo3, "message") ?? ChatGptOAuth.Text(eo3, "detail") : null)
                                    ?? ChatGptOAuth.Text(root, "detail") ?? ChatGptOAuth.Text(root, "message");
                                var failure = ParseFailure(null, errCode, errType, errMsg);
                                Diagnostics.InferenceFailure(null, failure.SafeCode ?? errCode, failure.SafeType ?? errType);
                                throw failure;
                            }
                        }
                        eventName = null;
                    }
                }
            }
        }
        catch (DecoderFallbackException) { throw RejectInference(ChatGptInferenceRejection.InvalidUtf8); }
        catch (JsonException) { throw RejectInference(ChatGptInferenceRejection.InvalidJson); }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        { throw RejectInference(ChatGptInferenceRejection.TerminalShape); }
        finally { Diagnostics.InferenceStream(total, events, maxEventBytes); }
        Diagnostics.InferenceRejected(ChatGptInferenceRejection.MissingCompletion);
        throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "ChatGPT stream ended before a completed response.");
    }

    internal static void Protect(JsonElement element, ChatGptTokens tokens)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                if (tokens.ContainsSecret(element.GetString()!))
                    throw new ChatGptFailure(ChatGptStatus.InvalidResponse, "ChatGPT authentication material was detected in model data.");
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) Protect(item, tokens);
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (tokens.ContainsSecret(property.Name)) throw ChatGptOAuth.InvalidResponse();
                    Protect(property.Value, tokens);
                }
                break;
        }
    }

    private static IReadOnlyList<string>? ParseSupportedEfforts(JsonElement item, ChatGptTokens tokens)
    {
        if (!item.TryGetProperty("supported_reasoning_levels", out var levelsEl) || levelsEl.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in levelsEl.EnumerateArray().Take(16))
        {
            string? effort = entry.ValueKind switch
            {
                JsonValueKind.String => entry.GetString(),
                JsonValueKind.Object => ChatGptOAuth.Text(entry, "effort")
                    ?? ChatGptOAuth.Text(entry, "reasoning_effort")
                    ?? ChatGptOAuth.Text(entry, "level")
                    ?? ChatGptOAuth.Text(entry, "slug")
                    ?? ChatGptOAuth.Text(entry, "id"),
                _ => null
            };
            if (IsSafeModelTag(effort, maxLength: 24, tokens) && seen.Add(effort!))
                list.Add(effort!);
        }
        return list.Count > 0 ? list.AsReadOnly() : Array.Empty<string>();
    }

    private static string? ParseDefaultEffort(JsonElement item, IReadOnlyList<string>? supportedEfforts, ChatGptTokens tokens)
    {
        string? raw = ChatGptOAuth.Text(item, "default_reasoning_level");
        if (!IsSafeModelTag(raw, maxLength: 24, tokens))
            return null;
        if (supportedEfforts is { Count: > 0 })
            return supportedEfforts.FirstOrDefault(e => string.Equals(e, raw, StringComparison.OrdinalIgnoreCase));
        return raw;
    }

    private static IReadOnlyList<string>? ParseInputModalities(JsonElement item, ChatGptTokens tokens)
    {
        if (!item.TryGetProperty("input_modalities", out var modalitiesEl) || modalitiesEl.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in modalitiesEl.EnumerateArray().Take(16))
        {
            if (entry.ValueKind != JsonValueKind.String) continue;
            string? mod = entry.GetString();
            if (IsSafeModelTag(mod, maxLength: 32, tokens) && seen.Add(mod!))
                list.Add(mod!);
        }
        return list.Count > 0 ? list.AsReadOnly() : Array.Empty<string>();
    }

    private static bool IsSafeModelTag(string? value, int maxLength, ChatGptTokens tokens) =>
        value is { Length: > 0 } && value.Length <= maxLength &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
        !tokens.ContainsSecret(value);

    public void Dispose() => http.Dispose();
}
