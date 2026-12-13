namespace KYNOVELT.Core;

public enum RequirementState { Verified, Pending, Failed, Unsupported, Unverifiable }
public enum ObjectiveState { Completed, PartiallyCompleted, Blocked, Failed, Cancelled, Unverified, Answered }

public sealed record RequirementResult(string Check, string Target, RequirementState State);
public sealed record ObjectiveEvidence(string Workspace, IReadOnlyList<RequirementResult> Requirements)
    : VerificationEvidence("Independently evaluated the user-reviewed completion criteria", Workspace);

public sealed record ObjectiveAssessment(ObjectiveState State, string Summary, ActionIdentity? Proof)
{
    public static ObjectiveAssessment From(Guid task, AgentOutcome outcome)
    {
        var verifiedCount = outcome.Actions.Count(a => a.Result is
            { Status: ExecutionStatus.Verified, Evidence: not ClarificationEvidence });
        if (outcome.Status == ExecutionStatus.Cancelled)
            return new(ObjectiveState.Cancelled, $"Cancelled. Earlier verified actions: {verifiedCount}.", null);
        if (outcome.Status == ExecutionStatus.ConversationalReply && outcome.Actions.All(a => a.Result.Evidence is ClarificationEvidence))
            return new(ObjectiveState.Answered, outcome.Summary, null);

        // Only an independently evaluated checklist in THIS task whose observations were not
        // invalidated by later mutating actions can establish completion.
        // Read-only inspection tools (e.g. file.metadata, file.read, directory.list) after
        // objective.verify do not invalidate the verified outcome.
        int verifyIndex = -1;
        for (int i = outcome.Actions.Count - 1; i >= 0; i--)
        {
            var candidate = outcome.Actions[i];
            if (candidate.Name is "objective.verify" or "desktop.verify" &&
                candidate.Result is { Status: ExecutionStatus.Verified, Identity: { } idCheck, Evidence: ObjectiveEvidence proofCheck } &&
                idCheck.TaskId == task &&
                proofCheck.Requirements.Count > 0)
            {
                verifyIndex = i;
                break;
            }
        }

        bool postVerifyClean = verifyIndex >= 0 &&
            outcome.Actions.Skip(verifyIndex + 1).All(IsVerifiedReadOnlyObservation);

        if (postVerifyClean &&
            outcome.Actions[verifyIndex] is { } verifyAction &&
            verifyAction.Result is { Status: ExecutionStatus.Verified, Identity: { } id, Evidence: ObjectiveEvidence proof } &&
            id.TaskId == task && proof.Requirements.Count > 0)
        {
            var checks = proof.Requirements;
            int passed = checks.Count(r => r.State == RequirementState.Verified);
            bool endedNormally = outcome.Status is ExecutionStatus.Verified or ExecutionStatus.CompletedWithFailures;
            var state = passed == checks.Count && endedNormally ? ObjectiveState.Completed :
                passed > 0 ? ObjectiveState.PartiallyCompleted :
                checks.Any(r => r.State == RequirementState.Failed) ? ObjectiveState.Failed :
                checks.All(r => r.State == RequirementState.Unverifiable) ? ObjectiveState.Unverified : ObjectiveState.Blocked;
            string details = string.Join("\n", checks.Select((r, i) => $"{i + 1}. {r.State} · {r.Check} · {r.Target}"));
            return new(state, $"{passed}/{checks.Count} reviewed requirements verified.\n{details}" +
                (endedNormally ? "" : $"\n{outcome.Summary}"), id);
        }

        var fallback = verifiedCount > 0 ? ObjectiveState.PartiallyCompleted : outcome.Status switch
        {
            ExecutionStatus.Denied or ExecutionStatus.ApprovalTimedOut or ExecutionStatus.LimitReached => ObjectiveState.Blocked,
            ExecutionStatus.Rejected when outcome.Failure is FailureKind.DesktopFocusUnavailable or FailureKind.DesktopElevationMismatch => ObjectiveState.Blocked,
            ExecutionStatus.Unverified or ExecutionStatus.Verified => ObjectiveState.Unverified,
            _ => ObjectiveState.Failed
        };
        return new(fallback, $"{outcome.Summary} Whole-objective verification is outstanding.", null);
    }

    private static bool IsVerifiedReadOnlyObservation(AgentAction action) =>
        action.Result.Status == ExecutionStatus.Verified &&
        action.Name is "file.metadata" or "file.read" or "directory.list" or "file.validate_manifest" or
            "project.overview" or "project.search_text" or "project.git_status" or "project.git_diff" or
            "project.check_website" or "project.check_source" or "process.status" or "process.output" or "application.list" or
            "desktop.list_windows" or "window.list" or "window.observe" or "ui.tree" or "screen.observe" or "desktop.capture_screen" or "browser.inspect" or
            "browser.screenshot" or "work.ask_user";
}
