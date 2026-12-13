# KYNOVELT v3.0.0

**Release date:** 2026-12-13  
**Tag:** `v3.0.0`

## What's New Since v2.7.1 (and v2.7.0)

- **Unified Agent + CLI Engine:** Single execution loop combining native shell/CLI (`cli.run`, `cli.background_start`, `cli.background_logs`, `cli.background_stop`), user-space file/code tools (`fs.list`, `fs.glob`, `fs.grep`, `fs.read`, `fs.write`, `fs.patch`, `fs.copy`, `fs.move`, `fs.delete`), and live Windows GUI automation with zero mode switching.
- **Whisper Large-v3-Turbo & Custom Vocabulary Voice Pipeline:** Offline Whisper Large-v3-Turbo (`ggml-large-v3-turbo-q8_0.bin`, CUDA with automatic CPU fallback) alongside Parakeet TDT English and Kokoro TTS, Markdown-free TTS speech sanitization, Custom Vocabulary & Names biasing, 3-second Mic Diagnostic, and **Hands-Free Voice Approvals** in `Ask` mode.
- **Native MP4 Screen Recorder:** Built-in Windows MediaFoundation screen recording (`Vortice.MediaFoundation`) with a floating timer and Stop pill.
- **Full-Desktop Vision, Direct Control & Rolling Pruning:** Composited monitor capture (overlay-tolerant), DPI-aware physical mouse/drag/keyboard gestures, full Windows app discovery (`VS Code`, `Antigravity`, elevated `.lnk` shortcut resolution, Explorer-delegated Chrome profile + URL navigation), and rolling screenshot pruning (84% smaller vision payloads).
- **60 FPS GPU-Accelerated WPF Motion & Zero-Approval Owner Mode:** Pure WPF Windows 11 Mica shell with **0 WebView2 processes** at startup, animated welcome ribbon and Voice Core 32-band frequency visualizer, and opt-in **Zero-Approval Owner Mode** + **Restart KYNOVELT as Administrator** in **Settings → Permissions & Apps**.
- **Flagship Documentation & Refreshed Visual Gallery:** Added [User Guide](USER_GUIDE.md), updated [README](../README.md) with all 7 sanitized `v3.0.0` screenshots in `docs/assets/`, and verified the autonomously built showcase website in [website/index.html](../website/index.html).

See the [User Guide](USER_GUIDE.md), [Unified Agent Guide](UNIFIED_AGENT.md), and [Packaging Guide](../scripts/packaging/README.md).

## Verification

- **Release build (`dotnet build KYNOVELT.slnx -c Release`):** 0 warnings, 0 errors.
- **Release test suite (`dotnet test KYNOVELT.slnx -c Release --no-build -m:1`):**
  - `KYNOVELT.ExecutionProof.Tests`: 554 passed, 0 failed, 1 skipped (`DanglingSymbolicLinkCannotRedirectCreation`, symbolic-link privilege required).
  - `KYNOVELT.Desktop.Layout.Tests`: 23 passed, 0 failed, 0 skipped (including refreshed `v3.0.0` layout fixture captures).
  - `KYNOVELT.Voice.Tests`: 85 passed, 0 failed, 2 skipped (official Whisper and Parakeet model download fixtures).
  - `KYNOVELT.Desktop.Tests`: 464 passed, 2 failed, 1 skipped (`CalculatorUsesTheAuthorizedWindowsControlAndReadsItsResult`) in the full solution run; on isolated re-run of the 2 foreground-handoff failures, `NotepadCreationAndSaveDialogEnforceWorkspaceContainmentAndVerifyFileOnDisk` passed and `FullAccessReviewsHighImpactActionsAndPermitsRoutineCaptureAndLocalCheckbox` failed (`Rejected The visible window content changed after image review`).
- **Windows x64 package:** `dist/KYNOVELT-v3.0.0-win-x64.zip` passed `scripts/Package-Kynovelt.ps1 -FinalBuild -OutputDir KYNOVELT-v3.0.0-win-x64` build and read-back verification with **724 entries** (**240,876,836 bytes**).
  - **SHA-256:** `5754CFCDDC7EA54D8DBDD00C92F75A714FBD1710B83E0612670C0DC96F55A44A` (recorded in `dist/KYNOVELT-v3.0.0-win-x64.zip.sha256`).
