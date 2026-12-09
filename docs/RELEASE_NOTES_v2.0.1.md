# KYNOVELT v2.0.1

**Windows x64 prerelease · 9 December 2026.** [All 892 distinct tests passed](VERIFICATION_v2.0.1.md), including the separately elevated symbolic-link check on the matching assembly.

This Windows x64 maintenance release focuses on the reliability of reviewed desktop actions and on making their verification reproducible. The [v2.0.0 record](V2_VERIFICATION.md) still describes the original tag and archive.

## Desktop input

- Native fixtures wait for the enrolled scratch window to be foreground, modifiers and buttons to be released, and the last-input timestamp to stay unchanged for a full second. This happens before the action; a failed action is never retried by the fixture.
- The test cover is a non-activating, owned Win32 popup in the topmost band. The test checks that the exact cover HWND owns the requested point and does not take foreground. A rectangle over the right coordinates alone is not an occlusion test.
- If an absolute move never reaches its reviewed pixel, the input diagnostic now distinguishes that from a cursor that moved away after confirmation. Neither case authorizes sending a click at another position.

## Build and acceptance

If a UI Automation traversal straddles a change to the document title, popup, bounds, or display geometry, the app discards that observation and identifies the changed category without disclosing either sampled value. It does not replay the input or report an uncertain edit as successful.

The solution includes all four test suites. The Desktop and ExecutionProof suites copy the process fixture from the resolved project output, including redirected builds. Tests that own a WPF application or private WebView2 controller run in bounded, separate STA processes. The [optional attended diagnostic](../tests/Fixtures/AttendedWork/README.md) uses the same synthetic field folder for preparation, human review and independent disk verification. It cannot sign in or grant permissions on the operator's behalf.

## Install

The sealed portable EXE opened its marked WPF practice window on a private desktop and exited cleanly after that window was closed. The [verification record](VERIFICATION_v2.0.1.md#packaged-wpf-startup-and-shutdown) distinguishes this from normal first-run setup.

Download `KYNOVELT-v2.0.1-win-x64.zip` and its SHA-256 file from this release. The ZIP is **94,930,769 bytes**; its SHA-256 is `3382766d07120ecc8f9d9b522096f3d22fb8817e84cac31867a40be52a6dc8db`. Compare with PowerShell's `Get-FileHash`, extract the entire ZIP into a new folder, then launch `KYNOVELT.Desktop.exe` as a standard user. The .NET runtime is included. Embedded browser panes need WebView2 Evergreen; browser Work also needs Edge. Text use needs neither a microphone nor downloaded voice models. See the [README](../README.md#install-and-launch) for provider setup and security boundaries.

Passing fixture tests is not proof of fresh authenticated project repair, live screenshot reasoning, physical two-way speech and acoustic interruption, physical mixed-DPI behavior, or first launch under a clean Windows identity. These remain separate acceptance gates. This release does not enable unattended model execution or turn a working directory into an operating-system sandbox.
