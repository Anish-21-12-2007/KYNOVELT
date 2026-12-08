# Background operation, system tray, and global shortcuts

## Interactive per-user lifecycle

KYNOVELT runs as a standard, interactive per-user Windows desktop process (`KYNOVELT.Desktop.exe`) with **no Windows service, no privileged daemon, and no administrator requirement**. Presentation state and execution state are tracked separately on `WorkspaceViewModel` (`BackgroundWorkspace.cs`) without duplicating execution authority:

- **Window presentation state (`WindowPresentationState`)**: `Foreground`, `Minimized`, `HiddenInTray`.
- **Execution lifecycle state (`ExecutionLifecycleState`)**: derived directly from existing task and latch state — `Idle`, `ExecutingTask`, `WaitingForApproval`, `Paused`, `Stopped`, `ShuttingDown`.

Hiding the main window to the system tray calls `Hide()` and sets `ShowInTaskbar = false` without disposing the active `ExecutionTask`, `SessionProfile`, `AuthorizedWorkspace`, or `ProcessSessionRegistry`.

## Prominent Computer Use toggle and active scopes

Task 13C.2 adds a persistent non-secret `ComputerUseEnabled` preference in `ApplicationSettings` (`LocalState.Behavior`, default `false`) surfaced directly across the desktop UI:

- **Controls**: Synchronized `Computer Use` toggles appear in the top window header (`MainWindow.xaml`), the Chat header (`ChatView.xaml`), and **Settings → Background operation & shortcuts** (`SettingsView.xaml`). Authorizing a practice window or Calculator in **Computer use** also sets `ComputerUseEnabled = true`.
- **Active scopes indicator (`ActiveScopeSummary`)**: The top header and Chat footer display `ActiveScopeSummary` (for example `Workspace: repo (RW) · Terminal & Apps · Calculator Ready`, `Computer Use (Foreground required)`, `Computer Use: On (No target)`, or `No active workspace or device scopes`), alongside `ComputerUseBadge` and `ComputerUseGuidance` when foreground presentation or target authorization is missing.
- **Session-only target grants**: Persisting `ComputerUseEnabled` never restores expired `GraphicalSession` or `CalculatorWindows` grants, `ScopeGrant`s, `ApprovalRequest`s, or active tasks on restart. Toggling `ComputerUseEnabled` to `false` immediately runs `InterruptGraphicalWork(); CloseGraphicalPractice();` to revoke active grants and close the practice window.

## System tray and close-window behavior

- **Native Win32 tray (`Win32TrayHost`)**: Uses `Shell_NotifyIconW` (`shell32.dll`), `HwndSource`, `TaskbarCreated` Explorer-restart recovery, and a native Win32 popup menu (`CreatePopupMenu` / `TrackPopupMenuEx`) with zero added third-party dependencies.
- **Tray menu items**: `Open KYNOVELT` (also available from tray icon activation), live `Status: ...` indicator, `Review pending approval` (enabled only when waiting for approval), `Pause new objectives` / `Resume availability`, `Emergency stop`, and `Exit KYNOVELT`.
- **Tray failure fallback**: If `Shell_NotifyIconW(NIM_ADD)` fails, `TrayAvailable` remains `false`, `CanHideToTray` stays `false`, and KYNOVELT retains a visible, controllable main window rather than hiding without a restoration mechanism.
- **Close-to-tray preference (`CloseToTray`, default `false`)**: When disabled, closing the window cancels active work and exits KYNOVELT completely (prompting confirmation when an active task or pending approval is open). When enabled, first-time closing displays a trusted explanation before hiding (`TrayHideExplained`), and subsequent closes hide to the tray. `Exit KYNOVELT` remains accessible from both the left navigation rail / Settings and the tray context menu.

## Authorized task continuation and pending approvals

When KYNOVELT leaves `Foreground` (`Minimized` or `HiddenInTray`), or when Windows locks, sleeps, or changes display settings (`WindowsSessionMonitor`), `InterruptGraphicalWork()` immediately revokes `graphicalSession` and `calculator` grants (`RevokeGraphicalAccess()`, `RevokeCalculatorAccess()`).

- **Dedicated graphical vs mixed-scope continuation (`dedicatedGraphicalWork`)**: If the active run has only graphical/Calculator or Vision tools (`dedicatedGraphicalWork == true`), `InterruptGraphicalWork()` stops `execution` and cancels the active task immediately. If the active run is a mixed-scope objective that also holds non-graphical scopes (such as `ActiveWorkspace` or `AllowTerminalExecution` / `AllowApplicationControl`), `dedicatedGraphicalWork` is `false`: the graphical/Calculator target grants still revoke immediately so any subsequent `ui.*` call fails closed with `ExecutionStatus.Rejected` (`FailureKind.ScopeOrPermission`), while the already-authorized non-graphical steps can continue under their existing `ExecutionBudget`, `AgentLimits`, `ScopeGrant`s, and `UserAuthority` mode.
- **No idle inference or capture**: Hiding KYNOVELT or leaving `ComputerUseEnabled` enabled never grants new permissions, never starts autonomous objectives while idle, and never runs background polling loops, inference, or screenshot capture.
- **Foreground approval requirement**: Pending `Sensitive` and `HighImpact` approvals never auto-approve while hidden or restricted (`Decide` enforces `ForegroundGraphics`): `Win32TrayHost.ShowGenericNotification` shows a generic local notification (`"KYNOVELT — Approval required"` / `"An authorized task is waiting for foreground review. Open KYNOVELT to inspect details."`). Notifications **never** contain API keys, tokens, paths, screenshots, file contents, or command arguments, and **never** expose an Approve button that bypasses foreground review. Vision screenshot transfers always require foreground review of the decoded PNG and destination. [Release boundaries](RELEASE_READINESS.md)

## Pause vs cancel vs emergency stop

| Control | Scope | Behavior |
| --- | --- | --- |
| **Pause new objectives** | Admission gate (`paused`) | Blocks new submissions (`CanSend = false`, `SubmitAsync`/`TestAsync`/graphical starts refused) while preserving UI, Settings, local workspace/project browsing, and letting an already-in-flight task finish or be explicitly cancelled. |
| **Cancel current task** | Active task (`CancelCurrent`) | Signals cooperative cancellation on the active `ExecutionTask` and clears pending review without latching new conversations closed. |
| **Emergency stop** | Host-wide latch (`EmergencyStop`) | Cancels active tasks, invalidates pending approvals, stops owned `ProcessSessionRegistry` Job Object children, closes owned Codex sessions, revokes Calculator and practice graphical sessions, and blocks all subsequent requests until a new conversation is started. |

## Global shortcuts, single-instance IPC, startup, and session lifecycle

- **Global shortcuts (`Win32GlobalShortcutHost`)**: Uses Win32 `RegisterHotKey` / `UnregisterHotKey` on a message-only `HwndSource` — no `WH_KEYBOARD_LL` hooks or keylogging. Defaults to `Ctrl+Alt+Space` (Open/Restore KYNOVELT) and `Ctrl+Alt+Shift+F12` (Emergency Stop), validates modifier requirements and distinct bindings (`ShortcutParser`), reports registration conflicts without overwriting other applications' shortcuts, disables cleanly when unchecked, and unregisters on shutdown.
- **Single-instance activation (`SingleInstanceCoordinator`)**: Uses a per-user `Mutex` (`Local\KYNOVELT.SingleInstance.<UserSidHash>`) and a per-user `NamedPipeServerStream` (`PipeOptions.CurrentUserOnly`, max 64-byte `"ACTIVATE\n"` payload, 500ms timeout) so secondary normal launches restore the primary window and exit cleanly. Malformed or oversized pipe messages are discarded. Dedicated `--graphical-practice <guid>` launches remain exempt so Tasks 10–11 practice windows run independently.
- **Windows startup (`RegistryStartupRegistration`)**: Disabled by default (`LaunchAtStartup = false`, `StartHiddenInTray = false`). When explicitly opted in, writes only the standard-user `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` `"KYNOVELT"` value with a quoted `.exe` path (and optional `--tray` argument when `StartHiddenInTray` is also opted in). Never installs a service or scheduled task.
- **Session lifecycle (`WindowsSessionMonitor`)**: Subscribes to `SystemEvents` (`SessionSwitch`, `PowerModeChanged`, `DisplaySettingsChanged`, `SessionEnding`). On lock (`SessionLocked`) or sleep (`PowerSuspending`), `sessionGraphicalRestricted` is set and `InterruptGraphicalWork()` revokes graphical/Calculator grants and cancels unapproved graphical/vision reviews so unlock (`SessionUnlocked` / `PowerResumed` on `NormalDesktop`) requires fresh foreground authorization. Display changes (`DisplayChanged`) likewise invoke `InterruptGraphicalWork()`. Shutdown notifications (`SessionEnding`) trigger bounded cleanup without blocking Windows sign-out.

## Bounded shutdown order

`WorkspaceViewModel.DisposeAsync` and `MainWindow` execute bounded cleanup:
1. Block new objectives (`closing = true`, `paused = true`).
2. Cancel active tasks (`ExecutionTask.Stop()`, `CancelCurrent()`).
3. Invalidate pending approvals.
4. Revoke graphical and Calculator session grants and close the practice window.
5. Wait up to 2 seconds for active operations and owned Codex app-server shutdown.
6. Stop and dispose `ProcessSessionRegistry` (owned child processes / Job Object).
7. Dispose in-memory provider and ChatGPT session credentials.
8. Save allowed non-secret `LocalState` metadata (including `ApplicationSettings`) and dispose `LocalStore`.
9. Unregister global shortcuts (`Win32GlobalShortcutHost.Dispose()`).
10. Remove tray icon (`Win32TrayHost.Dispose()`).
11. Dispose session monitor and per-user single-instance IPC/mutex (`App.OnExit`).
12. Exit the WPF application cleanly.

[Lifecycle ADR](decisions/0018-background-lifecycle-and-tray.md) · [Shortcuts, IPC, startup & session ADR](decisions/0019-shortcuts-ipc-startup-and-session.md) · [Permission policy](PERMISSIONS.md) · [Threat model](THREAT_MODEL.md)
