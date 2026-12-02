# 0013. Harden read-only Git inspection and keep general build/test runners disabled

Accepted for Task 09.

## Context

Software project workflows often ask for Git status/diff inspection and build/test execution (`dotnet build`, `dotnet test`, `npm`). However, Git can execute arbitrary binaries through repository-local config (`core.fsmonitor`, `core.hooksPath`, `diff.external`, `credential.helper`, `core.sshCommand`, `safe.directory`), and Task 08 established that Windows Job Objects provide process lifecycle control only — not a filesystem, network, or credential sandbox. Before enabling any build or test runner in Task 09, AURA evaluated Windows OS containment mechanisms against real developer toolchains.

## Decision

### 1. Hardened read-only Git inspection (`ProjectGitService`)

Because `AuthorizedWorkspace` blocks dot-prefixed entries (keeping `.git` internals inaccessible to filesystem tools), Git inspection runs `git.exe` through the Task 08 process boundary (`CommandCatalog.PinExecutable` / `VerifyPinned`, `WindowsProcessNative` with `CreateProcessW`, `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`, sanitized environment block, and session `SafeJobHandle` verified via `IsProcessInJob`) with additional Git-specific hardening:

- **Sanitized Git environment**: Suppresses system/interactive/credential prompts via `GIT_CONFIG_NOSYSTEM=1`, `GIT_TERMINAL_PROMPT=0`, `GIT_ASKPASS=`, `SSH_ASKPASS=`, `GCM_INTERACTIVE=never`, and `GIT_PAGER=cat` inside the allowlisted environment block (never inheriting parent API keys or OAuth tokens).
- **Mandatory `-c` config overrides**: Every `git.exe` invocation prepends:
  `-c core.fsmonitor=false -c core.hooksPath= -c diff.external= -c core.pager= -c core.editor= -c core.askPass= -c credential.helper= -c core.sshCommand= -c protocol.allow=never -c protocol.ext.allow=never -c core.alternateRefsCommand= -c diff.guitool= -c merge.guitool= -c safe.directory=<canonicalScopeRoot>`
- **Non-reparse root match**: `AuthorizedWorkspace.Pin` verifies the non-reparse workspace root handle, and `git rev-parse --show-toplevel` must normalize and match `scope.Root` exactly (rejecting parent repositories, symlinked worktrees, or subpaths outside the authorized root).
- **Read-only subcommand allowlist**: Only `rev-parse --show-toplevel`, bounded `status`, `diff --no-ext-diff --no-textconv --no-color` (optional `--staged` and validated relative path), and bounded local `log` are permitted. All mutating, remote, config, worktree, and submodule commands (`add`, `commit`, `checkout`, `switch`, `restore`, `reset`, `clean`, `rm`, `mv`, `merge`, `rebase`, `tag`, `branch -D/-m`, `fetch`, `pull`, `push`, `clone`, `submodule`, `config`, `remote`, `worktree`, `gc`) are disabled.
- **Output bounds**: Streams are capped at 64 KiB via `ProcessSessionRegistry`/`ProcessExecutionService` and scrubbed with `ScrubOutput` + `EntryContent.LooksSecret` + `knownCredential`.

### 2. Windows containment evaluation for build and test runners

| Mechanism | Filesystem & user profile | Network & registry | Credentials & UI/child control | Toolchain compatibility (`.NET`/`MSBuild`/`NuGet`/`Git`/`Node`/`Python`) & admin |
| --- | --- | --- | --- | --- |
| **Low Integrity** (`SetTokenInformation` + `TokenIntegrityLevel` `S-1-16-4096`, `NO_WRITE_UP`, `NEW_PROCESS_MIN`) | Blocks writes to Medium/High objects (`NO_WRITE_UP`), but **does not block reading** Medium-integrity user profile files (`.ssh`, `.aws`, `LocalAppData\AURA`, source secrets). Writes to Medium project folders, `%TEMP%`, and NuGet caches fail unless re-ACL'd Low. | **No network isolation.** Registry writes above Low are blocked; reads on Medium keys remain allowed. | Cannot block user-level DPAPI or Credential Manager reads. UIPI blocks window messages to higher-IL windows. Child inherits Low IL. No admin required to lower own token. | Breaks writes in `dotnet build`, NuGet, Git, Node, and Python unless caches/targets are lowered to Low, while still allowing Medium secret reads. Insufficient alone. |
| **Restricted Tokens** (`CreateRestrictedToken` / `SaferComputeTokenFromLevel`) | Dual access check (`SidsToRestrict` + enabled SIDs) and `DENY_ONLY` (`SidsToDisable`). Unless the user SID is restricted/disabled and every SDK, toolchain, and project path is re-ACL'd for a custom restricting SID, standard user/Users DACLs still leak reads or break tools. | **No network isolation.** Registry obeys the same DACL dual-check. | Removing the user SID or disabling privileges shrinks surface, but retaining the user SID still exposes DPAPI/Credential Manager; blocking `SendMessage`/`PostMessage` desktop attacks requires a separate `lpDesktop`. Deriving from own token via `CreateProcessAsUser` needs no admin (`SE_ASSIGNPRIMARYTOKEN_NAME` bypassed); `SANDBOX_INERT` / `SAFER_TOKEN_MAKE_INERT` requires `LocalSystem`/`TrustedInstaller`. | Fragile: restricting SIDs break `.NET SDK`, `MSBuild`, `NuGet`, `Git`, `Node`, and `Python` unless runtime, cache, and temp paths are explicitly ACL'd, while network remains unrestricted. |
| **AppContainer / LPAC** (`CreateAppContainerProfile` + `PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES`, optional `ALL_APPLICATION_PACKAGES_POLICY`) | Virtualized `Packages\<AC>\AC` storage; no generic `%USERPROFILE%` access. Standard AppContainer can still read paths ACL'd to `ALL APPLICATION PACKAGES` (`S-1-15-2-1`); LPAC drops `S-1-15-2-1` but breaks runtimes lacking explicit ACLs. | **Network blocked by default** unless `internetClient` / `privateNetworkClientServer` capabilities are granted. Registry writes virtualized to per-app hive; `HKLM` writes blocked. | **Strong boundary**: blocks host user DPAPI, Windows Credential Manager, and global desktop windows (UIPI/window isolation). Children inherit container token. No admin required via broker `CreateProcessW` (`EXTENDED_STARTUPINFO_PRESENT`), with `LOCALAPPDATA` and handle-list care. | **Major incompatibilities for general builds**: `MSBuild` out-of-process worker nodes (`MSBuild.dll /nodemode:1`) rely on named pipes (`\\.\pipe\MSBuild<pid>`) whose DACLs and object-namespace isolation fail across containers; NuGet/npm/pip caches in `%USERPROFILE%` are unreachable without per-package NTFS ACL edits or `internetClient` (which reopens exfiltration); Git/Node/Python require user-profile/SDK paths. |

### 3. Policy decision on build, test, package, and shell runners

Because none of Low Integrity, Restricted Tokens, or AppContainer/LPAC can safely and reliably contain arbitrary build/test/package pipelines on standard-user Windows without either breaking toolchain IPC/caches or reopening broad filesystem/network paths, `dotnet-build`, `dotnet-run`, `dotnet-test`, `npm`, `python`, `node`, `cmd`, `powershell`, `pwsh`, `wscript`, and `cscript` remain **disabled by policy** in `CommandCatalog` (`Enabled = false`). `BuildTestPolicyStatus` explicitly reports `BuildEnabled = false` and `TestEnabled = false`.

## Consequences

- Task 09 provides safe local Git status and diff inspection without executing repository hooks, external diff tools, SSH commands, or credential helpers.
- Build and test verification remain visibly unverified (`FilesystemVerified` rather than `BuildVerified`/`TestVerified`) with an explicit UI policy notice rather than shipping an incomplete or misleading sandbox.
- Enabling confined build/test execution in a future milestone will require a dedicated contained runner design (such as brokered LPAC/AppContainer or VM/container isolation with vetted cache/IPC handling) and separate verification.

[Coding workspace reference](../CODING_WORKSPACE.md) · [Terminal ADR](0009-terminal-and-process-control.md) · [Threat model](../THREAT_MODEL.md)
