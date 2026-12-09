# Terminal execution and Windows application control

Task 13A retains the diagnostic catalog, bounded output, exact destination review and Job Object lifecycle boundary. Calculator arithmetic uses a separate user-opened graphical scope. [Release boundary evaluation](RELEASE_READINESS.md#evaluated-limits)

The WPF host indexes Start Menu shortcuts, Shell AppsFolder, registered App Paths, and known installation locations in the background. **Terminal → Discover installed apps** refreshes the index. Chat and Work advertise `application.list` and `application.launch` on native-function connections. Search by app name or use a catalog ID to resolve ambiguous matches. Launch accepts an existing graphical app ID or name with zero arguments. The local catalog pins each direct executable by canonical path and SHA-256 and records exact AUMIDs for package activation.

In **Ask Me**, the inline launch review shows the exact target and offers **Allow Once**, **Always Allow (session)** for routine launches, and **Deny**. **Approve for Me** and **Full Access** automatically authorize argument-free launches from standard installation locations and eligible Windows packages. Other executable locations require high-impact review. Remembered approvals apply to the exact launch plan, including the executable digest or AUMID, and expire when the host exits or Emergency Stop is used.

The desktop launch result is `LaunchedAndFocused`, `LaunchedBackground`, `AlreadyRunningFocused`, or `Failed`. A verified result records the live HWND, PID, and a scrubbed title locally. The provider receives the outcome and a task-scoped target alias. `desktop.list_windows` shares eligible visible app names and task-local aliases, with optional name filtering and pagination. `desktop.focus_window` binds a listed window and checks the foreground independently. Supported UI Automation and reviewed visual tools use the bound target and the existing per-monitor geometry checks. Rich UI Automation disclosures, image transfers, and sensitive interactions retain their review requirements. The built-in Notepad editor can disclose its bounded editor metadata and verifies the requested text with a fresh UI Automation read.

## Grants, catalog approvals, and scopes

KYNOVELT separates **terminal command execution** from **Windows application control** using distinct host scopes and local approval boundaries:

- **Terminal grant (`terminalScope`)**: Enables `terminal.run`, `process.status`, `process.stop`, and — only when an approved provider destination is configured — `process.output`. Terminal runs execute only entries from the vetted `CommandCatalog` that are marked `Enabled = true`.
- **Application grant (`applicationScope`)**: Covers catalog inspection and launch. The WPF host authorizes each launch through the current task and permission mode. The separate legacy tracked-process controls and fixture catalogs retain their explicit grant and approval checks. Discovered entries start with `ApprovedByUser = false` and `AllowArguments = false`.
- **Independent tool registration**: `TerminalTool.Register` accepts `includeTerminalTools` and `includeApplicationTools` flags so a host can expose either surface or both. `process.status` and `process.stop` are registered whenever either surface is active; `process.output` is omitted unless `includeTerminalTools` is true and `approvedOutputDestination` is non-null.
- **Working directory boundary**: Built-in diagnostics and approved applications require the executable's verified installation directory. Explicit fixture catalogs that support an authorized workspace directory validate it with `AuthorizedWorkspace.Open(..., writable: false)` and `EntryLease.AbsoluteDirectory`.

Grants, catalog approvals, tracked process records, and emergency-stop state stay in memory for the current session and do not resume after restart.

## Registered tools

Native function names replace the dot with an underscore in provider requests (for example `terminal_run` and `application_launch`). Every tool uses `RequiredCapability = "native-functions"` and `additionalProperties = false`; unknown or duplicate JSON properties and session credential echoes fail validation before dispatch.

| Tool | Arguments | Risk | Scope | Independent check |
| --- | --- | --- | --- | --- |
| `terminal.run` | `commandId`; optional `arguments`, `workingDirectory`, `timeoutSeconds` | Sensitive | Terminal | Pin `.exe` SHA-256, verify `IsProcessInJob`, wait for exit or timeout, record exit code, duration, and stream byte counts (`ProcessExecutionEvidence`) |
| `process.status` | `auraProcessId` | Routine | Terminal | Verify `SafeProcessHandle` creation time and image path, query `GetExitCodeProcess`, `IsProcessInJob`, and visible windows (`ProcessStatusEvidence`) |
| `process.output` | `auraProcessId`; optional `stream`, `startLine`, `lineCount` | High impact | Terminal | Read bounded scrubbed page from session-captured stream with byte, truncation, and redaction metadata (`ProcessOutputEvidence`) |
| `process.stop` | `auraProcessId` | High impact | Terminal | Check protected-target guard, verify process identity, call `TerminateProcess`, and confirm OS exit within 3s (`ProcessStopEvidence`) |
| `application.list` | optional `query` | Routine | Application | Read in-memory `ApplicationCatalog` entries and count available vs user-approved binaries (`ApplicationListEvidence`) |
| `application.launch` | `appId` | Routine for standard desktop installs and eligible packages, otherwise High impact | Application | Verify the executable or AUMID, bind an eligible live top-level window, and independently check foreground focus (`ApplicationLaunchEvidence`) |
| `desktop.list_windows` | Optional `query`, `offset` | Routine | Desktop task | Enumerate eligible visible same-session windows and issue task-local aliases |
| `desktop.focus_window` | `window` | Routine | Desktop task | Revalidate the listed instance, bind the window, and confirm actual foreground focus |
| `application.focus` | `auraProcessId` | Sensitive | Application | Verify running GUI identity and non-protected target, restore/focus window, verify `GetForegroundWindow() == hwnd` (`ApplicationWindowEvidence`) |
| `application.close` | `auraProcessId` | Sensitive | Application | Verify GUI identity and non-protected target, send `WM_CLOSE` via `SendMessageTimeoutW`, wait and check OS exit (`ApplicationCloseEvidence`) |

`terminal.run`, `process.stop`, `application.launch`, and `application.close` set `AllowRepeatedExecution = false`. `process.output` is always `HighImpact`, so it requires explicit user approval for every page even in `FullAccess` mode and names the active provider destination in the review preview.

## Vetted command catalog

The built-in diagnostics use known system or Program Files install paths and verified installation current directories. Application launches also use the approved executable's installation directory. A model-supplied alternate current directory is rejected on these routes. KYNOVELT holds the executable and directory leases through suspended process creation, job assignment, identity checks and resume. Installed dependencies remain trusted with the selected application. [Process audit](SECURITY_AUDIT.md#findings-and-disposition)

`CommandCatalog.CreateDefault()` discovers known Windows inspection executables at fixed paths (falling back to qualified `PATH` lookup) and pins each available binary. Only non-interactive, fixed-argument inspection commands are enabled; shells, script interpreters, package managers, and build/test runners are explicitly disabled until stronger OS sandboxing exists.

| Catalog ID | Executable / target | Fixed arguments | Timeout (default / max) | Status |
| --- | --- | --- | --- | --- |
| `dotnet-version` | `dotnet.exe` | `--version` | 15s / 30s | Enabled |
| `dotnet-sdks` | `dotnet.exe` | `--list-sdks` | 15s / 30s | Enabled |
| `dotnet-runtimes` | `dotnet.exe` | `--list-runtimes` | 15s / 30s | Enabled |
| `dotnet-info` | `dotnet.exe` | `--info` | 15s / 30s | Enabled |
| `git-version` | `git.exe` | `--version` | 10s / 20s | Enabled |
| `system-hostname` | `hostname.exe` | None | 10s / 15s | Enabled |
| `cmd`, `powershell`, `pwsh`, `python`, `node`, `wscript`, `cscript` | Shells and script interpreters | — | 10s / 10s | Disabled by policy |
| `npm`, `dotnet-build`, `dotnet-run`, `dotnet-test` | Package, build, run, and test tools | — | 10s / 10s | Disabled by policy |

Every enabled default command sets `AllowExtraArguments = false`. Where a custom catalog entry enables `AllowExtraArguments`, validation caps arguments at 16 entries (`MaxExtraArguments = 16`), 1,024 characters each (`MaxArgumentLength = 1024`), and rejects null, control characters, and shell metacharacters (`& | ; > < \` $ % \r \n \0`).

## Local application discovery and approval

`ApplicationCatalog.DiscoverDefault()` probes `Environment.SystemDirectory` for four built-in Windows utilities (`calc.exe`, `notepad.exe`, `mspaint.exe`, `charmap.exe`), pins each discovered `.exe` by canonical path and SHA-256, and marks every entry `ApprovedByUser = false` and `AllowArguments = false`.

- Only direct `.exe` files without reparse-point path segments or unsafe protocol tokens (`://`, `http:`, `https:`, `file:`, `ms-`, `cmd:`, `powershell:`, `javascript:`, `vbscript:`) are accepted into the catalog.
- Launch arguments are rejected whenever `AllowArguments = false`, and any allowed arguments are checked against unsafe protocol prefixes and disguised script/shortcut extensions (`.bat`, `.cmd`, `.ps1`, `.vbs`, `.js`, `.wsf`, `.hta`, `.lnk`, `.url`, `.msi`, `.scr`, `.com`, `.cpl`, `.reg`, etc.).
- A clean launcher exit or a returned activation PID alone cannot verify an open window. Windows can deny focus even when the app opened successfully.

## Bounds, verification, and safety guarantees

A terminal run that also sends bounded output is HighImpact and presents the HTTPS destination. A local-only run is Sensitive. An exact output page still uses the separate HighImpact `process.output` approval. A timeout or cancellation reports observed exit state. Session emergency stop uses the owned Job Object for lifecycle cleanup. [Process audit](SECURITY_AUDIT.md#findings-and-disposition)

- **Stream capture and output sharing**: `ProcessSessionRegistry` buffers up to **64 KiB** (65,536 bytes) per stream (`stdout` and `stderr`) using lossy UTF-8 decoding and records total byte counts and truncation flags (`StdoutTruncated`, `StderrTruncated`). Up to 128 process records (`MaxTrackedRecords = 128`) are retained per session registry (completed records are evicted oldest-first when full).
- **Local-first output and paged sharing**: By default (`shareOutputWithProvider = false`), `terminal.run` keeps captured text local (`outputHeldLocally = true`) and returns only IDs, exit code, duration, Job Object state, and byte/truncation/redaction counts to the model. When `shareOutputWithProvider = true`, model feedback caps `stdout` at 3,000 characters and `stderr` at 1,500 characters unless withheld. Explicit `process.output` requests return one page of **1 to 100 lines** (`startLine` 1..262,144), capped at 3,000 characters before redaction.
- **Best-effort secret scrubbing**: `ProcessExecutionService.ScrubOutput` applies non-backtracking regex patterns (PEM private keys, `Bearer` tokens, `sk-`/`gh*`/`github_pat_`/`AIza`/`xox*` prefixes, JWTs, and common `key=value` secret assignments), `knownCredential` line matching, and `EntryContent.LooksSecret` checks; window titles are similarly scrubbed and capped at 200 characters. Secret scrubbing is **heuristic and incomplete**: it cannot recognize every encoding, split secret, or domain-specific confidential string.
- **Executable SHA-256 pinning**: `CommandCatalog.PinExecutable` requires a fully qualified `.exe` path (<= 260 characters), rejects reparse segments and offline/directory/reparse attributes, opens the file for read without write sharing, checks `WindowsEntries.Canonical`, validates the `MZ` header, and records SHA-256, byte length, and `LastWriteUtc`. Validation and execution re-pin and reject binaries that changed on disk.
- **PID-reuse protection and protected targets**: `ProcessSessionRegistry` keeps each child's `SafeProcessHandle`, `GetProcessTimes` creation timestamp, and `QueryFullProcessImageNameW` path. Before `process.status`, `application.focus`, `application.close`, `process.stop`, or emergency-stop termination acts on a record, `WindowsProcessNative.VerifyProcessIdentity` confirms the handle still refers to the same creation time and image path. `WindowsProcessNative.IsProtectedTarget` blocks PIDs `<= 4`, KYNOVELT's own PID, access-denied processes, and critical Windows/security/host process names (`lsass`, `csrss`, `svchost`, `winlogon`, `dwm`, `taskmgr`, `msmpeng`, `aura.desktop`, `executionproof`, and others).
- **Graceful close vs HighImpact stop**: `application.close` (`Sensitive`) posts `WM_CLOSE` via `SendMessageTimeoutW` (`SMTO_ABORTIFHUNG`) and waits up to 2.5s (service clamps 250..10,000ms), truthfully reporting if the window stayed open (for example on an unsaved-work prompt). Forced termination uses `process.stop` (`HighImpact`), which terminates via verified `SafeProcessHandle` and confirms exit.
- **Isolation limitations**: Child processes launch via `CreateProcessW` with `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` (inheriting only explicit pipe handles when redirected) and a minimal allowlisted environment block (`SYSTEMROOT`, `WINDIR`, `TEMP`, `TMP`, `NUMBER_OF_PROCESSORS`, `PROCESSOR_ARCHITECTURE`, `ProgramFiles*`, `PATH`, and `NO_COLOR`/`DOTNET_*` flags). They are assigned suspended to a session Windows Job Object (`KILL_ON_JOB_CLOSE`, `DIE_ON_UNHANDLED_EXCEPTION`, `ACTIVE_PROCESS` limit 16) and verified with `IsProcessInJob` before resuming. **Windows Job Object containment provides lifecycle and process-count control only — it is NOT a filesystem, network, or credential sandbox.** Launched processes run with the current Windows user's permissions.
- **Coding workspace Git reuse**: Task 09's `ProjectGitService` reuses `WindowsProcessNative` (with extra safe `GIT_*`/`SSH_ASKPASS`/`GCM_INTERACTIVE` overrides in the allowlisted environment block), `ProcessSessionRegistry`, and `CommandCatalog.PinExecutable` / `VerifyPinned` for `-c`-hardened read-only `git.exe` inspection inside the verified `AuthorizedWorkspace` root, while general build, test, package, and shell runners remain disabled in `CommandCatalog` (`Enabled = false`). [Coding workspace](CODING_WORKSPACE.md) · [Git & build containment ADR](decisions/0013-git-and-build-containment.md)

[Terminal ADR](decisions/0009-terminal-and-process-control.md) · [Application ADR](decisions/0010-windows-application-control.md) · [Permission policy](PERMISSIONS.md) · [Threat model](THREAT_MODEL.md)

## Dedicated Native Codex process

Task 09A reuses the suspended `CreateProcessW` path with stdio handles explicitly inherited and a retained parent stdin pipe. The Codex process has its own one-process Job Object, verified image identity, fresh working and home directories, and no access to KYNOVELT terminal grants or process catalog IDs. Cancellation and shutdown close only this job. Job Objects provide lifecycle containment. Filesystem permissions and network access require distinct controls. Native commands are disabled. Project Git commands additionally opt out of Git's optional index refresh writes and retain the pinned root through child startup. [Native Codex](NATIVE_CODEX.md) ? [Git status refresh behavior](https://git-scm.com/docs/git-status#_background_refresh)
