using System.ComponentModel;
using System.IO;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class DesktopTarget
{
    internal static bool ElevatedForeground()
    {
        if (WindowsElevation.IsAdministrator) return false;
        nint window = GetForegroundWindow();
        return WindowIntegrity(window) == 0x3000 && GetForegroundWindow() == window;
    }

    internal static int? WindowIntegrity(nint hwnd)
    {
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out uint pid) == 0) return null;
        using var handle = OpenProcess(0x1000, false, pid);
        return handle.IsInvalid ? null : SameUserIntegrity(handle);
    }

    internal sealed record LaunchSurface(nint Window, int Pid, bool ConsoleHost);

    // Observation only. Neither terminal windows nor higher-integrity processes
    // become enrolled targets through this verification path.
    internal static List<LaunchSurface> LaunchSurfaces(ApprovedApplicationEntry app, bool elevated, CancellationToken token)
    {
        var found = new List<LaunchSurface>();
        bool powershell = app.Kind == ApplicationKind.Console && TerminalTool.LaunchOnlyShell(app);
        bool terminal = app.Kind == ApplicationKind.Packaged && TerminalTool.LaunchOnlyShell(app);
        if (!GraphicalWindows.NormalDesktop()) return found;
        EnumWindows((hwnd, _) =>
        {
            if (token.IsCancellationRequested) return false;
            if (!EligibleWindow(hwnd) || GetWindowThreadProcessId(hwnd, out uint pid) == 0) return true;
            try
            {
                using var handle = OpenProcess(0x1000, false, pid);
                if (handle.IsInvalid || SameUserIntegrity(handle) is not int level ||
                    (elevated ? level != 0x3000 : !AllowsIntegrity(level, WindowsElevation.IsAdministrator))) return true;
                string path = WindowsProcessNative.QueryFullProcessImageName(handle);
                bool direct = path.Equals(app.ExecutablePath, StringComparison.OrdinalIgnoreCase);
                bool hosted = false;
                if (!direct && (powershell || terminal))
                {
                    bool console = path.Equals(Path.Combine(Environment.SystemDirectory, "conhost.exe"), StringComparison.OrdinalIgnoreCase);
                    bool windowsTerminal = Path.GetFileName(path).Equals("WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase) &&
                        path.StartsWith(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                            "WindowsApps", "Microsoft.WindowsTerminal_"), StringComparison.OrdinalIgnoreCase);
                    hosted = terminal ? windowsTerminal : (console || windowsTerminal) &&
                        SanitizeWindowTitle(hwnd).Contains("PowerShell", StringComparison.OrdinalIgnoreCase);
                }
                if ((direct || hosted) && GetWindowThreadProcessId(hwnd, out uint check) != 0 && check == pid && EligibleWindow(hwnd))
                    found.Add(new(hwnd, (int)pid, hosted));
            }
            catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or IOException or InvalidOperationException) { }
            return true;
        }, 0);
        token.ThrowIfCancellationRequested();
        return found;
    }
}

internal sealed partial class DesktopWindowNavigation
{
    internal const string ElevatedBlock = "An administrator window is blocking focus. Bring the requested window forward or restart KYNOVELT as Administrator in Settings → Permissions & Apps.";
    internal static ToolResult FocusBlocked() =>
        new(ExecutionStatus.Rejected, ElevatedBlock, Failure: FailureKind.DesktopElevationMismatch);

    private async Task<ToolResult> VerifyLaunchOnlyAsync(ActionDetails details, ApprovedApplicationEntry app,
        Func<CancellationToken, Task<ApplicationActivation>> activate, bool elevated, CancellationToken token)
    {
        var before = DesktopTarget.LaunchSurfaces(app, elevated, token);
        var activation = await activate(token).ConfigureAwait(false);
        DesktopTarget.LaunchSurface? match = null;
        if (activation.Error == null)
        {
            for (int i = 0; i < 60; i++)
            {
                RequireLaunchAccess();
                var surfaces = DesktopTarget.LaunchSurfaces(app, elevated, token);
                var current = surfaces.FirstOrDefault(w => !before.Contains(w) ||
                    !w.ConsoleHost && w.Pid == activation.ProcessId);
                if (current != null && match == current) break;
                match = current;
                if (i == 59) { match = null; break; }
                await Task.Delay(150, token).ConfigureAwait(false);
            }
        }
        string message = activation.Error ?? (match == null
            ? "Windows did not confirm a visible application window."
            : elevated ? "Verified a visible administrator window." : "Verified a visible application window.");
        var evidence = new ApplicationLaunchEvidence(details.Target, app.Id, match == null ? "Failed" : "Launched",
            match?.Pid ?? activation.ProcessId, activation.TrackedId, null, activation.InJobObject && match?.Pid == activation.ProcessId,
            match?.Window.ToInt64(), match == null ? message : null, app.DisplayName);
        return new(match == null ? ExecutionStatus.Unverified : ExecutionStatus.Verified, message, evidence,
            match == null ? FailureKind.Verification : FailureKind.None, ModelData: JsonSerializer.Serialize(new
            {
                appId = app.Id, elevated, windowHandle = evidence.WindowHandle, verified = match != null, message
            }));
    }
}
