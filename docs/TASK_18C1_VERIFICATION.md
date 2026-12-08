# Task 18C.1 native verification

5 December 2026. This record covers the local Windows development checkout at `.`. Release acceptance remains open.

## Baseline and environment

The handoff contained 93 changed or untracked paths relative to main at `edfd6e76ed2eb809854bb66c06af021cc20fa580`. Its two TRX files recorded 649 passes, 34 failures and two skips out of 685. The first native run in this investigation recorded 675 passes, nine failures and one skip from the same 685 cases. The earlier Calculator opt-in skip ran and passed. The 34 cases are reconciled by TRX identity below.

The test process ran under the standard Windows user token. Its thread desktop and the input desktop both reported `Default`. Both available Computer plugin entry points returned Windows error 267 during initialization. The inherited project path had been relocated. The helper’s internal working-directory choice was not established. KYNOVELT's own worker could enroll and inspect real Windows applications from the current project path.

## Architecture and corrections

| Area | Finding and implementation |
| --- | --- |
| Inference and context | The inherited plan adapter recognizes structured context-length errors, HTTP 413 and bounded stream failures. The offline transport tests exercise these cases for the plan and BYOK. The earlier live diagnostic only recorded a generic provider failure. It cannot establish which error occurred. Request construction keeps function calls paired with results and bounds context and feedback. A role filter on `window.observe` reduces disclosure and transfer size when only a particular control is relevant. |
| Identity and observation | Enrollment binds a window to a process instance and a local window marker. Packaged Calculator binds both the frame and its content. Observed controls carry short-lived task references. The host checks the exact reviewed rows before disclosing them. Client-relative bounds now use the client origin. Rows with no usable runtime identity or control type are excluded. A review can fail during animation; the client must observe again. |
| Disclosure following an action | Fresh references are issued only for previously reviewed control identities with the same role, parent and label. New labels require a new explicit observation. A successful input reports its readback and may report that rows were omitted. Raw text in the focused control is excluded from keyboard feedback. |
| Full Access | The test previously named for a sensitive invoke changes Character Map's Advanced view checkbox through TogglePattern. Separate tests now cover actual InvokePattern classification. Only known, non-dialog Calculator keypad controls qualify for the reduced review level. An arbitrary button labelled Continue requires review. |
| Physical input | Keyboard input requires a focused, eligible control in the enrolled foreground surface. Text chunks recheck the target. Pointer dispatch checks occlusion and the foreground near the effect. An image-grounded pointer action rechecks masked pixels against the reviewed frame. Unsupported shortcuts are rejected. Cancellation after dispatch can leave an uncertain effect. The host asks for a fresh observation. |
| Shell and common dialogs | Explorer is available for inspection. Make workspace file changes with the authorized filesystem tools. Raw pointer, keyboard and visual-tool mutation are excluded in owned dialogs. An enabled semantic Save requires the enrolled Notepad, a bound file-name control, a fresh match to its reviewed absolute workspace path, no existing destination and the expected text-file extension. The host checks the file and dialog after invoking Save. Windows owns the final file operation. This path does not offer the same journal and handle-based write guarantees as the workspace filesystem tool. |
| Floating bar | Ordinary mixed Work tasks can accept a revision while desktop tools are available. The previous turn is cancelled and settled before the revised turn is admitted under its own origin. Dedicated graphical work retains its interruption guard. Tray hiding, session suspension, stop and stale enrollment invalidate the associated authority. |
| Reliability | UIA readiness for the general Calculator test now includes stable geometry and controls plus a real keypad button. An Explorer capture that encounters an unbound native control gets one new complete inspection. A second ownership failure refuses the frame. A new common dialog can take more than one UIA read to settle. Only observation is retried. Interrupted or uncertain input is never repeated by the host. In a repeated run, Paint updated control bounds during review. The fixture now proves that the stale review discloses nothing, then requests and reviews a fresh observation once. The native occlusion test uses physical pixels when positioning its scratch overlay. |

## Windows and provider acceptance

The following rows describe the type of evidence. The final counts and individual outcomes follow below.

| Scenario | Evidence and boundary |
| --- | --- |
| Live Character Map | The acceptance harness opens official ChatGPT sign-in in a disposable test store and presents each action for owner review. The owner reported an exhausted workspace allowance and could not sign in. The attempt was stopped. No new live model response, control change or objective completion was verified. On an earlier build, the model requested the enrolled-window list and the first review expired. |
| Notepad | The native scenario launches a unique empty scratch text file and exercises text replacement, Save As, path traversal rejection and independent on-disk content verification. The test uses a provider fixture. Its final result is in the reconciliation. |
| Explorer and Calculator | Tests use a unique scratch folder and a new Calculator window respectively. Explorer must expose the synthetic file through a real control. Calculator clears its scratch input, invokes real number and arithmetic buttons, verifies the exact label and independently reads its display through UIA. |
| Unfamiliar app and multiple apps | Native integration tests use Paint and Character Map to exercise enrollment, reference separation and outcome checks. This establishes dispatcher behavior on these applications. Live unfamiliar-app planning and live cross-app adaptation still require a model run. |
| Screen reasoning | Real-window capture, filtering, PNG encoding, reversible frame transforms, stale observations, review and transport are tested separately. The BYOK provider in the continuation test is synthetic. There is no current-build evidence that an external model saw those pixels or chose coordinates from them. |
| Safety, Work bar and recovery | The suite exercises denial, stop, deadlines, changed targets, revisions and minimized versus hidden or suspended sessions. A tool dispatch marked Verified can mean only that its independent check ran. The overall objective requires separate proof of its requested effects. |

### Codex comparison and remaining work

| Capability | KYNOVELT evidence and gap |
| --- | --- |
| Discovery and accessibility | Implemented and native-tested for enrolled ordinary windows, including packaged Calculator and Explorer. Generic approved applications depend on available Windows accessibility patterns. Protected desktops and ambiguous surfaces fail closed. |
| Capture and grounding | Implemented and integration-tested for local window captures, client-relative coordinates, resizing, DPI transforms, masking and capture review. Real model-selected image grounding is blocked for this run by account availability. |
| Mouse and keyboard | Semantic input and physical keyboard Save As are native-tested. Coordinate clicks, wheel, double-clicks and drag have a shared enrolled foreground dispatch path. The verification record below distinguishes tested effects from validation-only paths. |
| Switching and dialogs | Native fixtures cover independent evidence from two enrolled windows and the specific Notepad Save As flow. Arbitrary dialog commits and Explorer mutation need additional effect and workspace boundaries. |
| Multi-step work, steering and recovery | The shared agent loop correlates tool results with model calls and re-admits revisions. Integration tests exercise stop, denied approvals and stale reference recovery. Open-ended live replanning and live handoff remain unverified. |
| Results and interruption | Local readback independently verifies selected control states, text files and other reviewed checklist requirements. Emergency Stop revokes task authority. A dispatched action whose effect is unknown requires inspection before proceeding. |
| Performance | Per-task limits, bounded worker calls and on-demand images are implemented. Comparative latency and sustained laptop resource use are unmeasured. |

The documented computer-use API accepts a screenshot back after the host performs model-selected actions. The public Codex repository documents tool calls, results, threads and approvals. Neither source establishes the private implementation of the installed desktop helper. KYNOVELT has a local Windows broker, task-bound observations, input dispatch, a workspace filesystem and a turnaround from tool results to the selected provider. Live screenshot-to-action reasoning, coverage across unfamiliar applications, and recovery from ambiguous visual effects remain unverified. [Computer use guide](https://developers.openai.com/api/docs/guides/tools-computer-use) · [Public Codex source](https://github.com/openai/codex) · [Pinned architecture review](CODEX_ARCHITECTURE_RESEARCH.md)

The official ChatGPT plan preview supports image input when the selected model accepts it and excludes the hosted native computer-use tool. KYNOVELT currently exposes local screenshot metadata on the plan route. Its reviewed image continuation uses an image-capable BYOK configuration. Model discovery, account eligibility and an actual accepted image request are separate checks. No paid fallback was used. [Plan preview limitations](https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations) · [Models and inference](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)

Computer Use remains on demand. Captures are bounded to 3840 × 2160 raw pixels and 1200 × 800 encoded pixels. Desktop coordinate observations expire after 90 seconds. Graphical worker calls have a five-second deadline. The provider loop caps context and event sizes. Cancellation cannot terminate a hung third-party UIA provider inside its thread. A worker that is still occupied rejects more work. This investigation did not benchmark memory pressure, dual-monitor hardware, GPU load or prolonged use on the target 16 GB machine.

Task 18C.2 is required before advancing to 18D. With eligible access, run the normal live Character Map test through all reviews, then complete a scratch Notepad task and an unfamiliar-app or cross-app task with independent readback. For visual acceptance, verify a selected model's documented image capability, deliver one reviewed frame, capture its resulting decision, and check its effect on Windows. Preserve the current image-transfer review, stop handling and workspace constraints. Investigate any failing current-build native case below before widening application support.

## Standard-user runs

Restore succeeded. The solution built with zero warnings and zero errors.

| Run | Discovered | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: | ---: |
| Earlier complete native run, `TestResults/18C1-verified` | 695 | 694 | 0 | 1 |
| Latest execution proof, `TestResults/18C1-final-proof` | 455 | 454 | 0 | 1 |
| Latest desktop, `TestResults/18C1-final-proof` | 240 | 238 | 2 | 0 |
| Latest combined | 695 | 692 | 2 | 1 |

The symbolic-link case remains pending for the current build. The standard run skipped it because Windows did not grant link creation.

The isolated baseline recorded 27 explicit desktop-check failures and seven discovery cancellations. The table matches the 34 results by TRX test ID across the isolated run, first native run and latest native run. Thirty-three passed in the latest full run. Notepad passed the earlier full run and its latest run was blocked before input by the Windows foreground requirement. The intentionally renamed Full Access test is matched by its method change.

| Isolated test identity by method | Cases | First native | Latest native |
| --- | ---: | --- | --- |
| `ActualVisionCaptureUsesOfflineTransportAndTrustedGraphicalDispatcher` | 5 | 5 passed | 5 passed |
| `ActualWindowsPracticePatternsAndScopedCaptureUseVerifiedReadback` | 1 | 1 passed | 1 passed |
| `CalculatorResolvesViaApplicationFrameHostAndExecutesGeneralPurposeWindowInvokeReadback` | 1 | 1 failed | 1 passed |
| `ChatGptPlanEnforcesVisionRestrictionWhileAllowingLocalScreenObserveAndByokVisionRunsTurnImageReview` | 1 | 1 failed | 1 passed |
| `EnrolledAccessoryCaptureRequiresCurrentWindowAndMasksEditableRegions` | 1 | 1 passed | 1 passed |
| `EnrolledPaintAndCharacterMapYieldIndependentWindowEvidence` | 1 | 1 failed | 1 passed |
| `FileExplorerCabinetWClassIsDiscoveredWhileTaskbarAndDesktopShellsAreBlocked` | 1 | 1 failed | 1 passed |
| `FullAccessAutoPermitsRoutineScreenObserveAndSensitiveInvokeWhileReviewingHighImpactWindowAndPointerActions` | 1 | 1 failed | 1 passed |
| `GraphicalObjectiveRunsThroughDesktopDispatcherAndDoesNotPersistItsGrant` | 1 | 1 passed | 1 passed |
| `GraphicalReviewCannotProceedAfterTrustedStop` | 4 | 4 passed | 4 passed |
| `MaskedSettingsAndCompactReviewUseRealDesktopControls` | 1 | 1 passed | 1 passed |
| `MinimizedActiveFromBarTaskContinuesAndFreshFromBarReceivesDesktopAndCoordinateTools` | 1 | 1 failed | 1 passed |
| `MultiAppWorkflowCoordinatesTwoEnrolledWindowsAndCatalogBlocksUnsafeProgramFilesApps` | 1 | 1 passed | 1 passed |
| `NewGeometryRevocationAndClosedWindowRejectPriorInput` | 1 | 1 passed | 1 passed |
| `NotepadCreationAndSaveDialogEnforceWorkspaceContainmentAndVerifyFileOnDisk` | 1 | 1 failed | 1 failed |
| `RealChangedTargetAfterReviewRejectsWithoutOverwritingTheManualState` | 1 | 1 passed | 1 passed |
| `ScreenObservePointerActAndKeyboardActValidateBoundsStalenessOcclusionAndRevokeOnRealWindow` | 1 | 1 failed | 1 passed |
| `SecondVisionImageRequiresFreshApprovalAndGrounding` | 4 | 4 passed | 4 passed |
| `StaleEnrollmentsArePrunedOnMinimizeAndAdmissionAndHideTrayStopSessionEventsFailClosed` | 1 | 1 passed | 1 passed |
| `TaskTextRequiresFreshEmptyNativeControlAndExactReadback` | 1 | 1 passed | 1 passed |
| `WindowObserveEnterTextReplaceInvokeAndRevokeWorkEndToEndOnRealWindow` | 1 | 1 failed | 1 passed |
| `WindowReviewsFollowPermissionMode` | 2 | 2 passed | 2 passed |
| `WorkWindowReferencesControlRealInstalledCharacterMap` | 1 | 1 passed | 1 passed |

Four focused repetitions passed all 12 outcomes for the practice-window patterns and readback, Paint and Character Map enrollment, and Explorer observation and capture. Each repetition used a new test process. TRX files are under `TestResults/18C1-startup-proof`.

The dedicated English Standard Calculator opt-in passed in both of the last two full native runs. The generalized Calculator workflow independently read back `13` after clearing the scratch input and entering `7 + 6`. The earlier full native run verified an image-coordinate click through UIA checkbox readback and the guarded Notepad save with exact text readback. The latest full run and the targeted rerun in `TestResults/18C1-foreground-proof` stopped both at foreground activation, before sending input. The desktop remained unlocked. Windows kept a different application in the foreground. Both Computer plugin entry points failed to start, so no external test-window activation was available. The production code and those two test bodies were the same. Explorer observation and capture, two enrolled applications and the minimized floating-bar revision path passed in both runs.

## Reproduction

Run the standard stage in an unlocked ordinary Windows desktop with one scratch English Standard Calculator. The Calculator opt-in fixture starts a scratch instance if it finds none. If a “KYNOVELT native input test” window appears, click it once so Windows can grant it foreground focus. The opt-in live Character Map environment variable should be absent for the offline regression suite.

```powershell
Set-Location '.'
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
$env:KYNOVELT_TEST_CALCULATOR = '1'
dotnet test KYNOVELT.slnx --no-build --no-restore -m:1 --logger trx --results-directory TestResults/18C1-final-proof
```

If the two physical-input tests stop at Windows foreground activation, rerun just those cases and bring the scratch test window forward when it appears.

```powershell
dotnet test .\tests\KYNOVELT.Desktop.Tests\KYNOVELT.Desktop.Tests.csproj --no-build --no-restore --filter 'FullyQualifiedName~ReviewedImageCoordinateClick|FullyQualifiedName~NotepadCreation' --logger trx --results-directory TestResults/18C1-foreground-proof
```

Run the one privileged proof against the same built DLL in Administrator PowerShell. Reconcile its TRX by test identity. Earlier privileged passes belong to earlier builds.

```powershell
Set-Location '.'
dotnet vstest '.\tests\KYNOVELT.ExecutionProof.Tests\bin\Debug\net10.0-windows\KYNOVELT.ExecutionProof.Tests.dll' '--TestCaseFilter:FullyQualifiedName=KYNOVELT.Tests.ExecutionTests.DanglingSymbolicLinkCannotRedirectCreation' '--ResultsDirectory:TestResults\18C1-privileged' '--Logger:trx;LogFileName=symbolic-link.trx'
```

When an eligible ChatGPT workspace is available, run the isolated live Character Map harness. Complete official sign-in and review each requested action in the test window. The opt-in test independently reads the checkbox state and restores it after the run. Use a new PowerShell session for standard regression so the live flag is absent.

```powershell
Set-Location '.'
$env:KYNOVELT_LIVE_WINDOW_TEST = '1'
dotnet test .\tests\KYNOVELT.Desktop.Tests\KYNOVELT.Desktop.Tests.csproj --no-build --no-restore --filter "FullyQualifiedName~WorkWindowReferencesControlRealInstalledCharacterMap" --logger trx --results-directory TestResults/18C1-live
```

Launch the application as the ordinary user.

```powershell
Set-Location '.'
dotnet run --project .\src\KYNOVELT.Desktop\KYNOVELT.Desktop.csproj
```

Implementation changes in this investigation span the desktop accessibility, semantic action, coordinate input, visual target, shared session and Core failure-reporting paths. The desktop regression fixtures exercise profile-image isolation, save and readback, application startup, exact approvals and task lifecycle. The inherited working tree also contains earlier provider, tools, storage, WPF, assets and documentation changes. The local verification evidence is under the ignored `TestResults` directory. The local main branch remains at `edfd6e76ed2eb809854bb66c06af021cc20fa580`. The working tree has 66 modified tracked paths and 30 untracked paths, including inherited work. The aborted live run used a disposable KYNOVELT store. Its verified scratch store, workspace and empty output folder were removed. The cleanup also closed identified test-owned Character Map instances. Codex and ChatGPT were read-only references. No work was published to GitHub.

