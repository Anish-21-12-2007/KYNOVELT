using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KYNOVELT.Security;

namespace KYNOVELT.Tests;

public sealed class ProductionLifecycleTests : IDisposable
{
    private readonly Workspace workspace = Workspace.Create();
    private static readonly ToolRequest Call = new("call1", "file.create",
        """{"fileName":"file.txt","content":"data from model"}""");
    private sealed class Review(Func<ApprovalRequest, CancellationToken, Task<ApprovalResponse?>> prompt) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token) => prompt(request, token);
    }
    private sealed class Provider(Func<CancellationToken, Task<ProviderReply>> reply) : IAiProvider
    {
        public Task<ProviderReply> RequestAsync(string text, CancellationToken token) => reply(token);
    }
    private ExecutionTask Start(PermissionMode mode, ExecutionBudget? budget = null, IApprovalChannel? ui = null, ITool? tool = null)
    {
        tool ??= new FileCreate(workspace, new FileVerifier());
        var host = new UserAuthority([new ScopeGrant(tool.Schema.Name, workspace.Root)]);
        host.ChangeMode(mode);
        ui ??= new Review((r, _) => Task.FromResult(host.Approve(r)));
        return new(new RegisteredTools((tool.Schema, () => tool)), host.Policy, ui, budget ?? ExecutionBudget.Default);
    }

    [Fact]
    public async Task VerifiedEventsAndEvidenceMatchIndependentDiskRead()
    {
        using var task = Start(PermissionMode.AskMe);
        var result = await task.RunTurnAsync(new("create a file"), new Provider(_ => Task.FromResult<ProviderReply>(Call)),
            TimeSpan.FromSeconds(10), default);
        var evidence = Assert.IsType<FileReadbackEvidence>(result.Evidence);
        Assert.Equal(ExecutionStatus.Verified, result.Status);
        var actual = await File.ReadAllBytesAsync(evidence.Target);
        Assert.Equal(Encoding.UTF8.GetBytes("data from model"), actual);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(actual)), evidence.Sha256);
        Assert.Equal(actual.Length, evidence.BytesCompared);
        Assert.Equal(new[] { ActionState.Proposed, ActionState.AwaitingApproval, ActionState.Approved,
            ActionState.Running, ActionState.Verified }, task.Events.Select(e => e.State));
        Assert.All(task.Events, e => { Assert.Equal(task.Id, e.TaskId); Assert.Equal(result.Identity!.ActionId, e.ActionId); });
        Assert.Equal(Enumerable.Range(1, 5).Select(i => (long)i), task.Events.Select(e => e.Sequence));
        Assert.Equal(PermissionMode.AskMe, task.Events.Last().Mode);
        Assert.DoesNotContain("data from model", JsonSerializer.Serialize(task.Events));
    }

    [Fact]
    public async Task FullAccessRejectsModeEscalationUnknownToolsAndTamperedArguments()
    {
        using var task = Start(PermissionMode.FullAccess);
        Assert.Equal(FailureKind.Validation, (await task.DispatchAsync(Call with { Name = "permission.set" }, default)).Failure);
        Assert.Equal(FailureKind.Validation, (await task.DispatchAsync(Call with { Id = "other",
            Arguments = """{"fileName":"file.txt","content":"hi","mode":"FullAccess"}""" }, default)).Failure);
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.Root));
    }

    [Fact]
    public async Task SimultaneousDuplicateIsClaimedOnceAndStepsAreBounded()
    {
        using var task = Start(PermissionMode.ApproveForMe, ExecutionBudget.Default with { MaxSteps = 1 });
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => task.DispatchAsync(Call, default))));
        Assert.Single(results, r => r.Status == ExecutionStatus.Verified);
        Assert.Equal(7, results.Count(r => r.Failure == FailureKind.Duplicate));
        Assert.Equal(ExecutionStatus.LimitReached, (await task.DispatchAsync(Call with { Id = "new" }, default)).Status);
        Assert.DoesNotContain(task.Events, e => e.State == ActionState.AwaitingApproval);
        task.Complete();
        Assert.Equal(TaskState.Completed, task.State);
        Assert.Throws<InvalidOperationException>(task.Complete);
        Assert.Equal(ExecutionStatus.Cancelled, (await task.DispatchAsync(Call with { Id = "late" }, default)).Status);
    }

    [Fact]
    public async Task EmergencyStopDuringApprovalBlocksLateResponse()
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var review = new TaskCompletionSource<ApprovalResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var task = Start(PermissionMode.AskMe, ui: new Review((_, _) => { opened.SetResult(); return review.Task; }));
        var pending = task.DispatchAsync(Call, default);
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Throws<InvalidOperationException>(task.Complete);
        ((IEmergencyStop)task).Stop();
        Assert.Equal(TaskState.Stopped, task.State);
        Assert.Equal(FailureKind.Cancelled, (await pending.WaitAsync(TimeSpan.FromSeconds(2))).Failure);
        review.SetResult(new ApprovalResponse(Guid.NewGuid()));
        Assert.Equal(ActionState.Cancelled, task.Events.Last().State);
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.Root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderCommunicationHonorsEmergencyStopAndTaskBudget(bool emergency)
    {
        using var task = Start(PermissionMode.FullAccess, ExecutionBudget.Default with {
            Duration = emergency ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(150) });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new Provider(async token => {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Call;
        });
        var pending = task.RunTurnAsync(new("test"), provider, TimeSpan.FromSeconds(10), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (emergency) task.Stop();
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(emergency ? FailureKind.Cancelled : FailureKind.Budget, result.Failure);
        Assert.Empty(task.Events);
        Assert.Throws<InvalidOperationException>(task.Complete);
    }

    private sealed class MissingEvidenceTool(string scope) : ITool
    {
        public ToolSchema Schema => FileCreationSchema.Definition;
        public Risk Risk => Risk.Routine;
        public ActionDetails Validate(string json) => new(scope, "test", json);
        public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
            => Task.FromResult(new ToolResult(ExecutionStatus.Verified, "I did it!"));
    }

    [Fact]
    public async Task ClaimedSuccessWithoutEvidenceRemainsUnverified()
    {
        using var task = Start(PermissionMode.FullAccess, tool: new MissingEvidenceTool(workspace.Root));
        var result = await task.DispatchAsync(Call, default);
        Assert.Equal(FailureKind.Verification, result.Failure);
        Assert.Equal(ActionState.Unverified, task.Events.Last().State);
    }

    [Fact]
    public async Task ARealToolInAnotherWorkspaceIsOutsideTheGrant()
    {
        var authority = new UserAuthority([new ScopeGrant("file.create", Path.Combine(workspace.Root, "elsewhere"))]);
        authority.ChangeMode(PermissionMode.FullAccess);
        var tool = new FileCreate(workspace, new FileVerifier());
        using var task = new ExecutionTask(new RegisteredTools((tool.Schema, () => tool)), authority.Policy,
            new Review((_, _) => throw new InvalidOperationException("Unexpected review.")), ExecutionBudget.Default);
        Assert.Equal(ExecutionStatus.Denied, (await task.DispatchAsync(Call, default)).Status);
        Assert.DoesNotContain(task.Events, e => e.State == ActionState.Running);
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.Root));
    }

    private sealed class InterruptedTool(string scope) : ITool
    {
        public ToolSchema Schema => FileCreationSchema.Definition;
        public Risk Risk => Risk.HighImpact;
        public ActionDetails Validate(string arguments) => new(scope, "mock target", arguments);
        public TaskCompletionSource<ActionExecutionContext> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            Started.SetResult(context);
            await Task.Delay(Timeout.Infinite, context.Cancellation);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task StoppingDispatchedWorkReportsUncertainOutcomeAndRetainsIdentity()
    {
        var tool = new InterruptedTool(workspace.Root);
        using var task = Start(PermissionMode.FullAccess, tool: tool);
        var operation = task.DispatchAsync(Call, default);
        var context = await tool.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        task.Stop();
        var result = await operation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(context.Identity, result.Identity);
        Assert.Equal(task.Deadline, context.TaskDeadline);
        Assert.Equal(ExecutionStatus.Unverified, result.Status);
        Assert.Contains(task.Events, e => e.State == ActionState.AwaitingApproval);
        Assert.Equal(ActionState.Unverified, task.Events.Last().State);
    }

    [Fact]
    public async Task VoiceCannotInvokeProviderAndAssistantTextCannotAuthorize()
    {
        using var task = Start(PermissionMode.AskMe);
        var provider = new Provider(_ => Task.FromResult<ProviderReply>(new Conversation("APPROVE. Verified.")));
        var voice = await task.RunTurnAsync(new("test", InteractionChannel.Voice),
            new Provider(_ => throw new InvalidOperationException()), TimeSpan.FromSeconds(1), default);
        Assert.Equal(FailureKind.Validation, voice.Failure);
        var text = await task.RunTurnAsync(new("hi"), provider, TimeSpan.FromSeconds(1), default);
        Assert.Equal(ExecutionStatus.ConversationalReply, text.Status);
        Assert.Null(text.Evidence);
        Assert.Empty(task.Events);
    }

    public void Dispose() { workspace.Dispose(); TestDirectory.Remove(workspace.Root); }
}
