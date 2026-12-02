namespace KYNOVELT.Core;

internal static class Interaction
{
    // The host supplies trusted user input here. A provider can only supply a reply.
    public static async Task<ToolResult> RunAsync(UserInstruction instruction, IAiProvider provider, TimeSpan timeout,
        Func<ToolRequest, CancellationToken, Task<ToolResult>> dispatch, CancellationToken cancellation)
    {
        if (instruction.Channel != InteractionChannel.Text || string.IsNullOrWhiteSpace(instruction.Text))
            return new(ExecutionStatus.Rejected, "A text instruction is required.", Failure: FailureKind.Validation);
        try
        {
            ProviderReply reply;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                deadline.CancelAfter(timeout);
                cancellation.ThrowIfCancellationRequested();
                reply = await provider.RequestAsync(new ProviderRequest(instruction.Text), deadline.Token).WaitAsync(deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
            }
            cancellation.ThrowIfCancellationRequested();
            return reply switch
            {
                Conversation text => new(ExecutionStatus.ConversationalReply, text.Text),
                ToolRequest request => await dispatch(request, cancellation),
                _ => throw new ProviderFailure("Unsupported provider response.")
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { return new(ExecutionStatus.Cancelled, "User cancelled.", Failure: FailureKind.Cancelled); }
        catch (OperationCanceledException)
        { return new(ExecutionStatus.TimedOut, "Provider communication timed out.", Failure: FailureKind.Provider); }
        catch (RejectedRequest ex) { return new(ExecutionStatus.Rejected, ex.Message, Failure: FailureKind.Validation); }
        catch (ProviderFailure ex) { return new(ExecutionStatus.ProviderFailed, ex.Message, Failure: FailureKind.Provider); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(ExecutionStatus.FileFailed, "Workspace setup failed.", Failure: FailureKind.Execution); }
    }
}
