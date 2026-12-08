# Task 18C.3C live acceptance verification

6 December 2026 (local UTC+05:30). **Partially blocked.** The frozen 18C.3B baseline is intact and focused checks exercised real Windows effects. This run did not observe a live KYNOVELT model choosing a Windows action, a model receiving a screenshot, or a physical mixed-DPI display transition. [Owner procedure](TASK_18C3C_LIVE_ACCEPTANCE.md)

## Recovered build and host

- Local `main` and local `origin/main` both pointed to `edfd6e76ed2eb809854bb66c06af021cc20fa580`. Intake status was 77 modified tracked paths and 51 untracked paths, with nothing staged. Only acceptance documents changed; production code, tests and binaries did not.
- Both test DLLs and the Desktop DLL matched the SHA-256 values in the [18C.3B record](TASK_18C3B_VERIFICATION.md#final-current-build-regression) before and after the focused runs. The retained build on SDK `10.0.404` had zero warnings and errors. No new restore, build or full regression was needed.
- The CLI shell was interactive in session 1, Windows x64 build `10.0.26300.0`, with a standard-user token. Native tests observed Windows `Default` and exercised UI Automation, capture and input. CLI filesystem access did not grant desktop-plugin access: the plugin could enumerate some app inventory, but opening the verified KYNOVELT executable returned `Computer Use was not approved to use desktop`. The browser plugin returned `The browser access host is unavailable`. Neither was bypassed.
- One active primary display (`DISPLAY1`, origin `(0,0)`) was `1920 x 1080` at 144 Hz and 120 DPI (125%). The native WPF test independently reported one intersecting display, a `1920 x 1080` virtual desktop and matching move/resize geometry with a final `430 x 240` physical client. WMI reported one active monitor connection. No second display, other scale or negative origin was observed. No display settings changed.

## Automated and native evidence

Retained `TestResults/18C3B-standard-final` contains 458 ExecutionProof passes and one privilege skip; all 254 Desktop cases passed, including real Calculator. The owner-run `TestResults/18C3B-privileged/symbolic-link.trx` contains one pass for `DanglingSymbolicLinkCannotRedirectCreation`, matching the skipped test ID `be9a6919-1668-5850-e3c2-8c9d310af63c`, class/method, assembly path and on-disk proof DLL SHA-256 `795A673A3FC801AEB183B7910C1BE1F62C327631CF1ED1F2C162382200A5E644`. That is **713 distinct passed cases on the unchanged build**. No new Administrator run was needed or performed. The three retained `TestResults/18C3B-owner-focus` reports contain nine further passes, zero failures or skips.

Current 18C.3C runs used `--no-build --no-restore -m:1` and `KYNOVELT_LIVE_WINDOW_TEST=0`. The real Calculator opt-in was enabled for the native focus. Reports are under `TestResults/18C3C-native`.

| TRX | Passed | Failed | Skipped | Observed result |
| --- | ---: | ---: | ---: | --- |
| `focused.trx` | 7 | 1 | 0 | Calculator, Character Map coordinate click, Paint/Character Map coordination, wheel/slider, window geometry, stale/occluded/revoked action checks and a handoff cancellation check passed. Notepad stopped before input. |
| `notepad-retry.trx` | 0 | 1 | 0 | Windows again did not grant foreground to the scratch Notepad window or its test prompt on `Default`. No save was attempted. |
| `route-and-permissions.trx` | 6 | 0 | 0 | Real Character Map semantic readback with all three permission modes and a fixture provider; canceled and timed-out approvals; fresh foreground samples; plan local-only capture and separate fixture BYOK image review. |

Thirteen of fourteen selected test identities passed in this session. Both failures were attempts at the same Notepad case, which stopped in `ConfirmTestForegroundAsync` before observation and input, not at Save As or readback. The unchanged case passed in the retained 18C.3B full run and all three accepted foreground rounds. Keep both new TRXs and use the [attended reproduction](TASK_18C3C_LIVE_ACCEPTANCE.md#owner-run-notepad-foreground-retry) to recheck. No production or test correction followed these attempts.

| Native action or control | Independent verification |
| --- | --- |
| Standard Calculator | The real UI read back `5`, `-3` and `12` for typed arithmetic. Denial, stale state and invalidation also had fixture coverage. No inference was involved. |
| Character Map and Paint | The actual Character Map checkbox matched expected UI Automation state after fixture-selected semantic actions and a reviewed coordinate click grounded in a real capture. Paint and Character Map were both observed in one enrolled task, but only Character Map changed. This did not transfer information into a second independently verified app output. |
| Vertical and horizontal wheel | Actual intended-axis offsets increased from zero while the outer pane stayed put. At the known upper limit the state stayed unchanged and the result was a typed boundary, not verified movement. |
| Slider drag | The target read back `20` to `80`; an expected `90` with actual `80` stayed unverified. The second slider did not change. Cancellation, revocation and Emergency Stop released the left button. Stale geometry, occlusion and wrong destinations failed closed. |
| Geometry and recovery | Native move/resize agreed with WPF client coordinates on the available display. Fixture checks exercised two fresh foreground samples, canceled or timed-out reviews without dispatch, and rejection of stale, occluded and revoked targets. Prior mixed-DPI and negative-origin transforms remain synthetic. |

## Live gates and security

KYNOVELT uses the official browser-driven ChatGPT plan integration: owner authorization at `auth.openai.com`, then model discovery and inference at `api.openai.com`. The [18C.1 record](TASK_18C1_VERIFICATION.md) documents the earlier exhausted allowance. This session did not recheck it: no owner-completed sign-in or eligible model was established. No KYNOVELT OAuth, catalog or inference request was sent, no live provider/model reply was observed, and no account or billing change was attempted. Codex CLI authentication is not evidence for KYNOVELT. Public documentation reads included the [sign-in contract](https://developers.openai.com/siwc/token-sharing-open-source/sign-in) and [model discovery and inference](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference).

| Acceptance gate | Disposition |
| --- | --- |
| Live natural-language action, unfamiliar app and cross-app outcome | **Pending owner sign-in, eligible model with usable allowance, and trusted reviews.** No held-out app was controlled by a live model and no cross-app outcome was verified live. Prior live milestones and fixture coordination do not close these gates. |
| Live wheel, drag and recovery | **Not run live.** Native effects, readback, interruption and release passed with fixtures; no live model selected, adapted to or replanned after these actions. |
| Reviewed screenshot reasoning | **Provider route blocked in this build.** The [official preview](https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations) documents conditional image input for compatible selected models. KYNOVELT's plan adapter rejects image-bearing requests before HTTP, and the host does not stage plan image transfer. Native Codex stays limited to account, usage and catalog. Local capture and mock transfer are not live visual reasoning. No gate bypass, fallback or API-key purchase is required or authorized. |
| Physical multiple-monitor and mixed-DPI | **Hardware unavailable.** The single-display native evidence and synthetic geometry evidence are separate. Transitions, off-origin and spanning-window effects require an owner-provided physical configuration and the [hardware procedure](TASK_18C3C_LIVE_ACCEPTANCE.md#physical-multiple-monitor-and-mixed-dpi-acceptance). |

Ask Me, Approve For Me and Full Access still use the shared dispatcher and exact scoped authorization. Full Access does not waive high-impact reviews. Windows foreground denial was honored; cancellation and revocation released held input. Identity, freshness, focus, occlusion, Emergency Stop, image restrictions and the disabled build/test/shell and native Codex turn paths were not changed. No credentials were read, created or restored by the agent.

## Handoff and cleanup

Preserved all TRXs and verified binaries. No test-owned process remained; removed only three confirmed empty temporary fixture directories. No screenshots or new account state were retained. The owner reference tree remained ignored and outside the Git index/history. Reference repositories, installed application files and sibling projects were not changed. At handoff, local `main` remained at `edfd6e7` with 77 modified tracked paths, 52 untracked paths (one new report), and nothing staged. Nothing was committed, published or written to GitHub.

**Next engineering task, with separate owner authorization: 18D.1 - Editor and typed CLI workspace.** The account, image route, attended Notepad and physical mixed-DPI checks do not block reviewed project inspection, diff/patch and typed CLI work with the existing dispatcher and journal. They remain open for Computer Use acceptance and release; do not use them as proof for later cross-tool claims. Keep general builds, tests, shells and native Codex turns disabled. Defer 18C.4 until a concrete browser or control case requires it. [15-stage roadmap](AGENT_UPGRADE_ROADMAP.md)
