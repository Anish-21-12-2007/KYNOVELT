using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace KYNOVELT.Desktop;

internal sealed class Win32GlobalShortcutHost : IGlobalShortcutHost
{
    private const int WmHotKey = 0x0312;
    private const int OpenHotKeyId = 1;
    private const int StopHotKeyId = 2;
    private const int ErrorHotKeyAlreadyRegistered = 1409;

    private HwndSource? source;
    private bool openRegistered;
    private bool stopRegistered;
    private bool disposed;

    public event Action? OpenShortcutPressed;
    public event Action? EmergencyStopShortcutPressed;

    public ShortcutRegistrationResult Apply(bool enabled, string openShortcut, string emergencyStopShortcut)
    {
        if (disposed)
            return new(false, false, "Disposed", "Disposed", "Global shortcuts unavailable.");

        UnregisterAll();

        if (!enabled)
            return new(false, false, "Disabled", "Disabled", "Global shortcuts disabled.");

        EnsureWindow();
        if (source == null)
            return new(false, false, "Window handle unavailable", "Window handle unavailable", "Could not initialize shortcut listener.");

        bool openValid = ShortcutParser.TryParse(openShortcut, out var openBinding, out string openErr);
        bool stopValid = ShortcutParser.TryParse(emergencyStopShortcut, out var stopBinding, out string stopErr);

        if (openValid && stopValid && openBinding!.Modifiers == stopBinding!.Modifiers && openBinding.VirtualKey == stopBinding.VirtualKey)
        {
            stopValid = false;
            stopErr = "Conflict: Emergency stop shortcut must differ from Open KYNOVELT shortcut.";
        }

        string openStatus;
        if (!openValid)
        {
            openStatus = openErr;
        }
        else if (RegisterHotKey(source.Handle, OpenHotKeyId, openBinding!.Modifiers, openBinding.VirtualKey))
        {
            openRegistered = true;
            openStatus = $"Registered ({openBinding.Canonical})";
        }
        else
        {
            int err = Marshal.GetLastWin32Error();
            openStatus = err == ErrorHotKeyAlreadyRegistered
                ? $"Conflict: {openBinding.Canonical} is already registered by another application."
                : $"Unavailable ({openBinding.Canonical}, Win32 error {err}).";
        }

        string stopStatus;
        if (!stopValid)
        {
            stopStatus = stopErr;
        }
        else if (RegisterHotKey(source.Handle, StopHotKeyId, stopBinding!.Modifiers, stopBinding.VirtualKey))
        {
            stopRegistered = true;
            stopStatus = $"Registered ({stopBinding.Canonical})";
        }
        else
        {
            int err = Marshal.GetLastWin32Error();
            stopStatus = err == ErrorHotKeyAlreadyRegistered
                ? $"Conflict: {stopBinding.Canonical} is already registered by another application."
                : $"Unavailable ({stopBinding.Canonical}, Win32 error {err}).";
        }

        string summary = $"Open: {openStatus} · Stop: {stopStatus}";
        return new(openRegistered, stopRegistered, openStatus, stopStatus, summary);
    }

    private void EnsureWindow()
    {
        if (source != null) return;
        var parameters = new HwndSourceParameters("AURA_GlobalShortcutHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3) // HWND_MESSAGE: receives WM_HOTKEY without visible window
        };
        source = new HwndSource(parameters);
        source.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            int id = wParam.ToInt32();
            if (id == OpenHotKeyId)
            {
                OpenShortcutPressed?.Invoke();
                handled = true;
            }
            else if (id == StopHotKeyId)
            {
                EmergencyStopShortcutPressed?.Invoke();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void UnregisterAll()
    {
        if (source == null) return;
        if (openRegistered)
        {
            UnregisterHotKey(source.Handle, OpenHotKeyId);
            openRegistered = false;
        }
        if (stopRegistered)
        {
            UnregisterHotKey(source.Handle, StopHotKeyId);
            stopRegistered = false;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        UnregisterAll();
        if (source != null)
        {
            source.RemoveHook(WndProc);
            source.Dispose();
            source = null;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
