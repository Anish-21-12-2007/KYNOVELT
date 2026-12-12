using System.Diagnostics;
using System.Windows.Automation;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop;

internal static class DesktopPointerReadback
{
    internal sealed record Measurement(int[] Runtime, double Value, double Minimum, double Maximum)
    {
        internal bool SameControl(Measurement? other) => other != null &&
            Minimum == other.Minimum && Maximum == other.Maximum && Runtime.AsSpan().SequenceEqual(other.Runtime);
    }

    internal static Measurement? Read(DesktopTarget target, DesktopTarget.Geometry geometry, int x, int y,
        string operation, bool horizontal, Func<string, bool> sensitive, CancellationToken token, bool requireForeground = true)
    {
        token.ThrowIfCancellationRequested();
        var element = DesktopCoordinateInput.HitTestEligible(target, geometry, x, y, sensitive, requireForeground);
        var root = AutomationElement.FromHandle(target.ActiveSurfaceHandle);
        for (int depth = 0; element != null && depth < 32; depth++, element = TreeWalker.RawViewWalker.GetParent(element))
        {
            token.ThrowIfCancellationRequested();
            var info = element.Current;
            if (!info.IsEnabled || info.IsOffscreen || DesktopCoordinateInput.IsBlockedSinkElement(target, info, sensitive) ||
                (info.ProcessId != target.Identity.Pid && info.ProcessId != target.Identity.HostPid))
                return null;

            if (operation == "scroll" && element.TryGetCurrentPattern(ScrollPattern.Pattern, out var pattern))
            {
                var scroll = ((ScrollPattern)pattern).Current;
                if (horizontal ? scroll.HorizontallyScrollable : scroll.VerticallyScrollable)
                    return Snapshot(element, horizontal ? scroll.HorizontalScrollPercent : scroll.VerticalScrollPercent, 0, 100);
            }
            if (operation == "drag" && info.ControlType == ControlType.Slider &&
                element.TryGetCurrentPattern(RangeValuePattern.Pattern, out var rangePattern))
            {
                var range = ((RangeValuePattern)rangePattern).Current;
                if (!range.IsReadOnly)
                    return Snapshot(element, range.Value, range.Minimum, range.Maximum);
            }
            if (Automation.Compare(root, element)) break;
        }
        return null;
    }

    internal static PointerEffect Verify(Measurement? before, Func<Measurement?> readFresh, int? scrollDirection,
        double? expectedValue, CancellationToken token)
    {
        if (before == null) return new(PointerDelivery.Submitted, PointerEffectOutcome.Unknown);
        var time = Stopwatch.StartNew();
        var effect = new PointerEffect(PointerDelivery.Submitted, PointerEffectOutcome.Unknown, before.Value);
        do
        {
            if (token.WaitHandle.WaitOne(45)) token.ThrowIfCancellationRequested();
            var current = readFresh();
            effect = before.SameControl(current)
                ? new(PointerDelivery.Submitted, Compare(before, current!.Value, scrollDirection, expectedValue), before.Value, current.Value)
                : new(PointerDelivery.Submitted, PointerEffectOutcome.Unknown, before.Value);
            if (effect.Outcome == PointerEffectOutcome.Changed) return effect;
        }
        while (time.ElapsedMilliseconds < 300);
        return effect;
    }

    private static PointerEffectOutcome Compare(Measurement before, double after, int? direction, double? expected)
    {
        if (after == before.Value)
            return (direction is > 0 && after == before.Maximum) || (direction is < 0 && after == before.Minimum)
                ? PointerEffectOutcome.Boundary
                : PointerEffectOutcome.Unchanged;
        if (direction is { } sign)
            return Math.Sign(after.CompareTo(before.Value)) == sign ? PointerEffectOutcome.Changed : PointerEffectOutcome.UnexpectedChange;
        return expected == null || Math.Abs(after - expected.Value) <= Math.Max(1e-9, Math.Abs(expected.Value) * 1e-12)
            ? PointerEffectOutcome.Changed : PointerEffectOutcome.UnexpectedChange;
    }

    private static Measurement? Snapshot(AutomationElement element, double value, double min, double max)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max) || !double.IsFinite(value) || max <= min || value < min || value > max)
            return null;
        var runtime = element.GetRuntimeId();
        return runtime is { Length: >= 1 and <= 16 } ? new(runtime, value, min, max) : null;
    }
}
