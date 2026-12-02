# 0010. Mediate local Windows application launches and window lifecycle

Accepted for Task 08.

## Trusted discovery and user-approved catalog

`ApplicationCatalog.DiscoverDefault()` probes fixed paths in `Environment.SystemDirectory` (`calc.exe`, `notepad.exe`, `mspaint.exe`, `charmap.exe`), pins each available binary with `CommandCatalog.PinExecutable`, and initializes every entry with `ApprovedByUser = false` and `AllowArguments = false`.

Exposing application tools (`application.list`, `application.launch`, `application.focus`, `application.close`) requires an active host `applicationScope` grant. In addition, `application.launch` requires `ApprovedByUser == true` in `ApplicationCatalog`, which can only be toggled by trusted local user interaction (`SetApproval`). Models can inspect availability and approval status via `application.list` (`Risk.Routine`), but cannot add entries, modify approval flags, or launch unapproved binaries. `application.launch`, `application.focus`, and `application.close` carry `Risk.Sensitive`; forced termination (`process.stop`) carries `Risk.HighImpact`.

## Path, protocol, and argument validation

`ApplicationCatalog` enforces strict validation at catalog construction and launch validation:

- **Direct PE executables only**: Catalog entries must end in `.exe`, reject reparse-point path segments and reparse-point targets, and re-verify the pinned SHA-256 hash before launch so an executable replaced on disk after approval is rejected.
- **Protocol and disguised script rejection**: Catalog paths and launch arguments reject unsafe protocol tokens (`://`, `http:`, `https:`, `file:`, `ms-`, `cmd:`, `powershell:`, `javascript:`, `vbscript:`) and disguised script or shortcut extensions (`.bat`, `.cmd`, `.ps1`, `.psm1`, `.psd1`, `.vbs`, `.vbe`, `.js`, `.jse`, `.wsf`, `.wsh`, `.hta`, `.lnk`, `.url`, `.msi`, `.msp`, `.scr`, `.pif`, `.com`, `.cpl`, `.reg`, `.inf`).
- **Unexpected arguments blocked by default**: Because `ApprovedApplicationEntry.AllowArguments` defaults to `false`, `ValidateApplicationLaunch` rejects any supplied arguments unless the entry explicitly opts in and passes optional custom `ArgumentValidator` checks plus `CommandCatalog.ValidateSingleArgument` bounds.

## Process identity verification and PID-reuse protection

Windows reuses numeric process IDs (`dwProcessId`) after a process exits. Tracking by PID alone risks focusing, closing, or terminating an unrelated process if the original target exited quickly.

`ProcessSessionRegistry` retains each launched process's OS `SafeProcessHandle`, `OsCreatedAtUtc` (`GetProcessTimes`), and canonical `ExecutablePath` (`QueryFullProcessImageNameW`). Before `process.status`, `application.focus`, `application.close`, `process.stop`, or emergency-stop cleanup acts on a record, `WindowsProcessNative.VerifyProcessIdentity` re-queries the creation timestamp and image path on the retained handle and compares them against the recorded values. All focus, close, and stop operations also enforce `WindowsProcessNative.IsProtectedTarget` to reject PIDs `<= 4`, AURA's own PID, access-denied processes, and critical Windows, security, and AURA host processes.

## Truthful outcome distinctions

Tool results and `VerificationEvidence` records distinguish observed OS states rather than assuming every launch creates a controllable top-level window:

- **`application.launch` (`ApplicationLaunchEvidence`)**: Polls for up to ~2 seconds (20 x 100ms) to distinguish a running process with a discovered visible top-level window (title scrubbed and capped at 200 chars), a running process inside the session Job Object without a visible window yet, a clean exit (`0`) typical of Windows launcher stubs whose UI is hosted separately by Windows, and a non-zero startup failure (`ExecutionStatus.ExecutionFailed`).
- **`application.focus` (`ApplicationWindowEvidence`)**: Restores minimized windows (`SW_RESTORE`), calls `SetForegroundWindow`, and checks `GetForegroundWindow() == hwnd`, reporting `ForegroundVerified` accurately when Windows withholds foreground focus lock.
- **`application.close` vs `process.stop`**: `application.close` (`ApplicationCloseEvidence`, `Risk.Sensitive`) sends `WM_CLOSE` via `SendMessageTimeoutW` (`SMTO_ABORTIFHUNG`, 2s timeout per window) and waits up to 2,500ms, reporting `Exited = false` when the application remains open (such as waiting on an unsaved-work prompt). Forced termination requires `process.stop` (`ProcessStopEvidence`, `Risk.HighImpact`), which calls `TerminateProcess` through the verified handle and confirms exit via `GetExitCodeProcess`.

## Scope boundary (deferred GUI automation)

Task 08 covers only cataloged application inspection, launch, status, foreground focus, graceful `WM_CLOSE`, and verified forced stop. Arbitrary window discovery outside session-tracked processes, synthetic mouse clicking, keyboard input, UI Automation, and screenshot/vision-driven control are **out of scope** and deferred to Tasks 10–11. Like terminal runs, launched applications run inside the session Job Object for lifecycle cleanup and process-count limits only, not filesystem, network, or credential sandboxing.

[Tool surface and bounds](../TERMINAL_AND_APPLICATIONS.md) · [Terminal process control](0009-terminal-and-process-control.md) · [Permission policy](../PERMISSIONS.md)
