# KYNOVELT

KYNOVELT is a Windows desktop app for AI chat and work with local files, projects and apps. Use **Chat** to ask a question or **Work** to give the app a task. The model proposes actions; the app checks your permissions, performs the actions it allows and reports what it can independently verify.

**v2.0.1 · Windows x64 prerelease · 9 December 2026.** [Download KYNOVELT](https://github.com/Anish-21-12-2007/KYNOVELT/releases/download/v2.0.1/KYNOVELT-v2.0.1-win-x64.zip) · [Release notes](docs/RELEASE_NOTES_v2.0.1.md) · [Changelog](CHANGELOG.md)

All [892 distinct regression tests passed](docs/VERIFICATION_v2.0.1.md), including the real Windows desktop cases and a separately elevated symbolic-link check. This is not a claim of clean-profile, live account or physical voice acceptance.

## Install and launch

1. From the [v2.0.1 release](https://github.com/Anish-21-12-2007/KYNOVELT/releases/tag/v2.0.1), download `KYNOVELT-v2.0.1-win-x64.zip` and its `.sha256` file, not the source archive. In PowerShell, run `Get-FileHash .\KYNOVELT-v2.0.1-win-x64.zip -Algorithm SHA256` and compare the result with the checksum file and [verification record](docs/VERIFICATION_v2.0.1.md#portable-package).
2. Use **Extract All** into a new folder. Keep the files together and open `Start-KYNOVELT.bat` or `KYNOVELT.Desktop.exe` on an interactive Windows x64 desktop as your normal user. No separate .NET runtime or SDK is needed. If execution is blocked, leave Windows and organizational protections in place.

Embedded panes need the **Microsoft Edge WebView2 Evergreen Runtime**. Browser Work needs the **Edge desktop browser** as well and does not use your signed-in browser session. Text use needs neither a microphone nor voice models; see the [optional voice prerequisites](docs/RELEASE_NOTES_v2.0.0.md#install).

## Try a local task without an account

Choose an empty folder on a fixed local NTFS drive and grant it **read/write**. In **Work**, keep **Ask Me**, enter `/starter web Demo` and choose **Run task**. Review the proposed files and archive, then compare the resulting files and `Demo.zip` with the inspector. This command does not contact a model, build the project or run the generated code.

The main window and floating bar share one foreground task. Schedules are reminders, not unattended execution. See the [Work guide](docs/WORK_MODE.md) for local commands, project edits and approved Windows actions.

## Connect a model

For AI chat or natural-language Work, choose an eligible [ChatGPT plan account](docs/CHATGPT_PLAN.md) or a separate [OpenAI, Anthropic or Google Gemini API-key profile](docs/PROVIDERS_AND_STORAGE.md). Check the displayed HTTPS destination before model discovery or inference. Enter keys in the masked Settings field, not in chat. Remembering credentials is opt-in and uses current-user Windows DPAPI. A plan limit does not trigger API billing.

## Privacy and Stop

- Grant [one physical folder per task](docs/FILESYSTEM.md), read-only unless writes are needed. Even **Full Access** does not grant another target or waive mandatory reviews. Sharing file text, terminal output or window images with a provider requires review.
- History and completed summaries are stored under `%LOCALAPPDATA%\KYNOVELT`. Sending prior context is opt-in per profile. Voice dictation stays local by default; opting into continuous voice chat sends finalized transcript text, not approval for Work.
- Workbench PowerShell is for commands **you** type. It runs with your Windows permissions, not in a sandbox. The model has no general shell, build or test runner.
- **Emergency Stop** cancels active work and pending reviews and blocks new requests until a new conversation. It cannot undo effects or recall data already sent. Restart does not restore tasks, grants or approvals.

## Build and test from source

Use PowerShell at the repository root with the **x64 .NET 10 SDK** and access to the NuGet dependencies. A [recorded development host](docs/TASK_18D2_VERIFICATION.md) used Windows 11 Home x64 (build `26300`), SDK `10.0.404` and runtime `10.0.15`. These are tested versions, not minimum requirements.

Use a dedicated, unlocked interactive desktop for tests that need foreground input, capture or WebView2. For the optional real Calculator case, set `$env:KYNOVELT_TEST_CALCULATOR = '1'` only with a dedicated English Standard Calculator. The commands below leave live-model window testing off.

```powershell
$env:KYNOVELT_LIVE_WINDOW_TEST = '0'
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx -c Release --no-restore
dotnet test KYNOVELT.slnx -c Release --no-build --no-restore -m:1
```

The solution includes **ExecutionProof**, **Desktop**, **Voice** and **Layout**. The [v2.0.0 record](docs/V2_VERIFICATION.md) remains specific to that earlier release. When updating the [project state](docs/PROJECT_STATE.md), record the revision and environment with its passes, failures and skips. Fixture passes do not establish live provider, physical voice or clean-profile acceptance.

The [optional attended Work diagnostic](tests/Fixtures/AttendedWork/README.md) has offline build pinning and an independent synthetic-file checker. It never runs as an xUnit test; a live attempt requires a separate human launch and approval.

To launch the Release build, use `dotnet run --project src/KYNOVELT.Desktop/KYNOVELT.Desktop.csproj -c Release --no-build`.

## Maintainer references

- [Requirements](docs/REQUIREMENTS.md) · [Architecture](docs/ARCHITECTURE.md) · [Decision records](docs/decisions/)
- [Permissions](docs/PERMISSIONS.md) · [Threat model](docs/THREAT_MODEL.md) · [Third-party notices](docs/THIRD_PARTY.md)

## The three interfaces

These Windows controls were rendered with isolated fixture data. The images do not show a signed-in account, a live model response or a microphone recording.

![Main workspace, showing an empty Memory and Skills page](docs/media/main-workspace-fixture.png)

![Floating Work bar with its permission mode and emergency stop](docs/media/work-bar-fixture.png)

![Voice HUD showing a synthetic transcript and local controls](docs/media/voice-hud-fixture.png)
