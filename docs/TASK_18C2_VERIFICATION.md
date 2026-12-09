# Task 18C.2 foreground reliability and verification

5 December 2026 · KYNOVELT V1.1.0 local development.

## Recovered checkpoint

The local project was on main at `edfd6e76ed2eb809854bb66c06af021cc20fa580` with 96 changed or untracked paths. Task 18C.1 recorded 692 passes, two foreground-activation failures and one symbolic-link skip out of 695 in its last full run. The preceding run with the same production code passed both affected methods. The older guarded-save, real window capture, Calculator, task revision and Full Access behavior remain part of the regression baseline. [Task 18C.1 audit](TASK_18C1_VERIFICATION.md)

## Foreground root cause

Both earlier failures occurred in the scratch test's activation helper, before keyboard or pointer input. Opening a topmost WPF window does not confer the authority to activate it. This session's shell used a medium-integrity token and the OS reported `Default` for both the current thread and the input desktop. The foreground process was ChatGPT at diagnostic sampling. The old TRX did not identify the specific Windows last-input, menu or foreground lock condition. Foreground access is verified from the actual HWND after a bounded supported request. [SetForegroundWindow](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setforegroundwindow) · [GetForegroundWindow](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getforegroundwindow)

The earlier code also accepted the parent HWND while a modal was active and used cached popup information to treat another enrolled window as a legitimate source of foreground transfer. Now the exact modal must own foreground when present. A different enrolled window can be used as a transfer source only after its own identity is refreshed. Windows may refuse activation despite an apparently eligible request. The application issues at most one request, then samples actual foreground briefly. [GetLastActivePopup](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getlastactivepopup)

## Human handoff through Work Mode

- When the target has not received input and its foreground is lost or denied, the inspector and floating Work bar identify the affected application and explain how to bring it forward. The task waits locally for up to 30 seconds. A shorter remaining task deadline still applies.
- During the wait KYNOVELT sends no click or key and makes no new provider request. It clears reviewed controls, prior target observations, remembered editor text for the task, and dialog bindings. The old screenshot generation becomes invalid.
- Two consistent foreground samples of the same enrolled geometry release the wait. The original effect is abandoned. The agent gets a typed recovery result to make a fresh observation, then submits a separate proposal through normal authorization. Remaining calls in that model batch are returned as correlated rejected proposals without dispatch.
- Timeout stops the task with a foreground blocker. Cancellation and Emergency Stop remain available while waiting. A loss after any dispatch remains uncertain and requires inspection before another effect.
- The production path avoids promoting unrelated windows. Semantic UI Automation remains available where it can perform and verify work within its existing grants. Keyboard focus ancestry is checked again immediately before a key or shortcut. Windows receives each complete chord as one bounded input batch. Pointer wheel actions recheck the foreground, hit point and eligible ancestry after moving the cursor. [SendInput](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput)

The two native fixtures establish an exact ready scratch target before observing it for input. They request ordinary activation once, allow a bounded manual foreground handoff if needed, and record only safe process and desktop categories on failure. Notepad uses the production `window.focus` path before observation, explicitly exercises the reviewed keyboard shortcut, rejects traversal and verifies the entire contents of the resulting scratch file. Character Map uses a physical screenshot-grounded click and an independent checkbox readback. The foreground assertion stays enforced.

## Verification evidence

The standard test runner uses the same build, a normal Windows Default desktop, a separate TRX directory and the real Calculator opt-in. The focused protection tests cover exact modal matching, stable foreground sampling, cancellation, skipping queued effects, a fresh approved action and stopping on timeout. The native repetitions exercise Explorer screenshot capture, Paint and Character Map output, and practice-window state readback.

The final restore and build succeeded with zero warnings and zero errors on SDK 10.0.404 and Windows build 26300. The earlier successful full suite remains under `TestResults/18C2-standard`. Tests ran serially as a standard user. The complete suite preserved all 695 prior test identities and added 11.

| Run | Total | Passed | Failed | Skipped | TRX directory |
| --- | ---: | ---: | ---: | ---: | --- |
| Execution proof | 457 | 456 | 0 | 1 | `TestResults/18C2-final` |
| Desktop including the real Calculator opt-in | 249 | 249 | 0 | 0 | `TestResults/18C2-final` |
| Standard-user total | 706 | 705 | 0 | 1 | `TestResults/18C2-final` |
| Focused Administrator rerun of the skipped test | 1 | 1 | 0 | 0 | `TestResults/18C2-privileged/symbolic-link.trx` |
| Foreground contract focus | 11 | 11 | 0 | 0 | `TestResults/18C2-handoff` |
| Notepad and Character Map physical input focus | 2 | 2 | 0 | 0 | `TestResults/18C2-input` |
| Explorer, Paint, Character Map and practice-window repetitions | 12 | 12 | 0 | 0 | `TestResults/18C2-repetitions` |

Both formerly blocked physical input tests passed again in the full suite. Explorer's screenshot and local accessibility verification passed in all four focused rounds and in that suite. Both Calculator paths, task cancellation and revision, and the minimized Work-bar authorization and stale-grant tests passed. The standard WPF compact review test passed on the current build. I inspected the generated compact inspector and its Approve and Deny controls. The optional all-screens capture run produced that image, then reached its 40-second fixture timeout. An isolated non-capture run also timed out before the first practice image review. The former five-second test wait could end before the existing five-second graphical worker and three-second encoder budgets had elapsed. The fixture now surfaces a completed rejection promptly, gives the first review a bounded ten-second allowance, and gives the aggregate WPF test room for its independent stages. The unchanged production deadlines still apply. The isolated layout recheck passed in 15 seconds. The original timing variance was not reproduced with phase diagnostics. See `TestResults/18C2-render`, `TestResults/18C2-compact-review`, and `TestResults/18C2-layout-recheck`.

Windows skipped `KYNOVELT.Tests.ExecutionTests.DanglingSymbolicLinkCannotRedirectCreation` at standard privilege. The owner confirmed Administrator identity and ran the single case on 5 December 2026. The focused TRX records one pass, zero failures and zero skips. Its result reports 60.20 ms duration and the result timestamps span about 65.77 ms.

```powershell
Set-Location '.'
dotnet vstest '.\tests\KYNOVELT.ExecutionProof.Tests\bin\Debug\net10.0-windows\KYNOVELT.ExecutionProof.Tests.dll' '--TestCaseFilter:FullyQualifiedName=KYNOVELT.Tests.ExecutionTests.DanglingSymbolicLinkCannotRedirectCreation' '--ResultsDirectory:TestResults\18C2-privileged' '--Logger:trx;LogFileName=symbolic-link.trx'
```

The two TRXs name the same test ID, `be9a6919-1668-5850-e3c2-8c9d310af63c`, and the same execution-proof assembly at `tests/KYNOVELT.ExecutionProof.Tests/bin/Debug/net10.0-windows/KYNOVELT.ExecutionProof.Tests.dll`. The original assembly SHA-256 matched the previously recorded `3F115B56F1DC8A858394A8D842BD1A9E0ADD305EAE9BE5FFBCA7F45B650AA806` before the isolated 18C.3A build. **All 706 unique tests passed across the two 18C.2 runs.** Later builds have their own results and privilege gates. [18C.3A baseline summarized in 18C.3B](TASK_18C3B_VERIFICATION.md#recovered-checkpoint)

## Capability and live acceptance

The current provider allowance was last reported exhausted by the owner. The live procedure is ready for eligible account access. This checkpoint uses no new live inference and no paid fallback. The plan integration exposes semantic/window metadata. The BYOK fixture proves the reviewed image transport and a separate native fixture proves a screenshot-grounded click. Actual remote screenshot-based reasoning requires an eligible image route and live evidence. Live proof is also pending for open-ended graphical adaptation, unfamiliar applications and cross-app workflows. Hardware mixed-DPI testing and nontrivial wheel and drag effects need stronger independent readback. Coordinate mapping already has mixed-DPI and negative-origin fixtures. [Subsequent live gates and limits](TASK_18C3C_VERIFICATION.md#live-gates-and-security)

The revised roadmap separates native wheel and drag effect verification in 18C.3B, and a reviewed screenshot-to-action workflow and unfamiliar-app foreground handoff in 18C.3C. Both need concrete independent readback. Actual mixed-DPI monitor acceptance needs representative hardware. [18C.3B gesture results](TASK_18C3B_VERIFICATION.md)

## Modules and local state

Changes are in the desktop target, coordinate input and dispatcher, the Work bar and inspector, the shared agent and action-result contracts, targeted regression fixtures, and these project documents. The task does not open another app's private state. Codex and ChatGPT serve as read-only references. Work and generated test evidence remain in the local checkout. Git main still points to `edfd6e76ed2eb809854bb66c06af021cc20fa580`. The working tree has 68 modified tracked paths and 33 untracked paths including inherited work. Test-owned Windows processes closed through the fixtures. Cleanup removed 115 verified synthetic scratch workspaces and 14 generated screenshots while retaining the TRX evidence. This task created no live authentication state or backups. GitHub received no writes.

```powershell
Set-Location '.'
dotnet run --project .\src\KYNOVELT.Desktop\KYNOVELT.Desktop.csproj --no-build --no-restore
```
