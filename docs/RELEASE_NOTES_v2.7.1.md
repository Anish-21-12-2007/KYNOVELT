# KYNOVELT v2.7.1

## What's New Since v2.7.0

- **Unified Agent + CLI execution engine.** Multi-step desktop and developer tasks run inside one conversation with `fs.*` file/patch/search tools, vetted `cli.run` developer commands, and managed background server jobs (`cli.background_start`, `cli.background_logs`, `cli.background_stop`).
- **Full-desktop composited screen capture.** Active-monitor capture in Full Access avoids focus/eligibility aborts, attaches real vision images to vision-capable models, and keeps overlay capture withholding clean.
- **Direct mouse control & Chrome profile selection.** `desktop.click` supports full-screen pointer actions in Full Access, and Chrome launches resolve named profiles from local profile metadata.
- **Desktop user-folder tools.** Relative paths in Full Access resolve from the Windows user profile, with known-folder support for `Desktop` (including OneDrive-redirected Desktop), `Downloads`, `Documents`, and `Pictures`.
- **Expandable CLI / Patch / Vision badges.** The Chat execution timeline renders expandable activity rows with bounded command output, file patch details, and vision capture metadata.
- **Autonomously built showcase website.** Added [website/index.html](../website/index.html), scaffolded, served, and visually verified by KYNOVELT from a single prompt, and previewed in `docs/assets/self-built-website.png`.

See the [build instructions](../README.md#build-from-source), [unified agent guide](UNIFIED_AGENT.md), and [Windows package verification](../scripts/packaging/README.md).

## Verification

- **Release build (`dotnet build KYNOVELT.slnx -c Release`):** 0 warnings, 0 errors.
- **Release test suite (`dotnet test KYNOVELT.slnx -c Release --no-build -m:1`):**
  - `KYNOVELT.ExecutionProof.Tests`: 553 passed, 0 failed, 1 skipped (`DanglingSymbolicLinkCannotRedirectCreation`, symbolic-link privilege required).
  - `KYNOVELT.Desktop.Layout.Tests`: 20 passed, 0 failed, 0 skipped.
  - `KYNOVELT.Voice.Tests`: 69 passed, 0 failed, 2 skipped (official Whisper and Parakeet model download fixtures).
  - `KYNOVELT.Desktop.Tests`: 431 passed, 3 failed, 1 skipped (`CalculatorUsesTheAuthorizedWindowsControlAndReadsItsResult`) in the full solution run; on isolated re-run of the 3 cases, 5 of 6 passed and `FullAccessReviewsHighImpactActionsAndPermitsRoutineCaptureAndLocalCheckbox` failed.
- **Windows x64 package:** `KYNOVELT-v2.7.1-win-x64.zip` passed `scripts/Package-Kynovelt.ps1` build and read-back verification with 691 entries (95,298,000 bytes). Its SHA-256 is `C59E73997C6B105E61BB5D537036B6E16F9DCE5EE1363036AC9295ECC71DA3B2`.
