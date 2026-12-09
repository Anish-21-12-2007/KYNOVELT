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

## Scope

These tests include real Windows applications, an independent filesystem read-back and an embedded private WebView2 renderer. Provider fixtures and synthetic voice tests are not evidence of an authenticated model request or acoustic playback. Fresh account-powered project repair, live reviewed-screenshot reasoning, physical microphone/speaker barge-in, physical mixed-DPI and a clean Windows-profile first launch remain manual acceptance gates.
