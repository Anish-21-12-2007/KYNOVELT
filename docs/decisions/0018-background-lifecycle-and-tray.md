# 0018. Interactive per-user lifecycle, system tray, and bounded shutdown

Accepted in Task 12.

## Context

Task 12 requires AURA to remain available in the background across window hides, notify the user generically when an active task needs review, support pausing new objectives separately from emergency stop, and shut down deterministically without leaving orphaned tray icons, child processes, or credentials.

## Decision

1. **Interactive per-user desktop process only**: Keep AURA as a standard-user WPF application (`ShutdownMode.OnExplicitShutdown` for normal runs, `ShutdownMode.OnMainWindowClose` for `--graphical-practice`). Do not introduce a Windows service, background daemon, or scheduled task.
2. **Separated presentation and execution state**: Track `WindowPresentationState` (`Foreground`, `Minimized`, `HiddenInTray`) separately from `ExecutionLifecycleState` (`Idle`, `ExecutingTask`, `WaitingForApproval`, `Paused`, `Stopped`, `ShuttingDown`), deriving `ExecutionLifecycleState` directly from existing dispatcher/latch state so there is no competing source of truth.
3. **Zero-dependency Win32 tray host (`Win32TrayHost`)**: Implement notification-area support via `Shell_NotifyIconW`, `HwndSource`, `TaskbarCreated` recovery, and `CreatePopupMenu`/`TrackPopupMenuEx`. If `Shell_NotifyIconW` fails, retain a visible controllable window (`TrayAvailable == false`, `CanHideToTray == false`).
4. **Explicit close-to-tray opt-in and generic notifications**: Default `CloseToTray = false` and require a one-time trusted explanation (`TrayHideExplained`) before first hide. Notifications (`NIF_INFO`) when hidden and waiting for approval contain only generic text with no secrets, paths, screenshots, or approval actions; foreground review remains mandatory.
5. **Bounded shutdown**: `WorkspaceViewModel.DisposeAsync` cancels active tasks, invalidates pending approvals, revokes graphical sessions, bounds waits on unresponsive provider/Codex tasks (2s cap), terminates owned Job Object children, disposes credentials, saves non-secret `LocalState`, unregisters shortcuts, deletes the tray icon, and disposes IPC.

## Consequences

- Hiding AURA preserves active authorized tasks and budgets without widening permissions or running idle background inference/capture.
- An unresponsive external HTTP call or COM object cannot hang application exit indefinitely; any in-flight side effect interrupted during shutdown remains `Unverified`.
