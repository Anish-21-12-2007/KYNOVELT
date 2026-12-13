using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed record PhysicalGesture(string Operation, DesktopPixelBounds Bounds,
    (int X, int Y) Start, (int X, int Y) End, int? Delta)
{
    internal static PhysicalGesture Create(bool fullAccess, string op, DesktopPixelBounds bounds,
        (int X, int Y) start, (int X, int Y) end, int? delta)
    {
        if (!fullAccess) throw new RejectedRequest("Full Access required.", FailureKind.ScopeOrPermission);
        foreach (var (x, y) in new[] { start, end })
            DesktopCoordinateInput.NormalizeVirtualDesktopPoint(x, y, bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        if (op == "drag" && start == end || op == "scroll" && delta is null or 0 or < -1200 or > 1200)
            throw new RejectedRequest("Invalid drag or scroll.");
        return new(op, bounds, start, end, delta);
    }

    internal ToolResult Execute(ActionDetails details, string name, Action access,
        Func<string, bool> sensitive, bool routine, CancellationToken token)
    {
        bool attempted = false;
        try
        {
            access();
            DesktopCoordinateInput.SendGesture(Bounds, Operation, Start.X, Start.Y, End.X, End.Y, Delta,
                false, access, () => { }, () => attempted = true, token, true, null, null, sensitive, routine);
            if (DesktopCoordinateInput.ConfirmPhysicalPoint(End.X, End.Y))
                return new(ExecutionStatus.Verified, $"Sent {Operation} at {Start}. Check the screen for the result.",
                    new UiEvidence(details.Target, "SendInput and independent cursor and button read-back", 0, name, Operation),
                    ModelData: JsonSerializer.Serialize(new { sent = true, x = End.X, y = End.Y, appEffectVerified = false }));
        }
        catch (RejectedRequest ex) when (!attempted)
        {
            return new(ExecutionStatus.Rejected, ex.Message, Failure: ex.Failure);
        }
        catch (RejectedRequest) { }
        return new(ExecutionStatus.Unverified, "Check the desktop before retrying the gesture.", Failure: FailureKind.Verification);
    }
}
