using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed class DesktopVisualTarget(DesktopTarget target, Func<string, bool> sensitive) : IGraphicalTarget
{
    internal long TargetGeneration => target.Generation;
    public IReadOnlyList<UiNode> Inspect(UiWindow window, CancellationToken token) =>
        target.Inspect(sensitive, token).Nodes.Select(Convert).ToArray();

    private static UiNode Convert(DesktopTarget.Node n) => new(n.Runtime, n.Label, n.Role, n.Runtime, n.Parent, n.Bounds,
        n.Pattern switch { "toggle" => UiEffect.Toggle, "select" => UiEffect.Select, "scroll" => UiEffect.Scroll, _ => UiEffect.Observe },
        n.Enabled, false, n.State, n.State);

    public UiReadback Apply(UiWindow window, UiNode expected, string? text, int? position, Action before, CancellationToken token)
    {
        var sample = target.Inspect(sensitive, token);
        if (target.Identity.Application == "Explorer" || sample.Geometry.ActivePopupHandle != 0)
            throw new RejectedRequest("This surface only supports reviewed observation through visual tools.", FailureKind.ScopeOrPermission);
        var entry = sample.Nodes.SingleOrDefault(n => Convert(n) == expected) ?? throw new RejectedRequest("The reviewed visual control changed.");
        var desired = (expected.Effect, expected.Stamp) switch
        {
            (UiEffect.Toggle, "On") => "Off",
            (UiEffect.Toggle, "Off") => "On",
            (UiEffect.Select, _) => "Selected",
            (UiEffect.Scroll, _) when position is >= 0 and <= 100 => position.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => throw new RejectedRequest("This pattern is unavailable for the reviewed image.")
        };
        bool matched = target.Change(sample.Geometry, entry, desired, sensitive, before, token);
        return new UiReadback(matched ? $"Verified {entry.Role} {entry.Label} · {desired}" : "The requested state could not be verified.",
            "Independent UI Automation control state", matched);
    }

    public UiPixels Capture(UiWindow window, CancellationToken token) => target.CaptureMasked(token);
    public UiCaptureGeometry CaptureGeometry(UiWindow window) => target.VisualGeometry();
}
