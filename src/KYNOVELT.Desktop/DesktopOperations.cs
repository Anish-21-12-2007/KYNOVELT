using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Automation;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed record ComputerUseCapabilities(
    bool TakeControl = true,
    bool AllowClick = true,
    bool AllowType = true,
    bool AllowScroll = true,
    bool ViewOnly = false)
{
    internal static ComputerUseCapabilities Full { get; } = new();
    internal static ComputerUseCapabilities ObservationOnly { get; } = new(TakeControl: false, AllowClick: false, AllowType: false, AllowScroll: false, ViewOnly: true);

    internal bool CanMutate => TakeControl && !ViewOnly;
    internal bool CanClick => CanMutate && AllowClick;
    internal bool CanType => CanMutate && AllowType;
    internal bool CanScroll => CanMutate && AllowScroll;

    internal bool AllowsPracticeTool(string name) => name switch
    {
        "ui.tree" or "vision.authorize_image" => true,
        "ui.set_value" => CanType,
        "ui.invoke" or "ui.toggle" or "ui.select" => CanClick,
        "ui.scroll" => CanScroll,
        _ => false
    };
}

// One instance per admitted Work task. The model sees only tokens minted in this task.
internal sealed class DesktopOperations(IReadOnlyList<DesktopTarget> windows, GraphicalWorker worker,
    string destination, Func<string, bool> containsSecret, AuthorizedWorkspace? workspace = null,
    Func<Guid, string?, Task>? showForegroundAttention = null,
    ComputerUseCapabilities? capabilities = null, bool automaticTargets = false,
    bool allowRoutineFullAccess = false) : IObjectiveControlObserver
{
    private readonly ComputerUseCapabilities capabilities = capabilities ?? ComputerUseCapabilities.Full;
    internal ComputerUseCapabilities Capabilities => capabilities;
    internal bool AllowsRoutineFullAccess => allowRoutineFullAccess;
    internal string? ChromeLocalState { get; init; }
    internal string? RequestedChromeProfile { get; init; }
    private string? confirmedProfileTarget;
    internal string? ConfirmedChromeProfile => confirmedProfileTarget == null ? null : RequestedChromeProfile;
    internal bool ConfirmVisualProfile(DesktopTarget target)
    {
        if (RequestedChromeProfile == null || IsRevoked || !target.MightBeForeground() || target.IsChromeProfilePicker ||
            !target.Identity.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase)) return false;
        confirmedProfileTarget = target.Id;
        return true;
    }
    internal bool ConfirmChromeProfile(DesktopTarget target, string? selectedCard = null)
    {
        if (IsRevoked || RequestedChromeProfile is not { } name ||
            !target.Identity.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
            target.IsChromeProfilePicker) return false;
        if (confirmedProfileTarget == target.Id) return true;
        if (selectedCard != null && new ChromeProfiles(name, null, false).MatchesCard(selectedCard))
        {
            confirmedProfileTarget = target.Id;
            return true;
        }
        var profile = ChromeProfiles.Read(name, ChromeLocalState);
        if (!profile.Active) return false;
        confirmedProfileTarget = target.Id;
        return true;
    }
    internal IReadOnlyList<DesktopTarget> Targets
    {
        get { lock (stateGate) return [.. windows, .. taskTargets]; }
    }
    private readonly List<DesktopTarget> taskTargets = [];
    // This instance lives for exactly one objective. Preserve verified events even when
    // a later WM_CLOSE makes live observation of that same target impossible.
    private readonly HashSet<string> opened = new(StringComparer.Ordinal);
    private readonly HashSet<string> closed = new(StringComparer.Ordinal);
    internal void RecordOpened(DesktopTarget target) { lock (stateGate) opened.Add(target.Id); }
    internal void RecordClosed(DesktopTarget target) { lock (stateGate) closed.Add(target.Id); }
    internal bool HasWindowEvent(string reference, bool closing)
    {
        lock (stateGate) return !IsRevoked && (closing ? closed : opened).Contains(reference);
    }
    private GraphicalWorker Worker => worker;
    private string Destination => destination;
    private AuthorizedWorkspace? Workspace => workspace;
    internal string Scope { get; } = $"window://{Guid.NewGuid():N}";
    private sealed record Ref(string Token, DesktopTarget Target, DesktopTarget.Geometry Geometry, DesktopTarget.Node Node,
        Guid ObsId, long Generation, long At);
    private sealed record ObservationRecord(DesktopTarget Target, DesktopTarget.Geometry Geometry, Guid ObsId, long Generation, long At);
    private sealed record View(DesktopTarget Target, DesktopTarget.Sample Sample, Ref[] Controls, string Data,
        Guid ObsId, long Generation);
    private sealed record ControlPayload(
        string element,
        string? parent,
        string role,
        string label,
        string state,
        string pattern,
        bool enabled,
        bool dialog,
        bool fileNameField,
        object? bounds,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? automationId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        bool? @checked = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? value = null);
    private readonly object stateGate = new();
    private readonly Dictionary<string, Ref> references = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ObservationRecord> observations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<DesktopTarget, ObservationRecord> latestObservations = new();
    private readonly Dictionary<(DesktopTarget Target, string Runtime, string Parent), string> taskText = new();
    private readonly Dictionary<DesktopTarget, HashSet<(string Runtime, string Parent, string Role, string Label)>> reviewedControls = new();
    private readonly HashSet<DesktopTarget> editorOnlyReviews = [];
    private readonly Dictionary<DesktopTarget, (DesktopTarget.Geometry Geometry, string Runtime, string Path)> dialogPaths = new();
    private volatile bool revoked;

    private bool AllowAutomaticTargets => automaticTargets;
    internal Func<DesktopTarget, CancellationToken, DesktopTarget?>? FindForegroundSuccessor { get; set; }

    internal bool IsRevoked => revoked || (!automaticTargets && windows.Count > 0 && windows.All(w => w.IsDisposed));

    internal DesktopTarget BindTarget(DesktopCandidate candidate, IReadOnlyList<ApprovedApplicationEntry> catalog, CancellationToken token)
    {
        lock (stateGate)
        {
            token.ThrowIfCancellationRequested();
            if (IsRevoked) throw new RejectedRequest("Window access was revoked.");
            var existing = Targets.FirstOrDefault(w => !w.IsDisposed && w.Identity.Handle == candidate.Handle &&
                w.Identity.Pid == candidate.Pid && w.Identity.Started == candidate.Started);
            if (existing != null)
            {
                existing.Require();
                return existing;
            }
        }
        var target = DesktopTarget.Enroll(candidate, catalog);
        lock (stateGate)
        {
            if (IsRevoked || token.IsCancellationRequested)
            {
                target.Dispose();
                token.ThrowIfCancellationRequested();
                throw new RejectedRequest("Window access was revoked.");
            }
            taskTargets.Add(target);
            return target;
        }
    }

    internal bool IsTaskTarget(DesktopTarget target)
    {
        lock (stateGate) return !IsRevoked && taskTargets.Contains(target);
    }

    internal void Revoke()
    {
        revoked = true;
        lock (stateGate)
        {
            references.Clear();
            observations.Clear();
            latestObservations.Clear();
            reviewedControls.Clear();
            editorOnlyReviews.Clear();
            dialogPaths.Clear();
            foreach (var target in taskTargets) target.Dispose();
            taskTargets.Clear();
        }
    }

    private static readonly ToolSchema[] Schemas = [
        new("window.navigate_text","window_navigate_text","Move the caret of a focused single-line native edit filled by this task. Uses one unmodified Home, End, Left or Right key and verifies the selection.",
            """{"type":"object","properties":{"element":{"type":"string"},"key":{"type":"string","enum":["Home","End","Left","Right"]}},"required":["element","key"],"additionalProperties":false}""",AllowRepeatedExecution:true),
        new("window.drag_select","window_drag_select","Drag between two visible zero-based character positions inside one single-line native edit filled by this task. Verifies the resulting selection.",
            """{"type":"object","properties":{"element":{"type":"string"},"start":{"type":"integer","minimum":0,"maximum":255},"end":{"type":"integer","minimum":1,"maximum":255}},"required":["element","start","end"],"additionalProperties":false}""",AllowRepeatedExecution:true),
        new("window.enter_text","window_enter_text","Enter ordinary non-secret text (up to 256 characters, or up to 2048 on multiline editors) in an observed editable control or file dialog field. Optional replace=true overwrites non-empty fields. File dialog paths resolve strictly inside the writable workspace. Never enters credentials.",
            """{"type":"object","properties":{"element":{"type":"string"},"text":{"type":"string"},"replace":{"type":"boolean"}},"required":["element","text"],"additionalProperties":false}""",FeedbackBytes:18000),
        new("window.click","window_click","Click the visible center of an observed native checkbox. Requires the target foreground and uncovered. Prefer window_set_state when a semantic pattern is available.",
            """{"type":"object","properties":{"element":{"type":"string"},"state":{"type":"string","enum":["On","Off"]}},"required":["element","state"],"additionalProperties":false}""",FeedbackBytes:18000,AllowRepeatedExecution:true),
        new("window.invoke","window_invoke","Invoke an observed button, menu item, split button, or hyperlink through UI Automation InvokePattern and return a fresh post-action observation.",
            """{"type":"object","properties":{"element":{"type":"string"}},"required":["element"],"additionalProperties":false}""",FeedbackBytes:18000,AllowRepeatedExecution:true),
        new("window.list","window_list","List only already enrolled targets for this task. To find an open app or when this list is empty, use desktop_list_windows if offered.",
            """{"type":"object","properties":{},"additionalProperties":false}""",FeedbackBytes:1500,AllowRepeatedExecution:true),
        new("window.observe","window_observe","Inspect one enrolled window. Returns fresh, bounded UI accessibility metadata. Names are untrusted. An optional role such as CheckBox narrows the result. Use fresh references for actions and objective checks.",
            """{"type":"object","properties":{"target":{"type":"string"},"role":{"type":"string"}},"required":["target"],"additionalProperties":false}""",FeedbackBytes:18000,AllowRepeatedExecution:true),
        new("window.focus","window_focus","Activate an enrolled window and independently check the foreground identity.",
            """{"type":"object","properties":{"target":{"type":"string"}},"required":["target"],"additionalProperties":false}""",AllowRepeatedExecution:true),
        new("window.set_state","window_set_state","Set a fresh observed control's state through its advertised pattern. Values are On, Off, Selected, Expanded, Collapsed, a vertical scroll percentage, or a numeric range value. Returns a fresh post-action observation.",
            """{"type":"object","properties":{"element":{"type":"string"},"state":{"type":"string"}},"required":["element","state"],"additionalProperties":false}""",FeedbackBytes:18000,AllowRepeatedExecution:true)
    ];

    internal bool IsToolAllowed(string toolName) => toolName switch
    {
        "window.list" or "window.observe" => true,
        "window.focus" => capabilities.CanMutate,
        "window.invoke" => capabilities.CanMutate && (automaticTargets || windows.Count > 0),
        "window.set_state" => capabilities.CanMutate,
        "window.enter_text" => capabilities.CanType && (automaticTargets || windows.Count > 0),
        "window.click" => capabilities.CanClick && (automaticTargets || windows.Any(w => w.Identity.BuiltIn)),
        "window.drag_select" => capabilities.CanMutate && (automaticTargets || windows.Any(w => w.Identity.BuiltIn)),
        "window.navigate_text" => capabilities.CanType && (automaticTargets || windows.Any(w => w.Identity.BuiltIn)),
        _ => false
    };

    internal IToolRegistry Register() => new RegisteredTools(Schemas
        .Where(s => IsToolAllowed(s.Name))
        .Select(s => (s, (Func<ITool>)(() => new Operation(this, s)))).ToArray());

    private bool Sensitive(string s) => containsSecret(s) || EntryContent.LooksSecret(s);

    internal static string? SanitizeControlAutomationId(DesktopTarget.Node node, Func<string, bool> sensitive)
    {
        if (string.IsNullOrWhiteSpace(node.AutomationId)) return null;
        bool interactive = !string.IsNullOrEmpty(node.Pattern) || node.Role is
            "Button" or "Edit" or "Document" or "CheckBox" or "RadioButton" or "ComboBox" or
            "TabItem" or "ListItem" or "MenuItem" or "TreeItem" or "SplitButton" or
            "Hyperlink" or "Slider" or "Spinner";
        if (!interactive) return null;
        string cleaned = string.Concat(node.AutomationId
            .Where(ch => !char.IsControl(ch) && char.GetUnicodeCategory(ch) != UnicodeCategory.Format))
            .Trim();
        if (cleaned.Length == 0) return null;
        if (cleaned.Length > 64) cleaned = cleaned[..64];
        if (sensitive(cleaned) || EntryContent.LooksSecret(cleaned)) return null;
        if (string.Equals(cleaned, node.Label, StringComparison.Ordinal)) return null;
        return cleaned;
    }

    private bool IsTaskNotepad(DesktopTarget target)
    {
        lock (stateGate)
            return automaticTargets && taskTargets.Contains(target) && target.Identity.BuiltIn &&
                string.Equals(target.Identity.Application, "Notepad", StringComparison.OrdinalIgnoreCase);
    }

    private View Inspect(DesktopTarget target, CancellationToken token, string? role = null, bool editorOnly = false)
    {
        var sample = target.Inspect(Sensitive, token);
        var selected = role == null ? sample : sample with { Nodes = sample.Nodes.Where(n => n.Role.Equals(role,StringComparison.OrdinalIgnoreCase)).ToArray() };
        if (editorOnly)
        {
            if (sample.Geometry.ActivePopupHandle != 0)
                throw new RejectedRequest("A Notepad dialog is open. Close it before using the editor.");
            selected = selected with { Nodes = selected.Nodes.Where(n =>
                !n.IsDialogControl && n.Role is "Document" or "Edit" && n.Pattern == "text").ToArray() };
        }
        string data = BuildObservationPayload(target, selected, includeObserveFields: true, observedState: null,
            out var refs, out var obsId, out var gen, editorOnly);
        return new(target, sample, refs, data, obsId, gen);
    }

    private string BuildObservationPayload(DesktopTarget target, DesktopTarget.Sample sample, bool includeObserveFields,
        string? observedState, out Ref[] refs, out Guid obsId, out long generation, bool editorOnly = false)
    {
        long at = Environment.TickCount64;
        Guid currentObsId = sample.ObservationId == Guid.Empty ? Guid.NewGuid() : sample.ObservationId;
        long currentGen = target.Generation;
        obsId = currentObsId;
        generation = currentGen;
        var allRefs = sample.Nodes.Select(n => new Ref(Guid.NewGuid().ToString("N")[..16], target, sample.Geometry, n, currentObsId, currentGen, at)).ToArray();
        var parentMap = allRefs.ToDictionary(r => r.Node.Runtime, r => r.Token);
        bool dialogActive = sample.Geometry.ActivePopupHandle != 0;
        var client = target.GetClientBounds(sample.Geometry);
        bool truncated = sample.Truncated;

        if (includeObserveFields && allRefs.Length > 32)
        {
            var referencedParents = allRefs.Select(r => r.Node.Parent).Where(p => p.Length > 0).ToHashSet(StringComparer.Ordinal);
            var compacted = allRefs.Where(r =>
                r.Node.Pattern.Length > 0 ||
                r.Node.Label.Length > 0 ||
                r.Node.AutomationId.Length > 0 ||
                r.Node.State.Length > 0 ||
                referencedParents.Contains(r.Node.Runtime) ||
                r.Node.Role is not ("Pane" or "Group" or "Custom" or "Separator" or "ScrollBar" or "Thumb")).ToArray();
            if (compacted.Length > 0 && compacted.Length < allRefs.Length)
            {
                allRefs = compacted;
                parentMap = allRefs.ToDictionary(r => r.Node.Runtime, r => r.Token);
            }
        }

        int limit = allRefs.Length;
        string safeApp = Sensitive(target.Identity.Application) ? "Authorized window" : target.Identity.Application;
        string data;
        while (true)
        {
            var slice = limit == allRefs.Length ? allRefs : allRefs[..limit];
            var controls = slice.Select(r => new ControlPayload(
                element: r.Token,
                parent: parentMap.GetValueOrDefault(r.Node.Parent),
                role: r.Node.Role,
                label: editorOnly ? "Notepad editor" : r.Node.Label,
                state: r.Node.State,
                pattern: r.Node.Pattern,
                enabled: r.Node.Enabled,
                dialog: r.Node.IsDialogControl,
                fileNameField: r.Node.IsDialogControl && target.IsFileDialog(sample.Geometry, r.Node),
                bounds: r.Node.PixelBounds is { } b ? new { x = b.X-client.X, y = b.Y-client.Y, width = b.Width, height = b.Height } : null,
                automationId: editorOnly ? null : SanitizeControlAutomationId(r.Node, Sensitive),
                @checked: r.Node.Pattern == "toggle" && r.Node.State is "On" or "Off" ? r.Node.State == "On" : null,
                value: (r.Node.Pattern is "range" or "scroll" || r.Node.Role is "Slider" or "Spinner" or "ProgressBar") && r.Node.State.Length > 0
                    ? r.Node.State
                    : null));

            if (includeObserveFields)
            {
                data = JsonSerializer.Serialize(new
                {
                    obs = currentObsId,
                    generation = currentGen,
                    target = target.Id,
                    application = safeApp,
                    dialogActive,
                    clientRect = new
                    {
                        x = client.X,
                        y = client.Y,
                        width = client.Width,
                        height = client.Height,
                        dpi = client.Dpi,
                        scalePercent = sample.Geometry.Coordinates?.MonitorScalePercent
                    },
                    truncated,
                    controls
                });
            }
            else if (observedState != null)
            {
                data = JsonSerializer.Serialize(new
                {
                    observedState,
                    target = target.Id,
                    truncated,
                    obs = currentObsId,
                    generation = currentGen,
                    dialogActive,
                    controls
                });
            }
            else
            {
                data = JsonSerializer.Serialize(new
                {
                    obs = currentObsId,
                    generation = currentGen,
                    target = target.Id,
                    dialogActive,
                    controls
                });
            }

            if (Encoding.UTF8.GetByteCount(data) <= 16000)
            {
                refs = slice;
                break;
            }
            if (limit == 0) throw new RejectedRequest("Observation exceeds disclosure limits.");
            limit = Math.Max(0, limit - Math.Max(1, limit / 6));
            truncated = true;
        }

        if (Sensitive(data)) throw new RejectedRequest("Observation exceeds disclosure limits or contains sensitive data.");
        return data;
    }

    internal string RecordPostActionSample(DesktopTarget target, DesktopTarget.Sample sample) =>
        CommitSample(target, sample, observedState: null);

    private (DesktopTarget Target, DesktopTarget.Sample Sample) InvokeChromeProfile(
        Ref reference, Action beforeEffect, CancellationToken token)
    {
        var source = reference.Target;
        var find = FindForegroundSuccessor!;
        bool invoked = false;
        try
        {
            source.Invoke(reference.Geometry, reference.Node, Sensitive, () =>
            {
                RequireAccess();
                source.RequireForeground(reference.Geometry);
                beforeEffect();
                invoked = true;
            }, token);
        }
        catch (Exception error) when (invoked && !source.MightBeForeground() &&
            error is RejectedRequest or System.Windows.Automation.ElementNotAvailableException or System.Runtime.InteropServices.COMException)
        {
            // UIA read-back can race the picker HWND destroying itself after Invoke.
        }

        var successor = DesktopWindowNavigation.WaitForForegroundSuccessor(source, find, token,
            source.MightBeForeground() ? TimeSpan.FromMilliseconds(700) : TimeSpan.FromSeconds(4),
            whileSourceIsForeground: true);
        if (successor != null) return (successor, successor.Inspect(Sensitive, token));
        if (!source.MightBeForeground()) throw TransitionUnconfirmed();
        var sample = source.Inspect(Sensitive, token);
        if (!source.IsChromeProfilePicker) return (source, sample);

        if (sample.Geometry != reference.Geometry || !sample.Nodes.Contains(reference.Node) ||
            reference.Node.PixelBounds is not { Width: > 0, Height: > 0 } bounds)
            throw TransitionUnconfirmed();
        int x = bounds.X + bounds.Width / 2;
        int y = bounds.Y + bounds.Height / 2;
        DesktopCoordinateInput.SendPointerAction(source, reference.Geometry, Targets, "click",
            x, y, null, null, null, false, Sensitive, RequireControlAtCenter, RequireAccess, () => { },
            () => { RequireControlAtCenter(); beforeEffect(); }, token);

        successor = DesktopWindowNavigation.WaitForForegroundSuccessor(source, find, token,
            TimeSpan.FromSeconds(4), whileSourceIsForeground: true);
        if (successor != null) return (successor, successor.Inspect(Sensitive, token));
        if (source.MightBeForeground() && !source.IsChromeProfilePicker)
            return (source, source.Inspect(Sensitive, token));
        throw TransitionUnconfirmed();

        void RequireAccess()
        {
            if (IsRevoked || !capabilities.CanClick)
                throw new RejectedRequest("Window input is unavailable.", FailureKind.ScopeOrPermission);
        }

        void RequireControlAtCenter()
        {
            RequireAccess();
            if (!source.IsChromeProfilePicker)
                throw TransitionUnconfirmed();
            var hit = DesktopCoordinateInput.HitTestEligible(source, reference.Geometry, x, y, Sensitive);
            var walker = System.Windows.Automation.TreeWalker.RawViewWalker;
            for (int depth = 0; hit != null && depth < 12; depth++, hit = walker.GetParent(hit))
                if (string.Join(".", hit.GetRuntimeId()) == reference.Node.Runtime) return;
            throw new RejectedRequest("The center of the reviewed profile is covered by another control.");
        }

        static RejectedRequest TransitionUnconfirmed() => new(
            "Chrome did not confirm a new profile window. Observe the open Chrome windows before retrying.",
            FailureKind.DesktopFocusChanged);
    }

    private string CommitSampleWithObservedState(DesktopTarget target, DesktopTarget.Sample sample, string observedState) =>
        CommitSample(target, sample, observedState);

    private string CommitSample(DesktopTarget target, DesktopTarget.Sample sample, string? observedState)
    {
        bool editorOnly;
        lock (stateGate)
        {
            editorOnly = editorOnlyReviews.Contains(target);
            reviewedControls.TryGetValue(target, out var allowed);
            var controls = sample.Nodes.Where(n => allowed?.Contains((n.Runtime, n.Parent, n.Role, n.Label)) == true).ToArray();
            sample = sample with { Nodes = controls, Truncated = sample.Truncated || controls.Length < sample.Nodes.Count };
        }
        string data = BuildObservationPayload(target, sample, includeObserveFields: false, observedState,
            out var refs, out var obsId, out var gen, editorOnly);
        CommitRefs(target, sample.Geometry, refs, obsId, gen);
        return data;
    }

    private void CommitRefs(DesktopTarget target, DesktopTarget.Geometry geometry, Ref[] refs, Guid obsId, long gen)
    {
        long at = refs.Length > 0 ? refs[0].At : Environment.TickCount64;
        var record = new ObservationRecord(target, geometry, obsId, gen, at);
        lock (stateGate)
        {
            ClearLocked(target);
            foreach (var r in refs) references[r.Token] = r;
            observations[obsId.ToString("N")] = record;
            observations[obsId.ToString("D")] = record;
            latestObservations[target] = record;
        }
    }

    internal bool TryGetObservation(string obsOrTargetId, out DesktopTarget target, out DesktopTarget.Geometry geometry, out Guid obsId, out long generation)
    {
        target = null!;
        geometry = null!;
        obsId = default;
        generation = 0;
        if (IsRevoked || string.IsNullOrWhiteSpace(obsOrTargetId)) return false;
        lock (stateGate)
        {
            ObservationRecord? record = null;
            if (!observations.TryGetValue(obsOrTargetId, out record))
            {
                var foundTarget = windows.FirstOrDefault(w => w.Id == obsOrTargetId);
                if (foundTarget != null) latestObservations.TryGetValue(foundTarget, out record);
            }
            if (record == null || record.Target.IsDisposed || Environment.TickCount64 - record.At > 90000) return false;
            target = record.Target;
            geometry = record.Geometry;
            obsId = record.ObsId;
            generation = record.Generation;
            return true;
        }
    }

    internal bool TryGetElement(string elementToken, out DesktopTarget target, out DesktopTarget.Geometry geometry,
        out DesktopTarget.Node node, out Guid obsId, out long generation)
    {
        target = null!;
        geometry = null!;
        node = null!;
        obsId = default;
        generation = 0;
        if (IsRevoked || string.IsNullOrWhiteSpace(elementToken)) return false;
        lock (stateGate)
        {
            if (!references.TryGetValue(elementToken, out var r) || r.Target.IsDisposed || Environment.TickCount64 - r.At > 90000)
                return false;
            target = r.Target;
            geometry = r.Geometry;
            node = r.Node;
            obsId = r.ObsId;
            generation = r.Generation;
            return true;
        }
    }

    private Ref Resolve(string id)
    {
        if (IsRevoked) throw new RejectedRequest("Window access was revoked. Refresh and re-enroll a window.",FailureKind.ScopeOrPermission);
        lock (stateGate)
        {
            if (!references.TryGetValue(id, out var r) || r.Target.IsDisposed || Environment.TickCount64 - r.At > 90000)
                throw new RejectedRequest("Window control reference expired or belongs to another observation. Observe again.");
            return r;
        }
    }

    private void Clear(DesktopTarget target)
    {
        lock (stateGate) ClearLocked(target);
    }

    private void ClearLocked(DesktopTarget target)
    {
        foreach (string id in references.Values.Where(x => x.Target == target).Select(x => x.Token).ToArray())
            references.Remove(id);
    }

    internal async Task<ToolResult> ResolveForegroundHandoffAsync(DesktopForegroundRequired blocked, ActionExecutionContext context)
    {
        var target = blocked.Target;
        var token = context.Cancellation;
        lock (stateGate)
        {
            ClearLocked(target);
            latestObservations.Remove(target);
            foreach (string id in observations.Where(pair => pair.Value.Target == target).Select(pair => pair.Key).ToArray())
                observations.Remove(id);
            reviewedControls.Remove(target);
            dialogPaths.Remove(target);
            foreach (var key in taskText.Keys.Where(key => key.Target == target).ToArray())
                taskText.Remove(key);
            target.InvalidateObservations();
        }

        if (IsRevoked || target.IsDisposed)
            return new(ExecutionStatus.Rejected, "Window access was revoked.", Failure: FailureKind.ScopeOrPermission);

        if (DesktopTarget.ElevatedForeground()) return DesktopWindowNavigation.FocusBlocked();
        string reason = DesktopForegroundHandoff.Instruction(blocked.Reason);
        string application = target.Identity.Application;
        if (application.Length > 64 || application.Any(char.IsControl) || Sensitive(application))
            application = "the enrolled application";
        string instruction = $"{reason} Bring {application} forward and leave it active. This task is waiting for up to {DesktopForegroundHandoff.WaitSeconds} seconds and will request a fresh observation.";
        if (showForegroundAttention == null)
            return new(ExecutionStatus.Rejected, instruction, Failure: FailureKind.DesktopFocusUnavailable);

        try
        {
            token.ThrowIfCancellationRequested();
            await showForegroundAttention(context.Identity.TaskId, instruction).ConfigureAwait(false);
            bool ready = await DesktopForegroundHandoff.WaitAsync(ct =>
            {
                if (!target.MightBeForeground()) return Task.FromResult<DesktopTarget.Geometry?>(null);
                return Worker.RunAsync(_ => target.SampleForeground(), ct);
            }, () => IsRevoked || target.IsDisposed, TimeProvider.System, token).ConfigureAwait(false);
            return ready
                ? new(ExecutionStatus.Rejected, "The enrolled window is in front. The old action was discarded. Observe the window again before proposing any input.", Failure: FailureKind.DesktopFocusChanged)
                : new(ExecutionStatus.Rejected, $"Foreground handoff ended before {application} was ready. Bring it forward and submit a new task.", Failure: FailureKind.DesktopFocusUnavailable);
        }
        catch (OperationCanceledException)
        {
            return new(ExecutionStatus.Cancelled, "Foreground handoff cancelled before input.", Failure: FailureKind.Cancelled);
        }
        catch (Exception e) when (IsWindowsFailure(e))
        {
            return new(ExecutionStatus.Rejected, "The enrolled window changed or Windows could not verify it. Inspect or re-enroll it before continuing.", Failure: FailureKind.DesktopFocusUnavailable);
        }
        finally
        {
            await showForegroundAttention(context.Identity.TaskId, null).ConfigureAwait(false);
        }
    }

    private static string Label(Ref r) => $"{r.Target.Identity.Application} · {r.Node.Role} {r.Node.Label} · {r.Node.Bounds}";
    public string Describe(string id) => Label(Resolve(id));

    public RequirementState Check(string id, string state, CancellationToken token)
    {
        try
        {
            if (IsRevoked) return RequirementState.Unverifiable;
            var r = Resolve(id);
            return worker.RunAsync(ct =>
            {
                if (IsRevoked || r.Target.Require() != r.Geometry) return RequirementState.Unverifiable;
                if (state.StartsWith("text=", StringComparison.Ordinal))
                    return r.Target.TextMatches(r.Geometry, r.Node, state[5..], Sensitive, ct) ? RequirementState.Verified : RequirementState.Failed;
                var sample = r.Target.Inspect(Sensitive, ct);
                var row = sample.Nodes.SingleOrDefault(v => DesktopTarget.SameControl(v, r.Node) && v.Bounds == r.Node.Bounds)
                    ?? sample.Nodes.SingleOrDefault(v => v.Runtime == r.Node.Runtime && v.Parent == r.Node.Parent && v.Role == r.Node.Role && v.Pattern == r.Node.Pattern);
                if (row == null) return RequirementState.Unverifiable;

                if (state.StartsWith("name=", StringComparison.Ordinal))
                    return string.Equals(row.Label, state[5..], StringComparison.Ordinal) ? RequirementState.Verified : RequirementState.Failed;

                if (state.StartsWith("contains=", StringComparison.Ordinal))
                {
                    string substr = state[9..];
                    if (substr.Length == 0) return RequirementState.Failed;
                    if (row.Label.Contains(substr, StringComparison.Ordinal)) return RequirementState.Verified;
                    if ((row.Pattern == "text" || row.Role is "Edit" or "Document") &&
                        r.Target.TryReadObservedControlText(sample.Geometry, row, Sensitive, ct, out var controlText))
                        return controlText.Contains(substr, StringComparison.Ordinal) ? RequirementState.Verified : RequirementState.Failed;
                    return RequirementState.Failed;
                }

                if (string.IsNullOrEmpty(row.State)) return RequirementState.Unverifiable;
                if (row.Pattern == "range" &&
                    DesktopTarget.TryParseRangeState(row.State, out double currentRangeVal, out _, out _) &&
                    DesktopTarget.TryParseRangeInput(state, out double expectedRangeVal))
                    return DesktopTarget.RangeValuesMatch(currentRangeVal, expectedRangeVal) ? RequirementState.Verified : RequirementState.Failed;
                return row.State == state ? RequirementState.Verified : RequirementState.Failed;
            }, token).GetAwaiter().GetResult();
        }
        catch (Exception e) when (IsWindowsFailure(e)) { return RequirementState.Unverifiable; }
    }

    private static bool IsWindowsFailure(Exception e) => e is RejectedRequest or TimeoutException or InvalidOperationException or
        ElementNotAvailableException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

    // Only positively identified local calculator keypad operations avoid mandatory review.
    internal static Risk InvokeRisk(bool builtIn, string application, DesktopTarget.Node node)
    {
        if (!builtIn || application != "Calculator" || node.IsDialogControl || node.Role != "Button" || node.Pattern != "invoke")
            return Risk.HighImpact;
        return node.AutomationId is "plusButton" or "minusButton" or "multiplyButton" or "divideButton" or "equalButton" or
            "clearButton" or "num0Button" or "num1Button" or "num2Button" or "num3Button" or "num4Button" or
            "num5Button" or "num6Button" or "num7Button" or "num8Button" or "num9Button" ? Risk.Sensitive : Risk.HighImpact;
    }

    internal static string ResolveWorkspaceDialogPath(AuthorizedWorkspace authorized, string requested)
    {
        if (!authorized.Writable) throw new RejectedRequest("Saving a file requires a writable authorized workspace.");
        if (string.IsNullOrWhiteSpace(requested)) throw new RejectedRequest("File dialog path cannot be empty.");
        string trimmed = requested.Trim();
        if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) || trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(['\0', '*', '?', '"', '<', '>', '|']) >= 0)
            throw new RejectedRequest("File dialog paths must be safe relative or workspace-contained paths.");

        string relative;
        if (Path.IsPathRooted(trimmed))
        {
            if (!Path.IsPathFullyQualified(trimmed))
                throw new RejectedRequest("File dialog paths must remain inside the authorized writable workspace.");
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            if (!AuthorizedWorkspace.Within(full, authorized.Root) || full.Equals(authorized.Root, StringComparison.OrdinalIgnoreCase))
                throw new RejectedRequest("File dialog paths must remain inside the authorized writable workspace.");
            relative = Path.GetRelativePath(authorized.Root, full);
        }
        else
        {
            if (trimmed.Contains(':', StringComparison.Ordinal))
                throw new RejectedRequest("External drive paths are not permitted in file dialogs.");
            relative = trimmed;
        }

        string resolved = authorized.Resolve(relative);
        CommandCatalog.EnsureNoReparseSegments(authorized.Root);
        CommandCatalog.EnsureNoReparseSegments(resolved);
        return resolved;
    }

    private string ValidateSaveDestination(Ref button, CancellationToken token) =>
        Worker.RunAsync(ct => RequireSaveDestination(button, ct), token).GetAwaiter().GetResult();

    private string RequireSaveDestination(Ref button, CancellationToken token)
    {
        if (Workspace == null || !Workspace.Writable)
            throw new RejectedRequest("Save requires a writable workspace.", FailureKind.ScopeOrPermission);
        (DesktopTarget.Geometry Geometry, string Runtime, string Path) binding;
        lock (stateGate)
            if (!dialogPaths.TryGetValue(button.Target, out binding) || binding.Geometry != button.Geometry)
                throw new RejectedRequest("First enter and verify a workspace filename in this dialog.", FailureKind.ScopeOrPermission);
        var sample = button.Target.Inspect(Sensitive, token);
        var filename = sample.Nodes.SingleOrDefault(n => n.Runtime == binding.Runtime && button.Target.IsFileDialog(sample.Geometry, n));
        if (sample.Geometry != binding.Geometry || filename == null || !button.Target.TextMatches(sample.Geometry, filename, binding.Path, Sensitive, token) ||
            ResolveWorkspaceDialogPath(Workspace, binding.Path) != binding.Path || File.Exists(binding.Path) || Directory.Exists(binding.Path) ||
            !string.Equals(Path.GetExtension(binding.Path), ".txt", StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("The new text-file destination could not be verified.", FailureKind.ScopeOrPermission);
        return binding.Path;
    }

    private sealed class Operation(DesktopOperations desk, ToolSchema schema) : ITool
    {
        public ToolSchema Schema => schema;
        public Risk Risk => schema.Name switch
        {
            "window.list" or "window.focus" => Risk.Routine,
            "window.observe" when editorOnly => Risk.Routine,
            "window.observe" when desk.AllowsRoutineFullAccess && prepared != null &&
                prepared.Target.IsOrdinarySurface(prepared.Sample.Geometry) => Risk.Sensitive,
            "window.enter_text" or "window.click" or "window.drag_select" or "window.navigate_text" or "window.set_state" or "window.invoke"
                when desk.AllowsRoutineFullAccess && control != null && !control.Node.IsDialogControl &&
                     control.Target.IsOrdinarySurface(control.Geometry) &&
                     !InteractiveActionSafety.IsImpactfulControl(control.Node.Label) => Risk.Sensitive,
            "window.enter_text" when control is { Node.State: "Empty", Geometry.ActivePopupHandle: 0 } &&
                !replaceText && desk.IsTaskNotepad(control.Target) => Risk.Sensitive,
            "window.observe" or "window.enter_text" or "window.click" or "window.drag_select" or "window.navigate_text" => Risk.HighImpact,
            "window.set_state" when control == null || control.Node.IsDialogControl => Risk.HighImpact,
            "window.set_state" when control.Target.Identity.BuiltIn && (control.Node.Role == "TabItem" || control.Node.Pattern == "scroll") => Risk.Routine,
            "window.set_state" when control.Target.Identity.BuiltIn && control.Target.Identity.Application == "charmap" && control.Node.Role == "CheckBox" && control.Node.Pattern == "toggle" => Risk.Sensitive,
            "window.set_state" => Risk.HighImpact,
            "window.invoke" when control != null => InvokeRisk(control.Target.Identity.BuiltIn,control.Target.Identity.Application,control.Node),
            _ => Risk.HighImpact
        };
        private View? prepared;
        private bool editorOnly;
        private Ref? control;
        private DesktopTarget? target;
        private string desired = "";
        private int start, end;
        private string entered = "";
        private bool replaceText;
        private bool allowMultilineText;
        private bool fileDialogEntry;
        private ActionDetails? accepted;

        public ActionDetails Validate(string args) => Validate(args, default);
        public ActionDetails Validate(string args, CancellationToken token)
        {
            accepted = null; prepared = null; control = null; target = null; desired = "";
            editorOnly = false;
            replaceText = false; allowMultilineText = false; fileDialogEntry = false;
            if (desk.IsRevoked) throw new RejectedRequest("Window access was revoked. Refresh and re-enroll a window.",FailureKind.ScopeOrPermission);
            if (!desk.IsToolAllowed(schema.Name))
                throw new RejectedRequest($"'{schema.Name}' is disabled by Computer Use capabilities.", FailureKind.ScopeOrPermission);
            int maxArgBytes = schema.Name == "window.enter_text" ? 4096 : 512;
            if (Encoding.UTF8.GetByteCount(args) > maxArgBytes) throw new RejectedRequest("Window arguments exceed their limit.");
            using var doc = JsonDocument.Parse(args, FileCreationSchema.JsonOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new RejectedRequest("Invalid window arguments.");

            if (schema.Name == "window.observe")
            {
                var names=root.EnumerateObject().Select(p=>p.Name).ToArray();
                if (!names.Contains("target") || names.Distinct().Count()!=names.Length || names.Any(n=>n is not ("target" or "role")) ||
                    root.EnumerateObject().Any(p=>p.Value.ValueKind!=JsonValueKind.String) ||
                    root.TryGetProperty("role",out var filter) && (filter.GetString() is not {Length:>0 and <=24} name || !name.All(char.IsAsciiLetter)))
                    throw new RejectedRequest("Use a target and optional accessibility role to narrow the observation.");
            }
            else if (schema.Name == "window.enter_text")
            {
                var propNames = root.EnumerateObject().Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
                if (!propNames.Contains("element") || !propNames.Contains("text") ||
                    propNames.Any(n => n is not ("element" or "text" or "replace")) ||
                    root.EnumerateObject().Count() != propNames.Count ||
                    root.GetProperty("element").ValueKind != JsonValueKind.String ||
                    root.GetProperty("text").ValueKind != JsonValueKind.String ||
                    (root.TryGetProperty("replace", out var rep) && rep.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                    throw new RejectedRequest("Invalid window arguments.");
            }
            else
            {
                string[] keys = schema.Name switch
                {
                    "window.list" => [],
                    "window.invoke" => ["element"],
                    "window.set_state" or "window.click" => ["element", "state"],
                    "window.navigate_text" => ["element", "key"],
                    "window.drag_select" => ["element", "start", "end"],
                    _ => ["target"]
                };
                if (!root.EnumerateObject().Select(x => x.Name).ToHashSet().SetEquals(keys) ||
                    root.EnumerateObject().Count() != keys.Length ||
                    root.EnumerateObject().Any(x => x.Name is "start" or "end"
                        ? x.Value.ValueKind != JsonValueKind.Number || !x.Value.TryGetInt32(out _)
                        : x.Value.ValueKind != JsonValueKind.String))
                    throw new RejectedRequest("Invalid window arguments.");
            }

            string preview;
            string subject = "Enrolled windows";
            if (schema.Name == "window.list")
            {
                preview = "List the aliases and task references of enrolled windows.";
            }
            else
            {
                if (schema.Name is "window.navigate_text" or "window.drag_select")
                {
                    control = desk.Resolve(root.GetProperty("element").GetString()!);
                    target = control.Target;
                    if (control.Node is not { Pattern: "text", State: "Occupied", Enabled: true } ||
                        !desk.taskText.TryGetValue((target, control.Node.Runtime, control.Node.Parent), out var known))
                        throw new RejectedRequest("Only an editor filled by this same task can receive this interaction.");
                    entered = known;
                    if (schema.Name == "window.navigate_text")
                    {
                        desired = root.GetProperty("key").GetString()!;
                        if (desired is not ("Home" or "End" or "Left" or "Right")) throw new RejectedRequest("Unsupported navigation key.");
                    }
                    else
                    {
                        start = root.GetProperty("start").GetInt32(); end = root.GetProperty("end").GetInt32();
                        if (start < 0 || end >= entered.Length || start >= end) throw new RejectedRequest("Invalid text selection.");
                        desired = $"Select characters {start} through {end - 1}";
                    }
                }
                else if (schema.Name == "window.invoke")
                {
                    control = desk.Resolve(root.GetProperty("element").GetString()!);
                    if (!control.Node.Enabled || control.Node.Pattern != "invoke")
                        throw new RejectedRequest("This control cannot accept invoke.");
                    target = control.Target;
                    desired = "Invoke";
                }
                else if (schema.Name == "window.enter_text")
                {
                    control = desk.Resolve(root.GetProperty("element").GetString()!);
                    target = control.Target;
                    desired = root.GetProperty("text").GetString()!;
                    if (!control.Node.Enabled || control.Node.Pattern != "text")
                        throw new RejectedRequest("This control cannot accept the requested interaction.");
                    bool explicitReplace = root.TryGetProperty("replace", out var repVal) && repVal.GetBoolean();
                    fileDialogEntry = desk.Worker.RunAsync(ct =>
                    {
                        if (target.Require() != control.Geometry)
                            throw new RejectedRequest("Window changed before validation. Observe again.");
                        return target.IsFileDialog(control.Geometry, control.Node);
                    }, token).GetAwaiter().GetResult();

                    if (fileDialogEntry)
                    {
                        if (desk.Workspace == null || !desk.Workspace.Writable)
                            throw new RejectedRequest("A writable authorized workspace is required to enter a file dialog path.");
                        if (desk.Sensitive(desired))
                            throw new RejectedRequest("Sensitive content is outside the text entry surface.");
                        desired = ResolveWorkspaceDialogPath(desk.Workspace, desired);
                        if (!DesktopTarget.OrdinaryText(desired) || desk.Sensitive(desired))
                            throw new RejectedRequest("Resolved file dialog path exceeds bounds or contains invalid characters.");
                        replaceText = true;
                        allowMultilineText = false;
                    }
                    else
                    {
                        replaceText = explicitReplace;
                        if (!replaceText && control.Node.State != "Empty")
                            throw new RejectedRequest("This control cannot accept the requested interaction.");
                        allowMultilineText = desk.Worker.RunAsync(ct =>
                            target.IsMultilineEdit(control.Geometry, control.Node, desk.Sensitive, ct), token).GetAwaiter().GetResult();
                        bool valid = allowMultilineText ? DesktopTarget.MultilineOrdinaryText(desired) : DesktopTarget.OrdinaryText(desired);
                        if (!valid || desk.Sensitive(desired))
                            throw new RejectedRequest("This control cannot accept the requested interaction.");
                    }
                }
                else if (schema.Name is "window.set_state" or "window.click")
                {
                    control = desk.Resolve(root.GetProperty("element").GetString()!);
                    desired = root.GetProperty("state").GetString()!;
                    if (schema.Name == "window.set_state" && control.Node.Pattern == "scroll" && !desk.capabilities.CanScroll)
                        throw new RejectedRequest("Scroll actions are disabled by Computer Use capabilities.", FailureKind.ScopeOrPermission);
                    if (!control.Node.Enabled || control.Node.Pattern.Length == 0 ||
                        (schema.Name == "window.click" && !control.Target.Identity.BuiltIn))
                        throw new RejectedRequest("This control cannot accept the requested interaction.");
                    if (schema.Name == "window.set_state" && control.Node.Pattern == "range")
                    {
                        if (!DesktopTarget.TryParseRangeInput(desired, out double rangeDesired))
                            throw new RejectedRequest("This range control requires a finite numeric state value.");
                        if (DesktopTarget.TryParseRangeState(control.Node.State, out _, out double minVal, out double maxVal) &&
                            (rangeDesired < minVal || rangeDesired > maxVal))
                            throw new RejectedRequest("Requested value is outside the control's range.");
                    }
                    else if (desired.Length is 0 or > 12 || desired.Any(c => !char.IsAsciiLetterOrDigit(c)))
                    {
                        throw new RejectedRequest("This control cannot accept the requested interaction.");
                    }
                    target = control.Target;
                }
                else
                {
                    target = desk.Targets.SingleOrDefault(w => w.Id == root.GetProperty("target").GetString()) ??
                        throw new RejectedRequest("Unknown target. List enrolled windows.");
                    if (target.IsDisposed) throw new RejectedRequest("Window access was revoked.");
                }

                if (target.Identity.Application=="Explorer" && schema.Name is not ("window.focus" or "window.observe"))
                    throw new RejectedRequest("File Explorer is available for inspection. Use the workspace tools for file changes.",FailureKind.ScopeOrPermission);
                if (control is { Geometry.ActivePopupHandle: not 0 } modal &&
                    !(schema.Name == "window.enter_text" && fileDialogEntry))
                {
                    if (schema.Name != "window.invoke" || !modal.Target.IsSaveButton(modal.Geometry, modal.Node))
                        throw new RejectedRequest("This dialog action has no verified workspace destination.", FailureKind.ScopeOrPermission);
                    desired = desk.ValidateSaveDestination(modal, token);
                }
                subject = target.Identity.Application;
                preview = $"{subject} · PID {target.Identity.Pid} · HWND 0x{target.Identity.Handle:X}\n";
                if (schema.Name == "window.observe")
                {
                    string? role = root.TryGetProperty("role",out var filter) ? filter.GetString() : null;
                    editorOnly = desk.IsTaskNotepad(target) && (role == null ||
                        role.Equals("Document", StringComparison.OrdinalIgnoreCase) ||
                        role.Equals("Edit", StringComparison.OrdinalIgnoreCase));
                    try { prepared = desk.Worker.RunAsync(ct => desk.Inspect(target, ct, role, editorOnly), token).GetAwaiter().GetResult(); }
                    catch (Exception e) when (e is not (RejectedRequest or OperationCanceledException))
                    {
                        var frame = new System.Diagnostics.StackTrace(e, true).GetFrames()
                            .FirstOrDefault(f => f.GetMethod()?.DeclaringType?.Assembly == typeof(DesktopTarget).Assembly);
                        var line = frame?.GetFileLineNumber() ?? 0;
                        throw new RejectedRequest($"Windows accessibility observation failed ({e.GetType().Name}, 0x{e.HResult:X8}, line {line}). Refresh the enrolled window.");
                    }
                    preview += $"Share these exact control labels, roles, states and references with {desk.Destination}?\n{prepared.Data}";
                }
                else
                {
                    if (schema.Name is "window.navigate_text" or "window.drag_select" or "window.click")
                        preview += "Bring this enrolled window forward if KYNOVELT or another enrolled window has focus. ";
                    if (schema.Name == "window.navigate_text") preview += "Focus this task's editor. ";
                    if (fileDialogEntry) preview += $"File dialog destination inside workspace: {desired}\n";
                    preview += control == null ? "Activate this window." : $"{Label(control)}\n{control.Node.State} → {desired}";
                }
            }
            return accepted = new(desk.Scope, subject, args, preview);
        }

        public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            if (accepted != details) throw new RejectedRequest("The reviewed window action changed.");
            accepted = null;
            if (desk.IsRevoked)
                return new(ExecutionStatus.Rejected, "Window access was revoked. Refresh and re-enroll a window.", Failure: FailureKind.ScopeOrPermission);
            if (!desk.IsToolAllowed(schema.Name))
                return new(ExecutionStatus.Rejected, $"'{schema.Name}' is disabled by Computer Use capabilities.", Failure: FailureKind.ScopeOrPermission);
            if (control is { Node.Pattern: "scroll" } && schema.Name == "window.set_state" && !desk.capabilities.CanScroll)
                return new(ExecutionStatus.Rejected, "Scroll actions are disabled by Computer Use capabilities.", Failure: FailureKind.ScopeOrPermission);
            var token = context.Cancellation;
            int attempted = 0;
            try
            {
                string? data = null;
                string outcome;
                if (schema.Name == "window.list")
                {
                    data = await desk.Worker.RunAsync(ct =>
                    {
                        if (desk.IsRevoked) return null;
                        return JsonSerializer.Serialize(desk.Targets.Where(w =>
                        {
                            ct.ThrowIfCancellationRequested();
                            try { w.Require(); return true; }
                            catch (RejectedRequest) { return false; }
                        }).Select(w => new
                        {
                            target = w.Id,
                            application = w.Identity.Application,
                            processName = w.Identity.ProcessName,
                            windowClass = w.Identity.WindowClass,
                            dpi = w.Identity.Dpi,
                            dialogActive = w.ActivePopupHandle != 0
                        }));
                    }, token);
                    if (data == null || desk.IsRevoked)
                        return new(ExecutionStatus.Rejected, "Window access was revoked. Refresh and re-enroll a window.", Failure: FailureKind.ScopeOrPermission);
                    outcome = data == "[]" && desk.AllowAutomaticTargets
                        ? "No target bound in this task yet. Use desktop_list_windows, then desktop_focus_window."
                        : "Listed the user's enrolled targets.";
                }
                else if (prepared is { } v)
                {
                    if (desk.IsRevoked || v.Target.IsDisposed)
                        return new(ExecutionStatus.Rejected, "Window access was revoked. Refresh and re-enroll a window.", Failure: FailureKind.ScopeOrPermission);
                    var now = await desk.Worker.RunAsync(ct => v.Target.Inspect(desk.Sensitive, ct), token);
                    if (now.Geometry != v.Sample.Geometry)
                        throw new RejectedRequest("The window geometry changed after the disclosure preview. Observe again.");
                    var changed = v.Controls.FirstOrDefault(r => !now.Nodes.Contains(r.Node));
                    if (changed != null)
                    {
                        var current = now.Nodes.FirstOrDefault(n => n.Runtime == changed.Node.Runtime);
                        string field = current == null ? "identity" :
                            current.Parent != changed.Node.Parent ? "parent" :
                            current.Bounds != changed.Node.Bounds ? "bounds" :
                            current.Label != changed.Node.Label ? "label" : "control metadata";
                        throw new RejectedRequest($"The window changed after the disclosure preview ({field}). Observe again.");
                    }
                    lock (desk.stateGate)
                    {
                        if (editorOnly) desk.editorOnlyReviews.Add(v.Target);
                        else desk.editorOnlyReviews.Remove(v.Target);
                        desk.reviewedControls[v.Target] = v.Controls.Select(r => (r.Node.Runtime, r.Node.Parent, r.Node.Role, r.Node.Label)).ToHashSet();
                        desk.CommitRefs(v.Target, v.Sample.Geometry, v.Controls, v.ObsId, v.Generation);
                    }
                    data = v.Data; outcome = $"Re-observed {v.Controls.Length} controls.";
                }
                else if (control is { } r)
                {
                    if (desk.IsRevoked || r.Target.IsDisposed)
                        return new(ExecutionStatus.Rejected, "Window access was revoked. Refresh and re-enroll a window.", Failure: FailureKind.ScopeOrPermission);
                    desk.Resolve(r.Token);
                    desk.Clear(r.Target);
                    void Before() => Interlocked.Exchange(ref attempted, 1);

                    if (schema.Name == "window.invoke" && desk.capabilities.CanClick &&
                        desk.FindForegroundSuccessor != null && r.Geometry.ActivePopupHandle == 0 &&
                        r.Target.IsChromeProfilePicker)
                    {
                        var (nextTarget, sample) = await desk.Worker.RunAsync(ct =>
                            desk.InvokeChromeProfile(r, Before, ct), token, TimeSpan.FromSeconds(8));
                        outcome = desk.ConfirmChromeProfile(nextTarget, r.Node.Label) ? "Chrome profile selection verified." : "Chrome opened the selected profile window.";
                        data = desk.CommitSampleWithObservedState(nextTarget, sample, outcome);
                    }
                    else if (schema.Name is "window.navigate_text" or "window.drag_select")
                    {
                        bool matched = await desk.Worker.RunAsync(ct =>
                        {
                            if (desk.IsRevoked) throw new RejectedRequest("Window access was revoked.");
                            if (r.Target.Require() != r.Geometry || !r.Target.Focus(desk.Targets, ct))
                                throw new RejectedRequest("Windows could not return focus to the reviewed target. Observe again.");
                            if (schema.Name == "window.navigate_text") r.Target.FocusTaskEditor(r.Geometry, r.Node, entered, desk.Sensitive, ct);
                            return schema.Name == "window.navigate_text"
                                ? r.Target.NavigateText(r.Geometry, r.Node, entered, desired, desk.Sensitive, Before, ct)
                                : r.Target.DragSelection(r.Geometry, r.Node, entered, start, end, desk.Sensitive, Before, ct);
                        }, token);
                        if (!matched) return new(ExecutionStatus.Unverified, "The expected control state was not observed.", Failure: FailureKind.Verification);
                        outcome = $"{r.Node.Role} {r.Node.Label} · {desired}";
                        data = JsonSerializer.Serialize(new { observedState = desired });
                    }
                    else
                    {
                        var (matched, postSample) = await desk.Worker.RunAsync(ct =>
                        {
                            if (desk.IsRevoked) throw new RejectedRequest("Window access was revoked.");
                            bool verifyNotepad = schema.Name == "window.enter_text" && !fileDialogEntry && desk.IsTaskNotepad(r.Target);
                            if (verifyNotepad) r.Target.Focus(desk.Targets, ct);
                            if (schema.Name == "window.click")
                            {
                                if (r.Target.Require() != r.Geometry || !r.Target.Focus(desk.Targets, ct))
                                    throw new RejectedRequest("Windows could not return focus to the reviewed target. Observe again.");
                            }
                            if (schema.Name == "window.invoke")
                            {
                                void BeforeInvoke()
                                {
                                    ct.ThrowIfCancellationRequested();
                                    if (desk.IsRevoked) throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
                                    if (r.Geometry.ActivePopupHandle != 0 && desk.RequireSaveDestination(r, ct) != desired)
                                        throw new RejectedRequest("The reviewed save destination changed.", FailureKind.ScopeOrPermission);
                                    Before();
                                }
                                var invokedSample = r.Target.Invoke(r.Geometry, r.Node, desk.Sensitive, BeforeInvoke, ct);
                                if (r.Geometry.ActivePopupHandle != 0)
                                {
                                    var wait = System.Diagnostics.Stopwatch.StartNew();
                                    while (!File.Exists(desired) && wait.ElapsedMilliseconds < 1600)
                                    {
                                        ct.ThrowIfCancellationRequested();
                                        if (desk.IsRevoked) throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
                                        ct.WaitHandle.WaitOne(60);
                                    }
                                    if (!File.Exists(desired) || ResolveWorkspaceDialogPath(desk.Workspace!, desired) != desired)
                                        throw new RejectedRequest("Windows has not created the reviewed file at its workspace destination.");
                                    invokedSample = r.Target.Inspect(desk.Sensitive, ct);
                                    if (invokedSample.Geometry.ActivePopupHandle != 0)
                                        return (false, (DesktopTarget.Sample?)null);
                                }
                                return (true, invokedSample);
                            }
                            bool ok = schema.Name switch
                            {
                                "window.enter_text" => r.Target.EnterText(r.Geometry, r.Node, desired, desk.Sensitive, Before, ct,
                                    replace: replaceText, allowMultiline: allowMultilineText),
                                "window.click" => r.Target.ClickToggle(r.Geometry, r.Node, desired, desk.Sensitive, Before, ct),
                                _ => r.Target.Change(r.Geometry, r.Node, desired, desk.Sensitive, Before, ct)
                            };
                            // A native toggle can acknowledge its new state before the resized client
                            // finishes painting. Let the animation settle before recording the next observation.
                            if (ok && r.Node.Pattern == "toggle" && r.Target.Identity.ProcessName.Equals("charmap", StringComparison.OrdinalIgnoreCase)
                                && ct.WaitHandle.WaitOne(240)) ct.ThrowIfCancellationRequested();
                            if (ok && verifyNotepad) ok = r.Target.VerifyUiaText(r.Node, desired, desk.Sensitive, ct);
                            if (!ok) return (false, (DesktopTarget.Sample?)null);
                            return (true, r.Target.Inspect(desk.Sensitive, ct));
                        }, token);
                        if (!matched || postSample == null)
                            return new(ExecutionStatus.Unverified, "The expected control state was not observed.", Failure: FailureKind.Verification);
                        if (schema.Name == "window.enter_text" && !fileDialogEntry && !allowMultilineText && DesktopTarget.OrdinaryText(desired))
                            desk.taskText[(r.Target, r.Node.Runtime, r.Node.Parent)] = desired;
                        if (fileDialogEntry && schema.Name == "window.enter_text")
                            lock (desk.stateGate) desk.dialogPaths[r.Target] = (r.Geometry, r.Node.Runtime, desired);
                        string observed = schema.Name == "window.enter_text" ? "Exact text independently matched" :
                            schema.Name == "window.invoke" ? "Invoked and observed" : desired;
                        outcome = desk.IsTaskNotepad(r.Target) && schema.Name == "window.enter_text"
                            ? observed : $"{r.Node.Role} {r.Node.Label} · {observed}";
                        data = desk.CommitSampleWithObservedState(r.Target, postSample, observed);
                    }
                }
                else
                {
                    if (desk.IsRevoked || target!.IsDisposed)
                        return new(ExecutionStatus.Rejected, "Window access was revoked. Refresh and re-enroll a window.", Failure: FailureKind.ScopeOrPermission);
                    if (!await desk.Worker.RunAsync(ct => target!.Focus(desk.Targets, ct), token))
                        return new(ExecutionStatus.Unverified, "Windows did not confirm foreground activation. Bring the target forward manually.", Failure: FailureKind.Verification);
                    outcome = "Confirmed foreground window identity.";
                }
                return new(ExecutionStatus.Verified, outcome, new UiEvidence(details.Target, "Windows window and state readback", target?.Identity.Pid ?? 0, schema.Name, outcome), ModelData: data);
            }
            catch (DesktopForegroundRequired blocked) when (Volatile.Read(ref attempted) == 0)
            {
                return await desk.ResolveForegroundHandoffAsync(blocked, context).ConfigureAwait(false);
            }
            catch (Exception e) when (IsWindowsFailure(e) || e is OperationCanceledException or DesktopForegroundRequired)
            {
                if (Volatile.Read(ref attempted) != 0) return new(ExecutionStatus.Unverified,
                    "Input may have reached the target. " + (e is RejectedRequest ? e.Message : "Inspect it before continuing."), Failure: FailureKind.Verification);
                if (e is OperationCanceledException) throw;
                if (desk.IsRevoked)
                    return new(ExecutionStatus.Rejected, "Window access was revoked. Refresh and re-enroll a window.", Failure: FailureKind.ScopeOrPermission);
                return new(ExecutionStatus.Rejected, e is RejectedRequest ? e.Message : "Windows observation is unavailable. Refresh the authorized target.", Failure: FailureKind.Validation);
            }
        }
    }
}
