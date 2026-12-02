using System.Security.Cryptography;
using System.Text;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop;

// The host reviews a snapshot it already holds. There is no reread or model-callable sharing action.
internal sealed class ProjectContextReview(string scope, string destination, string profile, string model) : ITool
{
    internal static readonly ToolSchema Definition = new("project.authorize_context", "project_authorize_context",
        "Review the exact project context the host selected for this objective.",
        """{"type":"object","properties":{},"additionalProperties":false}""", RequiredCapability: "host-context-review");
    private ActionDetails? binding;
    private int used;

    public ToolSchema Schema => Definition;
    public Risk Risk => Risk.HighImpact;

    internal ToolRequest Bind(string exactObjective)
    {
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(exactObjective)));
        string preview = $"Provider  {profile}\nModel  {model}\nDestination  {destination}\nWorkspace  {scope}\n" +
            $"Objective SHA-256  {digest}\n\nReview the exact selected file contents and objective below.\n\n{exactObjective}";
        var details = new ActionDetails(scope, destination, digest, preview);
        if (Interlocked.CompareExchange(ref binding, details, null) != null)
            throw new RejectedRequest("The project context review was already bound.");
        return new ToolRequest("context-review-" + Guid.NewGuid().ToString("N"), Definition.Name, "{}");
    }

    public ActionDetails Validate(string arguments) => arguments == "{}" && binding is { } details
        ? details : throw new RejectedRequest("The host has no prepared project context review.");

    public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        if (context.Cancellation.IsCancellationRequested)
            return Task.FromResult(new ToolResult(ExecutionStatus.Cancelled, "Project context sharing cancelled.", Failure: FailureKind.Cancelled));
        if (details != binding || Interlocked.CompareExchange(ref used, 1, 0) != 0)
            return Task.FromResult(new ToolResult(ExecutionStatus.Rejected, "The project context review is invalid or already used.", Failure: FailureKind.ScopeOrPermission));
        return Task.FromResult(new ToolResult(ExecutionStatus.Verified, "Exact project context approved for this objective.",
            new ContextReviewEvidence(destination, details.Payload)));
    }

    internal sealed record ContextReviewEvidence(string Target, string Digest)
        : VerificationEvidence("Single-use exact project context review", Target);
}
