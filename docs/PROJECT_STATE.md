# Project state

## WPF desktop v3.0.1 · 15 December 2026

The [v3.0.1 release notes](RELEASE_NOTES_v3.0.1.md) record the desktop changes, verification results and Windows x64 ZIP digest. See the [user guide](USER_GUIDE.md) for setup and [README](../README.md) for a gallery of isolated WPF captures. The milestone reports below describe earlier builds.

## Local desktop upgrade · 13 December 2026

The [v3.0.0 desktop](RELEASE_NOTES_v3.0.0.md) added local Whisper Large-v3-Turbo, spoken Ask reviews, Full Access monitor gestures and a Media Foundation screen recorder. See the [operation and verification notes](DESKTOP_UPGRADE.md) for limits, dependencies and testing. The historical milestone results below describe earlier builds.

## Phase 1 desktop application workflow · 9 December 2026

The post-v2.0.1 desktop host indexes installed graphical apps and uses the same launch and window tools from Chat and Work. Inline application approvals bind the local executable digest or exact package identity. Verified launches and focus changes hand off a task-local target to the existing UI Automation and reviewed screen tools. [Desktop behavior and permissions](TERMINAL_AND_APPLICATIONS.md)

The production catalog probe found 100 entries on the test machine, including 41 Windows packages. Both WhatsApp and Notepad resolved to their installed AUMIDs. The offline regression cases cover a 300-package discovery fixture, a Chat launch review, exact session approval scope, and a real eligible Win32 fixture window with independent handle and PID evidence. Authenticated model tasks with the installed WhatsApp and Notepad packages remain pending.

Debug and Release built with zero warnings and errors. All five focused Phase 1 tests passed, and the inline approval card was rendered with the offline provider fixture. The final standard-user Debug sweep passed 892 tests, failed four, and skipped the existing privilege-dependent symbolic-link case. On a focused retry the BYOK vision continuation and Character Map click passed. The Notepad save and native wheel and drag cases remained blocked at foreground activation and quiet input handoff, respectively. The earlier full Release sweep passed 891 tests, failed four native desktop cases including the optional real Calculator case, and skipped the same symbolic-link case. Foreground, input, and verification safeguards stayed active in every run.

### Phase 1 provider tool-calling fix

The Plan model selector and BYOK form previously defaulted tool calling off. Selecting a BYOK catalog entry with unspecified capabilities also reset it off. Plan and BYOK now default to offering local actions, and older saved BYOK profiles without an explicit preference marker adopt the new default. A current explicit opt-out is saved with the profile. Catalog entries known to lack native functions still select text-only mode.

The request policy tells the model to use the offered Windows tools for app requests. Ambiguous names return a bounded list of safe app names and catalog IDs. The exact `ms-settings:` alias resolves to the cataloged Settings application. The Debug build passed with zero warnings and errors, and the requested filtered suite passed 43 tests. Captured requests used offline Plan and BYOK transports in Chat and Work, then launched and independently verified an approved, real Win32 fixture window.

### Voice and desktop continuation fixes

Microphone capture now uses a continuous sinc resampler and feeds 16 kHz mono PCM to the voice pipeline. The detectors preserve up to 400 ms of pre-roll and reject short or near-silent triggers. SenseVoice defaults to English, with a saved language selector and a visible Windows SAPI notice when the recognition model is missing. Playback prebuffers each speech batch at its generated rate, applies 9 ms fades to speech segment boundaries, and keeps three device buffers queued.

Vision-capable Chat and Work routes offer the next model turn the captured window image after a per-frame HighImpact review. A coordinate action can follow a newly foregrounded, eligible window of the same pinned process. Chat shows a local outcome summary after actions if it has no final model reply to display.

Debug and Release builds reported zero warnings and errors. The Debug verification passed 46 voice tests, 54 targeted desktop tests, the separate three-window WPF verification, and nine layout tests. The full standard-user Release sweep passed 927 tests with zero failures and two skips (the privilege-dependent symbolic-link case and the opt-in real Calculator case). The audio tests used synthetic PCM and the reviewed-image tests used offline provider fixtures. The live Chrome account workflow, physical speech accuracy and acoustic interruption latency remain unverified.

### Conversation follow-ups and application handoff

Chat, Work and provider-backed Voice now send up to eight completed turns from the active conversation by default. Verified app launches and focus changes contribute concise summaries. Settings can turn history sharing off before selecting a provider. The preference persists locally.

Graphical launch keeps the activation PID as a hint and checks visible windows against the reviewed package AUMID, package family, or pinned executable. The host polls every 150 ms for up to nine seconds and independently binds the selected window. Follow-up browser and chat guidance uses fresh discovery, focus, and observation. Windows foreground restrictions and exact action and screenshot review remain in force.

Debug built with zero warnings and errors. The requested filter passed 28 tests. Supplemental desktop runs passed seven tests each, including the context opt-out, Voice follow-up, and reviewed capture checks. ExecutionProof passed 529 with the privilege-dependent symbolic-link test skipped. The Debug WPF Memory & Skills page rendered with history sharing enabled. Offline Plan and BYOK fixtures exercised Edge follow-up routing through the focus review, and a synthetic hosted-package fixture covered a PID mismatch. Live signed-in Chrome, Edge and WhatsApp tasks remain pending.

### WPF workspace and ChatGPT sign-in

Chat and Settings show the live loopback authorization URL while ChatGPT sign-in is pending. The default browser still opens. The copy action uses a transient clipboard entry and excludes it from Windows clipboard history and sync. The desktop clears the pending URL when the callback arrives or after cancellation or failure.

The matte workspace brings task activity and approvals into Chat, keeps the Workbench closed at startup, and presents Computer Use and Voice in compact floating windows. Voice engine configuration remains in Voice & Audio. Saved action summaries include the completed run identifier so Chat can rebuild the activity row after reopening a conversation.

The Debug solution build reported zero warnings and errors. Layout passed 11 tests, the requested desktop filter passed 42, Voice passed 46, and ExecutionProof passed 529 with the existing symbolic-link test skipped. Both WPF interface and control fixtures passed. At 2.5 seconds the isolated empty WPF fixture used 221.9 MiB working set and 155.9 MiB private bytes. Ten process snapshots found zero WebView2 descendants and the private WebView2 cache remained uninitialized. OAuth lifecycle tests used a real loopback listener with synthetic callbacks and mocked token exchange. Live account sign-in and physical voice quality remain unverified.

### Full Access, English speech recognition, and desktop companions

Full Access permits eligible masked screenshots, standard Windows and browser actions, and bounded workspace reads and checks within the active grants. The automatic image path keeps the exact image, task, and provider binding. Protected surfaces, recovery operations, and high-impact effects retain their policy checks. Chat renders assistant Markdown as native WPF text and code blocks.

Silero and managed pre-roll share one consumed sample offset. The detector trims overlapping native segments and clears its pre-roll on flush and after speech playback. English selects Parakeet TDT 0.6B v2 int8 when installed. SenseVoice is available as a separate multilingual download. The pinned official Parakeet archive was downloaded and extracted in an isolated fixture. The installed runtime decoded the upstream English WAV, and the Silero fixture returned two sample-exact, non-overlapping segments.

The Computer Use capsule, top-right badge, and amber voice core are independent native WPF windows. A minimized-main-window fixture exercised automatic listening, a synthetic provider request, playback, mute, and return to the typing capsule with no private WebView2 cache. Physical microphone accuracy and authenticated browser tasks remain pending.

## v2.0.1 verification

All four previously failing desktop cases passed in both the focused run and the complete integrated sweep. Debug and Release each built with zero warnings and errors. The separately elevated symbolic-link check passed on the matching binary: [892 distinct passes, no failures or outstanding skips](VERIFICATION_v2.0.1.md). The [portable-package record](VERIFICATION_v2.0.1.md#portable-package) identifies the build and exact ZIP bytes.

## Earlier post-tag investigation, 8 December 2026

This earlier investigation kept the v2.0.0 production sources unchanged. A separate build directory contained 429 verified solution, source, test and script inputs, with no reference repositories, local Git history, user profile data or previous project outputs copied in. The .NET 10.0.404 SDK restored all 14 projects using the installed package cache. Debug and Release each built with zero warnings and errors. The four Release suites ran serially, with the Windows thread and input desktop both named Default. The real Calculator case was enabled on a fresh scratch instance.

| Release test suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| ExecutionProof | 528 | 0 | 1 |
| Desktop | 311 | 4 | 0 |
| Voice | 37 | 0 | 0 |
| Layout | 10 | 0 | 0 |
| **Total** | **886** | **4** | **1** |

The image-review fixtures, WPF lifetime tests, real private WebView2 rendering and Calculator passed. Four native cases did not: Character Map rejected a changed pointer position; wheel/drag detected a held modifier or mouse button; a test cover did not own the requested hit point; and Notepad changed during post-input observation. The Notepad result is unverified, not permission to replay a write. None of these four cases overlapped another test case. A later eight-second check, with no test input injected, observed 23 changes in the Windows last-input timestamp. This does not establish what caused each failure. Targeted passes do not override the full sweep. No test assertion or production input safeguard was relaxed to mark a failure as passing.

A final readiness check waited up to 48 seconds for an uninterrupted 18-second input-idle interval before retrying those four tests. The longest observed interval was 2.047 seconds, so it sent no input and started no test. Resume on a dedicated, hands-off desktop.

A separately elevated, filtered run passed the symbolic-link test. Its test ID and assembly path matched the standard-user skip; the assembly SHA-256 before and after was `E9CCE8F35DBAB76CB7560EFD8435806693ACA916C264992236BC1BE9F769D46F`. Across both privilege levels this closes the only skip: **887 distinct passes, 4 failures, no outstanding privilege skip**. No Windows security settings were changed.

A fresh authenticated model repair and reviewed screenshot response, physical two-way voice and interruption, physical mixed-DPI and clean Windows-profile first launch are separate, unverified gates. The [attended field-repair procedure](../tests/Fixtures/AttendedWork/README.md) describes how to capture both redacted provider evidence and independent disk verification without importing credentials. The prerelease is not promoted or replaced by this candidate.

## Build and test from source

Use Windows 11 x64, the .NET 10 SDK and a standard user account. No reference repositories, provider credentials or private configuration are build inputs. Run these commands in PowerShell from the solution root:

~~~powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx -c Debug --no-restore
dotnet build KYNOVELT.slnx -c Release --no-restore
dotnet test KYNOVELT.slnx -c Release --no-build --no-restore -m:1
~~~

Keep the interactive Windows Default desktop unlocked and available to the tests. Do not run native input or layout suites concurrently or interact with their windows. A foreground denial or unverifiable observation is not a successful action. The symbolic-link test may need a separately authorized elevated run; do not weaken Windows security settings. Provider fixtures and synthetic voice tests do not certify account access, a physical microphone or acoustic interruption.

The [packaging guide](../scripts/packaging/README.md) explains the positive file inventory, third-party notices, portable ZIP and independent hash checks. Production source lives under `src/`; the execution proof console under `prototypes/` is a maintained integration host used by the test suite.
