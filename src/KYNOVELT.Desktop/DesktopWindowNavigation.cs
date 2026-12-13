using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class DesktopWindowNavigation(DesktopOperations? desktop, GraphicalWorker worker,
    ApplicationCatalog catalog, Func<string, bool> containsSecret, Task<ApplicationCatalog>? discovery = null,
    string userInstruction = "") : IApplicationWindowHandoff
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
    private IReadOnlyList<ApprovedApplicationEntry> CatalogEntries =>
        (discovery is { IsCompletedSuccessfully: true } ? discovery.Result : catalog).Entries;

    internal IToolRegistry Register(bool allowFocus) => new RegisteredTools(
        (allowFocus
            ? new[] { (ListSchema, Navigate(ListSchema)), (FocusSchema, Navigate(FocusSchema)), (SwitchSchema, Navigate(SwitchSchema)),
                (CloseAppSchema, Close(CloseAppSchema)), (CloseWindowSchema, Close(CloseWindowSchema)) }
            : [(ListSchema, Navigate(ListSchema))]));

    private Func<ITool> Navigate(ToolSchema schema) => () => new NavigationTool(this, schema);
    private Func<ITool> Close(ToolSchema schema) => () => new CloseWindowTool(this, schema);

    private DesktopOperations RequireDesktop() => desktop is { IsRevoked: false } active
        ? active : throw new RejectedRequest("Desktop actions require an active foreground desktop session.", FailureKind.ScopeOrPermission);

    public bool FullLaunchAccess => desktop is { AllowsRoutineFullAccess: true, IsRevoked: false, Capabilities.CanMutate: true };

    private string? requestedDirectory;
    public void UseProfilePicker() => requestedDirectory = null;
    public bool ElevationRequested => WindowsElevation.Requested(userInstruction);
    public bool ElevateApplication(ApprovedApplicationEntry app) => WindowsElevation.RequestedFor(userInstruction, app);
    public Uri? ChromeDestination(ApprovedApplicationEntry app)
    {
        if (app.Shortcut != null || !Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) ||
            Sensitive(userInstruction) || (ChromeProfiles.RequestedName(userInstruction) != null && ChromeProfileDirectory(app) == null))
            return null;
        return ChromeProfiles.Destination(userInstruction);
    }

    public string? ChromeProfileDirectory(ApprovedApplicationEntry app)
    {
        if (!FullLaunchAccess || desktop?.RequestedChromeProfile is not { } name ||
            !Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)) return null;
        return requestedDirectory ??= ChromeProfiles.Read(name, desktop.ChromeLocalState).Directory;
    }

    public void RequireLaunchAccess()
    {
        if (!RequireDesktop().Capabilities.CanMutate)
            throw new RejectedRequest("Launching an app requires Take Control.", FailureKind.ScopeOrPermission);
    }

    private IReadOnlyList<DesktopCandidate> Discover(CancellationToken token) =>
        DesktopTarget.DiscoverWindows(CatalogEntries, token);

    internal IReadOnlyList<DesktopCandidate> ListCaptureCandidates(CancellationToken token) => Discover(token);

    internal DesktopTarget BindCaptureCandidate(DesktopCandidate candidate, CancellationToken token) =>
        RequireDesktop().BindTarget(candidate, CatalogEntries, token);

    internal static bool MatchesApplication(ApprovedApplicationEntry app, DesktopCandidate candidate)
    {
        if (app.Kind != ApplicationKind.Packaged)
            return string.Equals(candidate.Image, app.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        if (candidate.AppUserModelId.Length != 0)
            return string.Equals(candidate.AppUserModelId, app.AppUserModelId, StringComparison.OrdinalIgnoreCase);
        return candidate.PackageFamily.Length != 0 &&
            string.Equals(candidate.PackageFamily, DesktopTarget.PackageFamilyFromAumid(app.AppUserModelId), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsLaunchWindow(ApprovedApplicationEntry app, DesktopCandidate candidate,
        int? activationPid, bool foreground, IReadOnlyList<DesktopCandidate> previous) =>
        MatchesApplication(app, candidate) &&
        (candidate.Pid == activationPid || foreground || !previous.Any(window => SameInstance(window, candidate)));

    internal DesktopTarget? TryFollowForeground(DesktopTarget source, CancellationToken token)
    {
        var active = RequireDesktop();
        if (!active.IsTaskTarget(source)) return null;
        var candidate = Discover(token).FirstOrDefault(window =>
            IsWindowSuccessor(source.Identity, window) && DesktopTarget.IsForegroundSurface(window));
        if (candidate == null) return null;

        try
        {
            var target = active.BindTarget(candidate, CatalogEntries, token);
            return target.SampleForeground() != null ? target : null;
        }
        catch (RejectedRequest) when (!active.IsRevoked)
        {
            // Discovery and binding can straddle a short-lived foreground window.
            return null;
        }
    }

    internal static bool IsSameProcessSuccessor(DesktopCandidate source, DesktopCandidate candidate) =>
        source.Handle != candidate.Handle && source.Pid == candidate.Pid && source.Started == candidate.Started &&
        string.Equals(source.Image, candidate.Image, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(source.AppUserModelId, candidate.AppUserModelId, StringComparison.OrdinalIgnoreCase);

    internal static bool IsWindowSuccessor(DesktopCandidate source, DesktopCandidate candidate) =>
        IsSameProcessSuccessor(source, candidate) ||
        (source.Handle != candidate.Handle && DesktopTarget.IsChromePicker(source.Image, source.Title) &&
            !DesktopTarget.IsChromePicker(candidate.Image, candidate.Title) &&
            string.Equals(source.Image, candidate.Image, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(source.WindowClass, candidate.WindowClass, StringComparison.Ordinal) &&
            string.Equals(source.AppUserModelId, candidate.AppUserModelId, StringComparison.OrdinalIgnoreCase));

    internal static DesktopTarget? WaitForForegroundSuccessor(DesktopTarget source,
        Func<DesktopTarget, CancellationToken, DesktopTarget?> find, CancellationToken token,
        TimeSpan timeout, bool whileSourceIsForeground = false)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!source.MightBeForeground())
            {
                var successor = find(source, token);
                if (successor != null) return successor;
            }
            else if (!whileSourceIsForeground || !source.IsChromeProfilePicker)
                return null;
            TimeSpan remaining = timeout - watch.Elapsed;
            if (remaining <= TimeSpan.Zero) return null;
            var poll = TimeSpan.FromMilliseconds(75);
            token.WaitHandle.WaitOne(remaining < poll ? remaining : poll);
        }
    }

    internal static bool SameInstance(DesktopCandidate first, DesktopCandidate second) =>
        first.Handle == second.Handle && first.Pid == second.Pid && first.Started == second.Started &&
        first.Image == second.Image && first.WindowClass == second.WindowClass && first.AppUserModelId == second.AppUserModelId &&
        first.HostPid == second.HostPid && first.ContentHandle == second.ContentHandle && first.PackageFamily == second.PackageFamily;

    public async Task<ToolResult> LaunchAsync(ActionDetails details, ApprovedApplicationEntry app,
        Func<CancellationToken, Task<ApplicationActivation>> activate, CancellationToken cancellation)
    {
        ApplicationActivation? activation = null;
        try
        {
            RequireLaunchAccess();
            var active = RequireDesktop();
            bool elevated = ElevateApplication(app);
            if (TerminalTool.LaunchOnlyShell(app) || (elevated && !WindowsElevation.IsAdministrator))
                return await VerifyLaunchOnlyAsync(details, app, activate, elevated, cancellation).ConfigureAwait(false);
            bool standardChrome = ExplorerLaunch.Required(app, elevated, WindowsElevation.IsAdministrator);
            bool MatchesPrivilege(DesktopCandidate candidate) => elevated
                ? DesktopTarget.WindowIntegrity(candidate.Handle) == 0x3000
                : !standardChrome || DesktopTarget.WindowIntegrity(candidate.Handle) is >= 0 and <= 0x2000;
            var before = await worker.RunAsync(ct =>
            {
                var windows = Discover(ct).Where(candidate => MatchesApplication(app, candidate) && MatchesPrivilege(candidate)).ToArray();
                foreach (var candidate in windows.Where(w => DesktopTarget.IsForegroundSurface(w)))
                {
                    var target = active.BindTarget(candidate, [app with { ApprovedByUser = true }], ct);
                    if (target.SampleForeground() != null) return (Windows: windows, Target: target);
                }
                return (Windows: windows, Target: (DesktopTarget?)null);
            }, cancellation).ConfigureAwait(false);
            bool directProfile = requestedDirectory != null &&
                Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase);
            if (app.Shortcut == null && app.ChromeDestination == null && !directProfile && before.Target is { } existing &&
                (desktop?.RequestedChromeProfile == null || existing.IsChromeProfilePicker ||
                    !Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)))
                return Report("AlreadyRunningFocused", existing);

            cancellation.ThrowIfCancellationRequested();
            RequireDesktop();
            activation = app.Kind == ApplicationKind.Packaged
                ? await worker.RunAsync(ct => activate(ct).GetAwaiter().GetResult(), cancellation).ConfigureAwait(false)
                : await activate(cancellation).ConfigureAwait(false);
            if (activation.Error != null) return Report("Failed", reason: activation.Error);

            using var readiness = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            readiness.CancelAfter(TimeSpan.FromSeconds(9));
            var focusWait = Stopwatch.StartNew();
            try
            {
                while (true)
                {
                    var found = await worker.RunAsync(ct =>
                    {
                        RequireDesktop();
                        var candidates = Discover(ct)
                            .Select(w => (Window: w, Foreground: DesktopTarget.IsForegroundSurface(w)))
                            .Where(w => IsLaunchWindow(app, w.Window, activation.ProcessId, w.Foreground, before.Windows) &&
                                MatchesPrivilege(w.Window))
                            .OrderByDescending(w => !directProfile && DesktopTarget.IsChromePicker(w.Window.Image, w.Window.Title))
                            .ThenByDescending(w => w.Foreground)
                            .ThenByDescending(w => w.Window.Pid == activation.ProcessId);
                        foreach (var candidate in candidates)
                        {
                            try
                            {
                                var target = active.BindTarget(candidate.Window, [app with { ApprovedByUser = true }], ct);
                                if (DesktopTarget.ElevatedForeground()) return (Target: target, Focused: false);
                                try { target.Focus(active.Targets, ct, authorizedLaunch: active.AllowsRoutineFullAccess); }
                                catch (DesktopForegroundRequired) { }
                                return (Target: target, Focused: target.SampleForeground() != null);
                            }
                            catch (RejectedRequest) when (!active.IsRevoked)
                            {
                                // The candidate may be a splash window or may have changed during enrollment.
                            }
                        }
                        return (Target: (DesktopTarget?)null, Focused: false);
                    }, readiness.Token).ConfigureAwait(false);
                    if (!found.Focused && DesktopTarget.ElevatedForeground())
                    {
                        if (found.Target != null) return Report("LaunchedBackground", found.Target, ElevatedBlock);
                        // Reused Chrome processes may open only a tab. Do not claim that
                        // an old background HWND proves navigation or launch Chrome again.
                        if (before.Windows.Length > 0 && focusWait.ElapsedMilliseconds >= 750)
                            return Report("Failed", reason: ElevatedBlock);
                    }
                    if (found.Target != null && (found.Focused || !active.AllowsRoutineFullAccess ||
                        !DesktopCoordinateInput.IsSupportedBrowser(found.Target) || focusWait.ElapsedMilliseconds >= 1800))
                        return Report(found.Focused ? "LaunchedAndFocused" : "LaunchedBackground", found.Target,
                            found.Focused ? null : "A visible window was verified. Use desktop_focus_window if input requires foreground focus.");
                    await Task.Delay(150, readiness.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && readiness.IsCancellationRequested)
            {
                return Report("Failed", reason: "No eligible visible top-level window matched the reviewed application within the verification timeout.");
            }
        }
        catch (Exception ex) when (ex is RejectedRequest or Win32Exception or COMException or IOException or
            UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            string modelReason = ex switch
            {
                Win32Exception win32 => $"Windows rejected the operation (Win32 error {win32.NativeErrorCode}).",
                COMException when app.Kind == ApplicationKind.Desktop => "Explorer could not open Chrome at standard privilege. Start KYNOVELT normally and retry.",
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
            if (target != null) RequireDesktop().RecordOpened(target);
            var identity = target?.Identity;
            string? title = identity?.Title is { } t && !Sensitive(t) ? t : null;
            int? pid = identity?.Pid ?? activation?.ProcessId;
            long? hwnd = identity?.Handle.ToInt64();
            string? displayName = Sensitive(app.DisplayName) ? null : app.DisplayName;
            var evidence = new ApplicationLaunchEvidence(details.Target, app.Id, outcome, pid,
                activation?.TrackedId, title, activation?.InJobObject == true && pid == activation.ProcessId, hwnd, reason, displayName);
            string data = JsonSerializer.Serialize(new { outcome, appId = app.Id, application = displayName, processId = pid, windowHandle = hwnd,
                target = target?.Id, reason = modelReason ?? reason,
                navigationRequested = activation != null && app.ChromeDestination != null,
                chromeProfileVerified = target != null && RequireDesktop().ConfirmChromeProfile(target) });
            return new(target != null ? ExecutionStatus.Verified : ExecutionStatus.Unverified,
                reason == null ? outcome : $"{outcome}. {reason}", evidence,
                target != null ? FailureKind.None :
                    reason == ElevatedBlock ? FailureKind.DesktopElevationMismatch : FailureKind.Verification, ModelData: data)
            {
                RefreshMonitor = target != null && target.Identity.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) &&
                    (userInstruction.Contains("profile", StringComparison.OrdinalIgnoreCase) ||
                     userInstruction.Contains("account", StringComparison.OrdinalIgnoreCase))
            };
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
            if (schema == SwitchSchema)
            {
                string name = ReadWindowName(root);
                candidate = owner.ReadWindowsAsync(token => owner.ResolveWindows(name, allAppWindows: false, token).Single(), default)
                    .GetAwaiter().GetResult();
            }
            else if (schema != FocusSchema || root.EnumerateObject().Count() != 1 ||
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
            catch (DesktopForegroundRequired blocked)
            {
                var active = owner.RequireDesktop();
                var handoff = await active.ResolveForegroundHandoffAsync(blocked, context).ConfigureAwait(false);
                if (handoff.Failure != FailureKind.DesktopFocusChanged) return handoff;
                return await owner.RunAsync(_ => VerifiedFocus(blocked.Target), context.Cancellation).ConfigureAwait(false);
            }

            ToolResult VerifiedFocus(DesktopTarget target) =>
                target.SampleForeground() == null
                    ? new(ExecutionStatus.Rejected, "Foreground changed again. List windows and re-observe.", Failure: FailureKind.DesktopFocusChanged)
                    : new(ExecutionStatus.Verified, "Verified the focused window.",
                        new UiEvidence(details.Target, "Independent foreground HWND check", target.Identity.Pid, schema.Name, "Foreground verified"),
                        ModelData: JsonSerializer.Serialize(new { target = target.Id, application = target.Identity.Application }));

            Task<ToolResult> workerResult(CancellationToken ct) => owner.RunAsync(token =>
            {
                var active = owner.RequireDesktop();
                var windows = owner.Discover(token);
                if (schema == ListSchema)
                {
                    owner.listed.Clear();
                    var matching = windows.Where(c => !owner.Sensitive(c.Application) &&
                        (query == null || c.Application.Contains(query, StringComparison.OrdinalIgnoreCase)))
                        .OrderByDescending(DesktopTarget.IsForegroundSurface).ToArray();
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
                if (!owner.SafeWindow(current) || (!active.AllowsRoutineFullAccess || schema != SwitchSchema) &&
                    !string.Equals(current.Title, candidate!.Title, StringComparison.Ordinal))
                    throw new RejectedRequest("The reviewed window title changed. List windows again.");
                var target = active.BindTarget(current, owner.CatalogEntries, token);
                // Authorizing a switch to the reviewed destination does not authorize observing the
                // source window. A temporary binding only checks that the foreground origin is eligible.
                var foreground = windows.FirstOrDefault(DesktopTarget.IsForegroundSurface);
                using var origin = foreground == null || active.Targets.Any(w => w.MightBeForeground()) ? null :
                    DesktopTarget.Enroll(foreground, owner.CatalogEntries);
                var focusSources = origin == null ? active.Targets : [.. active.Targets, origin];
                if (active.IsRevoked) throw new RejectedRequest("Desktop access was revoked.");
                if (DesktopTarget.ElevatedForeground()) return FocusBlocked();
                target.Focus(focusSources, token);
                return VerifiedFocus(target);
            }, ct);
        }
    }

    private Task<ToolResult> RunAsync(Func<CancellationToken, ToolResult> action, CancellationToken token, TimeSpan? timeout = null) =>
        worker.RunAsync(action, token, timeout);
    private Task<T> ReadWindowsAsync<T>(Func<CancellationToken, T> action, CancellationToken token) => worker.RunAsync(action, token);
}
