using KYNOVELT.Core;

namespace KYNOVELT.Providers;

public enum ProviderErrorCategory
{
    None,
    Authentication,
    UsageQuotaExhausted,
    RateLimited,
    CapabilityUnsupported,
    ContextOrBudgetLimit,
    AccountIneligible,
    NetworkTransport,
    ServerError,
    Validation
}

public sealed record ProviderErrorDetails(
    ProviderErrorCategory Category,
    string SafeMessage,
    int? HttpStatus = null,
    string? ErrorCode = null,
    int? RetryAfterSeconds = null,
    string? RequestId = null,
    bool NoPaidApiFallback = true);

public static class ProviderErrorClassifier
{
    public static ProviderErrorDetails Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is ChatGptFailure cgf)
        {
            var cat = cgf.Status switch
            {
                ChatGptStatus.LimitReached => ProviderErrorCategory.UsageQuotaExhausted,
                ChatGptStatus.RateLimited => ProviderErrorCategory.RateLimited,
                ChatGptStatus.Unsupported => ProviderErrorCategory.CapabilityUnsupported,
                ChatGptStatus.Expired or ChatGptStatus.Revoked or ChatGptStatus.IdentityOnly or ChatGptStatus.ConsentDeclined => ProviderErrorCategory.Authentication,
                ChatGptStatus.Ineligible => ProviderErrorCategory.AccountIneligible,
                ChatGptStatus.ConnectionFailed => ProviderErrorCategory.NetworkTransport,
                ChatGptStatus.InvalidResponse when cgf.SafeCode == "context_length_exceeded" => ProviderErrorCategory.ContextOrBudgetLimit,
                _ => ProviderErrorCategory.ServerError
            };
            return new(cat, cgf.Message, cgf.HttpStatus, cgf.SafeCode ?? cgf.ErrorCode, cgf.RetryAfterSeconds, cgf.RequestId, NoPaidApiFallback: true);
        }

        if (exception is ProviderFailure pf)
        {
            var cat = pf.IsQuotaExhausted ? ProviderErrorCategory.UsageQuotaExhausted : pf.Kind switch
            {
                FailureKind.Budget => ProviderErrorCategory.ContextOrBudgetLimit,
                FailureKind.Capability => ProviderErrorCategory.CapabilityUnsupported,
                FailureKind.Network => ProviderErrorCategory.NetworkTransport,
                FailureKind.ScopeOrPermission => ProviderErrorCategory.Authentication,
                FailureKind.Validation => ProviderErrorCategory.Validation,
                _ when pf.HttpStatus is 401 or 403 => ProviderErrorCategory.Authentication,
                _ when pf.HttpStatus == 429 => ProviderErrorCategory.RateLimited,
                _ when pf.HttpStatus >= 500 => ProviderErrorCategory.ServerError,
                _ => ProviderErrorCategory.ServerError
            };
            return new(cat, pf.Message, pf.HttpStatus, pf.ErrorCode, pf.RetryAfterSeconds, null, NoPaidApiFallback: true);
        }

        if (exception is AgentLimitException)
            return new(ProviderErrorCategory.ContextOrBudgetLimit, exception.Message);

        if (exception is OperationCanceledException)
            return new(ProviderErrorCategory.None, "Cancelled or timed out.");

        return new(ProviderErrorCategory.ServerError, exception.Message);
    }
}
