# 0011. Detect and index coding workspaces deterministically without script execution

Accepted for Task 09.

## Context

Software project assistance requires identifying a project's language/framework markers and searching or previewing its source files without introducing alternate filesystem paths, executing untrusted project manifests, hanging on generated dependency trees (`node_modules`, `bin`, `obj`), or leaking local credentials.

## Decision

1. **Reuse `AuthorizedWorkspace` as the sole filesystem boundary**
   `ProjectDetector` and `ProjectIndexer` open directories and files exclusively through `AuthorizedWorkspace`, `EntryLease`, `WindowsEntries`, and `EntryContent`. All Task 07 invariants remain active: fixed local NTFS volumes, `<= 240`-character workspace paths, `<= 12` relative path components, non-reparse segment validation, default-stream-only reads (no Alternate Data Streams), and protected-name rejection (including dot-prefixed entries such as `.git`, key extensions, and staging artifacts).

2. **Deterministic local detection without executing project code**
   Project type detection inspects filenames and bounded manifest data (`<= 256 KiB` strict UTF-8 or BOM-marked UTF-16) using safe static parsers only:
   - **C# / .NET**: `.slnx`, `.sln`, `.csproj` (XML inspection for `TargetFramework`, `TargetFrameworks`, and SDK markers).
   - **JavaScript / TypeScript**: `package.json`, `tsconfig.json` (JSON inspection for dependencies/tooling such as React, Next, Vite, TypeScript).
   - **Python**: `pyproject.toml`, `requirements.txt`.
   - **Java**: `pom.xml`, `build.gradle`.
   - **C / C++**: `CMakeLists.txt`.
   - **HTML / CSS / Web**: `index.html`, `.html`, `.css`.
   - **Generic / Unknown**: `Generic` when `README*` or ordinary supported files exist without a specialized manifest; `Unknown` when the workspace is empty or inconclusive.
   - **Git repository marker**: Checked through `ProjectGitService` (`git rev-parse --show-toplevel` matched against pinned `scope.Root`) rather than reading `.git` internals through the filesystem tool boundary.
   AURA never runs MSBuild, NuGet restore, `npm` scripts, Python setup hooks, or editor plugins during project detection.

3. **Non-secret recent project metadata with no restored authority**
   `LocalState.RecentProjects` persists only `SavedProject(Id, Name, RootPath, Kind, LastOpenedUtc)` (up to 24 unique entries validated by `LocalStore.Validate`). No `Writable` flag, `AuthorizedWorkspace` grant, terminal toggle, or approval receipt is saved or restored on startup.

4. **Bounded directory traversal and default exclusions**
   `ProjectIndexer` skips noisy/generated directories by default (`node_modules`, `bin`, `obj`, `.venv`, `venv`, `__pycache__`, `dist`, `build`, `out`, `target`, `.git`, `TestResults`, `.vs`) as well as protected names, enforces maximum depth, maximum indexed files, per-file byte limit (`EntryContent.MaxTextFile` = `256 KiB`), total scan byte limit, and cooperative cancellation.

5. **Graceful binary and secret skipping**
   Files failing `EntryContent.Decode` (invalid UTF-8/UTF-16 or non-whitespace control characters) are skipped as binaries without failing indexing. Files matching `EntryContent.LooksSecret` or known session credentials are withheld from text search and line-numbered previews, and matched search snippets are scrubbed (`ProcessExecutionService.ScrubOutput`) and length-capped while reporting redacted/skipped counts truthfully.

## Consequences

- Local project browsing, file search, and line-numbered previews work reliably on real software repositories with predictable memory and latency bounds and zero external network calls.
- Because `AuthorizedWorkspace` excludes dot-prefixed entries globally, dotfiles (`.env`, `.gitignore`, `.git/`) are never exposed through workspace file indexing or `project.search_text`.
- Secret filtering remains heuristic and cannot detect every obfuscated, encoded, or domain-specific secret.

[Coding workspace reference](../CODING_WORKSPACE.md) · [Authorized filesystem ADR](0008-authorized-filesystem.md)
