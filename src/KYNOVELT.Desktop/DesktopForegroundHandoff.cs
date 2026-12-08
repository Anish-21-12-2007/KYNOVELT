using KYNOVELT.Core;

namespace KYNOVELT.Desktop;

internal enum DesktopFocusReason { OtherApplication, ActivationNotConfirmed, ForegroundChanged }

internal sealed class DesktopForegroundRequired(DesktopTarget target, DesktopFocusReason reason) :
    Exception("The enrolled window requires foreground attention.")
{
    internal DesktopTarget Target { get; } = target;
    internal DesktopFocusReason Reason { get; } = reason;
}

internal static class DesktopForegroundHandoff
{
    internal const int WaitSeconds = 30;

    internal static string Instruction(DesktopFocusReason reason) => reason switch
    {
        DesktopFocusReason.OtherApplication => "Another window has focus.",
        DesktopFocusReason.ActivationNotConfirmed => "Windows did not confirm activation.",
        _ => "Focus moved before the action could start."
    };

    // Two matching observations avoid resuming during an intermediate Windows activation transition.
    internal static async Task<bool> WaitAsync(
        Func<CancellationToken, Task<DesktopTarget.Geometry?>> sample,
        Func<bool> isUnavailable,
        TimeProvider clock,
        CancellationToken cancellation)
    {
        var start = clock.GetTimestamp();
        DesktopTarget.Geometry? previous = null;
        while (clock.GetElapsedTime(start) < TimeSpan.FromSeconds(WaitSeconds))
        {
            cancellation.ThrowIfCancellationRequested();
            if (isUnavailable()) return false;
            var current = await sample(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (isUnavailable()) return false;
            if (current != null && current == previous) return true;
            previous = current;
            await Task.Delay(TimeSpan.FromMilliseconds(200), clock, cancellation).ConfigureAwait(false);
        }
        return false;
    }
}
