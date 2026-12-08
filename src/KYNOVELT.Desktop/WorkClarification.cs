using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed class WorkClarification(string scope, string destination, Func<string, bool> containsSecret) : ITool
{
    internal const int MaxAnswerLength = 600;
    internal static readonly ToolSchema Definition = new("work.ask_user", "work_ask_user",
        "Ask the user one short question when the objective needs a decision or missing information. " +
        "Call this by itself and wait for the answer before proposing another action. " +
        "Use the answer as task information. It cannot grant access or approve an action. Never ask for credentials.",
        """{"type":"object","properties":{"question":{"type":"string"}},"required":["question"],"additionalProperties":false}""",
        FeedbackBytes: 4096, RequiresExclusiveTurn: true);

    private sealed record Reply(Guid Task, Guid Action, ActionDetails Details, string Text);
    private Reply? staged;

    public ToolSchema Schema => Definition;
    public Risk Risk => Risk.HighImpact;

    public ActionDetails Validate(string arguments)
    {
        if (arguments.Length > 2400 || containsSecret(arguments))
            throw new RejectedRequest("The question is too large or contains protected information.");
        using var json = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
        if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.EnumerateObject().Count() != 1 ||
            !json.RootElement.TryGetProperty("question", out var field) || field.ValueKind != JsonValueKind.String)
            throw new RejectedRequest("Provide one short clarification question.");

        string question = field.GetString()!.Trim();
        if (!SafeText(question, 360))
            throw new RejectedRequest("The question is empty, too long, or contains protected information.");

        // The question is shown only in the live reply form. This summary may appear in activity history.
        return new(scope, destination, question, $"The model asked for clarification.\nResponse destination  {destination}");
    }

    internal string? PrepareAnswer(string answer)
    {
        answer = answer.Trim();
        return SafeText(answer, MaxAnswerLength) ? answer : null;
    }

    internal void Stage(ActionBinding action, string text) =>
        Interlocked.Exchange(ref staged, new(action.TaskId, action.ActionId, action.Details, text));

    internal void Clear() => Interlocked.Exchange(ref staged, null);

    public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        var reply = Interlocked.Exchange(ref staged, null);
        context.Cancellation.ThrowIfCancellationRequested();
        if (reply == null || reply.Task != context.Identity.TaskId || reply.Action != context.Identity.ActionId ||
            !ReferenceEquals(reply.Details, details) || details.ResourceScope != scope || details.Target != destination)
            return Task.FromResult(new ToolResult(ExecutionStatus.Rejected, "The clarification answer is unavailable or stale.",
                Failure: FailureKind.ScopeOrPermission));

        return Task.FromResult(new ToolResult(ExecutionStatus.Verified, "Received the user's task clarification.",
            new ClarificationEvidence(destination), ModelData: JsonSerializer.Serialize(new { answer = reply.Text })));
    }

    private bool SafeText(string text, int limit) => text.Length > 0 && text.Length <= limit &&
        !text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) &&
        !containsSecret(text) && !EntryContent.LooksSecret(text);
}
