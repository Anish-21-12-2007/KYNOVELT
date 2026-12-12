# Unified desktop and developer tasks in 3.0.0

A tool-enabled desktop conversation can inspect files, make edits, run a build, open the result and check the screen within one task. The host supplies tools and permissions on each turn. The provider can request actions through the existing dispatcher. It cannot grant itself access.

## How to use it

Choose a writable project for project work. In Full Access with no project open, relative paths start at the Windows user profile. Use `Desktop`, `Downloads`, `Documents` and `Pictures` for the Windows known folders. A redirected Desktop follows the Windows setting. In another permission mode select a workspace before using developer tools. A read-only project has no write or command tools. Computer Use and vision require their own enabled capabilities.

For example, ask KYNOVELT to create a small site in a project, run its checks, correct any failures, open the preview in Edge, verify its appearance and stop the local server. Open the activity row to inspect each command, status, bounded output, file patch or capture size.

## What the host checks

- `fs.list`, `fs.glob` and `fs.grep` use bounded traversal, common local ignore patterns and generated-directory exclusions. `fs.read` returns numbered lines. Searches can truncate. Narrow the folder or pattern if needed.
- `fs.write` and `fs.mkdir` can create parents. `fs.patch` accepts a unique replacement or a single-file unified diff. Edits check the original identity and hash, journal the replacement and verify the result. Existing files need available recovery storage.
- `fs.copy` and `fs.move` require an unused destination under a common authorized root. `fs.delete` requires review and moves the entry to recovery. The file tools reject protected locations and reparse traversal.
- `cli.run` captures both streams, exit status, duration and timeout. Native developer commands run directly from installed executables. PowerShell handles supported literal built-ins. The optional cmd shell accepts literal echo, version and exit commands. File aliases use the checked file operations. Shell expansion, arbitrary command chains and inline programs are restricted.
- `cli.background_start` returns a session job ID. Read `cli.background_logs` and check the actual service before claiming readiness. Use `cli.background_stop` to close the job. Stop, conversation teardown and shutdown also terminate managed jobs. The default timeouts are 120 seconds for foreground commands and one hour for background jobs.
- A unified task has a maximum of 40 provider turns, 60 requested actions, eight failures and 20 minutes. A failed command returns bounded diagnostics for a repair and a fresh check. A screenshot verifies what was captured. It does not establish that every requested interaction succeeded.

## Full Access

Use Full Access only with trusted projects and dependencies. The host checks command forms, executable identity, working directory and explicit path restrictions. A Windows Job Object controls process lifetime. It provides no filesystem, credential or network isolation for code executed by a build, dependency or script. Those programs run with the user's Windows permissions. Routine commands, file contents, bounded output and enabled monitor captures may go to the selected provider without another prompt. CLI output and raw command targets are excluded from saved action records.

The host can launch ordinary installed GUI apps in Full Access. Named Chrome profiles can be resolved from local profile metadata. If a name is ambiguous, use the visible picker. Explicit screenshot requests in Full Access save a verified PNG under Pictures in `KYNOVELT Screenshots`. Ordinary observation remains separate from saving.

## Reproducing verification

Run from the repository root on an interactive Windows desktop with the .NET 10 SDK. Leave the display available for the WPF tests.

```powershell
dotnet build KYNOVELT.slnx -c Debug
dotnet build KYNOVELT.slnx -c Release
dotnet test KYNOVELT.slnx -c Release
dotnet test tests/KYNOVELT.Desktop.Layout.Tests/KYNOVELT.Desktop.Layout.Tests.csproj -c Release
```

The unified fixture uses an offline provider, real files, a real process tree, a local WPF preview of the HTML/CSS/JS fixture and a physical screen capture. It checks the rendered sample color and child exit. It exercises no external inference service or signed-in browser account.
