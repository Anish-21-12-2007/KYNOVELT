using System.Text.Json;

namespace KYNOVELT.Core;

public enum InteractionChannel { Text, Voice }
public sealed record UserInstruction(string Text, InteractionChannel Channel = InteractionChannel.Text);
public sealed record ProviderRequest(string Text);
public sealed record ProviderTextDelta(string TextDelta, bool IsReasoning = false, int Turn = 0);
public abstract record ProviderReply;
public sealed record Conversation(string Text) : ProviderReply;
public sealed record ToolRequest(string Id, string Name, string Arguments) : ProviderReply;
public interface IAiProvider
{
    Task<ProviderReply> RequestAsync(string instruction, CancellationToken cancellation);
    Task<ProviderReply> RequestAsync(ProviderRequest request, CancellationToken cancellation)
        => RequestAsync(request.Text, cancellation);
}
public interface IStreamingAiProvider : IAiProvider
{
    Task<ProviderReply> RequestStreamingAsync(ProviderRequest request, Action<ProviderTextDelta> onDelta, CancellationToken cancellation);
}

public enum Risk { Routine, Sensitive, HighImpact }
public enum PermissionMode { AskMe, ApproveForMe, FullAccess }
public enum PermissionDecision { Denied, Approved }
public enum PolicyDecision { Deny, Review, Permit }

public sealed record ToolSchema(string Name, string WireName, string Description, string ParametersJson,
    string RequiredCapability = "native-functions", int FeedbackBytes = 768, bool AllowRepeatedExecution = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool RequiresExclusiveTurn = false);
public static class FileCreationSchema
{
    public const int MaxArgumentsBytes = 128 * 1024;
    public static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false, MaxDepth = 16 };
    public static readonly ToolSchema Definition = new("file.create", "file_create",
        "Propose creating one new plain text file in the isolated workspace.",
        """{"type":"object","properties":{"fileName":{"type":"string"},"content":{"type":"string"}},"required":["fileName","content"],"additionalProperties":false}""");
}

// Only a trusted tool validator constructs these immutable details; payload is data for preview.
public sealed record ActionDetails(string ResourceScope, string Target, string Payload, string? ReviewPreview = null);
public sealed record ActionBinding(Guid TaskId, Guid ActionId, string Tool, Risk Risk, ActionDetails Details);
public sealed record ApprovalRequest(Guid Challenge, ActionBinding Action, DateTimeOffset ExpiresAt, PolicyDecision Decision, PermissionMode Mode);
public sealed record ApprovalResponse(Guid Receipt);
public interface IActionPolicy
{
    ApprovalRequest Evaluate(ActionBinding action, TimeSpan lifetime);
    bool Consume(ApprovalRequest request, ActionBinding action, ApprovalResponse? response);
    void Close(ApprovalRequest request);
}
public interface IApprovalChannel
{
    Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation);
}

public interface ITool
{
    ToolSchema Schema { get; }
    Risk Risk { get; }
    ActionDetails Validate(string arguments);
    ActionDetails Validate(string arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Validate(arguments);
    }
    Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context);
}
public interface IToolRegistry
{
    IReadOnlyList<ToolSchema> Declarations => [];
    ITool Resolve(string name);
}
public sealed class RegisteredTools : IToolRegistry
{
    private readonly Dictionary<string, Lazy<ITool>> tools = new(StringComparer.Ordinal);
    public IReadOnlyList<ToolSchema> Declarations { get; }
    public RegisteredTools(params (ToolSchema Schema, Func<ITool> Open)[] registrations)
    {
        var schemas = registrations.Select(r => r.Schema).ToArray();
        if (schemas.Select(s => s.WireName).Distinct(StringComparer.Ordinal).Count() != schemas.Length)
            throw new ArgumentException("Wire tool names must be unique.", nameof(registrations));
        Declarations = Array.AsReadOnly(schemas);
        foreach (var (schema, open) in registrations)
            tools.Add(schema.Name, new Lazy<ITool>(() => {
                var tool = open();
                return tool.Schema == schema ? tool : throw new InvalidOperationException("Registration does not match tool.");
            }));
    }
    public ITool Resolve(string name) => tools.TryGetValue(name, out var tool)
        ? tool.Value : throw new RejectedRequest("Unsupported tool.");
}

public enum ExecutionStatus
{
    Verified, Denied, Rejected, Duplicate, Cancelled, TimedOut,
    ProviderFailed, FileFailed, Unverified, ConversationalReply, ApprovalTimedOut, LimitReached, CompletedWithFailures,
    ExecutionFailed
}
public enum FailureKind { None, Provider, Validation, ScopeOrPermission, ApprovalExpired, Duplicate, Cancelled, Budget, Execution, Verification, UserDenied, Network, Capability, DesktopFocusChanged, DesktopFocusUnavailable, DesktopElevationMismatch }
public abstract record VerificationEvidence(string Method, string Target);
public sealed record ClarificationEvidence(string Destination)
    : VerificationEvidence("Single-use user clarification bound to the active action", Destination);
public sealed record FileReadbackEvidence(string Path, long BytesCompared, string Sha256)
    : VerificationEvidence("Independent file read-back", Path);
public sealed record FilesystemEvidence(string Path, string Checked, string Identity, string? Fingerprint = null,
    Guid? RecoveryId = null) : VerificationEvidence(Checked, Path);
public sealed record ProcessExecutionEvidence(string Target, string CommandId, int ProcessId, int ExitCode,
    long DurationMs, long StdoutBytes, long StderrBytes, bool StdoutTruncated, bool StderrTruncated,
    string ExecutableSha256, bool InJobObject, bool OutputRedacted)
    : VerificationEvidence("Direct Windows process execution", Target);
public sealed record ProcessStatusEvidence(string Target, Guid AuraProcessId, int ProcessId, string LifecycleState,
    int? ExitCode, long DurationMs, long StdoutBytes, long StderrBytes, bool InJobObject, string? WindowTitle)
    : VerificationEvidence("OS process handle and identity check", Target);
public sealed record ProcessOutputEvidence(string Target, Guid AuraProcessId, string Stream, int StartLine,
    int LineCount, long ReturnedBytes, bool Truncated, bool Redacted)
    : VerificationEvidence("Bounded local stream read-back", Target);
public sealed record ProcessStopEvidence(string Target, Guid AuraProcessId, int ProcessId, string Outcome, bool Terminated)
    : VerificationEvidence("Verified process termination", Target);
public sealed record ApplicationListEvidence(string Target, int ApprovedCount, int DiscoveredCount)
    : VerificationEvidence("Trusted local application catalog check", Target);
public sealed record ApplicationCandidate(string Id, string DisplayName);
public sealed record ApplicationLookupEvidence(IReadOnlyList<ApplicationCandidate> Candidates)
    : VerificationEvidence("Trusted local application catalog check", "Installed applications");
public sealed record ApplicationLaunchEvidence(string Target, string AppId, string Outcome, int? ProcessId,
    Guid? AuraProcessId, string? WindowTitle, bool InJobObject, long? WindowHandle = null, string? Reason = null, string? DisplayName = null)
    : VerificationEvidence("OS process and window verification", Target);
public sealed record ApplicationWindowEvidence(string Target, Guid AuraProcessId, int ProcessId, string Outcome,
    long WindowHandle, bool ForegroundVerified, string? WindowTitle)
    : VerificationEvidence("OS foreground window verification", Target);
public sealed record ApplicationCloseEvidence(string Target, Guid AuraProcessId, int ProcessId, string Outcome, bool Exited)
    : VerificationEvidence("Graceful WM_CLOSE verification", Target);
public sealed record ProjectOverviewEvidence(string Target, string ProjectKind, int ManifestCount,
    int IndexedFileCount, bool BuildRunnerEnabled)
    : VerificationEvidence("Deterministic local project detection", Target);
public sealed record ProjectSearchEvidence(string Target, string QueryHash, int FilesScanned,
    int MatchCount, int RedactedCount)
    : VerificationEvidence("Bounded local text search", Target);
public sealed record ProjectGitStatusEvidence(string Target, bool RepoRootVerified, string Branch,
    int ChangedCount, bool InJobObject)
    : VerificationEvidence("Hardened local Git status inspection", Target);
public sealed record ProjectGitDiffEvidence(string Target, bool Staged, long DiffBytes,
    bool Truncated, bool InJobObject, bool Redacted)
    : VerificationEvidence("Hardened local Git diff inspection", Target);
public sealed record ProjectPatchEvidence(string Target, string Checked, string Identity, string Sha256,
    Guid? RecoveryId, int LinesReplaced)
    : VerificationEvidence(Checked, Target);
public sealed record BrowserVerificationEvidence(string Target, string Operation, string? Url, string? Title,
    int? StatusCode = null)
    : VerificationEvidence(Operation, Target);
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<PointerDelivery>))]
public enum PointerDelivery { None, PartialOrUnknown, Submitted }
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<PointerEffectOutcome>))]
public enum PointerEffectOutcome { Unknown, Changed, Boundary, Unchanged, UnexpectedChange }
public sealed record PointerEffect(PointerDelivery Delivery, PointerEffectOutcome Outcome,
    double? Before = null, double? After = null);
public sealed record ToolResult(ExecutionStatus Status, string Message, VerificationEvidence? Evidence = null,
    FailureKind Failure = FailureKind.None, ActionIdentity? Identity = null, string? ModelData = null)
{
    public PointerEffect? PointerEffect { get; init; }
    // Host-only continuation hint. Never read from provider arguments or tool text.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RefreshMonitor { get; init; }
}
public sealed record ActionIdentity(Guid TaskId, Guid ActionId);
public sealed record ActionExecutionContext(ActionIdentity Identity, DateTimeOffset TaskDeadline, CancellationToken Cancellation);
public class RejectedRequest(string reason, FailureKind failure = FailureKind.Validation) : Exception(reason)
{
    public FailureKind Failure { get; } = failure;
}
public sealed class ApplicationLookupRejected(string reason, ApplicationLookupEvidence lookup) : RejectedRequest(reason)
{
    public ApplicationLookupEvidence Lookup { get; } = lookup;
}
public class ProviderFailure(string safeReason, FailureKind kind = FailureKind.Provider) : Exception(safeReason)
{
    public FailureKind Kind { get; } = kind;
    public string? ErrorCode { get; init; }
    public virtual int? HttpStatus { get; init; }
    public virtual int? RetryAfterSeconds { get; init; }
    public bool IsQuotaExhausted { get; init; }
}
public interface IEmergencyStop { void Stop(); }

public enum ActionState { Proposed, AwaitingApproval, Approved, Running, Verified, Failed, Denied, Cancelled, Unverified }
public enum TaskState { Active, Completed, Stopped, Expired }
public sealed record ExecutionEvent(long Sequence, DateTimeOffset Timestamp, Guid TaskId, Guid ActionId,
    ActionState State, FailureKind Failure, string? RegisteredTool, PermissionMode? Mode, PolicyDecision? Decision);
public sealed record ExecutionBudget(int MaxSteps, TimeSpan Duration, TimeSpan ApprovalWindow)
{
    public static ExecutionBudget Default { get; } = new(32, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2));
}
