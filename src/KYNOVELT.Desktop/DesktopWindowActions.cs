using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Runtime.InteropServices;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class DesktopWindowNavigation
{
    private const string WindowNameParameters =
        """{"type":"object","properties":{"nameOrHandle":{"type":"string","maxLength":90}},"required":["nameOrHandle"],"additionalProperties":false}""";

    private static readonly ToolSchema SwitchSchema = new("desktop.switch_window", "desktop_switch_window",
        "Focus an eligible window by app name, listed alias, task target, or exact HWND. Use a listed alias if multiple windows match.",
        WindowNameParameters, AllowRepeatedExecution: true);
    private static readonly ToolSchema CloseWindowSchema = new("desktop.close_window", "desktop_close_window",
        "Request a normal close of one eligible window. Accepts a name, listed alias, task target, or exact HWND.",
        WindowNameParameters);
    private static readonly ToolSchema CloseAppSchema = new("desktop.close_app", "desktop_close_app",
        "Request a normal close of the visible eligible windows of one app by name, listed alias, task target, or exact HWND. " +
        "Window closure is verified independently. If an app needs to save or confirm, report it and wait for the user.",
        WindowNameParameters);

    private static string ReadWindowName(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
            !root.TryGetProperty("nameOrHandle", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() is not { Length: > 0 and <= 90 } value || value.Any(char.IsControl) || value.Trim().Length == 0)
            throw new RejectedRequest("Provide one application name or exact window reference.");
        return value.Trim();
    }

    private bool SafeWindow(DesktopCandidate window) =>
        !Sensitive(window.Application) && !Sensitive(window.Title) &&
        !InteractiveActionSafety.IsProtectedSurface(window.Application) && !InteractiveActionSafety.IsProtectedSurface(window.Title);

    private static string AppIdentity(DesktopCandidate window) =>
        window.AppUserModelId.Length == 0 ? window.Image : window.AppUserModelId;

    private DesktopCandidate[] ResolveWindows(string name, bool allAppWindows, CancellationToken token)
    {
        if (Sensitive(name)) throw new RejectedRequest("The window reference contains protected information.");
        var active = RequireDesktop();
        var windows = Discover(token).Where(SafeWindow).ToArray();
        DesktopCandidate[] matches;
        if (listed.TryGetValue(name, out var listedWindow))
            matches = windows.Where(window => SameInstance(window, listedWindow)).ToArray();
        else if (active.Targets.FirstOrDefault(target => target.Id == name && !target.IsDisposed) is { } bound)
            matches = windows.Where(window => SameInstance(window, bound.Identity)).ToArray();
        else if (TryParseWindowHandle(name, out long handle))
            matches = windows.Where(window => window.Handle.ToInt64() == handle).ToArray();
        else
        {
            string query = NormalizeWindowName(name);
            if (query.Length < 3) throw new RejectedRequest("Use a full application name or exact window reference.");
            int best = 0;
            var ranked = new List<DesktopCandidate>();
            foreach (var window in windows)
            {
                var names = MatchingNames(window).ToArray();
                int score = names.Any(text => text == query) ? 3 :
                    names.Any(text => text.Contains(query, StringComparison.Ordinal)) ? 2 :
                    !allAppWindows && NormalizeWindowName(window.Title).Contains(query, StringComparison.Ordinal) ? 1 : 0;
                if (score == 0 || score < best) continue;
                if (score > best) ranked.Clear();
                best = score;
                ranked.Add(window);
            }
            matches = ranked.ToArray();
        }
        if (matches.Length == 0) throw new RejectedRequest("No eligible open window matched that app or reference.");
        if (matches.Select(AppIdentity).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any() ||
            !allAppWindows && matches.Length != 1)
            throw new RejectedRequest("More than one window matched. List windows and use an exact alias.");
        if (allAppWindows)
        {
            var app = AppIdentity(matches[0]);
            matches = windows.Where(window => AppIdentity(window).Equals(app, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        if (matches.Length > 12) throw new RejectedRequest("Use individual window aliases for an app with more than twelve open windows.");
        return matches;
    }

    private IEnumerable<string> MatchingNames(DesktopCandidate window)
    {
        yield return NormalizeWindowName(window.Application);
        yield return NormalizeWindowName(window.ProcessName);
        if (window.ProcessName.Equals("Code", StringComparison.OrdinalIgnoreCase))
        {
            yield return "vscode";
            yield return "visualstudiocode";
        }
        var app = CatalogEntries.FirstOrDefault(entry => MatchesApplication(entry, window));
        if (app != null) yield return NormalizeWindowName(app.DisplayName);
    }

    private static string NormalizeWindowName(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static bool TryParseWindowHandle(string name, out long handle) => name.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? long.TryParse(name.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out handle)
        : long.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out handle);

    internal static bool ExplicitEditorExit(string instruction, string name)
    {
        string editor = NormalizeWindowName(name) switch
        {
            "code" or "codeexe" or "vscode" or "visualstudiocode" => @"(?:vs\s*code|visual studio code|code\.exe)",
            "antigravity" => "antigravity",
            _ => ""
        };
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        return editor.Length != 0 && !Regex.IsMatch(instruction, @"\b(?:not|never|don['’]?t|except|without|avoid)\b", flags) &&
            Regex.IsMatch(instruction, @"\b(?:close|exit|quit)\s+(?:all\s+)?" + editor +
                @"(?:\s+(?:app|windows))?(?=\s*(?:$|[.,;!?]|\band\b|\bthen\b))", flags);
    }

    private sealed class CloseWindowTool(DesktopWindowNavigation owner, ToolSchema schema) : ITool
    {
        private ActionDetails? accepted;
        private DesktopCandidate[] reviewed = [];
        private bool exitEditor;
        private Risk risk = Risk.HighImpact;
        public ToolSchema Schema => schema;
        public Risk Risk => risk;
        public ActionDetails Validate(string arguments) => Validate(arguments, CancellationToken.None);

        public ActionDetails Validate(string arguments, CancellationToken token)
        {
            accepted = null;
            risk = Risk.HighImpact;
            var active = owner.RequireDesktop();
            if (arguments.Length > 512) throw new RejectedRequest("Window arguments exceed their limit.");
            using var json = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            string name = ReadWindowName(json.RootElement);
            exitEditor = active.AllowsRoutineFullAccess && ExplicitEditorExit(owner.UserInstruction, name);
            reviewed = owner.ReadWindowsAsync(ct => owner.ResolveWindows(name, schema == CloseAppSchema || exitEditor, ct), token).GetAwaiter().GetResult();
            if (active.AllowsRoutineFullAccess && owner.ReadWindowsAsync(ct => reviewed.All(item =>
                {
                    var target = active.BindTarget(item, owner.CatalogEntries, ct);
                    return owner.SafeWindow(item) && target.IsOrdinarySurface(target.Require());
                }), token).GetAwaiter().GetResult())
                risk = Risk.Sensitive;
            string target = reviewed[0].Application;
            string preview = $"Close {target} normally. Windows may ask to save unsaved work.\n" +
                string.Join("\n", reviewed.Select(window => $"{window.Title} · PID {window.Pid} · HWND 0x{window.Handle:X}"));
            string payload = JsonSerializer.Serialize(reviewed.Select(window => new
                { hwnd = window.Handle.ToInt64(), window.Pid, window.Started, window.Image, window.AppUserModelId, window.Title }));
            return accepted = new(active.Scope, target, payload, preview);
        }

        public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            if (details != accepted) throw new RejectedRequest("The reviewed window close changed.");
            accepted = null;
            return owner.RunAsync(token => CloseReviewed(details, token), context.Cancellation,
                exitEditor ? TimeSpan.FromSeconds(8) : null);
        }

        private ToolResult CloseReviewed(ActionDetails details, CancellationToken token)
        {
            var active = owner.RequireDesktop();
            var current = owner.Discover(token);
            var targets = new List<(DesktopTarget Target, DesktopTarget.Geometry Geometry)>();
            foreach (var item in reviewed)
            {
                var match = current.FirstOrDefault(window => SameInstance(item, window) && item.Title == window.Title);
                if (match == null || !owner.SafeWindow(match))
                    return new(ExecutionStatus.Rejected, "The reviewed window changed before close. Find the window again.", Failure: FailureKind.DesktopFocusChanged);
                var target = active.BindTarget(match, owner.CatalogEntries, token);
                var geometry = target.Require();
                if (!target.IsOrdinarySurface(geometry))
                    return new(ExecutionStatus.Rejected, "This window requires attention before it can close.", Failure: FailureKind.ScopeOrPermission);
                targets.Add((target, geometry));
            }

            using var tree = exitEditor ? EditorProcessTree.Capture(reviewed) : null;
            var submitted = new List<DesktopCandidate>();
            foreach (var (target, geometry) in targets)
            {
                token.ThrowIfCancellationRequested();
                if (active.IsRevoked) break;
                try
                {
                    if (target.Require() != geometry || !target.IsOrdinarySurface(geometry)) continue;
                    if (PostMessageW(target.Identity.Handle, 0x0010, 0, 0) || // WM_CLOSE
                        exitEditor && RequestMainWindowClose(target))
                        submitted.Add(target.Identity);
                }
                catch (RejectedRequest) { /* Another window may already have exited with its parent. */ }
            }
            var wait = Stopwatch.StartNew();
            int closed;
            var checkedDialogs = new HashSet<nint>();
            var browserTargets = active.AllowsRoutineFullAccess
                ? targets.Select(t => t.Target).Where(t => submitted.Contains(t.Identity))
                    .Where(t => ExplicitBrowserClose(owner.UserInstruction, t.Identity.ProcessName)).ToArray()
                : [];
            bool retried = false;
            do
            {
                token.ThrowIfCancellationRequested();
                closed = reviewed.Count(window => !IsWindow(window.Handle));
                bool exited = tree == null || targets.All(item => item.Target.ProcessExited) && tree.Exited;
                if (closed == reviewed.Length && exited || active.IsRevoked || wait.ElapsedMilliseconds >= (exitEditor ? 4200 : 2400)) break;
                if (tree != null && !retried && wait.ElapsedMilliseconds >= 1200)
                {
                    retried = true;
                    foreach (var (target, geometry) in targets)
                    {
                        token.ThrowIfCancellationRequested();
                        if (active.IsRevoked || !IsWindow(target.Identity.Handle)) continue;
                        try
                        {
                            if (target.Require() == geometry && target.IsOrdinarySurface(geometry) &&
                                GetLastActivePopup(target.Identity.Handle) == target.Identity.Handle)
                                RequestMainWindowClose(target);
                        }
                        catch (RejectedRequest) { }
                    }
                }
                if (wait.ElapsedMilliseconds >= 600)
                {
                    foreach (var target in browserTargets)
                    {
                        if (active.IsRevoked || !IsWindow(target.Identity.Handle)) continue;
                        var dialog = GetLastActivePopup(target.Identity.Handle);
                        if (dialog != 0 && dialog != target.Identity.Handle && checkedDialogs.Add(dialog))
                            ConfirmTabClose(target, dialog, active, token);
                    }
                }
                if (token.WaitHandle.WaitOne(35)) token.ThrowIfCancellationRequested();
            }
            while (true);

            if (tree != null && closed == reviewed.Length && (!tree.Exited || targets.Any(item => !item.Target.ProcessExited)))
                return new(ExecutionStatus.Unverified, "Editor windows closed, but the process is still running. Check for a save prompt.",
                    Failure: FailureKind.Verification);
            if (closed == reviewed.Length)
                foreach (var (target, _) in targets) active.RecordClosed(target);
            string data = JsonSerializer.Serialize(new { application = details.Target, closed, requested = reviewed.Length,
                targets = targets.Select(pair => pair.Target.Id) });
            return closed == reviewed.Length
                ? new(ExecutionStatus.Verified, $"Closed {details.Target}.",
                    new UiEvidence(details.Target, exitEditor ? "Win32 window and editor process tree exit" : "Independent Win32 window destruction check", reviewed[0].Pid, Schema.Name, "Closed"), ModelData: data)
                : new(ExecutionStatus.Unverified, $"Windows confirmed {closed} of {reviewed.Length} windows closed. Check for save or confirmation dialogs.",
                    Failure: FailureKind.Verification, ModelData: data);
        }
    }

    // Only retry a normal close against the exact reviewed process and HWND. Windows
    // integrity boundaries and unsaved prompts must survive a failed WM_CLOSE.
    private static bool RequestMainWindowClose(DesktopTarget target)
    {
        try
        {
            var id = target.Identity;
            using var process = Process.GetProcessById(id.Pid);
            return process.StartTime.ToUniversalTime() == id.Started && process.MainWindowHandle == id.Handle &&
                process.CloseMainWindow();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    private string UserInstruction => userInstruction;

    internal static bool ExplicitBrowserClose(string instruction, string processName)
    {
        string name = System.IO.Path.GetFileNameWithoutExtension(processName).ToLowerInvariant() switch
        {
            "msedge" => @"(?:microsoft\s+)?edge",
            "chrome" => @"(?:google\s+)?chrome",
            "brave" => @"brave(?:\s+browser)?",
            "firefox" => @"(?:mozilla\s+)?firefox",
            _ => ""
        };
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        return name.Length != 0 && !Regex.IsMatch(instruction, @"\b(?:not|never|don['’]?t|without|except|avoid)\b", flags) &&
            Regex.IsMatch(instruction, @"(?:^|[.,;]\s*|\b(?:then|and)\s+)(?:(?:please|can you|could you)\s+)*(?:close|quit|exit)\s+(?:the\s+)?" +
                name + @"(?:\s+(?:browser|app|window))?(?=\s*(?:$|[.,;!?]|\band\b|\bthen\b))", flags);
    }

    internal static void ConfirmTabClose(DesktopTarget target, nint dialog, DesktopOperations active, CancellationToken token)
    {
        // Only a browser-owned native dialog. Never invoke page content, discard
        // changes, suppress future prompts, or terminate the shared browser process.
        bool Owned() => active.AllowsRoutineFullAccess && !active.IsRevoked && GetLastActivePopup(target.Identity.Handle) == dialog &&
            GetWindow(dialog, 4) == target.Identity.Handle && GetWindowThreadProcessId(dialog, out uint pid) != 0 &&
            pid == target.Identity.Pid && IsWindowVisible(dialog);
        try
        {
            if (!Owned() || target.Require().ActivePopupHandle != dialog) return;
            var root = AutomationElement.FromHandle(dialog);
            if (root.Current.ProcessId != target.Identity.Pid || root.Current.ControlType != ControlType.Window) return;
            var walker = TreeWalker.ControlViewWalker;
            int visited = 0;
            AutomationElement? button = null;
            bool prompt = false, blocked = false;
            Visit(root, 0);
            token.ThrowIfCancellationRequested();
            if (blocked || !prompt || button == null || !button.Current.IsEnabled || button.Current.IsOffscreen ||
                !button.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke) || !Owned() ||
                target.Require().ActivePopupHandle != dialog) return;
            ((InvokePattern)invoke).Invoke();

            void Visit(AutomationElement element, int depth)
            {
                token.ThrowIfCancellationRequested();
                if (++visited > 48 || depth > 8) { blocked = true; return; }
                var info = element.Current;
                string text = (info.Name ?? "").Trim();
                if (info.ProcessId != target.Identity.Pid || info.IsPassword || info.ControlType == ControlType.Document ||
                    info.ControlType == ControlType.Edit || InteractiveActionSafety.IsProtectedSurface(text) ||
                    Regex.IsMatch(text, @"\b(save|discard|unsaved|downloads?|leave|changes|delete)\b", RegexOptions.IgnoreCase))
                { blocked = true; return; }
                if (info.ControlType == ControlType.Button && Regex.IsMatch(text, @"^Close (?:(?:all|\d+) )?tabs$", RegexOptions.IgnoreCase))
                {
                    if (button != null) blocked = true;
                    button = element;
                }
                else if (Regex.IsMatch(text, @"\bclos(?:e|ing) (?:all |multiple |\d+ )?(?:the )?tabs\b", RegexOptions.IgnoreCase))
                    prompt = true;
                for (var child = walker.GetFirstChild(element); child != null && !blocked; child = walker.GetNextSibling(child))
                    Visit(child, depth + 1);
            }
        }
        catch (Exception ex) when (ex is RejectedRequest or COMException or InvalidOperationException or ElementNotAvailableException)
        { /* A disappearing dialog is not proof of closure. Check the original HWND. */ }
    }

    [DllImport("user32.dll")] private static extern nint GetLastActivePopup(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindow(nint window);
}
