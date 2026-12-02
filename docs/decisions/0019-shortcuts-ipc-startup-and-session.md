# 0019. Global shortcuts, single-instance IPC, Windows startup, and session lifecycle

Accepted in Task 12.

## Context

Persistent desktop availability requires restoring a single workspace instance, optional global hotkeys (including emergency stop), optional standard-user Windows sign-in startup, and safe handling of Windows lock, sleep, display changes, and sign-out events without expanding trust boundaries.

## Decision

1. **Win32 `RegisterHotKey` without global hooks**: `Win32GlobalShortcutHost` registers only configured shortcuts (`Ctrl+Alt+Space` for Open/Restore AURA and `Ctrl+Alt+Shift+F12` for Emergency Stop by default) on a message-only `HwndSource`, rejecting bare non-modifier keys and identical bindings (`ShortcutParser`). It never installs `WH_KEYBOARD_LL` hooks or intercepts unrelated keystrokes, reports conflicts cleanly without overriding other apps, and unregisters on disable/shutdown.
2. **Same-user single-instance Mutex and bounded IPC**: `SingleInstanceCoordinator` acquires `Local\AURA.SingleInstance.<UserSidHash>` and listens on a `PipeOptions.CurrentUserOnly` named pipe accepting only `ACTIVATE\n` (<= 64 bytes, 500ms read deadline), discarding malformed/oversized input. `--graphical-practice <guid>` launches bypass single-instance coordination.
3. **Standard-user opt-in startup**: `RegistryStartupRegistration` defaults to `LaunchAtStartup = false` and `StartHiddenInTray = false`, and only writes/verifies a quoted executable path under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` when explicitly opted in. Startup never restores active tasks, pending approvals, or filesystem/terminal/graphical grants, and always restores `AskMe`.
4. **Session lock and power suspend invalidation**: `WindowsSessionMonitor` (`SystemEvents`) invalidates active graphical observations (`InvalidateObservations()`), clears local vision previews, and cancels waiting graphical/vision approvals on `SessionLock` or `PowerModes.Suspend`, requiring fresh foreground authorization after unlock/resume. `SessionEnding` triggers non-blocking explicit shutdown.

## Consequences

- Second normal launches safely focus the existing workspace without exposing a remote or unauthenticated command channel.
- Startup and hotkey registrations remain strictly per-user and reversible, and automated tests use isolated in-memory or disposable test-subkey fixtures rather than modifying the developer's Windows Run configuration.
