using System.Text;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal sealed record WebsiteCheckEvidence(string Target, string Snapshot, bool Ready, int Pages, int Styles, int Images, int Issues)
    : VerificationEvidence(Ready
        ? $"Checked {Pages} page(s), {Styles} stylesheet(s) and {Images} image(s). Local references passed."
        : $"Checked website. Found {Issues} issue(s).", Target);

internal sealed class WebsiteCheckTool(AuthorizedWorkspace scope, string destination, Func<string, bool> containsSecret,
    bool allowRoutineFullAccess = false) : ITool
{
    public static ToolSchema Definition { get; } = new("project.check_website", "project_check_website",
        "Inspect a saved HTML entry and the reachable static pages and assets in its folder for broken local references. " +
        "Read the ready flag and repair findings before completion. External links, rendering, interaction and deployments require separate verification.",
        """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}""",
        FeedbackBytes: 4096, AllowRepeatedExecution: true);

    public ToolSchema Schema => Definition;
    public Risk Risk => allowRoutineFullAccess ? Risk.Sensitive : Risk.HighImpact;

    public ActionDetails Validate(string arguments) => Validate(arguments, CancellationToken.None);

    public ActionDetails Validate(string arguments, CancellationToken token)
    {
        if (Encoding.UTF8.GetByteCount(arguments) > 1200 || containsSecret(arguments))
            throw new RejectedRequest("The website check request exceeds the review limit or contains sensitive data.");
        using var json = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
        if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.EnumerateObject().Count() != 1 ||
            !json.RootElement.TryGetProperty("path", out var value) || value.ValueKind != JsonValueKind.String)
            throw new RejectedRequest("Provide one website entry path.");
        string path = ProjectWebsite.ResolveEntry(scope, value.GetString()!, containsSecret);
        var report = ProjectWebsite.Check(scope, value.GetString()!, containsSecret, token);
        string data = Serialize(report);
        return new(scope.Root, path, report.Snapshot,
            $"Share the exact static website check below with {destination}.\n\n{data}");
    }

    public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        if (details.ResourceScope != scope.Root || !AuthorizedWorkspace.Within(details.Target, scope.Root))
            throw new RejectedRequest("The project scope changed.");
        var report = ProjectWebsite.Check(scope, Path.GetRelativePath(scope.Root, details.Target), containsSecret, context.Cancellation);
        if (!string.Equals(report.Snapshot, details.Payload, StringComparison.Ordinal))
            return Task.FromResult(new ToolResult(ExecutionStatus.Rejected, "The website changed after review. Request a new check.",
                Failure: FailureKind.Validation));
        var evidence = new WebsiteCheckEvidence(details.Target, report.Snapshot, report.Ready, report.Pages.Count, report.Stylesheets,
            report.Images, report.IssueCount);
        return Task.FromResult(new ToolResult(ExecutionStatus.Verified, evidence.Method, evidence,
            ModelData: Serialize(report)));
    }

    private string Serialize(WebsiteReport report)
    {
        // Keep the entire reviewed payload within the continuation budget.
        string? data = null;
        for (int count = Math.Min(report.Issues.Count, 6); count >= 0; count--)
        {
            data = JsonSerializer.Serialize(new
            {
                entry = report.Entry, ready = report.Ready, pages = report.Pages.Count, stylesheets = report.Stylesheets,
                images = report.Images, externalLinksUnchecked = report.ExternalLinks, issueCount = report.IssueCount,
                issues = report.Issues.Take(count).Select(issue => new { page = issue.Page, problem = issue.Problem, target = issue.Target })
            });
            if (Encoding.UTF8.GetByteCount(data) <= Schema.FeedbackBytes) break;
        }
        if (data == null || containsSecret(data))
            throw new RejectedRequest("The site diagnostics contain sensitive data.");
        return data;
    }
}
