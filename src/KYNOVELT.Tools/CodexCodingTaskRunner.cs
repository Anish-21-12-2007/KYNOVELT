using KYNOVELT.Core;

namespace KYNOVELT.Tools;

public sealed class CodexCodingTaskRunner : ICodingTaskRunner, IAsyncDisposable
{
    private readonly IAgentProvider provider;
    private readonly CommandCatalog commandCatalog;
    private readonly string? codexDataRoot;
    private readonly object gate = new();
    private ExecutionTask? activeTask;
    private CancellationTokenSource? activeCts;
    private bool disposed;

    public string RunnerId { get; }
    public string? ReasoningEffort { get; set; }
    public event Action<ProviderTextDelta>? StreamDelta;

    public CodexCodingTaskRunner(
        IAgentProvider provider,
        string runnerId = "kynovelt-codex-runner",
        CommandCatalog? commandCatalog = null,
        string? codexDataRoot = null,
        string? reasoningEffort = null)
    {
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        RunnerId = string.IsNullOrWhiteSpace(runnerId) ? "kynovelt-codex-runner" : runnerId.Trim();
        this.commandCatalog = commandCatalog ?? CommandCatalog.CreateDefault();
        this.codexDataRoot = codexDataRoot;
        ReasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim();
    }

    public CodexCodingTaskRunner(
        Func<AgentRequest, CancellationToken, Task<AgentReply>> continueAsync,
        string runnerId = "kynovelt-codex-runner",
        CommandCatalog? commandCatalog = null,
        string? codexDataRoot = null,
        string? reasoningEffort = null)
        : this(new DelegateAgentProvider(continueAsync), runnerId, commandCatalog, codexDataRoot, reasoningEffort) { }

    public CodexCodingTaskRunner(
        Func<AgentRequest, Action<ProviderTextDelta>, CancellationToken, Task<AgentReply>> continueStreamingAsync,
        string runnerId = "kynovelt-codex-runner",
        CommandCatalog? commandCatalog = null,
        string? codexDataRoot = null,
        string? reasoningEffort = null)
        : this(new DelegateStreamingAgentProvider(continueStreamingAsync), runnerId, commandCatalog, codexDataRoot, reasoningEffort) { }

    public Task<CodingTaskOutcome> RunObjectiveAsync(
        CodingTaskRequest request,
        IToolRegistry tools,
        IActionPolicy policy,
        IApprovalChannel approval,
        CancellationToken cancellation,
        IProgress<AgentProgress>? progress = null) =>
        RunObjectiveCoreAsync(request, tools, policy, approval, onStreamDelta: null, reasoningEffort: null, cancellation, progress);

    public Task<CodingTaskOutcome> RunObjectiveAsync(
        CodingTaskRequest request,
        IToolRegistry tools,
        IActionPolicy policy,
        IApprovalChannel approval,
        Action<ProviderTextDelta>? onStreamDelta,
        string? reasoningEffort = null,
        CancellationToken cancellation = default,
        IProgress<AgentProgress>? progress = null) =>
        RunObjectiveCoreAsync(request, tools, policy, approval, onStreamDelta, reasoningEffort, cancellation, progress);

    // The desktop owns this task, including its registered tools, grants, and review channel.
    public Task<AgentOutcome> RunAdmittedWorkAsync(
        ExecutionTask task, UserInstruction objective, IReadOnlyList<ConversationMessage> history,
        bool nativeFunctions, TimeSpan requestTimeout, AgentLimits limits, CancellationToken cancellation,
        IProgress<AgentProgress>? progress = null, ToolRequest? contextReview = null,
        Func<CancellationToken, Task>? waitToContinue = null, Action<ProviderTextDelta>? onStreamDelta = null,
        string? reasoningEffort = null)
    {
        var subscriber = StreamDelta;
        Action<ProviderTextDelta>? forward = onStreamDelta == null ? subscriber :
            subscriber == null ? onStreamDelta : delta => { onStreamDelta(delta); subscriber(delta); };
        return task.RunAgentAsync(objective, provider, history, nativeFunctions, requestTimeout, limits, cancellation,
            progress, hostContextReview: contextReview, waitToContinue: waitToContinue, onStreamDelta: forward,
            reasoningEffort: reasoningEffort ?? ReasoningEffort);
    }

    private async Task<CodingTaskOutcome> RunObjectiveCoreAsync(
        CodingTaskRequest request,
        IToolRegistry tools,
        IActionPolicy policy,
        IApprovalChannel approval,
        Action<ProviderTextDelta>? onStreamDelta,
        string? reasoningEffort,
        CancellationToken cancellation,
        IProgress<AgentProgress>? progress)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(approval);

        var buildStatus = commandCatalog.GetBuildTestPolicyStatus();

        if (!string.IsNullOrWhiteSpace(codexDataRoot))
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var discovery = CodexInstallation.DiscoverWithDetails(roaming);
            if (discovery.Executable == null && discovery.RejectedPath != null)
            {
                throw new ProviderFailure(
                    discovery.Diagnostic ?? "Installed Codex binary failed verification. No silent paid API fallback will occur.",
                    FailureKind.Capability);
            }
        }

        string enrichedObjective = BuildEnrichedObjective(request, tools);
        var budget = new ExecutionBudget(
            Math.Max(ExecutionTask.AgentBudget.MaxSteps, request.Limits.MaxActions * 2),
            ExecutionTask.AgentBudget.Duration,
            ExecutionTask.AgentBudget.ApprovalWindow);

        using var task = new ExecutionTask(tools, policy, approval, budget);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            activeTask = task;
            activeCts = cts;
        }

        try
        {
            string? effectiveEffort = !string.IsNullOrWhiteSpace(reasoningEffort)
                ? reasoningEffort.Trim()
                : !string.IsNullOrWhiteSpace(ReasoningEffort)
                    ? ReasoningEffort.Trim()
                    : null;

            var outcome = await RunAdmittedWorkAsync(task,
                new UserInstruction(enrichedObjective, InteractionChannel.Text),
                request.History,
                nativeFunctions: true,
                request.RequestTimeout,
                request.Limits,
                cts.Token,
                progress,
                onStreamDelta: onStreamDelta,
                reasoningEffort: effectiveEffort).ConfigureAwait(false);

            return new CodingTaskOutcome(outcome, buildStatus, RunnerId);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(activeTask, task)) activeTask = null;
                if (ReferenceEquals(activeCts, cts)) activeCts = null;
            }
        }
    }

    public Task InterruptAsync(CancellationToken cancellation)
    {
        ExecutionTask? task;
        CancellationTokenSource? cts;
        lock (gate)
        {
            task = activeTask;
            cts = activeCts;
        }

        try { task?.Stop(); } catch { }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        return Task.CompletedTask;
    }

    private string BuildEnrichedObjective(CodingTaskRequest request, IToolRegistry tools)
    {
        var toolNames = tools.Declarations.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        bool hasBrowserServe = toolNames.Contains("browser.serve_workspace");
        bool hasBrowserNav = toolNames.Contains("browser.navigate");

        var capabilities = new List<string>();
        if (toolNames.Contains("terminal.run"))
            capabilities.Add("Terminal=fixed installation diagnostics only; no project scripts, build/test or Blender rendering");
        if (hasBrowserServe || hasBrowserNav)
            capabilities.Add(hasBrowserServe
                ? "Browser=serve_workspace+navigate+inspect+act/key/scroll"
                : "Browser=navigate+inspect+act/key/scroll");

        if (request.Context is null && capabilities.Count == 0)
            return request.Objective;

        var parts = new List<string> { request.Objective };

        if (request.Context is { } ctx)
            parts.Add($"[Workspace: {ctx.DetectedKind} at {ctx.WorkspaceRoot} (Writable={ctx.Writable})]");

        if (capabilities.Count > 0)
            parts.Add("[Tools: " + string.Join("; ", capabilities) +
                ". Verify file edits or browser DOM + consoleErrors with the available tools before reporting done.]");

        if (request.Context is { Items.Count: > 0 } withItems)
        {
            foreach (var item in withItems.Items.Take(8))
                parts.Add($"--- {item.RelativePath}:{item.StartLine}-{item.EndLine} ---\n{item.Content}");
        }

        return string.Join("\n\n", parts);
    }

    public ValueTask DisposeAsync()
    {
        lock (gate) disposed = true;
        return ValueTask.CompletedTask;
    }

    private sealed class DelegateAgentProvider(Func<AgentRequest, CancellationToken, Task<AgentReply>> continueAsync) : IAgentProvider
    {
        private readonly Func<AgentRequest, CancellationToken, Task<AgentReply>> fn =
            continueAsync ?? throw new ArgumentNullException(nameof(continueAsync));

        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation) =>
            fn(request, cancellation);
    }

    private sealed class DelegateStreamingAgentProvider(
        Func<AgentRequest, Action<ProviderTextDelta>, CancellationToken, Task<AgentReply>> continueStreamingAsync) : IStreamingAgentProvider
    {
        private readonly Func<AgentRequest, Action<ProviderTextDelta>, CancellationToken, Task<AgentReply>> fn =
            continueStreamingAsync ?? throw new ArgumentNullException(nameof(continueStreamingAsync));

        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation) =>
            fn(request, _ => { }, cancellation);

        public Task<AgentReply> ContinueStreamingAsync(AgentRequest request, Action<ProviderTextDelta> onDelta, CancellationToken cancellation) =>
            fn(request, onDelta, cancellation);
    }
}
