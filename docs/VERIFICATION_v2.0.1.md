# Windows x64 verification: v2.0.1

On 8 December 2026, SDK 10.0.404 restored all 14 projects. Both Debug and Release solution builds completed with zero warnings and zero errors. All seven application assemblies report version 2.0.1.0. No native input safeguards, tool permissions, approvals or test assertions were disabled for this run.

## Standard-user regression

The calling thread and input desktop were both Windows Default. No pre-existing scratch target applications were used. The operator was notified before each interactive interval. The final focused run covered the four previously failing native cases plus a new regression for rejecting mixed observations: **5 passed, 0 failed, 0 skipped**. These are not added to the integrated test count. The four suites then ran serially against the same Release output, with the real Calculator case enabled.

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Desktop | 316 | 0 | 0 |
| Layout | 10 | 0 | 0 |
| ExecutionProof | 528 | 0 | 1 |
| Voice | 37 | 0 | 0 |

Standard-user total: **891 passed, 0 failed, 1 privilege skip**. The filtered Administrator result below closes that skip: **892 distinct tests passed, 0 failed, 0 outstanding skips** across both privilege levels.

### Administrator verification · 9 December 2026

With the owner's UAC approval, the Microsoft-signed x64 .NET host ran only `KYNOVELT.Tests.ExecutionTests.DanglingSymbolicLinkCannotRedirectCreation`. The elevated TRX contains exactly one result, **Passed**. Its test ID (`be9a6919-1668-5850-e3c2-8c9d310af63c`) and resolved assembly path match the standard-user skip. The ExecutionProof DLL SHA-256 was `E4996ABC18963A09FE62169D50A780BBFD9EF231A45509C8CA7E893B2EA84DE5` before and after the run. The full suite was not rebuilt, repeated or elevated; no Windows security settings were changed. Raw TRX files remain local.

## What the four failures meant

| Case | Evidence and correction |
| --- | --- |
| Character Map checkbox | The earlier run could not confirm the pointer at the reviewed pixel. That message did not distinguish failure to arrive from later movement. The fixture now waits for a quiet foreground handoff, and the production diagnostics distinguish the two failures without rounding away a mismatch. The real checkbox changed on the final run. |
| Wheel and drag | Windows reported a held modifier or mouse button. The old fixture treated foreground ownership as a complete handoff, even if the activation click was still held. The fixture now requires released input and an unchanged last-input timestamp for one second before starting. It does not synthesize releases or retry a failed gesture. Actual wheel, drag and interruption assertions passed. |
| Occlusion | The old owned cover requested the top of the normal window band. Its bounds were correct but Windows hit-tested another HWND; the earlier diagnostic showed no topmost flag. The non-activating cover now requests and verifies the topmost band without moving its owner, and still has to own the exact point before testing the rejection. |
| Notepad save | An input may have reached the editor, but the two geometry/identity samples on either side of the subsequent UI Automation traversal differed. The earlier evidence cannot identify which field changed. The app still discards such a sample; it now identifies the changed category without logging either value. With a stable scratch editor and quiet handoff, the test verified containment and the resulting file on disk. No write was replayed. |

## Portable package

The [policy fixture](https://github.com/Anish-21-12-2007/KYNOVELT/actions/runs/48210006255) and [package build](https://github.com/Anish-21-12-2007/KYNOVELT/actions/runs/48210187767) both ran on the exact source commit `fc42e08f1368b042b1b1f315a7df3438b5ad11f4`. The checked-in transaction ran as a non-administrator on NTFS, using SDK 10.0.404. It published from the primed NuGet cache, checked the positive inventory and notices, and verified both the ZIP and its extracted sibling. The GitHub workflow had read-only repository permissions; it did not publish the release.

| Measurement | Observed |
| --- | --- |
| Release asset | `KYNOVELT-v2.0.1-win-x64.zip` |
| SHA-256 | `3382766d07120ecc8f9d9b522096f3d22fb8817e84cac31867a40be52a6dc8db` |
| ZIP size | 94,930,769 bytes |
| Extracted contents | 685 files, 245,863,423 bytes |
| EXE product / file version | 2.0.1 / 2.0.1.0; all seven application assemblies are 2.0.1.0 |
| Self-contained runtimes | Microsoft.NETCore.App and Microsoft.WindowsDesktop.App, both 10.0.15 |

On receipt, the Actions artifact digest, the original ZIP digest in the build log, and the exact checksum sidecar matched. All 685 files were extracted into a fresh directory and hashed again. The ZIP was not repacked. The EXE is not Authenticode signed; the checksum identifies the bytes, not a signing identity.

An independent ZIP reader checked every regular entry, its CRC and SHA-256, the positive inventory, 29 notice hashes and six vendor HUD hashes. All 144 source-bound entries matched the corresponding raw Git blobs. There were no extra entries or path collisions; only three optional WebView2 XML documentation files were absent. The scan found no screened credential signatures, private profile paths or reference-tree paths in the uncompressed payload. This is not proof against concealed data. The desktop manifest requests `asInvoker` with `uiAccess=false`.

### Packaged WPF startup and shutdown

The verified portable EXE started in graphical-practice mode on a new private Windows desktop, without switching the input desktop. The final probe independently identified one 570 × 520 WPF window by its launch-specific marker, primary thread, held process, process image and membership in that desktop. Two other visible HWNDs belonged to the same process (`UAC Input Indicator` and `UAC_InputIndicatorOverlayWnd`); neither was the practice window and neither received input or a close message. The probe rechecked the marked window, sent `WM_CLOSE` only to it, and observed process exit code 0. The private desktop and scratch directory were released and the ZIP digest was unchanged.

Earlier probes did not verify a clean shutdown: Windows denied a cross-process desktop-handle query, and counting every visible HWND as an application window rejected the two indicators. Those attempts are not passing evidence. The final probe used the intersection of the owned desktop's and the child thread's window enumerations, not a foreign desktop handle. This checks packaged WPF startup, not normal workspace first launch under a clean Windows identity.

## Scope

These tests include real Windows applications, an independent filesystem read-back and an embedded private WebView2 renderer. Provider fixtures and synthetic voice tests are not evidence of an authenticated model request or acoustic playback. Fresh account-powered project repair, live reviewed-screenshot reasoning, physical microphone/speaker barge-in, physical mixed-DPI and a clean Windows-profile first launch remain manual acceptance gates.
