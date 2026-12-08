using System.Windows.Input;

namespace KYNOVELT.Desktop;

public enum WindowPresentationState
{
    Foreground,
    Minimized,
    HiddenInTray
}

public enum ExecutionLifecycleState
{
    Idle,
    ExecutingTask,
    WaitingForApproval,
    Paused,
    Stopped,
    ShuttingDown,
    WaitingForWindowFocus
}

internal sealed record ShortcutBinding(uint Modifiers, uint VirtualKey, string Canonical);

internal sealed record ShortcutRegistrationResult(
    bool OpenRegistered,
    bool EmergencyStopRegistered,
    string OpenStatus,
    string EmergencyStopStatus,
    string Summary);

internal sealed record StartupState(
    bool Enabled,
    bool Verified,
    bool StartHidden,
    string Status,
    string? RegisteredCommand = null);

internal interface ITrayHost : IDisposable
{
    bool IsAvailable { get; }
    string StatusDetail { get; }
    event Action? OpenRequested;
    event Action? ReviewApprovalRequested;
    event Action? PauseToggleRequested;
    event Action? EmergencyStopRequested;
    event Action? ExitRequested;
    bool Initialize();
    void UpdateState(ExecutionLifecycleState executionState, bool isPaused, bool hasPendingApproval, string statusSummary);
    void ShowGenericNotification(string title, string body);
}

internal interface IGlobalShortcutHost : IDisposable
{
    event Action? OpenShortcutPressed;
    event Action? EmergencyStopShortcutPressed;
    ShortcutRegistrationResult Apply(bool enabled, string openShortcut, string emergencyStopShortcut);
}

internal interface IStartupRegistration
{
    StartupState Query(string? executablePath, bool expectedStartHidden);
    StartupState SetEnabled(bool enabled, string? executablePath, bool startHidden);
}

internal interface ISessionLifecycleSource : IDisposable
{
    event Action? SessionLocked;
    event Action? SessionUnlocked;
    event Action? PowerSuspending;
    event Action? PowerResumed;
    event Action? DisplayChanged;
    event Action? SessionEnding;
}

internal sealed class BackgroundServices(
    Func<ITrayHost> createTray,
    Func<IGlobalShortcutHost> createShortcuts,
    IStartupRegistration startup,
    Func<ISessionLifecycleSource> createSessionSource)
{
    public Func<ITrayHost> CreateTray { get; } = createTray;
    public Func<IGlobalShortcutHost> CreateShortcuts { get; } = createShortcuts;
    public IStartupRegistration Startup { get; } = startup;
    public Func<ISessionLifecycleSource> CreateSessionSource { get; } = createSessionSource;

    public static BackgroundServices Production() => new(
        () => new Win32TrayHost(),
        () => new Win32GlobalShortcutHost(),
        new RegistryStartupRegistration(),
        () => new WindowsSessionMonitor());

    public static BackgroundServices Headless() => new(
        () => new NullTrayHost(),
        () => new NullGlobalShortcutHost(),
        new InMemoryStartupRegistration(),
        () => new NullSessionLifecycleSource());
}

internal sealed class NullTrayHost : ITrayHost
{
    public bool IsAvailable => false;
    public string StatusDetail => "Tray unavailable in headless/test session";
#pragma warning disable CS0067
    public event Action? OpenRequested;
    public event Action? ReviewApprovalRequested;
    public event Action? PauseToggleRequested;
    public event Action? EmergencyStopRequested;
    public event Action? ExitRequested;
#pragma warning restore CS0067
    public bool Initialize() => false;
    public void UpdateState(ExecutionLifecycleState executionState, bool isPaused, bool hasPendingApproval, string statusSummary) { }
    public void ShowGenericNotification(string title, string body) { }
    public void Dispose() { }
}

internal sealed class NullGlobalShortcutHost : IGlobalShortcutHost
{
#pragma warning disable CS0067
    public event Action? OpenShortcutPressed;
    public event Action? EmergencyStopShortcutPressed;
#pragma warning restore CS0067
    public ShortcutRegistrationResult Apply(bool enabled, string openShortcut, string emergencyStopShortcut) =>
        enabled
            ? new(false, false, "Shortcuts disabled in headless session", "Shortcuts disabled in headless session", "Global shortcuts inactive.")
            : new(false, false, "Disabled", "Disabled", "Global shortcuts disabled.");
    public void Dispose() { }
}

internal sealed class NullSessionLifecycleSource : ISessionLifecycleSource
{
#pragma warning disable CS0067
    public event Action? SessionLocked;
    public event Action? SessionUnlocked;
    public event Action? PowerSuspending;
    public event Action? PowerResumed;
    public event Action? DisplayChanged;
    public event Action? SessionEnding;
#pragma warning restore CS0067
    public void Dispose() { }
}

internal static class ShortcutParser
{
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    public static bool TryParse(string? text, out ShortcutBinding? binding, out string error)
    {
        binding = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Enter a shortcut such as Ctrl+Alt+Space.";
            return false;
        }

        string[] parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            error = "Global shortcuts must include at least one modifier key (Ctrl, Alt, Shift, or Win).";
            return false;
        }

        uint modifiers = 0;
        Key? mainKey = null;
        foreach (string raw in parts)
        {
            switch (raw.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModControl;
                    break;
                case "ALT":
                    modifiers |= ModAlt;
                    break;
                case "SHIFT":
                    modifiers |= ModShift;
                    break;
                case "WIN":
                case "WINDOWS":
                    modifiers |= ModWin;
                    break;
                default:
                    if (mainKey != null)
                    {
                        error = "Specify only one non-modifier key.";
                        return false;
                    }
                    if (!TryParseKey(raw, out var parsed))
                    {
                        error = $"Unsupported shortcut key '{raw}'.";
                        return false;
                    }
                    mainKey = parsed;
                    break;
            }
        }

        if (modifiers == 0)
        {
            error = "Global shortcuts require at least one modifier key.";
            return false;
        }
        if (mainKey is null)
        {
            error = "Specify a primary key (for example Space or F12).";
            return false;
        }

        int vk = KeyInterop.VirtualKeyFromKey(mainKey.Value);
        if (vk <= 0)
        {
            error = "The selected key has no Windows virtual-key mapping.";
            return false;
        }

        var names = new List<string>(5);
        if ((modifiers & ModControl) != 0) names.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) names.Add("Alt");
        if ((modifiers & ModShift) != 0) names.Add("Shift");
        if ((modifiers & ModWin) != 0) names.Add("Win");
        names.Add(FormatKey(mainKey.Value));

        binding = new ShortcutBinding(modifiers | ModNoRepeat, (uint)vk, string.Join("+", names));
        error = "";
        return true;
    }

    private static bool TryParseKey(string raw, out Key key)
    {
        if (raw.Length == 1)
        {
            char c = char.ToUpperInvariant(raw[0]);
            if (c is >= 'A' and <= 'Z')
            {
                key = Key.A + (c - 'A');
                return true;
            }
            if (c is >= '0' and <= '9')
            {
                key = Key.D0 + (c - '0');
                return true;
            }
        }

        if (Enum.TryParse<Key>(raw, ignoreCase: true, out var parsed) && IsAllowedKey(parsed))
        {
            key = parsed;
            return true;
        }

        key = Key.None;
        return false;
    }

    private static bool IsAllowedKey(Key key) => key is
        (>= Key.A and <= Key.Z) or
        (>= Key.D0 and <= Key.D9) or
        (>= Key.F1 and <= Key.F12) or
        Key.Space or Key.Home or Key.End or Key.Insert or Key.Delete or Key.Pause or Key.Escape;

    private static string FormatKey(Key key) => key is >= Key.D0 and <= Key.D9
        ? ((char)('0' + (key - Key.D0))).ToString()
        : key.ToString();
}
