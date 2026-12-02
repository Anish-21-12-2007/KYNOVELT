# 0009. Confine vetted terminal commands with direct process creation and Job Objects

Accepted for Task 08.

## Process execution and environment boundary

Launch cataloged executables directly with `CreateProcessW` (`lpApplicationName` set to the validated executable path and `CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT`, plus `CREATE_NO_WINDOW` for terminal commands) rather than invoking `cmd.exe` or `UseShellExecute`. Build command lines using explicit Windows argument quoting without shell interpretation.

When redirecting standard streams (`stdout`, `stderr`, and closed `stdin`), create non-inheritable anonymous pipes, mark only the child ends inheritable, and restrict inheritance with `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` (`InitializeProcThreadAttributeList` / `UpdateProcThreadAttribute`). Close parent copies of the child pipe ends and the `stdin` write handle immediately after `CreateProcessW` returns so EOF propagates cleanly. Construct an allowlisted Unicode environment block (`SYSTEMROOT`, `WINDIR`, `TEMP`, `TMP`, `NUMBER_OF_PROCESSORS`, `PROCESSOR_ARCHITECTURE`, `ProgramFiles`, `ProgramFiles(x86)`, `ProgramW6432`, a minimal `PATH` containing `SystemDirectory` and the executable's directory, and `DOTNET_CLI_TELEMETRY_OPTOUT=1`, `DOTNET_NOLOGO=1`, `NO_COLOR=1`) so parent environment variables, API keys, and OAuth tokens are never inherited by child processes.

## Command authorization and binary pinning

Authorize only commands defined in the trusted `CommandCatalog`. Enabled default entries are strictly non-interactive inspection commands (`dotnet-version`, `dotnet-sdks`, `dotnet-runtimes`, `dotnet-info`, `git-version`, `system-hostname`) with `AllowExtraArguments = false`. Interactive shells (`cmd`, `powershell`, `pwsh`, `python`, `node`, `wscript`, `cscript`) and build/run/test/package runners (`npm`, `dotnet-build`, `dotnet-run`, `dotnet-test`) remain disabled by policy with explicit `DisabledReason` messages.

`TerminalTool.Validate` produces an immutable `ActionDetails` proposal binding the command ID, canonical executable path, SHA-256 digest, validated arguments, resolved working directory, and clamped timeout. Working directories require an active `workingDirectoryRoot` validated through `AuthorizedWorkspace.Open(..., writable: false)` and `EntryLease.AbsoluteDirectory`, or fall back to `Environment.SystemDirectory`. `CommandCatalog.PinExecutable` and `VerifyPinned` reject non-`.exe` files, paths over 260 characters, reparse-point segments, missing `MZ` headers, or binaries modified on disk between validation and execution.

## Windows process containment evaluation

Attach each suspended child process to a session `SafeJobHandle` configured with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, `JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION`, and `JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 16`, verify membership via `IsProcessInJob`, and only then call `ResumeThread`. If Job Object assignment or verification fails, terminate the suspended child before returning; if `terminal.run` ever observes `!InJobObject`, report `ExecutionStatus.Unverified`.

Stronger OS containment (such as AppContainer, restricted tokens, or network/filesystem virtualization) is **deferred** because running arbitrary commands, shells, and build pipelines safely requires full OS isolation and separate verification. Limiting Task 08's enabled catalog to vetted read-only inspection binaries keeps risk proportional to Job Object containment until a future isolation milestone.

## Cancellation and emergency stop

`terminal.run` enforces per-entry timeouts (`DefaultTimeoutSeconds` / `MaxTimeoutSeconds`) and cooperative task cancellation via `RegisterWaitForSingleObject` on the retained `SafeProcessHandle`. On timeout or cancellation, `ProcessExecutionService` verifies process identity and protected-target guards before calling `TerminateProcess` and waiting briefly for exit.

`ProcessSessionRegistry` implements `IEmergencyStop`. Calling `Stop()` latches `emergencyStopped` (blocking further launches until explicit reset or a new session), calls `TerminateJobObject` on the session Job Object, and terminates any remaining running tracked processes whose handle identity still matches and that are not protected targets.

## Output confidentiality and known limitations

- **Bounded local capture and opt-in sharing**: `ProcessSessionRegistry` captures at most 64 KiB per stream (`stdout` and `stderr`) using lossy UTF-8 decoding. By default (`shareOutputWithProvider = false`), `terminal.run` retains captured output locally and sends only process metadata and byte/truncation/redaction counts to the model. Reading captured output into a provider request requires `process.output` (`Risk.HighImpact`), an explicit `approvedOutputDestination`, and bounded paging (1–100 lines, capped at 3,000 characters).
- **Heuristic redaction limits**: `ProcessExecutionService.ScrubOutput` applies non-backtracking regexes (private keys, `Bearer`, common token prefixes, JWTs, `key=value` secrets), exact `knownCredential` matching, and `EntryContent.LooksSecret` line redaction/withholding. This is best-effort defense in depth and cannot detect encoded, split, obfuscated, or arbitrary confidential output.
- **Known sandbox limitations**: A Windows Job Object with `KILL_ON_JOB_CLOSE` and `ACTIVE_PROCESS` limits controls process tree lifetime and count only. It is **not** a filesystem, network, registry, or credential sandbox; any launched process inherits the Windows user's access rights. Every tool preview states this limitation explicitly.

[Tool surface and bounds](../TERMINAL_AND_APPLICATIONS.md) · [Permission policy](../PERMISSIONS.md) · [Threat model](../THREAT_MODEL.md)
