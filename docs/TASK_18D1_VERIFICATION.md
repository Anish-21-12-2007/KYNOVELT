# Task 18D.1 Editor and typed CLI verification

6 December 2026. Work is local on the inherited V1.1.0 checkout at published baseline `edfd6e76ed2eb809854bb66c06af021cc20fa580`. Intake matched 77 modified tracked paths and 52 untracked paths, with nothing staged. The 713-test 18C.3B evidence remains historical; it does not verify the new binaries. [18C.3C open acceptance](TASK_18C3C_VERIFICATION.md)

## Implementation checkpoint

- Native WPF Editor uses the existing project picker, bounded file tree and text search. Open tabs retain independent session drafts and undo stacks. Source provides line numbers, language highlighting, local find, go-to-line and selected-line project context. Search results open at the matching line. Dirty drafts are neither persisted nor sent to the provider.
- Exact diffs precede local saves. A local-only HighImpact save passes through the shared dispatcher and journal, revalidates identity and SHA-256, and independently verifies the new file and recovery backup. Supported UTF-8/UTF-16 BOM status and uniform line endings are preserved; mixed-ending files are read-only in the Editor. A stale version leaves the disk and draft intact.
- Typed CLI maps six operations to the existing broker. It displays bounded local results and session command history, and uses the shared approval, cancel and Emergency Stop flow. It does not start a shell or a build runner. Work Mode can reach the same project tools while Computer Use remains off; selected editor ranges still require explicit destination-bound transfer review.
- Reference source studied: Hermes Agent terminal and diff presentation; Dodaios host approval bridge; the voice-agent reference bounded-loop guard; public Codex patch preparation, command/result correlation and review design from the existing pinned research. No reference framework code or binaries were copied. The pinned WPF control is separately attributed in [Third-party notices](THIRD_PARTY.md).

## Functional evidence and review

| Case | Independent check |
| --- | --- |
| Open, search and navigate | Synthetic files were indexed and found by literal text in two source files. A separate rendered WPF fixture opened a C# file with syntax highlighting, line numbers and an independent in-memory draft. |
| Review, save and recover | A HighImpact review remained mandatory under Full Access. Before approval the file bytes were unchanged; after approval the UTF-16 BOM and CRLF bytes matched the expected complete file. The recovery entry reached `FilesystemVerified`; an independently reviewed restoration returned the original bytes. |
| Conflict and draft protection | An external write after review opened was preserved when the user approved the stale proposal; the unsaved draft remained in memory. Explicit discard was required to reload it. Workspace/conversation switches did not silently discard drafts. Read-only roots, traversal, protected/reference paths, binary, oversized and mixed-format cases exercised their restrictions. |
| Typed operations | Real local Git status and working-tree diff, two-file search and valid/invalid manifest diagnostics produced local output. Canceling a pending diff invalidated its receipt. Accepted argument tails were literal; shell, chained commands, test and install verbs were rejected. |
| Shared Work | A fixture model saw the existing `project.patch` but no local `editor.save`, terminal or screen tools. Selecting saved editor lines did not attach source until the existing explicit opt-in. Existing context-review, model patch, partial/failure and recovery fixtures stayed in the suites. No live inference was used. |

The first focused project run passed 16 cases (`TestResults/18D1-initial/focused.trx`). The WPF fixture captured Source with an unsaved tab and diff, the exact HighImpact approval with Approve/Deny, and Typed CLI with a verified structured result. Inspected all three rendered views in `TestResults/18D1-render`; longer diff and output content remain scrollable. The captures are produced by the actual WPF visual tree with synthetic data, not by a live model.

## Build and test evidence

At the repository root, `dotnet restore KYNOVELT.slnx` succeeded. `dotnet build KYNOVELT.slnx --no-restore` succeeded in 4.71 seconds with **zero warnings and zero errors** on SDK `10.0.404`. Logs and standard-user TRXs are under `TestResults/18D1-final`. The Desktop suite used `KYNOVELT_TEST_CALCULATOR=1` and disabled the live model opt-in.

| Run | Passed | Failed | Skipped | Evidence |
| --- | ---: | ---: | ---: | --- |
| ExecutionProof, standard user | 465 | 0 | 1 | `TestResults/18D1-final/execution-proof.trx` |
| Desktop, first full run | 259 | 1 | 0 | `TestResults/18D1-final/desktop.trx` |
| Desktop, second full run | 258 | 2 | 0 | `TestResults/18D1-final/desktop-confirmed.trx` |
| Desktop, third full run | 255 | 5 | 0 | `TestResults/18D1-final/desktop-quiet.trx` |
| Desktop, fourth full run (serialized xUnit collections) | 257 | 3 | 0 | `TestResults/18D1-final/desktop-serialized.trx` |
| Desktop, focused native rounds | 12 | 0 | 0 | `TestResults/18D1-native/round-1.trx` through `round-3.trx` |
| Desktop, Paint/Character Map window-state recheck | 2 | 0 | 0 | `TestResults/18D1-native/window-state-recheck.trx` |
| Desktop, complementary group (includes real Calculator) | 251 | 0 | 0 | `TestResults/18D1-partitioned/complement.trx` |
| Desktop, isolated WPF controls | 1 | 0 | 0 | `TestResults/18D1-partitioned/wpf-controls.trx` |
| Desktop, isolated stale target and Full Access review | 1 | 1 | 0 | `TestResults/18D1-partitioned/review-and-stale.trx` |
| ExecutionProof, owner Administrator | 1 | 0 | 0 | `TestResults/18D1-privileged/symbolic-link.trx` |

**726 distinct current-build tests have a passing result:** 465 standard-user proof, 1 matching Administrator proof, and 260 Desktop. Reconcile the 260 Desktop identities as 251 complementary passes, four native passes from round 3, two passing window-state rechecks, one passing isolated WPF controls case, one passing isolated stale-target case and one Full Access review pass from the first full run. This set matches the full Desktop inventory by test ID, method and assembly path. No test was removed or permanently skipped. None of the four full Desktop invocations from this environment was failure-free; the Full Access fixture timed out again even in the isolated late recheck. Its earlier pass is current-build evidence but not proof it is stable. The single-invocation native regression gate remains open.

The first full Desktop run stopped the wheel/drag test at “Pointer position changed before input”; `RequireCursor` could not confirm the required point before wheel dispatch. The source of the mismatch was not established. All three focused rounds passed the same unmodified gesture test, Notepad save/readback, reviewed Character Map click and native WPF window geometry.

The second full run passed wheel/drag. It failed a Paint/Character Map list assertion because one previously enrolled ID was missing, and failed the Character Map stale-geometry case when `DesktopTarget.Require` rejected the target after the fixture moved it. The first full run passed these same two identities. Window listing rechecks live eligibility; the stale-geometry helper requires fresh native samples. The diagnostic did not establish which specific eligibility predicate failed. Both failure reports are retained, and no production focus/identity checks or existing assertions were relaxed. This does not change the separate historical 18C.3C live acceptance record.

Both window-state cases passed the two-case recheck. The third full run recorded other failures: Notepad stopped at an uncertain post-input observation with no required saved file; the wheel gate again did not confirm the cursor; a Full Access review fixture exceeded its deadline; the composite WPF test timed out in the existing second vision review, not the new editor render; and a stale practice-target test rejected the proposal but did not read back the expected manual text length. The fourth disabled xUnit collection parallelism explicitly (MSBuild `-m:1` does not do this). The Character Map click and wheel tests still hit the cursor gate, and the Full Access review fixture again timed out. This did not establish a production root cause. Each failed case also has a passing result on these same binaries; preserve both categories of evidence.

| Tested build artifact | SHA-256 |
| --- | --- |
| `KYNOVELT.ExecutionProof.Tests.dll` | `ED3D9CF53179463A812E049D6035170AD5D39F08AA5B82BAC2FEBE27A5CFE81B` |
| `KYNOVELT.Desktop.Tests.dll` | `96F768B0A8C92F183224FA1BB5B2F8C6F2423AF1A00663D17C498224ED6B6027` |
| `KYNOVELT.Desktop.dll` | `EECB9BEFE1A1B43ACE45772A2574F360AC7A0CECBDB60281DA09C3ADF2ACC78C` |
| `KYNOVELT.Tools.dll` | `E5DC2D4D13ADF08699905D657EB313CFFC2AC4DEBC56EE9AACC276D279C58B15` |

### Reconciled Administrator symbolic-link check

The owner ran only `KYNOVELT.Tests.ExecutionTests.DanglingSymbolicLinkCannotRedirectCreation` in a separate elevated PowerShell and passed it (runner: 51 ms). The single elevated result matched the standard-user `NotExecuted` result by ID `be9a6919-1668-5850-e3c2-8c9d310af63c`, class and method, and the exact `TestMethod.codeBase` in the same checkout. The resolved DLL still matches the table's SHA-256. No application elevation, policy change or rebuild was needed for this check.

Exact owner reproduction for this retained binary:

~~~powershell
Set-Location '.'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Use a separate Administrator PowerShell.' }
$dll = (Resolve-Path -LiteralPath '.\tests\KYNOVELT.ExecutionProof.Tests\bin\Debug\net10.0-windows\KYNOVELT.ExecutionProof.Tests.dll').Path
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $dll).Hash -ne 'ED3D9CF53179463A812E049D6035170AD5D39F08AA5B82BAC2FEBE27A5CFE81B') { throw 'Test assembly changed.' }
dotnet vstest $dll '--TestCaseFilter:FullyQualifiedName=KYNOVELT.Tests.ExecutionTests.DanglingSymbolicLinkCannotRedirectCreation' '--ResultsDirectory:TestResults\18D1-privileged-repro' '--Logger:trx;LogFileName=symbolic-link.trx'
if ($LASTEXITCODE -ne 0) { throw 'Administrator test did not pass.' }
~~~

## Bounds, references and remaining work

The development host reported an i7-13645HX, 15.7 GiB RAM and one 1920 × 1080 display with effective DPI 120 (125%). In the first full Desktop run, a synthetic 321-file fixture took 44 ms for open/index plus the local Git probe, 174 ms for text search and 7 ms to open the 192 KiB source file. These are single development-host samples, not latency percentiles, memory/idle benchmarks or minimum-hardware certification. File/byte, tree-depth, tab, search-result and diff budgets remain explicit; project open/refresh moves indexing off the dispatcher and publishes batched rows. The restored AvalonEdit DLL is 622,592 bytes and adds no separate runtime.

Reference examination was read-only. Hermes `terminal-output.tsx` and `diff-lines.tsx` informed bounded output and diff presentation; Dodaios `approval_bridge.py` and the voice-agent reference `loop_guard.py` informed keeping authority and action budgets in the host. The pinned public Codex `apply_patch.rs` confirmed preparation, approval and execution separation. No code from these references was copied. AvalonEdit is the only new dependency; its version, license, upstream revision and package hash are in [Third-party notices](THIRD_PARTY.md). Build/test paths and source discovery are explicit; the owner collection is not an input. Synthetic exclusions exercise direct grants, project search, preview, editor reads, context and typed diagnostics without reading the real reference tree at runtime.

Evaluated `Compile`, `Content`, `Resource`, `EmbeddedResource`, `Page`, `None` and `ProjectReference` across the nine solution projects and ProcessFixture: no `AI_REFERENCES` inputs. The root ignore remains active and no reference paths are in the Git index. Removed 220 empty scratch directories matching these test runs; left 45 matching nonempty directories untouched. No test host remained. Preserved the current build, TRXs and synthetic WPF captures under ignored `TestResults`. Local `main` remained at `edfd6e7` with 89 modified tracked paths, 61 untracked paths and nothing staged. Installed application files, owner reference repositories and sibling projects were untouched. No commits, releases or GitHub writes.

Task 18C.3C remains partially blocked: owner eligibility and allowance, live unfamiliar-app and cross-app model decisions, live wheel/drag and recovery, reviewed screenshot transport/reasoning, and physical mixed-DPI still require distinct evidence. Current native Notepad runs do not replace the retained historical foreground failures. Task **18D.2 · Evaluate Windows isolation** is next, only with separate authorization. A Windows Job Object is not filesystem/network/credential confinement; general shell, project build/test, installations and native Codex turns stay disabled.
