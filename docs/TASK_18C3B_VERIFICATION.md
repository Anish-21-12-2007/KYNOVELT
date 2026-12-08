# Task 18C.3B engineering and verification

## Recovered checkpoint

The continuation began on local `main` at `edfd6e76ed2eb809854bb66c06af021cc20fa580` with 75 modified tracked files and 44 untracked files. Task 18C.3A's isolated evidence contains 457 proof passes with one Windows privilege skip and ten targeted Desktop passes. Task 18C.2 previously verified 706 unique cases, including the Administrator symbolic-link case on its own build. Both evidence sets remain historical for 18C.3B. [Task 18C.3A handoff](research/HANDOFF.md#current-build-verification) · [Task 18C.2 evidence](TASK_18C2_VERIFICATION.md)

## Current checkpoint

Task 18C.3B is complete locally. All **713 distinct tests passed across the final standard-user and matched Administrator runs**. The three affected native cases also passed in each of three focused reruns after foreground access became available. Earlier foreground setup failures remain in the evidence. Live provider behavior and physical mixed-DPI acceptance belong to separately authorized Task 18C.3C. [Two-stage verification](VERIFICATION_PROCEDURE.md) · [Roadmap](AGENT_UPGRADE_ROADMAP.md#computer-use)

## Targeted reference review

| Reference | Source inspected | Decision |
| --- | --- | --- |
| Microsoft UFO | `ufo/automator/ui_control/controller.py` · `ControlReceiver.click_on_coordinates`, `drag_on_coordinates` and `scroll` | Window-relative input and separate control patterns inform the split between semantic readback and physical dispatch. The PyAutoGUI result and focus request do not verify either destination or effect. |
| AutoCua | `AutoCua/browser/controller/scroll/service.rs` · `scroll`. `AutoCua/browser/connector/browser.rs` · `scroll_probe`. `AutoCua/windows/controller/service.py` · `scroll`. `AutoCua/windows/tree/element.py` · DPI/rectangle handling and clipping ancestors. | The browser before/after probe distinguishes movement, no movement and unavailable state. Its document fallback and the Windows path's dispatch-only result cannot establish movement of the intended nested pane. Use the same native scroll provider and axis to tell a confirmed edge from a stable but unexplained position. |
| Windows Computer Use MCP | `src/windows_computer_use_mcp/win32_mouse.py` · `drag`, `scroll` and `scroll_at` | Windows wheel detents, vertical and horizontal sign conventions, and release in `finally` inform design. KYNOVELT retains enrolled-window, hit ownership and interpolation guards. |
| OpenComputer | `src/shared/coordinates.ts` and `coordinates.test.ts`. `src/main/automation.ts` · `verifyAction`. | Test inclusive edge mapping, interior scaling and observation binding. Use typed state for the intended effect, since a delayed primary-screen capture only provides another observation. |
| Agentic Computer Use | `windows.py` · `Mouse.drag` and `scroll`. `agent.py` · batch tool loop and screenshot. | This demonstration separates pointing and input, then returns a desktop image after a full batch. KYNOVELT keeps its window-scoped observation, per-effect readback and button cleanup. |

The five inspected snapshot roots carry MIT notices. This was read-only source research. No reference code, binaries or license assets were imported, modified or executed. [Source inventory and attribution](research/COMPUTER_INVENTORY.md) · [Computer Use research](research/COMPUTER_USE.md)

## Implementation and security boundaries

| Changes | Readback and remaining limits |
| --- | --- |
| Wheel | `pointer.act` accepts a vertical or horizontal axis, default vertical, and bounded nonzero Windows delta. The readback walks the hit control's authorized ancestors to the nearest applicable `ScrollPattern` and compares the requested axis on the same runtime identity and range. Positive vertical delta goes toward the minimum. Positive horizontal delta goes toward the maximum. A stable edge is a boundary, an unchanged interior value gets a distinct result, and movement on an unexpected direction is unverified. |
| Drag | The gesture guards start, destination and eight interpolated points under the existing exact target, foreground, current geometry, cursor and eligibility rules. For a supported slider, the before and after values must come from the same writable `RangeValuePattern` control with the same range. When `expectedValue` is supplied, both endpoints must bind to that slider and the approved intended value must be within range. Generic same-window drag with unavailable readback cannot verify a drop. |
| Delivery, review and cancellation | `PointerEffect` separates Windows submission from observed outcome, including `Changed`, `Boundary`, `Unchanged`, `UnexpectedChange` and `Unknown`. Boundary and unexplained outcomes are `Unverified`. A confirmed boundary can return typed feedback for replanning under the task budget. It withholds the rest of that batch and prevents identical repeat proposals. Unresolved or partial effects stop the run for review. Existing dispatcher scope, exact high-impact approval in every mode, sink restrictions and modal policy still apply. After interruption the tool stops path movement and releases only the button press it owns, including a checked cleanup attempt in `finally`. The bounded pre-effect foreground handoff still discards stale proposals and requires a new observation and approval. |
| Display and DPI | `DesktopDisplayGeometry` samples window and client bounds in physical pixels, nullable logical client coordinates, window DPI, anchor monitor bounds and scale, virtual desktop and intersecting monitors. The frame describes image scale and an opaque monitor ID. Capture and input compare current geometry to the observation. Physical gaps and changed client/window/monitor geometry fail closed. Negative origins, simulated mixed DPI and image/client/screen round-trip remain separately testable from real hardware. |

Readback samples again at 45 ms intervals when no intended movement has been found, with a 300 ms polling target inside the existing worker budget. It does not add continuous capture, polling at idle or another dependency. The app reports bounded verifier values separately from fresh observation data. Native handles, raw screenshots and ambient accessibility contents are not part of the effect summary. No lower-end hardware benchmark was run. [Tool and result](../src/KYNOVELT.Desktop/DesktopCoordinateTools.cs) · [Windows input](../src/KYNOVELT.Desktop/DesktopCoordinateInput.cs) · [UI Automation readback](../src/KYNOVELT.Desktop/DesktopPointerReadback.cs) · [Shared statuses](../src/KYNOVELT.Core/Contracts.cs) · [Display geometry](../src/KYNOVELT.Desktop/DesktopDisplayGeometry.cs)

## Verification environment

A read-only Win32 probe observed Windows version 10.0.26300.0 with both the test shell's thread desktop and the input desktop named `Default`. The shell was a standard user. Monitor enumeration reported one active display at physical bounds `(0,0)–(1920,1080)` and effective DPI `120 × 120`, which is 125% scale. The native WPF geometry fixture independently compared its client bounds against the new sampling path before and after moving and resizing. Its two samples took 0.01 ms and 0.06 ms in the first combined focus. These are two geometry measurements from the available host. Real mixed-DPI, negative-origin and spanning-window monitor cases still need suitable hardware. Display settings were left as found.

## Interim development evidence

The separate DPI draft passed three synthetic geometry cases. The first combined focused Desktop run had four passes and six failed fixture cases. One scratch capture came back blank, and five cases could not activate that scratch window before observing it. The revised native fixture kept these scenario assertions in a single sequential case with an owned out-of-process WPF target. It used normal `window.observe` and client coordinates through the production dispatcher and high-impact review. Test setup binds the scratch process identity because the product picker limits allowed application roots. Existing Character Map coverage exercises `screen.observe` separately.

The revised case passed in 6.86 seconds. It proved vertical and horizontal responses in the intended nested pane while the outer pane stayed unchanged, a known limit with no changed state, slider value movement from 20 to 80 and an unverified request for 90. It retained checks for stale or invalid destinations, a different slider, occlusion, revocation before action and during a press, cancellation and Emergency Stop. Interruption checks observed the native left button released and stopped further movement. The focused proof attempts showed that the original status handling ended a run at a confirmed non-effect before returning the typed boundary result. The updated agent loop uses bounded replanning only for this confirmed boundary.

The first full serial run restored and built cleanly. The real Calculator opt-in, existing native workflows and revised gesture case passed. The sole Desktop failure was in the new geometry fixture. The fixture used `Window.Show` after an earlier test shut down the global WPF `Application`, and it reached sampling without a valid native window. The geometry reader rejected it. The fixture changed to an independent nonactivating WPF `HwndSource` while preserving the native `PointToScreen` comparison and geometry validation. These reports retain the development failures separately from the final current-build result.

| Run | Passed | Failed | Skipped | TRX |
| --- | ---: | ---: | ---: | --- |
| DPI draft synthetic geometry | 3 | 0 | 0 | `TestResults/18C3B-dpi-draft/trx/synthetic.trx` |
| First combined Desktop focus | 4 | 6 | 0 | `TestResults/18C3B-targeted/gestures-first.trx` |
| First focused execution proof | 2 | 1 | 0 | `TestResults/18C3B-targeted/proof-targeted.trx` |
| Second focused execution proof | 2 | 1 | 0 | `TestResults/18C3B-targeted/proof-corrected.trx` |
| Revised native gesture case | 1 | 0 | 0 | `TestResults/18C3B-targeted/gestures-second.trx` |
| First full execution proof | 458 | 0 | 1 | `TestResults/18C3B-standard-first` |
| First full Desktop | 253 | 1 | 0 | `TestResults/18C3B-standard-first` |

## Final current-build regression

At the repository root with .NET SDK 10.0.404, `dotnet restore KYNOVELT.slnx` exited 0 and `dotnet build KYNOVELT.slnx --no-restore` exited 0 with zero warnings and zero errors. The final standard-user run used `KYNOVELT_TEST_CALCULATOR=1` and `dotnet test KYNOVELT.slnx --no-build --no-restore -m:1` with TRX logging to `TestResults/18C3B-standard-final`. The solution's two test projects are ExecutionProof and Desktop. The build also includes `ProcessFixture`, which is a helper with no separate suite.

| Final standard-user run | Total | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: | ---: |
| ExecutionProof | 459 | 458 | 0 | 1 |
| Desktop | 254 | 254 | 0 | 0 |
| Combined | 713 | 712 | 0 | 1 |

The real Calculator opt-in, guarded Notepad Save As, Explorer inspection and capture, Paint and Character Map workflows, reviewed screenshot click, composite wheel/drag fixture, adjusted WPF geometry case and reference-exclusion regression passed. Nine solution projects and the referenced process fixture evaluated no `AI_REFERENCES` paths in the checked MSBuild inputs. The root ignore and authorized project-tree rules remain active. No reference project or installed application files were modified.

| Preserved binary | SHA-256 |
| --- | --- |
| `tests/KYNOVELT.ExecutionProof.Tests/bin/Debug/net10.0-windows/KYNOVELT.ExecutionProof.Tests.dll` | `795A673A3FC801AEB183B7910C1BE1F62C327631CF1ED1F2C162382200A5E644` |
| `tests/KYNOVELT.Desktop.Tests/bin/Debug/net10.0-windows/KYNOVELT.Desktop.Tests.dll` | `88A2CC5EA141C688C9F301FF11D8C52D75E9BC1BBB3E73746BC464285A9349ED` |
| `src/KYNOVELT.Desktop/bin/Debug/net10.0-windows/KYNOVELT.Desktop.dll` | `DABEF6EEFE1549035067ED68E195794C774A18C5F6DA05A253823B900E7855CE` |

### Focused current-build repetitions

The first focused rerun and three subsequent rounds each passed four of seven. A broader filter with two existing WPF lifecycle cases passed six of nine. An isolated gesture retry also stopped before input. Notepad, reviewed Character Map click and the composite wheel/drag case all recorded the same unrelated foreground owner. Windows refused the ordinary activation request during fixture setup. A supported request to raise the owned scratch window could not establish foreground. The three cases passed in the final full standard-user suite, and the composite passed earlier in its own focus using the same production Desktop DLL.

After the owner changed foreground, all three affected cases passed in three serial standard-user rounds on the frozen binaries. The nine passing results cover real Notepad Save As, the reviewed physical Character Map click and the composite native wheel/drag case. The TRXs record about 13 seconds elapsed per round. The earlier setup failures remain preserved and the product foreground and target checks stayed in force.

| Focused run | Passed | Failed | Skipped | TRX |
| --- | ---: | ---: | ---: | --- |
| First focused rerun | 4 | 3 | 0 | `TestResults/18C3B-repetitions/round-1.trx` |
| Three blocked rounds, per round | 4 | 3 | 0 | `TestResults/18C3B-repetitions-final/round-1.trx` through `round-3.trx` |
| Expanded WPF lifecycle group | 6 | 3 | 0 | `TestResults/18C3B-repetitions-interactive/round-1.trx` |
| Isolated gesture handoff retry | 0 | 1 | 0 | `TestResults/18C3B-repetitions-handoff/gesture.trx` |
| Accepted rounds after foreground handoff | 9 | 0 | 0 | `TestResults/18C3B-owner-focus/round-1.trx` through `round-3.trx` |

To reproduce the accepted focused cases, use standard-user PowerShell on an interactive Default desktop with the same build. When the native input prompt appears, click that named test window or select the exact named scratch window. Let the tests drive their own native input after establishing foreground.

~~~powershell
Set-Location '.'
$affected = @(
    'NativeWheelAndDragVerifyIntentAndReleaseInput',
    'NotepadCreationAndSaveDialogEnforceWorkspaceContainmentAndVerifyFileOnDisk',
    'ReviewedImageCoordinateClickChangesARealCharacterMapCheckbox'
) | ForEach-Object { "FullyQualifiedName~$_" }
$filter = $affected -join '|'
for ($round = 1; $round -le 3; $round++) {
    dotnet test '.\tests\KYNOVELT.Desktop.Tests\KYNOVELT.Desktop.Tests.csproj' --no-build --no-restore -m:1 --filter $filter --logger "trx;LogFileName=round-$round.trx" --results-directory 'TestResults\18C3B-owner-focus-repro'
    if ($LASTEXITCODE -ne 0) { throw "Focused run $round needs review." }
}
~~~

## Administrator symbolic-link result

The final standard-user proof TRX has one `NotExecuted` row for `KYNOVELT.Tests.ExecutionTests.DanglingSymbolicLinkCannotRedirectCreation` with ID `be9a6919-1668-5850-e3c2-8c9d310af63c`. The owner's Administrator run recorded one pass, zero failures and zero skips in `TestResults/18C3B-privileged/symbolic-link.trx`. Its single result matched the skipped test's ID, class, method and `TestMethod` assembly path. The on-disk proof assembly still matched the SHA-256 above. The TRX recorded 35.90 ms, and the runner console reported 41 ms. The matching pass closes the only standard-user skip and brings the total to **713 distinct verified cases**.

To reproduce the elevated case from the preserved binary, use a separate Administrator PowerShell and a separate results directory.

~~~powershell
Set-Location '.'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Open Administrator PowerShell first.' }
$proofDll = (Resolve-Path -LiteralPath '.\tests\KYNOVELT.ExecutionProof.Tests\bin\Debug\net10.0-windows\KYNOVELT.ExecutionProof.Tests.dll').Path
$proofHash = '795A673A3FC801AEB183B7910C1BE1F62C327631CF1ED1F2C162382200A5E644'
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $proofDll).Hash -ne $proofHash) { throw 'The verified proof binary changed.' }
dotnet vstest $proofDll '--TestCaseFilter:FullyQualifiedName=KYNOVELT.Tests.ExecutionTests.DanglingSymbolicLinkCannotRedirectCreation' '--ResultsDirectory:TestResults\18C3B-privileged-repro' '--Logger:trx;LogFileName=symbolic-link.trx'
if ($LASTEXITCODE -ne 0) { throw 'The elevated symbolic-link test failed.' }
~~~

Inspect the reproduced TRX for exactly one `Passed` result with the same test identity and assembly path. The command runs only the prebuilt test case. It leaves the application running at ordinary privilege and leaves Windows security settings unchanged.

## Local repository and cleanup

Local `main` and its local `origin/main` tracking reference remain at `edfd6e76ed2eb809854bb66c06af021cc20fa580`. The working tree has 77 modified tracked files and 51 untracked files, including inherited development. GitHub received no writes. Cleanup removed only draft-generated `bin` and `obj` under `TestResults/18C3B-dpi-draft`. No test-owned process remained after reruns. The draft TRX, other evidence and the final binaries stay available. The authorized reference collection, installed application files and Windows settings were left untouched.

## Separate live and physical acceptance

Live provider interaction, actual reviewed image reasoning, held-out cross-app foreground recovery and physical mixed-DPI validation remain separate. The [18C.3C procedure](TASK_18C3C_LIVE_ACCEPTANCE.md) records evidence requirements and stop conditions for each run.
