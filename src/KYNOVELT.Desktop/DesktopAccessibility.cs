using System.Diagnostics;
using System.Globalization;
using System.Windows.Automation;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class DesktopTarget
{
    internal sealed record DesktopRect(int X, int Y, int Width, int Height);
    internal sealed record Node(string Runtime, string Parent, string Role, string Label, string State,
        string Bounds, string Pattern, bool Enabled, bool IsDialogControl = false, DesktopRect? PixelBounds = null, string AutomationId = "");
    internal sealed record Sample(Geometry Geometry, IReadOnlyList<Node> Nodes, bool Truncated, Guid ObservationId = default);
    private sealed record Entry(Node Node, AutomationElement Element, object? Pattern);

    private Geometry? lastInspectedGeometry;
    private Node[]? lastInspectedNodes;

    internal static void RequireStableObservation(Geometry before, Geometry after)
    {
        if (before == after) return;
        string cause = (before.Left, before.Top, before.Right, before.Bottom) != (after.Left, after.Top, after.Right, after.Bottom)
            ? "window bounds" : (before.ActivePopupHandle, before.PopupClass, before.PopupTitleHash) != (after.ActivePopupHandle, after.PopupClass, after.PopupTitleHash)
            ? "popup identity" : before.Document != after.Document ? "document title" : "display or client geometry";
        throw new RejectedRequest($"The {cause} changed during observation. Snapshot discarded. Re-observe.", FailureKind.DesktopFocusChanged);
    }

    internal Sample Inspect(Func<string, bool> sensitive, CancellationToken token)
    {
        var geometry = Require();
        var entries = Read(geometry, sensitive, token, out bool truncated);
        RequireStableObservation(geometry, Require());
        var nodes = entries.Select(v => v.Node).ToArray();
        if (lastInspectedNodes == null || lastInspectedGeometry != geometry || !nodes.SequenceEqual(lastInspectedNodes))
        {
            lastInspectedGeometry = geometry;
            lastInspectedNodes = nodes;
            Interlocked.Increment(ref generation);
        }
        return new(geometry, nodes, truncated, Guid.NewGuid());
    }

    private List<Entry> Read(Geometry geometry, Func<string, bool> sensitive, CancellationToken token, out bool truncated)
    {
        nint surfaceRoot = geometry.ActivePopupHandle != 0 ? geometry.ActivePopupHandle :
            (Identity.ContentHandle != 0 ? Identity.ContentHandle : Identity.Handle);
        var root = AutomationElement.FromHandle(surfaceRoot);
        var walker = TreeWalker.ControlViewWalker;
        var entries = new List<Entry>();
        int visited = 0;
        bool limited = false;
        var watch = Stopwatch.StartNew();
        Walk(root, "", 0);
        truncated = limited;
        if (entries.Select(v => v.Node.Runtime).Distinct().Count() != entries.Count)
            throw new RejectedRequest("Ambiguous Windows control identity.");
        return entries;

        void Walk(AutomationElement element, string parent, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++visited > 240 || depth > 16 || entries.Count >= 96 || watch.ElapsedMilliseconds > 2500) { limited = true; return; }
            var info = element.Current;
            if (info.IsPassword || IsCredentialControl(info, sensitive)) return;
            if (info.ProcessId != Identity.Pid && (Identity.HostPid == 0 || info.ProcessId != Identity.HostPid)) return;
            nint child = (nint)(uint)info.NativeWindowHandle;
            if (child != 0 && !BelongsToSurface(child, surfaceRoot, geometry.ActivePopupHandle)) return;
            if (depth != 0)
            {
                if (info.IsOffscreen || info.ControlType == ControlType.TitleBar) return;
                if (info.ControlType == ControlType.MenuBar &&
                    (string.Equals(info.AutomationId, "SystemMenuBar", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(info.Name, "System", StringComparison.Ordinal)))
                    return;
                if (info.ControlType == ControlType.Window && geometry.ActivePopupHandle == 0 && !IsContentDialogElement(info))
                    return;
            }
            var id = element.GetRuntimeId();
            if (id is not { Length: >= 1 and <= 16 }) return;
            string runtime = string.Join(".", id);
            var role = info.ControlType;
            if (role == null) return;
            string kind = role.ProgrammaticName.Replace("ControlType.", "", StringComparison.Ordinal);

            bool labelRole = role == ControlType.CheckBox || role == ControlType.RadioButton || role == ControlType.TabItem ||
                role == ControlType.ComboBox || role == ControlType.Group || role == ControlType.Button ||
                role == ControlType.ListItem || role == ControlType.MenuItem || role == ControlType.TreeItem ||
                role == ControlType.Edit || role == ControlType.Document || role == ControlType.Text ||
                role == ControlType.SplitButton || role == ControlType.Hyperlink ||
                role == ControlType.Slider || role == ControlType.Spinner;
            bool fallbackIdRole = role == ControlType.Button || role == ControlType.Edit || role == ControlType.CheckBox ||
                role == ControlType.RadioButton || role == ControlType.ComboBox || role == ControlType.TabItem ||
                role == ControlType.ListItem || role == ControlType.MenuItem || role == ControlType.TreeItem ||
                role == ControlType.Document || role == ControlType.SplitButton || role == ControlType.Hyperlink ||
                role == ControlType.Slider || role == ControlType.Spinner;

            string rawCaption = labelRole ? info.Name : "";
            if (string.IsNullOrWhiteSpace(rawCaption) && fallbackIdRole) rawCaption = info.AutomationId;
            string caption = SanitizeLabel(rawCaption, role, sensitive);

            string state = "", operation = "";
            object? pattern = null;
            bool tryPattern(AutomationPattern key) => element.TryGetCurrentPattern(key, out pattern);

            if (role == ControlType.CheckBox && tryPattern(TogglePattern.Pattern))
                (state, operation) = (((TogglePattern)pattern!).Current.ToggleState.ToString(), "toggle");
            else if ((role == ControlType.RadioButton || role == ControlType.TabItem || role == ControlType.ListItem || role == ControlType.TreeItem) &&
                tryPattern(SelectionItemPattern.Pattern))
                (state, operation) = (((SelectionItemPattern)pattern!).Current.IsSelected ? "Selected" : "Unselected", "select");
            else if ((role == ControlType.ComboBox || role == ControlType.MenuItem || role == ControlType.TreeItem) &&
                tryPattern(ExpandCollapsePattern.Pattern) &&
                !(role == ControlType.MenuItem &&
                  ((ExpandCollapsePattern)pattern!).Current.ExpandCollapseState == ExpandCollapseState.LeafNode &&
                  element.TryGetCurrentPattern(InvokePattern.Pattern, out _)))
                (state, operation) = (((ExpandCollapsePattern)pattern!).Current.ExpandCollapseState.ToString(), "expand");
            else if ((role == ControlType.Button || role == ControlType.MenuItem || role == ControlType.SplitButton || role == ControlType.Hyperlink) &&
                tryPattern(InvokePattern.Pattern))
                (state, operation) = ("", "invoke");
            else if ((role == ControlType.Pane || role == ControlType.List || role == ControlType.Tree || role == ControlType.Document) &&
                tryPattern(ScrollPattern.Pattern) && ((ScrollPattern)pattern!).Current.VerticallyScrollable)
                (state, operation) = (((ScrollPattern)pattern!).Current.VerticalScrollPercent.ToString("0", CultureInfo.InvariantCulture), "scroll");
            else if (role == ControlType.Edit || role == ControlType.Document)
            {
                if (PlainEdit(child) && TryReadEditLength(child, out int editLength))
                {
                    (state, operation) = (editLength == 0 ? "Empty" : "Occupied", "text");
                }
                else if (tryPattern(ValuePattern.Pattern) && pattern is ValuePattern vp && !vp.Current.IsReadOnly && !info.IsPassword)
                {
                    string val = vp.Current.Value ?? "";
                    (state, operation) = (val.Length == 0 ? "Empty" : "Occupied", "text");
                }
            }
            else if (role != ControlType.ScrollBar && tryPattern(RangeValuePattern.Pattern) && pattern is RangeValuePattern rvp &&
                IsValidRange(rvp.Current.Value, rvp.Current.Minimum, rvp.Current.Maximum))
            {
                if (!rvp.Current.IsReadOnly)
                    (state, operation) = (FormatRangeState(rvp.Current.Value, rvp.Current.Minimum, rvp.Current.Maximum), "range");
                else if (role == ControlType.Slider || role == ControlType.Spinner || role == ControlType.ProgressBar)
                    (state, operation) = (FormatRangeState(rvp.Current.Value, rvp.Current.Minimum, rvp.Current.Maximum), "");
            }

            var rect = info.BoundingRectangle;
            var bounds = rect.ToString(CultureInfo.InvariantCulture);
            DesktopRect? pixelBounds = null;
            if (!rect.IsEmpty && double.IsFinite(rect.Left + rect.Top + rect.Right + rect.Bottom))
                pixelBounds = new((int)Math.Round(rect.Left), (int)Math.Round(rect.Top),
                    Math.Max(0, (int)Math.Round(rect.Width)), Math.Max(0, (int)Math.Round(rect.Height)));

            string sanitizedAutomationId = SanitizeAutomationId(info.AutomationId, role, operation,
                geometry.ActivePopupHandle != 0, Identity.Application, sensitive);

            entries.Add(new(new(runtime, parent, kind, caption, state, bounds, operation, info.IsEnabled,
                IsDialogControl: geometry.ActivePopupHandle != 0, PixelBounds: pixelBounds, AutomationId: sanitizedAutomationId), element, pattern));

            if (role == ControlType.Document || role == ControlType.Edit ||
               (role == ControlType.Custom && depth > 2)) return;
            for (var e = walker.GetFirstChild(element); e != null; e = walker.GetNextSibling(e))
            {
                if (visited >= 240 || entries.Count >= 96 || watch.ElapsedMilliseconds > 2500) { limited = true; break; }
                Walk(e, runtime, depth + 1);
            }
        }
    }

    private bool BelongsToSurface(nint child, nint surfaceRoot, nint activePopup)
    {
        if (child == surfaceRoot || GetAncestor(child, 2) == surfaceRoot) return true;
        if (activePopup != 0)
            return GetAncestor(child, 3) == Identity.Handle || GetWindow(child, 4) == Identity.Handle;
        if (Identity.ContentHandle != 0)
            return child == Identity.Handle || GetAncestor(child, 2) == Identity.Handle || GetAncestor(child, 2) == Identity.ContentHandle;
        return false;
    }

    private static bool IsContentDialogElement(AutomationElement.AutomationElementInformation info) =>
        info.ClassName?.Contains("ContentDialog", StringComparison.OrdinalIgnoreCase) == true ||
        info.AutomationId?.Contains("ContentDialog", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsCredentialControl(AutomationElement.AutomationElementInformation info, Func<string, bool> sensitive)
    {
        if (info.IsPassword) return true;
        string cls = info.ClassName ?? "";
        string id = info.AutomationId ?? "";
        string name = info.Name ?? "";
        if (cls.Equals("PasswordBox", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("Credential", StringComparison.OrdinalIgnoreCase))
            return true;
        if (id.Contains("Password", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("Credential", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("Passphrase", StringComparison.OrdinalIgnoreCase))
            return true;
        if ((info.ControlType == ControlType.Edit || info.ControlType == ControlType.Document) &&
            (name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("passphrase", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
             sensitive(name)))
            return true;
        return false;
    }

    private static string SanitizeLabel(string raw, ControlType role, Func<string, bool> sensitive)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (role == ControlType.Document && raw.IndexOfAny(['\r', '\n']) >= 0) return "";
        string cleaned = string.Concat(raw.Where(ch => !char.IsControl(ch) && char.GetUnicodeCategory(ch) != UnicodeCategory.Format)).Trim();
        if (cleaned.Length > 120) cleaned = cleaned[..120];
        return cleaned.Length == 0 || sensitive(cleaned) ? "" : cleaned;
    }

    private static string SanitizeAutomationId(string? raw, ControlType role, string operation, bool isDialogControl,
        string application, Func<string, bool> sensitive)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        bool include = isDialogControl || application == "Calculator" || operation.Length > 0 ||
            role == ControlType.Button || role == ControlType.Edit || role == ControlType.Document ||
            role == ControlType.CheckBox || role == ControlType.RadioButton || role == ControlType.ComboBox ||
            role == ControlType.TabItem || role == ControlType.ListItem || role == ControlType.MenuItem ||
            role == ControlType.TreeItem || role == ControlType.SplitButton || role == ControlType.Hyperlink ||
            role == ControlType.Slider || role == ControlType.Spinner;
        if (!include) return "";
        string cleaned = string.Concat(raw.Where(ch => !char.IsControl(ch) && char.GetUnicodeCategory(ch) != UnicodeCategory.Format)).Trim();
        if (cleaned.Length == 0) return "";
        if (cleaned.Length > 64)
        {
            if (application == "Calculator" || isDialogControl) return "";
            cleaned = cleaned[..64];
        }
        return sensitive(cleaned) || EntryContent.LooksSecret(cleaned) ? "" : cleaned;
    }

    private static bool IsValidRange(double value, double minimum, double maximum) =>
        double.IsFinite(value) && double.IsFinite(minimum) && double.IsFinite(maximum) &&
        maximum > minimum && value >= minimum && value <= maximum;

    internal static string FormatRangeState(double value, double minimum, double maximum) =>
        FormattableString.Invariant($"{FormatRangeNumber(value)} ({FormatRangeNumber(minimum)}..{FormatRangeNumber(maximum)})");

    private static string FormatRangeNumber(double value) =>
        (value == 0 || (Math.Abs(value) >= 1e-4 && Math.Abs(value) < 1e12))
            ? value.ToString("0.######", CultureInfo.InvariantCulture)
            : value.ToString("G15", CultureInfo.InvariantCulture);

    internal static bool TryParseRangeInput(string raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 24 || raw.Any(char.IsWhiteSpace))
            return false;
        return double.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    internal static bool TryParseRangeState(string? state, out double value, out double minimum, out double maximum)
    {
        value = minimum = maximum = 0;
        if (string.IsNullOrWhiteSpace(state)) return false;
        int open = state.IndexOf('(');
        int dots = open > 0 ? state.IndexOf("..", open + 1, StringComparison.Ordinal) : -1;
        int close = dots > open ? state.IndexOf(')', dots + 2) : -1;
        if (open <= 0 || dots <= open + 1 || close != state.Length - 1) return false;
        string valPart = state[..open].Trim();
        string minPart = state[(open + 1)..dots].Trim();
        string maxPart = state[(dots + 2)..close].Trim();
        return TryParseRangeInput(valPart, out value) &&
            TryParseRangeInput(minPart, out minimum) &&
            TryParseRangeInput(maxPart, out maximum) &&
            maximum > minimum;
    }

    internal static bool RangeValuesMatch(double actual, double expected) =>
        Math.Abs(actual - expected) <= Math.Max(1e-6, Math.Abs(expected) * 1e-9);

    internal bool Change(Geometry geometry, Node observed, string desired, Func<string, bool> sensitive,
        Action beforeEffect, CancellationToken token)
    {
        if (!observed.Enabled || Require() != geometry)
            throw new RejectedRequest("Target geometry or authority changed. Re-observe.");
        var actual = Read(geometry, sensitive, token, out _).SingleOrDefault(v => v.Node == observed);
        if (actual == null || desired == observed.State) throw new RejectedRequest("Control state changed or already matches. Re-observe.");
        bool isRangeChange = false;
        double desiredRangeValue = 0;
        Action change;
        if (actual.Pattern is RangeValuePattern rvp)
        {
            if (rvp.Current.IsReadOnly || !TryParseRangeInput(desired, out desiredRangeValue) ||
                !IsValidRange(rvp.Current.Value, rvp.Current.Minimum, rvp.Current.Maximum))
                throw new RejectedRequest("Requested state is incompatible with the observed pattern.");
            if (desiredRangeValue < rvp.Current.Minimum || desiredRangeValue > rvp.Current.Maximum)
                throw new RejectedRequest("Requested value is outside the control's range.");
            if (RangeValuesMatch(rvp.Current.Value, desiredRangeValue))
                throw new RejectedRequest("Control state changed or already matches. Re-observe.");
            isRangeChange = true;
            change = () => rvp.SetValue(desiredRangeValue);
        }
        else
        {
            change = (actual.Pattern, desired) switch
            {
                (TogglePattern p, "On") when observed.State == "Off" => p.Toggle,
                (TogglePattern p, "Off") when observed.State == "On" => p.Toggle,
                (SelectionItemPattern p, "Selected") when observed.State == "Unselected" => p.Select,
                (ExpandCollapsePattern p, "Expanded") when observed.State == "Collapsed" => p.Expand,
                (ExpandCollapsePattern p, "Collapsed") when observed.State == "Expanded" => p.Collapse,
                (ScrollPattern p, _) when int.TryParse(desired, NumberStyles.None, CultureInfo.InvariantCulture, out int percent)
                    && percent is >= 0 and <= 100 => () => p.SetScrollPercent(ScrollPattern.NoScroll, percent),
                _ => throw new RejectedRequest("Requested state is incompatible with the observed pattern.")
            };
        }
        if (Require() != geometry) throw new RejectedRequest("Window changed before dispatch.");
        token.ThrowIfCancellationRequested();
        beforeEffect();
        token.ThrowIfCancellationRequested();
        change();
        var until = Stopwatch.StartNew();
        do
        {
            token.ThrowIfCancellationRequested();
            // A verified toggle can resize its own window. Keep instance and control identity.
            var postGeom = Require();
            var found = Read(postGeom, sensitive, token, out _).SingleOrDefault(v => SameControl(v.Node, observed));
            if (found != null)
            {
                if (isRangeChange)
                {
                    if ((found.Pattern is RangeValuePattern postRange && RangeValuesMatch(postRange.Current.Value, desiredRangeValue)) ||
                        (TryParseRangeState(found.Node.State, out double observedVal, out _, out _) && RangeValuesMatch(observedVal, desiredRangeValue)))
                        return true;
                }
                else if (found.Node.State == desired)
                {
                    return true;
                }
            }
            if (token.WaitHandle.WaitOne(30)) token.ThrowIfCancellationRequested();
        } while (until.ElapsedMilliseconds < 1200);
        return false;
    }

    internal Sample Invoke(Geometry geometry, Node observed, Func<string, bool> sensitive,
        Action beforeEffect, CancellationToken token)
    {
        if (!observed.Enabled || observed.Pattern != "invoke" || Require() != geometry)
            throw new RejectedRequest("Target geometry or authority changed. Re-observe.");
        var actual = Read(geometry, sensitive, token, out _).SingleOrDefault(v => v.Node == observed);
        if (actual == null || actual.Pattern is not InvokePattern invoke || actual.Element.Current.IsPassword)
            throw new RejectedRequest("Invoke pattern is unavailable on the observed control.");
        if (Require() != geometry) throw new RejectedRequest("Window changed before invoke.");
        token.ThrowIfCancellationRequested();
        beforeEffect();
        token.ThrowIfCancellationRequested();
        invoke.Invoke();

        var watch = Stopwatch.StartNew();
        if (token.WaitHandle.WaitOne(90)) token.ThrowIfCancellationRequested();
        Sample? previous = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Sample current;
            try { current = Inspect(sensitive, token); }
            catch (RejectedRequest error) when (error.Failure == FailureKind.DesktopFocusChanged && watch.ElapsedMilliseconds < 650)
            {
                // UIA may read across a title or popup transition after a successful invoke.
                // Retry observation only. The original operation has already been submitted.
                previous = null;
                if (token.WaitHandle.WaitOne(60)) token.ThrowIfCancellationRequested();
                continue;
            }
            if (watch.ElapsedMilliseconds >= 650 ||
                (previous != null && previous.Geometry == current.Geometry && previous.Nodes.SequenceEqual(current.Nodes)))
                return current;
            previous = current;
            if (token.WaitHandle.WaitOne(60)) token.ThrowIfCancellationRequested();
        }
    }

    internal static bool SameControl(Node a, Node b) => a.Runtime == b.Runtime && a.Parent == b.Parent &&
        a.Role == b.Role && a.Label == b.Label && a.Pattern == b.Pattern;
}
