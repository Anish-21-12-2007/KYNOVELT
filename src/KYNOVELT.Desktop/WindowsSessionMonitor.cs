using Microsoft.Win32;

namespace KYNOVELT.Desktop;

internal sealed class WindowsSessionMonitor : ISessionLifecycleSource
{
    private bool disposed;

    public event Action? SessionLocked;
    public event Action? SessionUnlocked;
    public event Action? PowerSuspending;
    public event Action? PowerResumed;
    public event Action? DisplayChanged;
    public event Action? SessionEnding;

    public WindowsSessionMonitor()
    {
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (disposed) return;
        if (e.Reason == SessionSwitchReason.SessionLock) SessionLocked?.Invoke();
        else if (e.Reason == SessionSwitchReason.SessionUnlock) SessionUnlocked?.Invoke();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (disposed) return;
        if (e.Mode == PowerModes.Suspend) PowerSuspending?.Invoke();
        else if (e.Mode == PowerModes.Resume) PowerResumed?.Invoke();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!disposed) DisplayChanged?.Invoke();
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        if (!disposed) SessionEnding?.Invoke();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
    }
}
