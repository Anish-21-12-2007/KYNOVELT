# 0012. Separate local project inspection from HighImpact sharing and journaled patches

Accepted for Task 09.

## Context

In a coding workspace, users need fast local visibility (tree browsing, text search, line-numbered previews, diffs, and change history) without leaking source code or secrets to an external provider, while any model-initiated read or file modification must honor AURA's permission policy, recovery journal, and truthful verification guarantees.

## Decision

1. **Strict boundary between local inspection and external transmission**
   - **Local-only operations**: Opening a workspace, indexing, local filename/text search, line-numbered preview, local `ProjectGitService` inspection, and `ProjectChangeTracker` diff review run locally in-process and never contact a model provider.
   - **User-controlled Chat context (`ProjectContextBuilder`)**: Implements `IProjectWorkspaceContext` (`KYNOVELT.Core`) to pack only explicitly selected `(RelativePath, StartLine, EndLine)` slices within `AgentLimits.Default.MaxContextBytes` (`192 KiB` UTF-8). Sharing context with Chat defaults to **off**; enabling it displays exact selected item count, byte usage, and the active profile's HTTPS destination (`ApprovedDestination`).
   - **Provider-initiated reads preserve Task 07 `Risk.HighImpact`**: `project.search_text` and `project.git_diff` are registered with `Risk.HighImpact` and omitted from tool declarations unless `approvedReadDestination` is configured. Even in `FullAccess` mode, every invocation requires explicit user approval naming the target and destination. `project.overview` and `project.git_status` are `Risk.Routine` and return structural metadata without raw file contents or diff hunks.

2. **Heuristic secret filtering with explicit limits**
   `ProjectContextBuilder`, `ProjectIndexer`, and `ProjectTool` withhold files/lines matching `EntryContent.LooksSecret` or known session credentials and record withheld paths in `ProjectContextSnapshot.ExcludedFiles` or redacted counts in evidence. This filtering is explicitly documented as best-effort defense in depth: regex and known-credential checks cannot detect split, encoded, encrypted, or custom-format secrets.

3. **Shared `FilesystemTool` journaled execution for `project.patch`**
   `project.patch` (`Risk.Sensitive`, registered only when `scope.Writable && journal != null`) accepts `path`, pre-edit `sha256`, `replacement` (`<= 16 KiB`), and either a 1-based inclusive line range (`startLine`, `endLine`) or an exact unique `oldText` match. `Validate` pins the file identity, checks `sha256` and non-secret text (`<= 256 KiB`), and generates a deterministic `ProjectDiff` preview in `ActionDetails.ReviewPreview`. Execution delegates strictly to `FilesystemTool`'s shared handle-relative edit path: `RecoveryJournal.Begin` -> staged temp file -> `WindowsEntries.Rename` without overwrite -> independent reopen and SHA-256 verification -> `RecoveryJournal.Complete`. `ProjectPatchEvidence` carries `RecoveryId`, which `ToolFeedback.From` preserves for verified outcomes.

4. **Deterministic diffing and truthful verification states**
   `ProjectDiff` produces deterministic line-based `Context`/`Added`/`Removed` hunks and unified diff text (`<= 256 KiB` / bounded line count, flagging `Truncated` when capped) for both pre-apply review and post-apply `ProjectChangeTracker` comparison against `RecoveryJournal` objects. `ProjectChangeTracker` distinguishes `Proposed`, `Approved`, `Applied`, `FilesystemVerified`, `BuildVerified`, `TestVerified`, `PartiallyCompleted`, `Rejected`, and `Uncertain`. Because build and test execution are disabled by policy in Task 09, verified edits stop at `FilesystemVerified` and never report `BuildVerified` or `TestVerified`.

## Consequences

- No alternate file-writing implementation exists outside `FilesystemTool` and `RecoveryJournal`, preserving Task 07's non-overwrite rename, recovery, and conflict checks.
- Task 07's `HighImpact` guarantee holds uniformly across `file.read`, `project.search_text`, `project.git_diff`, `process.output`, and recovery/trash actions.
- Users always see an honest distinction between verified disk writes and unverified build/test status.

[Coding workspace reference](../CODING_WORKSPACE.md) · [Authorized filesystem ADR](0008-authorized-filesystem.md) · [Permission policy](../PERMISSIONS.md)
