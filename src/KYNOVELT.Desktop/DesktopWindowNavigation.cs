using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed class DesktopWindowNavigation(DesktopOperations? desktop, GraphicalWorker worker,
    ApplicationCatalog catalog, Func<string, bool> containsSecret) : IApplicationWindowHandoff
{
    private static readonly ToolSchema ListSchema = new("desktop.list_windows", "desktop_list_windows",
        "List eligible visible Windows apps and their task-local aliases. Filter by app name or use nextOffset to page, then call desktop_focus_window.",
        """{"type":"object","properties":{"query":{"type":"string","maxLength":90},"offset":{"type":"integer","minimum":0}},"additionalProperties":false}""",
        AllowRepeatedExecution: true, FeedbackBytes: 4096);
    private static readonly ToolSchema FocusSchema = new("desktop.focus_window", "desktop_focus_window",
        "Focus a window from desktop_list_windows and return its target for window_observe.",
        """{"type":"object","properties":{"window":{"type":"string"}},"required":["window"],"additionalProperties":false}""",
        AllowRepeatedExecution: true);
    private readonly Dictionary<string, DesktopCandidate> listed = new(StringComparer.Ordinal);
    private IReadOnlyList<ApprovedApplicationEntry> CatalogEntries => catalog.Entries;

    internal IToolRegistry Register(bool allowFocus) => new RegisteredTools(
        (allowFocus ? new[] { ListSchema, FocusSchema } : [ListSchema])
        .Select(s => (s, (Func<ITool>)(() => new NavigationTool(this, s)))).ToArray());

    private DesktopOperations RequireDesktop() => desktop is { IsRevoked: false } active
        ? active : throw new RejectedRequest("Desktop actions require an active foreground desktop session.", FailureKind.ScopeOrPermission);

    public void RequireLaunchAccess()
    {
        if (!RequireDesktop().Capabilities.CanMutate)
            throw new RejectedRequest("Launching an app requires Take Control.", FailureKind.ScopeOrPermission);
    }

    private IReadOnlyList<DesktopCandidate> Discover(CancellationToken token) =>
        DesktopTarget.DiscoverWindows(catalog.Entries, token);

    internal static bool MatchesApplication(ApprovedApplicationEntry app, DesktopCandidate candidate) =>
        app.Kind == ApplicationKind.Packaged
            ? string.Equals(candidate.AppUserModelId, app.AppUserModelId, StringComparison.OrdinalIgnoreCase) &&
                candidate.AppUserModelId.Length != 0
            : string.Equals(candidate.Image, app.ExecutablePath, StringComparison.OrdinalIgnoreCase);

    internal DesktopTarget? TryFollowForeground(DesktopTarget source, CancellationToken token)
    {
        var active = RequireDesktop();
        if (!active.IsTaskTarget(source)) return null;
        var candidate = Discover(token).FirstOrDefault(window =>
            IsSameProcessSuccessor(source.Identity, window) && DesktopTarget.IsForegroundSurface(window));
        if (candidate == null) return null;

        var target = active.BindTarget(candidate, CatalogEntries, token);
        return target.SampleForeground() != null ? target : null;
    }

    internal static bool IsSameProcessSuccessor(DesktopCandidate source, DesktopCandidate candidate) =>
        source.Handle != candidate.Handle && source.Pid == candidate.Pid && source.Started == candidate.Started &&
        string.Equals(source.Image, candidate.Image, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(source.AppUserModelId, candidate.AppUserModelId, StringComparison.OrdinalIgnoreCase);

    internal static bool SameInstance(DesktopCandidate first, DesktopCandidate second) =>
        first.Handle == second.Handle && first.Pid == second.Pid && first.Started == second.Started &&
        first.Image == second.Image && first.WindowClass == second.WindowClass && first.AppUserModelId == second.AppUserModelId &&
        first.HostPid == second.HostPid && first.ContentHandle == second.ContentHandle;

    public async Task<ToolResult> LaunchAsync(ActionDetails details, ApprovedApplicationEntry app,
        Func<CancellationToken, Task<ApplicationActivation>> activate, CancellationToken cancellation)
    {
        ApplicationActivation? activation = null;
        try
        {
            RequireLaunchAccess();
            var active = RequireDesktop();
            var before = await worker.RunAsync(ct =>
            {
                var windows = Discover(ct).Where(candidate => MatchesApplication(app, candidate)).ToArray();
                foreach (var candidate in windows.Where(w => DesktopTarget.IsForegroundSurface(w)))
                {
                    var target = active.BindTarget(candidate, [app with { ApprovedByUser = true }], ct);
                    if (target.SampleForeground() != null) return (Windows: windows, Target: target);
                }
                return (Windows: windows, Target: (DesktopTarget?)null);
            }, cancellation).ConfigureAwait(false);
            if (before.Target is { } existing)
                return Report("AlreadyRunningFocused", existing);

            cancellation.ThrowIfCancellationRequested();
            RequireDesktop();
            activation = app.Kind == ApplicationKind.Packaged
                ? await worker.RunAsync(ct => activate(ct).GetAwaiter().GetResult(), cancellation).ConfigureAwait(false)
                : await activate(cancellation).ConfigureAwait(false);
            if (activation.Error != null) return Report("Failed", reason: activation.Error);

            var found = await worker.RunAsync(ct =>
            {
                var timer = Stopwatch.StartNew();
                do
                {
                    RequireDesktop();
                    ct.ThrowIfCancellationRequested();
                    var candidate = Discover(ct).Where(w => MatchesApplication(app, w) &&
                            (w.Pid == activation.ProcessId ||
                             w.Application == "Explorer" && !before.Windows.Any(b => SameInstance(b, w))))
                        .OrderByDescending(DesktopTarget.IsForegroundSurface)
                        .ThenByDescending(w => w.Pid == activation.ProcessId)
                        .FirstOrDefault();
                    if (candidate != null)
                    {
                        var target = active.BindTarget(candidate, [app with { ApprovedByUser = true }], ct);
                        try { target.Focus(active.Targets, ct); }
                        catch (DesktopForegroundRequired) { }
                        return (Target: target, Focused: target.SampleForeground() != null);
                    }
                    ct.WaitHandle.WaitOne(100);
                } while (timer.Elapsed < TimeSpan.FromSeconds(3));
                return (Target: (DesktopTarget?)null, Focused: false);
            }, cancellation).ConfigureAwait(false);
            return found.Target == null
                ? Report("Failed", reason: "No eligible visible top-level window matched the reviewed application within the verification timeout.")
                : Report(found.Focused ? "LaunchedAndFocused" : "LaunchedBackground", found.Target,
                    found.Focused ? null : "A visible window was verified. Windows did not grant foreground focus.");
        }
        catch (Exception ex) when (ex is RejectedRequest or Win32Exception or COMException or IOException or
            UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            string modelReason = ex switch
            {
                Win32Exception win32 => $"Windows rejected the operation (Win32 error {win32.NativeErrorCode}).",
                COMException => $"Windows rejected package activation (HRESULT 0x{ex.HResult:X8}).",
                TimeoutException => "Windows did not complete the operation before the timeout.",
                RejectedRequest => "The reviewed application or its window no longer meets desktop eligibility checks.",
                _ => $"Windows launch or verification failed (HRESULT 0x{ex.HResult:X8})."
            };
            return Report("Failed", reason: ex is RejectedRequest or Win32Exception ? ex.Message : modelReason,
                modelReason: modelReason);
        }

        ToolResult Report(string outcome, DesktopTarget? target = null, string? reason = null, string? modelReason = null)
        {
            var identity = target?.Identity;
            string? title = identity?.Title is { } t && !Sensitive(t) ? t : null;
            int? pid = identity?.Pid ?? activation?.ProcessId;
            long? hwnd = identity?.Handle.ToInt64();
            var evidence = new ApplicationLaunchEvidence(details.Target, app.Id, outcome, pid,
                activation?.TrackedId, title, activation?.InJobObject == true && pid == activation.ProcessId, hwnd, reason);
            string data = JsonSerializer.Serialize(new { outcome, appId = app.Id, processId = pid, windowHandle = hwnd,
                target = target?.Id, reason = modelReason ?? reason });
            return new(target != null ? ExecutionStatus.Verified : ExecutionStatus.Unverified,
                reason == null ? outcome : $"{outcome}. {reason}", evidence,
                target != null ? FailureKind.None : FailureKind.Verification, ModelData: data);
        }
    }

    private bool Sensitive(string value) => containsSecret(value) || EntryContent.LooksSecret(value);

    private sealed class NavigationTool(DesktopWindowNavigation owner, ToolSchema schema) : ITool
    {
        private ActionDetails? accepted;
        private DesktopCandidate? candidate;
        private string? query;
        private int offset;
        public ToolSchema Schema => schema;
        public Risk Risk => Risk.Routine;
        public ActionDetails Validate(string arguments)
        {
            var active = owner.RequireDesktop();
            if (arguments.Length > 512) throw new RejectedRequest("Window arguments exceed their limit.");
            using var document = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new RejectedRequest("Invalid window arguments.");
            if (schema == ListSchema)
            {
                query = null;
                offset = 0;
                var names = new HashSet<string>();
                foreach (var property in root.EnumerateObject())
                {
                    if (!names.Add(property.Name)) throw new RejectedRequest("Duplicate window list argument.");
                    if (property.Name == "query" && property.Value.ValueKind == JsonValueKind.String &&
                        property.Value.GetString() is { Length: <= 90 } search && !search.Any(char.IsControl))
                        query = search.Trim();
                    else if (property.Name != "offset" || property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out offset) || offset < 0)
                        throw new RejectedRequest("Use an app name filter and a non-negative window list offset.");
                }
                return accepted = new(active.Scope, "Open Windows applications", arguments,
                    "Share the app names and task aliases of eligible visible windows. Window titles and content stay local.");
            }
            if (schema != FocusSchema || root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty("window", out var alias) || alias.ValueKind != JsonValueKind.String ||
                !owner.listed.TryGetValue(alias.GetString()!, out candidate))
                throw new RejectedRequest("Use a window alias from the most recent desktop window list.");
            return accepted = new(active.Scope, candidate.Application, arguments,
                $"Focus {candidate.Application}\n{candidate.Title}\nPID {candidate.Pid} · HWND 0x{candidate.Handle:X}");
        }

        public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            if (accepted != details) throw new RejectedRequest("Desktop window action changed after review.");
            accepted = null;
            try
            {
                return await workerResult(context.Cancellation).ConfigureAwait(false);
            }
            catch (DesktopForegroundRequired)
            {
                return new(ExecutionStatus.Unverified, "Windows did not confirm foreground focus.", Failure: FailureKind.Verification);
            }

            Task<ToolResult> workerResult(CancellationToken ct) => owner.RunAsync(token =>
            {
                var active = owner.RequireDesktop();
                var windows = owner.Discover(token);
                if (schema == ListSchema)
                {
                    owner.listed.Clear();
                    var matching = windows.Where(c => !owner.Sensitive(c.Application) &&
                        (query == null || c.Application.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
                    var items = matching.Skip(offset).Take(20).Select(c =>
                    {
                        string alias = Guid.NewGuid().ToString("N")[..16];
                        owner.listed.Add(alias, c);
                        return new { window = alias, application = c.Application, focused = DesktopTarget.IsForegroundSurface(c) };
                    }).ToArray();
                    return new(ExecutionStatus.Verified, $"Listed {items.Length} open Windows applications.",
                        new UiEvidence(details.Target, "OS window enumeration", Environment.ProcessId, schema.Name, "Eligible windows observed"),
                        ModelData: JsonSerializer.Serialize(new { windows = items,
                            nextOffset = (long)offset + items.Length < matching.Length ? offset + items.Length : (int?)null }));
                }

                var current = windows.FirstOrDefault(w => SameInstance(candidate!, w)) ??
                    throw new RejectedRequest("The reviewed window changed or closed. List windows again.");
                if (!string.Equals(current.Title, candidate!.Title, StringComparison.Ordinal))
                    throw new RejectedRequest("The reviewed window title changed. List windows again.");
                var target = active.BindTarget(current, owner.CatalogEntries, token);
                // Authorizing a switch to the reviewed destination does not authorize observing the
                // source window. A temporary binding only checks that the foreground origin is eligible.
                var foreground = windows.FirstOrDefault(DesktopTarget.IsForegroundSurface);
                using var origin = foreground == null || active.Targets.Any(w => w.MightBeForeground()) ? null :
                    DesktopTarget.Enroll(foreground, owner.CatalogEntries);
                var focusSources = origin == null ? active.Targets : [.. active.Targets, origin];
                if (active.IsRevoked) throw new RejectedRequest("Desktop access was revoked.");
                target.Focus(focusSources, token);
                if (target.SampleForeground() == null)
                    return new(ExecutionStatus.Unverified, "Windows did not confirm foreground focus.", Failure: FailureKind.Verification);
                return new(ExecutionStatus.Verified, "Verified the focused window.",
                    new UiEvidence(details.Target, "Independent foreground HWND check", current.Pid, schema.Name, "Foreground verified"),
                    ModelData: JsonSerializer.Serialize(new { target = target.Id, application = current.Application }));
            }, ct);
        }
    }

    private Task<ToolResult> RunAsync(Func<CancellationToken, ToolResult> action, CancellationToken token) => worker.RunAsync(action, token);
}
