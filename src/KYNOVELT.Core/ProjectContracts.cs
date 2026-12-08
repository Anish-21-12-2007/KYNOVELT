namespace KYNOVELT.Core;

public sealed record BuildTestPolicyStatus(bool BuildEnabled, bool TestEnabled, string Summary);

public enum ProjectCommandKind
{
    Overview, Search, GitStatus, GitDiff, GitDiffStaged, ValidateManifest
}

public sealed record ProjectCommand(ProjectCommandKind Kind, string? Argument = null);

public sealed record ProjectContextItem(string RelativePath, int StartLine, int EndLine, long Bytes, string Content);

public sealed record ProjectContextSnapshot(
    string WorkspaceRoot,
    string WorkspaceIdentity,
    bool Writable,
    string DetectedKind,
    IReadOnlyList<string> Frameworks,
    IReadOnlyList<ProjectContextItem> Items,
    IReadOnlyList<string> ExcludedFiles,
    long TotalBytes,
    string? ApprovedDestination);

public interface IProjectWorkspaceContext
{
    string WorkspaceRoot { get; }
    string WorkspaceIdentity { get; }
    bool Writable { get; }
    string DetectedKind { get; }
    Task<ProjectContextSnapshot> BuildBoundedContextAsync(
        IReadOnlyList<(string RelativePath, int StartLine, int EndLine)> selections,
        int maxBytes,
        string? approvedDestination,
        CancellationToken cancellation);
}

public sealed record CodingTaskRequest(
    string Objective,
    ProjectContextSnapshot? Context,
    IReadOnlyList<ConversationMessage> History,
    TimeSpan RequestTimeout,
    AgentLimits Limits);

public sealed record CodingTaskOutcome(
    AgentOutcome Outcome,
    BuildTestPolicyStatus BuildTestStatus,
    string? RunnerId = null);

public interface ICodingTaskRunner
{
    string RunnerId { get; }
    Task<CodingTaskOutcome> RunObjectiveAsync(
        CodingTaskRequest request,
        IToolRegistry tools,
        IActionPolicy policy,
        IApprovalChannel approval,
        CancellationToken cancellation,
        IProgress<AgentProgress>? progress = null);
    Task InterruptAsync(CancellationToken cancellation);
}
