namespace KYNOVELT.ExecutionProof;

// Narrow bridge from the original console review to the production approval channel.
internal sealed record ProposedFile(string Workspace, string Path, string Content);
internal interface IUserApproval
{
    Task<PermissionDecision> ReviewAsync(ProposedFile proposal, CancellationToken cancellation);
}

internal sealed class AskMe(IUserApproval user)
{
    public IApprovalChannel Connect(UserAuthority authority) => new Review(user, authority);
    private sealed class Review(IUserApproval user, UserAuthority authority) : IApprovalChannel
    {
        public async Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            var details = request.Action.Details;
            var decision = await user.ReviewAsync(new(details.ResourceScope, details.Target, details.Payload), cancellation);
            cancellation.ThrowIfCancellationRequested();
            return decision == PermissionDecision.Approved ? authority.Approve(request) : null;
        }
    }
}

internal sealed class ToolRegistry(Func<FileCreate> create) : IToolRegistry
{
    private readonly RegisteredTools tools = new((FileCreationSchema.Definition, create));
    public ToolRegistry(FileCreate tool) : this(() => tool) { }
    public ITool Resolve(string name) => tools.Resolve(name);
    public ScopeGrant WorkspaceGrant()
    {
        var file = (FileCreate)Resolve(FileCreationSchema.Definition.Name);
        return new(file.Schema.Name, file.WorkspaceRoot);
    }
}

internal sealed class ExecutionEngine : IDisposable
{
    private readonly IAiProvider provider;
    private readonly ExecutionTask task;
    public ExecutionEngine(IAiProvider provider, IToolRegistry registry, AskMe review, TimeSpan? approvalTimeout = null)
    {
        this.provider = provider;
        var authority = registry is ToolRegistry files ? new UserAuthority(files.WorkspaceGrant) : new UserAuthority([]);
        var budget = ExecutionBudget.Default with { ApprovalWindow = approvalTimeout ?? TimeSpan.FromMinutes(2) };
        task = new ExecutionTask(registry, authority.Policy, review.Connect(authority), budget);
    }

    public Task<ToolResult> RunAsync(string instruction, TimeSpan requestTimeout, CancellationToken cancellation)
        => task.RunTurnAsync(new(instruction), provider, requestTimeout, cancellation);

    public void Dispose() => task.Dispose();
}
