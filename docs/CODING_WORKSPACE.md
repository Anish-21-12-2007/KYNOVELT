# Coding and software project workspaces

Task 09 adds a read-first software project workspace experience on top of KYNOVELT's authorized filesystem, recovery journal, and vetted process execution boundaries. Models cannot run arbitrary shells, package managers, or build/test runners.

Task 18D.1 adds [Editor and typed CLI](EDITOR_AND_TYPED_CLI.md), not a new authority or command runner. The editor saves a bounded, immutable local draft with a complete diff, exact identity and digests, HighImpact approval in every mode, and the same `CommitJournaledFileEdit` path as provider patches. It checks for external changes without watching untrusted directories. The CLI creates a task with one registered operation and its exact existing workspace grant. Search and diff stay HighImpact; local output does not impersonate an approved provider destination. The underlying project session and recovery view correlate the common task/action IDs and verification evidence.

## Trusted project selection and recent projects

- **Single active root per objective**: Opening a project uses the trusted Windows folder picker (`AuthorizedWorkspace.Open(path, writable)`) to grant one fixed local NTFS directory outside protected user/system/authentication locations (`UserProfile` itself, `.ssh`, `.aws`, `.azure`, `.codex`, `.claude`, `.gemini`, `.kube`, `.gnupg`, `LocalApplicationData\KYNOVELT`, `Windows`, `ProgramFiles`, etc.) with `<= 240` absolute path characters and non-reparse root verification.
- **Create under an active writable root**: When a writable workspace is already granted, the user can create a starter project subfolder and manifest inside `scope.Root` using exclusive no-overwrite creation (`FileCreate.ValidateLeaf` and `WindowsEntries`).
- **Non-secret recent-project metadata**: `LocalState.RecentProjects` stores up to `24` `SavedProject(Id, Name, RootPath, Kind, LastOpenedUtc)` records validated by `LocalStore.Validate` (`Id != Guid.Empty`, `Name <= 120`, `RootPath <= 240` and fully qualified, `Kind <= 64`, no control characters, unique `Id`s and case-insensitive `RootPath`s).
- **No restored authority**: `SavedProject` stores zero permission or execution fields (`Writable`, grants, terminal toggles, and approval receipts are never persisted). On startup, `ActiveWorkspace` stays unset; reopening a recent project requires an explicit user choice (**Open read-only** or **Open read/write**).

## Supported project types and local markers

`ProjectDetector` inspects root and bounded child manifests through `AuthorizedWorkspace` + `EntryLease` + `WindowsEntries` without ever executing project scripts, build targets, or package-manager hooks:

| Project kind | Primary markers inspected | Safe static inspection |
| --- | --- | --- |
| `C#/.NET` | `.slnx`, `.sln`, `.csproj` | Bounded XML read (`<= 256 KiB`) for `TargetFramework` / `TargetFrameworks` / SDK attributes |
| `JS/TS` | `package.json`, `tsconfig.json` | Bounded JSON read (`<= 256 KiB`) for framework and toolchain hints (e.g. React, Next, Vite, TypeScript) |
| `Python` | `pyproject.toml`, `requirements.txt` | Bounded text manifest read |
| `Java` | `pom.xml`, `build.gradle` | Bounded manifest presence and text read |
| `C/C++` | `CMakeLists.txt` | Bounded manifest presence and text read |
| `HTML/CSS/Web` | `index.html`, `.html`, `.css` | Extension and entry-page presence |
| `Generic` | `README*` or ordinary text/source files | Fallback when recognizable files exist without a specialized project manifest |
| `Unknown` | Empty or inconclusive workspace | Reported truthfully when no markers or supported files are found |

Git presence is checked safely through `ProjectGitService` (`git rev-parse --show-toplevel` matched against `scope.Root`), because `AuthorizedWorkspace` blocks dot-prefixed entries such as `.git` from filesystem tools and indexing.

## Bounded local indexing and excluded directories

`ProjectIndexer` builds an in-memory index strictly through `AuthorizedWorkspace`, `EntryLease`, and `WindowsEntries` (inheriting fixed NTFS, `<= 240` path length, `<= 12` relative components, non-reparse, no Alternate Data Streams, and protected-name enforcement):

- **Default exclusions**: `node_modules`, `bin`, `obj`, `.venv`, `venv`, `__pycache__`, `dist`, `build`, `out`, `target`, `.git`, `TestResults`, and `.vs`, plus dot-prefixed and protected authentication/staging names.
- **Deterministic bounds**: Traversal enforces bounded depth, file count, per-file read limit (`EntryContent.MaxTextFile` = `256 KiB`), total scanned bytes, and cancellation.
- **Binary and secret skipping**: Non-UTF-8/UTF-16-BOM or control-character binaries are skipped cleanly (`EntryContent.Decode`). Files matching `EntryContent.LooksSecret` or known session credentials are withheld from text search and preview, and matched preview lines are scrubbed (`ProcessExecutionService.ScrubOutput`) and length-capped.
- **Local-only interaction**: Browsing the tree, searching filenames or text locally, and viewing the 1-based line-numbered source preview in the **Projects** view make zero provider network calls.

## Bounded context management and `HighImpact` external sharing

Task 13B uses the selection to prepare a one-objective context review. The host displays the exact bounded content and destination and requests a HighImpact receipt before sending. It forwards the reviewed snapshot even if a file changes during review. The selection checkbox resets for the next objective. [Context approval](SECURITY_AUDIT.md#findings-and-disposition)

- **User-selected bounded context**: `ProjectContextBuilder` implements `IProjectWorkspaceContext` (`KYNOVELT.Core`) to pack user-selected `(RelativePath, StartLine, EndLine)` slices into a `ProjectContextSnapshot` within `AgentLimits.Default.MaxContextBytes` (`192 KiB` UTF-8). Secret-looking or known-credential files are placed in `ExcludedFiles` rather than `Items`.
- **Explicit opt-in and destination disclosure**: Sending project context with a Chat objective is off by default. When enabled, the UI displays the selected file count, exact UTF-8 byte usage against `192 KiB`, and the active profile's HTTPS destination (`ApprovedDestination`) before submission.
- **Model-initiated reads remain `HighImpact`**: Model tools that return file contents or repository diffs to a provider (`project.search_text`, `project.git_diff`, alongside `file.read`) carry `Risk.HighImpact`, are omitted unless an `approvedReadDestination` is active, and require explicit per-action approval even in `FullAccess` mode.

## Code editing, deterministic diffs, and verification status

`ProjectTool` registers coding workspace tools alongside `FilesystemTool` (`RequiredCapability = "native-functions"`, `additionalProperties = false`):

| Tool (`WireName`) | Arguments | Risk | Availability | Independent check |
| --- | --- | --- | --- | --- |
| `project.overview` (`project_overview`) | None | `Routine` | Always when project tools registered | `ProjectOverviewEvidence` (detected kind, manifest count, indexed count, build runner state) |
| `project.search_text` (`project_search_text`) | `query`; optional `path`, `extension`, `limit` | `HighImpact` | Omitted unless `approvedReadDestination != null` | `ProjectSearchEvidence` (query hash, files scanned, match count, redacted count) |
| `project.git_status` (`project_git_status`) | None | `Routine` | Always when project tools registered | `ProjectGitStatusEvidence` (verified repo root, branch, changed count, `InJobObject`) |
| `project.git_diff` (`project_git_diff`) | Optional `path`, `staged` | `HighImpact` | Omitted unless `approvedReadDestination != null` | `ProjectGitDiffEvidence` (staged flag, diff bytes, truncation, `InJobObject`, redaction) |
| `project.patch` (`project_patch`) | `path`, `sha256`, `replacement`, plus (`startLine` & `endLine`) or `oldText` | `Sensitive` | Omitted unless `scope.Writable && journal != null` | `ProjectPatchEvidence` (method, identity, new SHA-256, `RecoveryId`, lines replaced) |

- **Zero alternate write path**: `project.patch` validates the file identity, pre-edit SHA-256, non-secret text (`<= 256 KiB`), and `replacement` (`<= 16 KiB`), requires a complete bounded `ProjectDiff`, and commits exclusively through `FilesystemTool`'s journaled two-step no-overwrite rename path (`RecoveryJournal` + `WindowsEntries`), preserving `RecoveryId` in `ToolFeedback.From`. A line-range patch does not normalize a file with mixed endings; use a unique exact `oldText` instead.
- **Deterministic diffs and recovery**: `ProjectDiff` computes line-based `Context`, `Added`, and `Removed` hunks and unified diff text (`--- a/...`, `+++ b/...`, `@@ ... @@`). `ProjectChangeTracker` correlates `RecoveryJournal` records and session actions so the user can review diffs and invoke `filesystem.recover` (`HighImpact`) from the **Projects** view.
- **Truthful verification states**: Change tracking distinguishes `Proposed`, `Approved`, `Applied`, `FilesystemVerified`, `BuildVerified`, `TestVerified`, `PartiallyCompleted`, `Rejected`, and `Uncertain`. Because build and test runners are disabled in Task 09, a verified patch reaches `FilesystemVerified` and never claims `BuildVerified` or `TestVerified`.

## Safe Git inspection

Task 13B limits native inspection to a local physical `.git` directory using a supported config subset. It screens metadata for alternate, linked and unsupported paths, disables global/system configuration and native helpers, and runs with explicit local Git and worktree paths. Whole diffs include only inspected, eligible literal paths and fail closed if an emitted patch header cannot be bound to them. An unsupported repository returns a local inspection error. [Git findings and limitations](SECURITY_AUDIT.md#findings-and-disposition)

`ProjectGitService` exposes read-only repository status and diff inspection using the Task 08 process boundary (`WindowsProcessNative` with `CreateProcessW`, `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`, sanitized allowlisted environment plus `GIT_CONFIG_NOSYSTEM=1`, `GIT_TERMINAL_PROMPT=0`, `GIT_ASKPASS=`, `SSH_ASKPASS=`, `GCM_INTERACTIVE=never`, `GIT_PAGER=cat`, session `SafeJobHandle` verified with `IsProcessInJob`, and `CommandCatalog.PinExecutable` / `VerifyPinned` on `git.exe`):

- **Strict `-c` hardening**: Every invocation uses `--no-optional-locks` and prepends `-c core.fsmonitor=false -c core.hooksPath= -c diff.external= -c core.pager= -c core.editor= -c core.askPass= -c credential.helper= -c core.sshCommand= -c protocol.allow=never -c protocol.ext.allow=never -c core.alternateRefsCommand= -c diff.guitool= -c merge.guitool= -c safe.directory=<canonicalScopeRoot>`.
- **Non-reparse root verification**: `git rev-parse --show-toplevel` is checked against the pinned `scope.Root` (`AuthorizedWorkspace.Pin`), rejecting parent repositories, escaped worktrees, or symlinked roots.
- **Read-only allowlist**: Only `rev-parse --show-toplevel`, bounded `status`, `diff --no-ext-diff --no-textconv --no-color`, and bounded local `log` are permitted; all mutating, remote, submodule, worktree, and config commands (`add`, `commit`, `checkout`, `switch`, `restore`, `reset`, `clean`, `rm`, `mv`, `merge`, `rebase`, `tag`, `branch -D/-m`, `fetch`, `pull`, `push`, `clone`, `submodule`, `config`, `remote`, `worktree`, `gc`) are disabled.

## Build and test containment policy

Task 13A retained the build restriction. Fixed project arguments cannot bound transitive MSBuild imports, test assemblies and child tools. KYNOVELT added no root-only trusted exception. [Release boundary evaluation](RELEASE_READINESS.md#evaluated-limits)

General build, test, package, and shell runners (`dotnet-build`, `dotnet-run`, `dotnet-test`, `npm`, `python`, `node`, `cmd`, `powershell`, `pwsh`, `wscript`, `cscript`) remain **disabled by policy** in `CommandCatalog` (`Enabled = false`). `BuildTestPolicyStatus` reports `BuildEnabled = false` and `TestEnabled = false`. A specific verified file change displays its own read-back result. Windows Job Objects provide process lifecycle containment, while the standard-user alternatives evaluated in Task 09 had read isolation or compatibility limitations.

## Native Codex in Projects

**Projects → Native Codex** checks the installed app-server and shows its separate account and model catalog controls. Existing project selection, indexing and context remain on the KYNOVELT side. No selected root, project snapshot, proposal or source is sent to the native process. `IProjectWorkspaceContext` and `ICodingTaskRunner` remain the provider-independent boundary for a future production coding runner. The Task 09A offline demonstration uses a synthetic protocol peer to supply a patch to the existing `project.patch` tool. KYNOVELT validates original bytes and identity, requires the same immutable review, journals prior content, verifies read-back and displays the deterministic diff. [Native Codex](NATIVE_CODEX.md)

[Project detection & indexing ADR](decisions/0011-project-detection-and-indexing.md) · [Context & change review ADR](decisions/0012-project-context-and-change-review.md) · [Git & build containment ADR](decisions/0013-git-and-build-containment.md) · [Task 09A boundary ADR](decisions/0014-task09a-coding-agent-boundary.md)
