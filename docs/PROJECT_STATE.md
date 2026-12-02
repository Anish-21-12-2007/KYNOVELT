# Project state on 2026-12-02

## Task 16 initial source publication

The source preview retains the application, both test suites, the proof console and the architecture and security references. Historical desktop captures and local development backup records were excluded from publication. Required runtime assets remain in the source tree.

The standard-user regression run included the real Windows Calculator case. **560 total, 559 passed, zero failed, and one symbolic-link test skipped** because Windows denied link creation with privilege error 1314. The project owner subsequently ran only DanglingSymbolicLinkCannotRedirectCreation in Administrator PowerShell and reported **one passed, zero failed, and zero skipped**. All 560 tests have therefore passed across two runs. The application was verified as a standard user.

## Task 15 Work Mode, Windows apps, ZIP and conversation deletion

Work Mode uses the configured tool-capable model, the existing permission engine, and the filesystem, app, project and semantic graphical tools available under the current grants. Ordinary Chat sends no execution declarations. Work has a compact window, pause and resume, cancellation, emergency stop, foreground review and a bounded optional extended budget. The compiled desktop showed the floating window. An isolated desktop fixture submitted from it. A real restart restored Work Mode and Computer Use without restoring a workspace, a graphical target or a pending approval. The conversation sidebar now offers Delete conversation for each row with confirmation. Regression coverage verifies that deleting a different conversation retains the active draft, removes the selected conversation's runs and survives restart.

The live GPT-6-Luna session discovered models after the user signed in. It proposed and completed separate Ask Me actions to create the test folder and a 75-byte HTML file. Independent disk readback matched every byte and SHA-256 `B4365F345047D66FE9CAE83BC023F7315BF46FD601BEB031361B5B1235235078`. Browser policy disallowed opening the local file, so the page's rendered behavior remains unverified. A second live objective confirmed the real Standard Calculator display returned `68` for `17 × 4`. A third found and opened Character Map, with a matching Windows process and window. The final app-discovery implementation found 56 direct desktop apps, 38 packages and the two native CLIs on this PC. Local verification used the production launch service to start Codex and Claude Code without arguments, independently checked each process image, and confirmed cleanup on disposal. The CLIs were launched locally without live model proposals or CLI sign-in/turns.

Fixture tests exercise reviewed ZIP creation, inspection, extraction and copying, including mismatch and unsafe archive handling. ZIP creation and extraction now bind their trusted approval target and independent verification to the same destination. App discovery now skips candidates that fail the existing protocol and identity guards without aborting discovery. General third-party graphical control, ongoing CLI coding turns, WhatsApp composition and sending, project builds/tests, local runtime verification and executable packaging remain outside the verified scope. ZIP and combined ZIP-plus-app execution were not exercised with a live provider. Existing supported API-key transport and security regressions ran with fixtures.

The clean restore and build passed with zero warnings or errors. The final suite returned **560 total, 559 passed, zero failed and one skipped**. The proof project returned 417 passed and one existing Windows privilege error 1314 symbolic-link skip. The desktop project passed all 142 cases, including the opt-in real Windows Calculator case. Twenty stale output directories and the task's live synthetic workspaces were removed. The KYNOVELT local snapshot, startup entry and development conversations were cleared. A first launch verified no account, API profile, conversation history, workspace grant or pending task, with Ask Me selected and Computer Use off. The KYNOVELT application was closed and its empty initialization snapshot removed. The authored checkout contains 235 files across one solution and ten projects. [Work Mode guide](WORK_MODE.md)

## Task 14 KYNOVELT rebrand and verification

The desktop and proof console now build from `KYNOVELT.slnx`. The solution's application projects, assemblies, namespaces, WPF resource references and test project identities use KYNOVELT. The desktop executable uses the new product metadata and K icon. The workspace, practice window, tray, startup entry, single-instance IPC, diagnostics and test switches use the new identity. The generic ProcessFixture remains an internal test executable. Historical task records, old migration names and both generations of protected-path exclusions retain the former name where required. The existing `auraProcessId` tool-wire field remains compatible with the established process tool schema.

The existing Windows user snapshot moved byte-for-byte from `%LOCALAPPDATA%\AURA\workspace.aura` to `%LOCALAPPDATA%\KYNOVELT\workspace.kynovelt`. The app restored the remembered ChatGPT account, conversation history, dark theme, close-to-tray behavior and Computer Use preference, with Ask Me and no restored target grant. Stable DPAPI entropy, credential references and OpenAI-issued registration IDs were preserved. Fixtures also exercised remembered API-key profile migration, recovery-object preservation and collision handling. The real snapshot had no supported API-key profiles to test live. Legacy unsupported profiles remained inactive. An interactive test was found bootstrapping the production workspace and writing its test host into the startup entry. The test now bypasses the production bootstrap, the registry adapter rejects foreign executables, and the user's original startup opt-in was restored to the renamed desktop.

Live discovery returned 10 eligible ChatGPT models. GPT-6.2 Sol replied `Ready.` and recalled `LANTERN` in a follow-up that used the synthetic conversation's opt-in context. The plan also proposed native `file.create` for `kynovelt-task14-check.txt` in an isolated create-only workspace. The trusted Ask Me workflow recorded the action as Verified. Independent readback found the exact 36 UTF-8 bytes of `KYNOVELT native action verification.` without a trailing newline. SHA-256 `A974171843637B1C22C33F133C28071954BDD4C26FCD122D32156C0191A2602F`. A real Windows Standard Calculator passed the authorized UI and readback checks with fixture transport.

The live desktop verified Settings navigation, theme switching, maximize and restore, hiding to the tray, same-instance reactivation, pause and resume, the Emergency Stop latch and reset, Computer Use across conversations and restart, and explicit exit. The existing Open shortcut conflicted with another Windows registration. The fixture suite exercises permission modes, mandatory reviews, scope containment, file and project tools, restricted terminal and application controls, graphical revocation, image transfer review, lock and sleep events, provider usage and error states, and the no-fallback boundary. Real system lock and sleep, live personal API-key routes and live vision were outside the observed checks.

The final clean restore and build recorded zero warnings and errors. The complete suite ran with the opt-in real Calculator case enabled. The proof suite passed 407 of 408 cases and the desktop suite passed all 140. Total **548 cases, 547 passed, zero failed, one skipped**. Windows denied symbolic-link creation with privilege error 1314. The test and Windows security configuration were preserved. An earlier random test workspace name fell within the protected-extension rules. The fixture now uses a GUID without an extension. The corrected suite left the repaired sign-in startup entry unchanged. The final desktop showed Connected and idle after restart, observed zero established TCP connections during the idle sample, and exited through its own control.

Repository cleanup recycled 21 verified development archives, 14 obsolete interactive desktop captures and 22 pre-rebrand output directories. After final verification, 21 regenerated test or intermediate output directories and six desktop debug symbol files were recycled. The temporary empty working-directory alias was removed. The current ignored desktop runtime remains at the registered startup path. The authored inventory contains 229 files and assets, one solution and 10 projects. Synthetic documentation evidence, all source, meaningful tests, dependency notices and Git metadata were retained. The credential artifact scan found no private key containers or user snapshots in the authored tree. The release provider list stays limited to ChatGPT sign-in, OpenAI API, Anthropic API and Google Gemini API. Live API-key, live vision, packaging, signing, clean-machine installation and publication remain pending.

## Task 13C.8 release provider scope

V1.0.0 exposes OpenAI, Anthropic (Claude) and Google Gemini as API-key providers in the desktop and proof console. The desktop also retains separate ChatGPT account sign-in. Removed development provider kinds keep their saved numeric identities for reading older stores. Their profiles stay inactive, their keys are skipped when opening provider sessions, and a stale active selection clears without switching to a supported provider. The compatible adapters remain available to internal fixtures.

Targeted local maintenance removed the temporary Agent Router testing credential and replaced its old binding reference through the AURA storage layer. A reopened snapshot retained the profile's inactive settings and showed the target encrypted record was absent. Both other protected credential records and the ChatGPT vault matched their original bytes. The maintenance check did not decrypt a credential or send a provider request. [Saved profile handling](PROVIDERS_AND_STORAGE.md#unsupported-saved-profiles)

Restore and build succeeded with zero warnings and errors. The two `task13c8-final.trx` reports record 541 passed, zero failed and the existing symbolic-link privilege skip. The desktop suite includes 134 passing cases and the actual Calculator check with a fixture provider. The rebuilt Settings screen showed the three supported API-key presets, an inactive-profile notice and a disabled saved-profile test. The remembered ChatGPT account displayed Connected. The desktop restored Computer Use with no authorized target and displayed Ask Me and Emergency stop. ChatGPT model discovery and inference passed the automated fixtures. This checkpoint sent no live provider requests.

## Task 13C.7 Agent Router checkpoint

Agent Router and Other are distinct in Settings and the proof console. New Agent Router profiles default to the documented enterprise Chat Completions route. The desktop can query the enterprise key-scoped catalog, display `support_apis` and keep catalog data scoped to the current route. Sol and Astra are explicitly labeled development candidates. Fixed built-in profile validation is independent of catalog availability, so existing editable Agent Router profiles retain their exact saved destination and DPAPI binding.

The previous public-host HTTP 401 remains unclassified. The enterprise API reference documents Chat Completions, Responses and a key-scoped model catalog. Its published model table does not establish Sol, Astra or account-specific function calling. Live catalog, inference, follow-up, reviewed execution and restart verification require the user's own gateway key entered and saved in AURA. [Later live test evidence](#task-13c7-live-public-connection)

The follow-up desktop inspection found two remembered profiles with the same name and model. The public `https://agentrouter.org/v1/responses` profile showed **Configured · untested** in the inspected session. Selecting the existing enterprise `https://co.agentrouter.org/v1/chat/completions` profile revealed **Connection failed** beside the same unclassified HTTP 401 shown in the editor footer. This identifies the saved profile that failed. The issuing host and the reason for the gateway rejection still need confirmation. No credential was read or sent during inspection.

The profile picker now displays host and protocol for Agent Router. **Test saved profile** shows its result on the selected saved profile card. The footer labels the editor destination and includes the exact catalog URL in catalog errors.

The follow-up restore and build passed with zero warnings and errors. Both projects' `TestResults/task13c7-route.trx` reports total 539 cases, with 538 passed, zero failed and the existing symbolic-link skip. The desktop displayed both distinct profile labels after restart. The selected enterprise profile displayed **Remembered on this PC**, and ChatGPT still displayed **Connected**. Agent Router inference with the remembered key awaits confirmation of its issuing host.

The account owner confirmed that the key was issued by `agentrouter.org`. The saved public profile uses Responses and the publisher's public setup example uses Chat Completions. The enterprise profile's 401 cannot establish public authorization. AURA now recognizes allowlisted gateway codes at either level of an error envelope and keeps conflicting codes unclassified. The regression fixtures reproduce the envelope reported in issue #25 and exercise the public Chat Completions request. [Public guide](https://github.com/agentrouter-org/docs/blob/main/en/codex.md) · [Issue #25](https://github.com/agentrouter-org/docs/issues/25)

Restore and build passed with zero warnings or errors. Both `TestResults/task13c7-error-envelope.trx` reports total 542 cases, with 541 passed, zero failed and the existing symbolic-link skip. All 132 desktop cases passed. The rebuilt UI displayed the remembered ChatGPT account as Connected. The public Chat Completions form previewed `https://agentrouter.org/v1/chat/completions` with the Sol candidate `gpt-6.2-sol`. The new profile needs the owner to enter the key under the new protocol binding before a live test.

Restore and build passed with zero warnings and errors in the first Task 13C.7 checkpoint. That run recorded 538 cases, 537 passed, zero failed and the existing symbolic-link skip. Both projects wrote `TestResults/task13c7-final.trx`. The first run found the storage validation coupling, an outdated preset expectation and the missing scratch Calculator for its opt-in case. These passed in the checkpoint run. The rebuilt settings screen displayed separate Agent Router and Other entries, both development candidates and the catalog destination. The remembered ChatGPT registration displayed Connected after launch.

### Task 13C.7 profile save investigation

The WPF Save button created and selected a separate public Chat Completions profile in an isolated store containing an enterprise Chat Completions profile and a public Responses profile. The test used three synthetic keys. After reopening the store and workspace, the selected public profile retained its exact endpoint, protocol, model and DPAPI key binding. The prior profile IDs, routes and keys also persisted. Changed bindings failed to recover the synthetic key.

An injected snapshot-write failure reproduced a stale **Profile saved** message in the footer. The footer now gives the immediate failure reason. After success it identifies the created or updated profile, the selected model and destination, and whether the key is remembered. Distinct **Save new profile** and **Save changes** controls identify the action.

Restore and build succeeded with zero warnings or errors. Both `TestResults/task13c7-profile-save.trx` reports total 542 cases, with 541 passed, zero failed and the existing symbolic-link skip. The real desktop restored ChatGPT as Connected and showed the two previous saved Agent Router profiles before the new profile was created.

### Task 13C.7 live public connection

The user entered a temporary key in AURA's masked field. AURA confirmed creation and selection of **Agent Router Public Chat Completions**, model `gpt-6.2-sol`, at `https://agentrouter.org/v1/chat/completions`, with the key remembered on this PC. After a full exit and relaunch, AURA restored the same active model, host, protocol and remembered-key status. The ChatGPT plan still displayed **Connected**.

One tool-free **Test saved profile** request after restart received **HTTP 401**. AURA's allowlisted error classifier reported **Agent Router rejected this client**. The gateway request ID was `20261201185925725734800lh28g9DAGg6ib`. The saved binding and request destination were verified locally. The gateway denied the AURA client for this request and did not establish model access. Sol and Astra inference, follow-up conversation, native function calling and file creation with independent readback remain blocked by live Agent Router access. No further live request or code change was needed for this checkpoint. The temporary key can be revoked.

## Task 13C.6 live inference checkpoint

The live Task 13C.5 build read an 850,906-byte model catalog, parsed 12 entries and published 10 listed models. This confirms that the old 512 KiB catalog limit was too small for the account response. With GPT-6.2 Sol selected, ordinary Chat and the old tool-free connection test each reached HTTP 200 at `https://api.openai.com/v1/responses` before failing with `InvalidResponse`. The old report had no response media or stream-stage evidence.

The diagnostic build sends the documented four-field `model`, `input`, `store`, `stream` payload from **Test model**. It logs only allowlisted media, content encodings and event types, byte counts and fixed rejection categories. It retains existing receive budgets and the production Chat request and parser requirements. [Inference contract](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)

Restore and build succeeded with zero warnings and errors. `TestResults/task13c6-diagnostics.trx` records 532 cases across both projects, with 531 passed, zero failed and the existing symbolic-link skip. All 130 desktop cases passed, including the real Calculator with a fixture provider. The diagnostic cases cover the minimal request, event and media logging, and omission of provider-controlled content. After a real desktop restart, the header still showed **Computer Use: On (No target)**. The preference persisted and the new session showed no active device grant.

The user-operated minimal retest sent 118 request bytes with zero tool declarations and received HTTP 200 with no `Content-Type` header. The client recorded `rejection=ContentType` before reading any body bytes. The repair lets the bounded SSE parser check a response with no media-type header. Explicit malformed or incompatible media types still fail, and the parser still requires a valid completed event before publishing text or a tool call. [HTTP media-type semantics](https://www.rfc-editor.org/rfc/rfc9110.html#section-8.3)

The repaired desktop restored the user's remembered registration and refreshed 10 listed models without browser sign-in. The single minimal GPT-6.2 Sol retest received HTTP 200 with no media type, read 7,536 wire bytes across 12 SSE events and validated `response.completed`. Its largest event was 2,263 bytes. The diagnostics recorded `inferenceVerified=True`. Ordinary Chat then sent `hi` to the official Responses endpoint and displayed the genuine reply “Hi! How can I help?”.

Restore and build succeeded with zero warnings or errors. Both `TestResults/task13c6-sse-fix.trx` reports total 536 cases, with 535 passed, zero failed and the existing symbolic-link skip. All 130 desktop cases passed. Added regression cases accept valid headerless SSE and reject headerless plain JSON, explicit JSON and an invalid content-type declaration.

## Task 13C.5 interactive authentication checkpoint

The interactive desktop had no running AURA process at the start of the check. AURA launched from the latest repository Debug output. Its Copy connection diagnostics report matched the on-disk provider module ID `757d8cd3-4fa0-41ec-a211-41820c88971b`. Settings showed a saved registration, **Not connected**, an empty model picker and disabled model refresh. The report confirmed that local storage was ready, sign-in was available and no plan grant was active. The visible conversation's HTTP 401 came from its Agent Router request. [Authentication evidence](CHATGPT_PLAN.md#task-13c5-interactive-evidence)

The first attempt reached OpenAI's account chooser, then timed out after five minutes without a callback. The account owner completed a second attempt. The report confirms a successful browser callback, token HTTP 200, signed identity and registration binding, and both requisite plan scopes. Three HTTPS catalog requests returned HTTP 200 and failed in `ModelRequest` before model parsing. The old 512 KiB body cap was below the 667,893-byte public OpenAI sample. The repair gives catalog responses a 2 MiB bound and records a sanitized byte count or failure reason. Live verification on the rebuilt app is required to determine the actual response size for this account. [Release gate](RELEASE_READINESS.md#task-13c5-live-gate)

### Dangling symbolic-link test

The focused test reproduced the existing discovery-time skip. Its `SymbolicLinkFactAttribute` tried to create a link to a missing target in an isolated temp directory. An independent .NET `File.CreateSymbolicLink` probe under the same non-elevated Windows account returned `IOException` with HRESULT `0x80070522` (`ERROR_PRIVILEGE_NOT_HELD`, Win32 1314). The effective token lacks `SeCreateSymbolicLinkPrivilege`. The current Windows session cannot create the fixture with its existing permissions. The test retains its original skip. [Windows symbolic-link user right](https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-10/security/threat-protection/security-policy-settings/create-symbolic-links)

### Build and automated verification

`dotnet restore KYNOVELT.slnx` and `dotnet build KYNOVELT.slnx --no-restore` succeeded with zero warnings and errors. With a dedicated English Standard Calculator and `KYNOVELT_TEST_CALCULATOR=1`, the full interactive run with AURA closed recorded **528 cases, 527 passed, zero failed and one skipped**. `ExecutionProof.Tests` recorded 397 passes and the symbolic-link skip. `KYNOVELT.Desktop.Tests` passed all 130 cases. Both test projects have `TestResults/task13c5-no-live-instance.trx`. The Calculator case exercised real UI read-back with a fixture provider, and the separate directory-junction containment test passed.

Two earlier full runs with AURA open each recorded a WPF closing-state exception in `MaskedSettingsAndCompactReviewUseRealDesktopControls`. The fixture creates an `App` and reaches the same single-instance check as the live AURA process. The test passed on the clean run after the live process exited.

For the catalog repair, restore and build succeeded with zero warnings and errors. Both `TestResults/task13c5-catalog.trx` reports recorded **530 cases, 529 passed, zero failed and one skipped** in total. `ExecutionProof.Tests` recorded 399 passes and the existing symbolic-link skip. `KYNOVELT.Desktop.Tests` passed all 130 cases, including the real Calculator with a fixture provider. The two added catalog cases cover a documented response larger than the old cap and a rejection above the new cap.

## Task 13C.4 live connection checkpoint

The baseline had 526 cases, 525 passed and one existing symbolic-link skip. All 130 desktop tests passed on the current interactive Windows desktop, including the opt-in Calculator case.

Settings and Chat now agree on returning sign-in. Catalog discovery follows the documented subscription envelope and visibility. OAuth and the direct plan adapter share a bounded, local diagnostics journal available in Settings. A failed sign-in retains prior validated credentials and does not trigger discovery for the previous registration. Restore and build succeeded with zero errors and warnings. The full suite ran 528 cases, 527 passed, zero failed and one existing symbolic-link skip. The desktop suite passed all 130 cases. Test results are in each test project's `TestResults/task13c4-final.trx`.

The freshly built WPF app was launched without a previous instance. The outstanding step is one user-performed browser sign-in and the resulting **Copy connection diagnostics** report. Browser callback, plan entitlement, live catalog, live inference, approved file creation, Calculator through the subscription adapter and account persistence all await evidence. Packaging is on hold. [Account recovery and acceptance](CHATGPT_PLAN.md)

## Task 13C.2 ChatGPT login and persistent computer use

No new solution projects or NuGet packages were added (`KYNOVELT.slnx` retains nine projects plus `tests/Fixtures/ProcessFixture`).

Task 13C.2 repairs the official Sign in with ChatGPT (SIWC) desktop flow, persists the non-secret `ComputerUseEnabled` preference across restarts, and unifies non-vision authorized scopes into ordinary Chat execution through AURA's existing `UserAuthority` dispatcher:

- **ChatGPT plan OAuth, SSE, and 429/401 repairs (`ChatGptOAuth.cs`, `ChatGptPlanClient.cs`, `ChatGptConnection.cs`, `ChatGptWorkspace.cs`)**: Added all 10 official display states (`Not connected`, `Signing in`, `Plan usage permission required`, `Connected`, `Model available`, `Usage limit reached`, `Temporarily rate limited`, `Session expired`, `Account ineligible`, `Connection failed`) plus preserved secondary error/denial labels; added `id_token_hint` on returning sign-in without `agent_name_hint`; widened `expires_in` validation to `0 < expires_in <= 31,536,000` with 20s/120s bounded HTTP timeouts; accepted HTTP `200`/`204` revocation responses; implemented single bounded refresh-on-401 (`ExecuteWithChatGptRefreshAsync`) before clearing local tokens (`Session expired`); parsed `{"detail": "..."}`, `error.code`, and `error.type` to separate HTTP `429` quota exhaustion (`LimitReached`) from temporary rate limits (`RateLimited` with bounded `RetryAfterSeconds` and zero uncontrolled retries) and `403` entitlement errors (`Ineligible`) from transport failures (`ConnectionFailed`); fixed SSE parsing (case-insensitive `text/event-stream`, single-space `event:`/`data:` trim, `[DONE]` handling, and `256 KiB` single-event allowance solely for `response.completed` payloads containing `reasoning.encrypted_content`); and surfaced prominent **Continue with ChatGPT**, composer **Sign in with ChatGPT** (shown whenever `HasChatGptAccount` is false, even with an existing API profile), inline `ChatGptModels`, **Use model**, **Refresh models**, and **Manage usage** controls directly in Chat (`ChatView.xaml`) alongside Settings (`SettingsView.xaml`, `SettingsView.xaml.cs`, `MainWindow.xaml.cs`). Zero automatic credit purchase, API-key fallback, or account switching exists. [ChatGPT plan guide](CHATGPT_PLAN.md)
- **Persistent `ComputerUseEnabled` and unified non-vision tool composition (`LocalState.cs`, `BackgroundWorkspace.cs`, `GraphicalWorkspace.cs`, `CalculatorWorkspace.cs`, `CalculatorWindows.cs`, `GraphicalTool.cs`, `WorkspaceViewModel.cs`, `MainWindow.xaml`, `ChatView.xaml`, `SettingsView.xaml`)**: Added `bool ComputerUseEnabled = false` to `ApplicationSettings` (`LocalState.Behavior`, preserving `LocalState.Version = 1`) exposed via synchronized `Computer Use` toggles in the window header, Chat header, and Settings, plus `ActiveScopeSummary`, `ComputerUseBadge`, and `ComputerUseGuidance`. Persisting `ComputerUseEnabled` never restores expired `GraphicalSession` or `CalculatorWindows` grants, `ScopeGrant`s, `ApprovalRequest`s, or active tasks across restarts; toggling it off immediately calls `InterruptGraphicalWork(); CloseGraphicalPractice();`. Ordinary `IAgentProvider` (`multiStep`) Chat objectives now compose all compatible non-vision scopes (`ActiveWorkspace` filesystem/project/context, `AllowTerminalExecution`/`AllowApplicationControl` terminal/apps, and `ComputerUseEnabled && ForegroundGraphics` Calculator/practice targets) via `CompositeToolRegistry` (enforcing both `Name` and `WireName` uniqueness and `FileCreate`/`FilesystemTool` mutual exclusion) through `UserAuthority` (`AskMe`/`ApproveForMe`/`FullAccess`, mandatory `HighImpact` reviews), while Vision stays strictly isolated. Mid-task revocation on minimize, hide, lock, sleep, display change, or user revocation stops `dedicatedGraphicalWork` runs and fails closed on `ui.*` calls (`ExecutionStatus.Rejected` / `FailureKind.ScopeOrPermission` via `GraphicalTool` and `CalculatorWindows.IsDisposed`) while allowing unrelated non-graphical steps in mixed objectives to complete. Zero inference or screenshot capture occurs while idle. [Permissions](PERMISSIONS.md) · [Graphical control](GRAPHICAL_CONTROL.md) · [Background operation](BACKGROUND_OPERATION.md)

### Final build, TRX suite, and live host check

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
$env:KYNOVELT_TEST_CALCULATOR = '0'
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task13c2-final.trx'
```

- **Restore and build**: `dotnet restore KYNOVELT.slnx` exited `0`; `dotnet build KYNOVELT.slnx --no-restore` succeeded with **0 Warning(s), 0 Error(s)**.
- **Test suite (`task13c2-final.trx`)**: Combined **523 total cases, 504 passed, 17 failed (expected non-interactive desktop blocks), 2 skipped (`NotExecuted`)**:
  - `tests/KYNOVELT.ExecutionProof.Tests/TestResults/task13c2-final.trx`: **393 total, 392 passed, 0 failed, 1 skipped** (`DanglingSymbolicLinkCannotRedirectCreation`, missing symbolic-link privilege). Includes 17 new cases in `ChatGptAccountTests` (46/46 passed).
  - `tests/KYNOVELT.Desktop.Tests/TestResults/task13c2-final.trx`: **130 total, 112 passed, 17 failed, 1 skipped** (`CalculatorUsesTheAuthorizedWindowsControlAndReadsItsResult` when `KYNOVELT_TEST_CALCULATOR=0`). All 17 failures are the baseline Task 10/11 practice-window tests blocked at `GraphicalWindows.Start` (`KYNOVELT.Core.RejectedRequest : A normal interactive Windows desktop is required.`): `GraphicalReviewCannotProceedAfterTrustedStop` (4), `ActualVisionCaptureUsesOfflineTransportAndTrustedGraphicalDispatcher` (5), `SecondVisionImageRequiresFreshApprovalAndGrounding` (4), `GraphicalObjectiveRunsThroughDesktopDispatcherAndDoesNotPersistItsGrant` (1), `RealChangedTargetAfterReviewRejectsWithoutOverwritingTheManualState` (1), `ActualWindowsPracticePatternsAndScopedCaptureUseVerifiedReadback` (1), and `MaskedSettingsAndCompactReviewUseRealDesktopControls` (1). All 45 Task 13C.2 desktop tests across `ChatGptWorkspaceTests`, `BackgroundLifecycleTests`, `LocalStoreTests`, and `UnifiedExecutionTests` passed (`0` failures).
- **Live compiled host (`KYNOVELT.Desktop.exe`)**: Launched cleanly (`"AURA — Workspace"`, HWND `61801214`, PID `26604`, 97 UIA descendants in `1324ms`). UIA confirmed `Header Computer Use toggle`, `Chat Computer Use toggle`, `Emergency stop`, `Exit AURA`, and the inline ChatGPT bar (`ChatGPT connection status`, `ChatGPT plan models`, `Use model`, `Refresh models`, `Manage usage`), while `Continue with ChatGPT` and `Sign in with ChatGPT` remained collapsed because the existing `%LOCALAPPDATA%\AURA` profile already holds both an API profile and a ChatGPT account entry (`HasChatGptAccount == true`). A second `KYNOVELT.Desktop.exe` launch exited in `221ms` with `ExitCode=0`, `WM_CLOSE` exited PID `26604` cleanly (`ExitCode=0`), `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\AURA` remained absent, and zero `KYNOVELT.Desktop` processes remained.
- **Offline WPF renders (`KYNOVELT_TEST_CAPTURE_13C2=1`)**: . *(Layout note: at `800×560` with the 267px Inspector open alongside stacked Workspace, Computer Use guidance, and ChatGPT bars in `ChatView` `Grid.Row="2"`, `Permission mode` sits below the 560px bottom edge unless the Inspector is collapsed.)*

### User live-testing walkthrough & change inventory

- **Live verification steps**: Follow the [12-step ChatGPT plan walkthrough](CHATGPT_PLAN.md#deferred-live-walkthrough) (signed-out clean start, persistence toggle, browser sign-in/decline, first-use notice, `id_token_hint` returning sign-in, `/v1/models` catalog, **Test model** & Chat **Use model**, greeting & reviewed file action, **Manage usage** & 429/limit zero-fallback check, 401 refresh/expiry, restart persistence without restored window grants, and HTTP 200/204 **Disconnect** / **Forget local account**) plus the [Provider & storage walkthrough](PROVIDERS_AND_STORAGE.md#deferred-live-walkthrough) and [Release readiness prerequisites](RELEASE_READINESS.md#live-testing-prerequisites-and-release-cutoff) in an unlocked interactive Windows session.

## Task 13C.1 Agent Router diagnosis

SDK 10.0.404 reproduced the Task 13B baseline of 468 cases with 467 passed and the existing Windows symbolic-link skip.

The user reported HTTP 401 with `gpt-6.2-sol` on `https://agentrouter.org/v1/responses` and on an earlier Chat Completions configuration. AURA's exact Bearer header, destination construction, profile restore, model and request payload were verified with synthetic credentials. The original 401 message omitted the gateway's denial class, so the original cause remains unresolved. The enterprise guide documents a separate `co.agentrouter.org` Chat Completions route and resource-pool-specific access. Direct public-host access for AURA and this key was not established. Existing profiles keep their host and protocol. Native Codex remains restricted. [Later live test evidence](#task-13c7-live-public-connection)

The Agent Router check now reports fixed allowlisted error classes and an optional validated request ID. It rejects common malformed base URLs and wrapped or whitespace-padded keys in the Agent Router preset. The Chat Completions probe sends one user message, and the Responses probe keeps `store: false`. Synthetic tests confirmed request shapes, credential binding, diagnostic redaction and client error handling. An offline Responses fixture passed through the production dispatcher with Ask Me approval, created one real synthetic file and independently verified the bytes. No request was sent to the live gateway and no saved credential or authentication file was inspected.

Final `dotnet restore KYNOVELT.slnx` and `dotnet build KYNOVELT.slnx --no-restore` succeeded with zero warnings and errors. `dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task13c1-verified.trx'` with `KYNOVELT_TEST_CALCULATOR=1` ran **493 cases, 492 passed, zero failed and one existing skip**. `ExecutionProof.Tests` reported 375 passed and one skip. `KYNOVELT.Desktop.Tests` reported 117 passed. The 25 new cases use synthetic credentials, fixture transport or isolated local files. AURA still exposes 36 public tools. No dependencies were added. The next evidence is one user-initiated **Test connection** on the exact selected profile. If a denial remains, its classification and request ID are the provider support evidence. [Release boundary](RELEASE_READINESS.md)

## Task 13B checkpoint

Unchanged baseline reproduced on SDK 10.0.404. Restore and build had zero warnings and errors. `task13b-baseline.trx` recorded 456 cases, 455 passed, zero failed and one existing symbolic-link skip with the dedicated Calculator flag on.

The audit fixed five High findings in the supported surface. Process launch holds the pinned image and directories through suspended creation and resume. Git preflights repository configuration and metadata and filters diff paths. Inline terminal output and exact selected project context require HighImpact approval in every mode. Calculator binds the complete expression and numeric result to read-back. Codex RPC rejects ambiguous nested keys. The audit covers all 36 public declarations with no new registrations or dependencies. [Findings and coverage](SECURITY_AUDIT.md)

### Final verification

On SDK 10.0.404, `dotnet restore KYNOVELT.slnx` and `dotnet build KYNOVELT.slnx --no-restore` passed with zero warnings and errors. With one scratch Windows Calculator in English Standard mode and `KYNOVELT_TEST_CALCULATOR=1`, `dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task13b-verified.trx'` recorded **468 cases, 467 passed, zero failed and one existing symbolic-link permission skip**. The two reports live in the test projects' `TestResults` directories. `ExecutionProof.Tests` passed 354 with one skip. `KYNOVELT.Desktop.Tests` passed all 113. The 12 new cases cover Git configuration and diff boundaries, process and transfer review, immutable project context, Calculator read-back and Codex response parsing. The real Calculator test verified subtraction with both positive and negative results. An aggregate desktop fixture exceeded its previous 20-second test budget, passed alone in 33 seconds, and passed the final suite with a 40-second budget. Its assertions and production deadlines are unchanged.

Interactive inspection of the compiled app verified the idle Ask Me screen, signed-out Settings, Projects, the registered emergency-stop shortcut, Hide to tray, restoration of the same window through a second launch and clean exit. Windows reported that another application owns `Ctrl+Alt+Space`; the registered `Ctrl+Alt+Shift+F12` stopped AURA. The Explorer notification-area menu was not exposed by the desktop inspection tool. The test suite exercised light and dark themes, narrow layout, masked credentials and approval presentation using real WPF controls and offline fixtures.

The scratch Calculator and AURA processes exited. No AURA startup entry was present before or after the check. The app rewrote its usual local snapshot at shutdown, which still contained no profiles, conversations, recent projects or credential entries. The source scan found no new credential-pattern hits or sensitive filenames and matched the 22 pre-existing synthetic cases. Local documentation file links resolved. The official NuGet feed reported no known vulnerable dependencies across nine projects. Git remains on unborn `master` with no remote or configured author.

The supported subset is ready for separately authorized Task 13C live testing. Public release remains pending live verification of advertised provider routes and Task 14 clean-machine packaging and install/uninstall. BYOK, ChatGPT plan and vision retain offline-only verification. Native Codex is restricted to account, usage and catalog operations. [Exact Task 13C checklist](SECURITY_AUDIT.md#task-13c-release-blocker-checklist)

## Task 13A checkpoint

The unchanged Task 12 baseline restored and built on SDK 10.0.404 with zero warnings and errors. `ExecutionProof.Tests` recorded 345 passed and one existing symbolic-link skip. `KYNOVELT.Desktop.Tests` recorded 99 passed. All 13 previously blocked graphical and vision tests passed on the current interactive Windows desktop through the original `OpenInputDesktop` guard. The complete baseline is 445 cases, 444 passed, zero failed and one skipped. `task13a-baseline.trx` is in each test project's `TestResults` directory.

### Final build and tests

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
$env:KYNOVELT_TEST_CALCULATOR = '1'
$env:KYNOVELT_TEST_CAPTURE_CALCULATOR = '1'
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task13a-final.trx'
```

The Calculator flags require one visible scratch Windows Calculator in English Standard mode. The full final run produced **456 total, 455 passed, zero failed and one existing symbolic-link permission skip**. `ExecutionProof.Tests` had 345 passed and one skipped. `KYNOVELT.Desktop.Tests` had 110 passed and no skips. Restore and build passed with zero warnings and errors. The 11 new cases cover six argument rejections, one actual Windows Calculator workflow with six approval and lifecycle scenarios, and four Windows vision follow-up scenarios. Both final reports are in the test projects' `TestResults` directories. Without the explicit Calculator fixture flag, that separate scratch-app integration case is reported as skipped.

### Actual execution and restricted capabilities

- `ui.calculate` is the only new public tool, for 36 tools across the existing contexts. The Windows adapter matched the packaged `CalculatorApp.exe` and its system frame, then exercised addition, subtraction and multiplication. The shared dispatcher reviewed `24 × 3`, the visible display independently read back `72`, and the offline provider received the verified number. Denial preserved the prior display. A change after review rejected the old action. Pause stopped new admission, and minimize, lock and emergency stop invalidated pending work and grants. A fresh host restored no Calculator permission.
- An opted-in second vision capture verified two practice-window effects using distinct reviewed PNG bytes and fresh references. Second-transfer denial and minimization sent no second image. A stale first observation could not change the second target. The mock provider did not perform live visual inference. The default remains one image. The Task 12 foreground fix revokes and cancels graphical work on minimize, hide, lock, sleep and display changes.
- Native Codex `0.172.0` generated 331 JSON schemas using an isolated temporary home. Official conditional approval events still do not establish AURA per-action mediation. Native turns remain disabled. Fixed `.NET` build/test strings and Job Objects cannot isolate imported targets, tests or their subprocesses. The existing project and deterministic terminal catalog remain available and no new shell or trusted-run exception was added. Physical input and broader apps remain outside the supported contract. [Capability matrix and detailed boundaries](RELEASE_READINESS.md) · [ADR 0020](decisions/0020-release-scope-calculator-and-vision.md)

### Desktop evidence and cleanup

- Computer Use inspected the running compiled workspace. A second real process exited with code 0 after signaling the existing host through its activation path. Windows denied foreground activation for Computer Use clicking in this session, so direct Explorer tray-menu operation and live shortcut keystrokes remain unverified. The suite passed real Win32 tray registration/cleanup and global shortcut registration/collision cases. The WPF lifecycle fixture exercised close-to-tray, restoration, pending approvals, emergency stop and bounded shutdown. The launched AURA window exited after its normal close request. The owned Calculator fixture was closed and no development AURA or Calculator process or AURA startup registration remained.
- Calculator review and result captures are WPF fixture renders with an actual Windows Calculator target and mock provider. The background Settings capture is a WPF fixture render using an offline tray host. The welcome workspace capture is from the running compiled app.

### Inventory and release handover

- Added desktop `CalculatorWindows.cs` and `CalculatorWorkspace.cs`, `CalculatorTests.cs`, the readiness guide, ADR 0020 and five evidence captures. Updated Core `AgentExecution.cs` and `AgentImages.cs`, Tools `VisionTools.cs`, and desktop `BackgroundWorkspace.cs`, `ChatView.xaml`, `GraphicalView.xaml` and its code-behind, `GraphicalWindows.cs`, `GraphicalWorkspace.cs`, `MainWindow.xaml.cs`, `VisionWorkspace.cs`, and `WorkspaceViewModel.cs`. Expanded `VisionWorkspaceTests.cs` and `WorkspaceTests.cs`. Updated the repository instructions, architecture, lifecycle, coding, graphical, native, permissions, requirements, threat, terminal, tracker and vision documentation. No projects, packages, executables or license obligations were added.
- The source scan found zero sensitive filenames and zero new credential-pattern matches. Git remains local and unborn with no configured author, commits or remote. No live provider or user account was accessed, and no credits were consumed.
- At the end of Task 13A, the bounded surface was ready for a focused security and reliability audit. Live provider routes and clean-machine install/uninstall were deferred. General build and native execution remained restricted pending enforceable isolation and mediation.

## Task 12 background operation and shortcuts verification

Local Git remains on unborn `master` with no author identity, commits, staged files, or configured remote. Zero new NuGet packages or solution projects were added (`KYNOVELT.slnx` retains nine projects plus `tests/Fixtures/ProcessFixture`).

Baseline reproduction on .NET SDK 10.0.404 built with zero warnings/errors and ran `435` cases: `ExecutionProof.Tests` reported `346` total (`345` passed, `0` failed, `1` existing symbolic-link skip); `KYNOVELT.Desktop.Tests` reported `89` total (`76` passed, `13` failed on `GraphicalWindows.Start` line 29 `"A normal interactive Windows desktop is required."` because this session lacks an unlocked interactive `Default` input desktop).

Task 12 delivers per-user persistent desktop operation without a Windows service or elevation: explicit `WindowPresentationState` (`Foreground`, `Minimized`, `HiddenInTray`) and `ExecutionLifecycleState` (`Idle`, `ExecutingTask`, `WaitingForApproval`, `Paused`, `Stopped`, `ShuttingDown`), Win32 `Shell_NotifyIconW` tray integration (`Win32TrayHost`) with `TaskbarCreated` recovery and graceful tray-unavailable fallback, opt-in `CloseToTray` with first-time explanation, generic tray alerts (`Waiting for approval`) that require restoring the foreground WPF window for review, conflict-reported `RegisterHotKey` global shortcuts (`Win32GlobalShortcutHost`, defaulting to `Ctrl+Alt+Space` and `Ctrl+Alt+Shift+F12`) with zero keyboard hooks, Pause/Resume vs Emergency Stop vs bounded shutdown (`DisposeAsync`), per-user `Mutex` + `PipeOptions.CurrentUserOnly` activation IPC (`SingleInstanceCoordinator`, exempting `--graphical-practice <guid>`), opt-in `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` startup (`RegistryStartupRegistration`, default disabled), and `WindowsSessionMonitor` (`SystemEvents`) grant/review invalidation across lock, sleep/resume, display change, and session ending. [Background operation guide](BACKGROUND_OPERATION.md) · [Lifecycle & tray ADR](decisions/0018-background-lifecycle-and-tray.md) · [Shortcuts, IPC, startup & session ADR](decisions/0019-shortcuts-ipc-startup-and-session.md)

### Final build and complete test suite

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task12_final.trx'
```

Restore (`RESTORE_EXIT=0`) and build (`BUILD_EXIT=0`) succeeded with **zero warnings and errors**. The final suite ran **445 total cases (`431` passed, `13` failed due to the non-interactive session block, `1` existing skip)**: `ExecutionProof.Tests` reported `346` total (`345` passed, `0` failed, `1` skipped `DanglingSymbolicLinkCannotRedirectCreation`); `KYNOVELT.Desktop.Tests` reported `99` total (`86` passed, `13` failed). All `10` new Task 12 automated facts (`1` in `LocalStoreTests` and `9` in `BackgroundLifecycleTests`, exercising the 14-step offline background + restart workflow, tray failure fallback, Pause vs Emergency Stop, real Win32 `RegisterHotKey` + collision, `Mutex` + `CurrentUserOnly` pipe IPC, isolated `HKCU` test subkey registration, `SystemEvents` session invalidation, bounded shutdown cancellation, and real `Win32TrayHost` creation/cleanup) passed cleanly; every failure in `KYNOVELT.Desktop.Tests` is one of the 13 baseline Task 10/11 practice-window tests blocked at `GraphicalWindows.Start` (`OpenInputDesktop` unavailable in this session). Reports are in `TestResults/task12_final.trx`.

### Live host measurements, WPF captures and remaining gaps

- **Live compiled host (`KYNOVELT.Desktop.exe`)**: Launched without provider credentials or `--tray` (`MainWindow` `AURA — Workspace`, HWND verified, `Settings` and `Exit AURA` rail controls observed via UIAutomation); idle memory measured `145.95`–`148.14 MB` working set (`93.3`–`95.0 MB` private bytes) with `46.88 ms` settled 3s CPU time (`328.12 ms` right after initial window creation); launching a second `KYNOVELT.Desktop.exe` exited immediately (`SECOND_CODE=0`) after signaling the single-instance pipe; closing `AURA — Workspace` exited cleanly (`EXIT_CODE=0`); `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\AURA` remained absent and zero `KYNOVELT.Desktop` processes remained.
- **Offline WPF renders**: `KYNOVELT_TEST_CAPTURE_BACKGROUND=1` captured the Light theme, narrow `800 x 560` Dark theme, and paused/emergency-stopped settings states in real WPF controls before hitting the `GraphicalWindows.Start` desktop block later in `MaskedSettingsAndCompactReviewUseRealDesktopControls`.
- **Honest verification limits**: `Shell_NotifyIconW` initialization and cleanup succeeded live, while clicking native Explorer notification-area menu items (`TrackPopupMenuEx`) and executing the 13 Task 10/11 `NormalDesktop` tests require an interactive unlocked Explorer session. Live BYOK/ChatGPT/Native Codex verification remains scoped to Task 13.

### Change inventory

- **Added (11 non-screenshot files + 3 captures)**: `src/KYNOVELT.Desktop/{ApplicationLifecycle.cs, BackgroundWorkspace.cs, SingleInstanceCoordinator.cs, StartupRegistration.cs, Win32GlobalShortcutHost.cs, Win32TrayHost.cs, WindowsSessionMonitor.cs}`, `tests/KYNOVELT.Desktop.Tests/BackgroundLifecycleTests.cs`, `docs/BACKGROUND_OPERATION.md`, `docs/decisions/0018-background-lifecycle-and-tray.md`, `docs/decisions/0019-shortcuts-ipc-startup-and-session.md`, and three `docs/screenshots/task12-offline-background-*.png` files.
- **Modified (17 files)**: `src/KYNOVELT.Storage/LocalState.cs`, `src/KYNOVELT.Desktop/{App.xaml.cs, GraphicalWorkspace.cs, MainWindow.xaml, MainWindow.xaml.cs, SettingsView.xaml, WorkspacePersistence.cs, WorkspaceViewModel.cs}`, `tests/KYNOVELT.Desktop.Tests/{LocalStoreTests.cs, WorkspaceTests.cs}`, `AGENTS.md`, `docs/{ARCHITECTURE.md, PERMISSIONS.md, PROJECT_STATE.md, REQUIREMENTS.md, TASK_TRACKER.md, THREAT_MODEL.md}`. Zero removals.
- **Security and doc scans**: Zero sensitive files (`.env`, `.pfx`, `.key`, `.pem`, `.dpapi`, `.p12`); `14` heuristic regex hits across existing test fixtures/strings (`ProjectWorkspaceTests.cs`, `CodingWorkspaceTests.cs`, `TerminalProcessTests.cs`, `ProcessFixture/Program.cs`, and `PROJECT_STATE.md` line 68); zero new credential matches; zero broken relative markdown links across `AGENTS.md` and `docs/**/*.md`.

## Task 11 vision verification

The unchanged Task 10 baseline returned **399 total, 398 passed, zero failed and one existing symbolic-link skip**. Restore and build succeeded on .NET SDK 10.0.404. Git remains on unborn `master` with no author identity, commits, staged files or configured remote.

Task 11 delivers one reviewed image and at most one independently verified semantic action per vision objective. WPF captures and masks the known sample input and decodes the exact PNG for user review. The HighImpact host-only sharing decision binds the task, window identity, UIA snapshot, image bytes, profile and payload to the exact HTTPS route and model. All modes review the image. The existing dispatcher separately evaluates any grounded semantic action. The 35 model-callable tools across all contexts remain available in their existing scopes. [Vision guide and capability matrix](VISION_CONTROL.md) · [Observation and sharing ADR](decisions/0017-reviewed-vision-observations.md)

### Final build and complete test suite

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
$env:KYNOVELT_TEST_CAPTURE_VISION='1'
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task11-final.trx'
```

The build passed with **zero warnings and errors**. The complete suite recorded **435 total, 434 passed, zero failed and one existing symbolic-link permission skip**. `ExecutionProof.Tests` recorded 345 passed and one skipped from 346 cases. `KYNOVELT.Desktop.Tests` recorded 89 passed from 89 cases. Task 11 added 30 host, approval and provider contract cases and six desktop cases, and extended the existing WPF render test. Reports are in each test project's `TestResults/task11-final.trx`.

### Windows verification and evidence

- The compiled practice window was authorized and captured via `PrintWindow`. The actual reviewed PNG is 695 × 603 pixels, 120 DPI and 20,805 bytes in the captured example. The request fixture matched the received PNG's SHA-256 to the digest shown during review. An in-process Chat Completions mock proposed toggling the checkbox, the dispatcher reviewed it, and independent UI Automation verified `On`. Four wire protocol fixtures confirm the corresponding PNG formats and verify unchanged text-only behavior.
- Denial, cancellation and emergency stop during image review made zero transport calls. Tests also cover model and destination changes, mismatched request and task, expired or reused approval, changed or revoked identity and state, changed control after action approval, unsupported and ambiguous proposals, oversized images, and screenshot exclusion from persistent state. A mock response with an unrelated file action was rejected before any graphical effect.
- Direct Computer Use inspection of the compiled application verified navigation and the disabled start state without a configured profile. Real WPF renders capture the authorized workspace, both approvals, verified result and cancellation, including the narrow dark layout. The practice PNG comes from the actual authorized client area. Mock analysis proves request and proposal handling only.  · [Fixture render and capture index](VISION_CONTROL.md#desktop-and-evidence)

### Change inventory and handover

- Added `AgentImages.cs` in Core, `VisionTools.cs` in Tools, and `VisionWorkspace.cs` in Desktop. Updated `AgentExecution.cs`, Core's internal access declarations, `GraphicalTool.cs`, `GraphicalAccessibility.cs`, `GraphicalWorkspace.cs`, `WorkspaceViewModel.cs`, `WorkspacePersistence.cs`, `Models.cs`, `SettingsView.xaml`, `ChatView.xaml`, and the graphical and inspector views. The existing four BYOK adapters and shared HTTP configuration carry the image receipt. `ChatGptPlanClient.cs` explicitly rejects image requests.
- Added `VisionProtocolTests.cs`, `VisionAuthorityTests.cs`, `VisionWorkspaceTests.cs`, the vision guide, ADR 0017 and seven captures. `WorkspaceTests.cs` invokes the new WPF render path. Updated the existing provider, architecture, requirements, permission, threat, graphical and tracker documents. The solution still has nine projects and no new packages or binaries.
- The source scan covered 203 authored files. Zero sensitive filenames and zero new credential-pattern matches were found. The 22 existing pattern matches are pre-change matches. Relative document links resolved. Development made no live provider requests, used no personal screenshots and consumed no credits.
- The next separately authorized milestone is Task 12. Keep screenshot capture user-initiated and per-transfer consent foreground as its lifecycle is designed. The live BYOK image-capability matrix and ChatGPT plan route remain Task 13 verification work. General desktop control and physical input remain outside the proven surface. The existing native Codex turn, Windows sandbox, filesystem atomicity and heuristic credential detection limitations still apply.

## Task 10 graphical computer-control verification

Task 10 delivers a **bounded Windows graphical control surface** for the first-party AURA practice window. The WPF Computer Use workspace discovers the owned child, shows window and process identity, requires explicit trusted authorization, inspects a bounded accessibility tree and previews local client-area pixels. Graphical objectives declare six `ui.*` tools through the existing provider and dispatcher stack. The 29 existing execution tools remain available in their existing contexts. The six graphical declarations are separate from filesystem, terminal, application and project declarations during a graphical objective. [Graphical control guide](GRAPHICAL_CONTROL.md) · [Graphical boundary ADR](decisions/0016-bounded-graphical-control.md)

### Starting state

- .NET SDK 10.0.404 restored and built all nine solution projects plus the test fixture with zero warnings and errors. The unchanged Task 09A baseline yielded **373 cases, 372 passed, zero failed and one existing symbolic-link permission skip**.

- The local Git repository remains on unborn `master`, with no configured author identity, staged files, commits or remotes. The task added no projects, NuGet packages, third-party binaries, provider requests or license obligations.
- The final scan covered 188 authored entries and found zero sensitive filenames and zero new credential-pattern matches. The 16 pre-existing matches belong to synthetic tests. New local documentation links resolve.

### Final build and tests

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
$env:KYNOVELT_TEST_CAPTURE_GRAPHICAL='1'
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task10-final.trx'
```

The final build recorded **zero warnings and errors**. The complete suite recorded **399 cases, 398 passed, zero failed and one existing symbolic-link permission skip**. `ExecutionProof.Tests` returned 315 passed and one skipped from 316 cases. `KYNOVELT.Desktop.Tests` returned 83 passed from 83 cases. Task 10 added 19 contract cases and seven Windows or WPF integration cases. The two `task10-final.trx` reports are under the test project `TestResults` folders. A build attempted during interactive inspection encountered a DLL lock from the inspected AURA instance. Closing that instance and rerunning cleared the lock.

### Windows, offline provider and visual verification

- Real Windows integration used the compiled practice application and the production adapter on a normal desktop. Value, Invoke, Toggle, SelectionItem and Scroll operations produced independently observed state changes. A stale-control regression test changed the actual target during review and confirmed that the obsolete proposal was rejected without overwriting the changed text.
- The offline provider completed a graphical objective with three tree observations and three reviewed mutations. Tests covered denial, cancellation, grant revocation and emergency stop during the exact pending action. Separate contract tests covered wrong scope, disabled, off-screen and unsupported controls, stale references, unverified results, unavailable physical input and screenshot transfer routes, and single-worker containment during cancellation. All tests used synthetic data.
- The compiled desktop window opened and Computer Use confirmed navigation, separate practice launch and discovered identity before authorization. WPF test renders show the off state, authorized tree and preview, the exact pending action, the narrow dark verification view and cancellation. Local `PrintWindow` capture returned **695 × 603 pixels at 120 DPI** for the authorized practice client area. The preview, review and result screenshots are test renders with a real practice process and offline provider. The two `task10-interactive-*.jpg` files record direct inspection. [Evidence and captures](GRAPHICAL_CONTROL.md#verification-evidence)

### Implementation inventory and constraints

- Added `src/KYNOVELT.Tools/GraphicalTool.cs` for tools, session and verified result handling. Updated `src/KYNOVELT.Core/ExecutionTask.cs` to preserve explicit trusted pre-effect rejection and cancellation. The dispatcher still requires independent evidence for success and treats thrown in-flight failures as uncertain.
- Added desktop `GraphicalWindows.cs`, `GraphicalAccessibility.cs`, `GraphicalWorkspace.cs`, `GraphicalView.xaml`, `GraphicalView.xaml.cs`, `GraphicalPracticeWindow.xaml` and `GraphicalPracticeWindow.xaml.cs`. Updated `App.xaml`, `App.xaml.cs`, `MainWindow.xaml`, `ChatView.xaml`, `ChatView.xaml.cs` and `WorkspaceViewModel.cs` for the owned practice role, navigation and trusted execution flow.
- Added `GraphicalContractTests.cs` and `GraphicalWorkspaceTests.cs`. Updated the desktop render test and the two earlier WPF navigation assertions to reflect the now-enabled Computer Use section. Added the graphical guide, ADR 0016 and screenshots. Updated `AGENTS.md`, architecture, requirements, permissions, threat model, tracker and project state.
- Physical input, third-party applications, account and security UI, protected windows, screenshot transfer and vision inference are outside the implemented surface. A worker can remain blocked in a Windows call after the caller times out. Emergency stop cannot reverse an effect already applied. The owned Job Object controls lifecycle without general filesystem or network isolation. Existing filesystem atomicity and heuristic secret-filter limitations still apply. Live BYOK, ChatGPT plan and native Codex authentication and inference remain unverified. Native Codex turns and project access stay disabled.

Task 11 uses the local capture and semantic action foundation described above. [Task 11 verification](#task-11-vision-verification)

## Task 09A native Codex app-server verification

**Level B, restricted integration.** AURA's Projects page now provides a separate local Codex app-server session. The official Codex CLI `0.172.0` Windows x64 npm binary was verified by Authenticode and SHA-256. An AURA-owned child initialized over stdio, confirmed its fresh home and required configuration, reported a signed-out account and listed 11 catalog models with reasoning options. The child shut down and its session directory was removed. The official JSON Schema and TypeScript generation commands both ran. Device sign-in, account and usage presentation, and cancellation were exercised against a synthetic process. Live account sign-in, usage, eligibility and inference remain unverified. [Native Codex guide and official sources](NATIVE_CODEX.md) · [Restricted session ADR](decisions/0015-native-codex-restricted-session.md)

Native turns, streaming and native tools are disabled in production. Codex approval requests do not cover every already-permitted action. The dedicated one-process Job Object and sanitized environment control lifetime and inheritance. They establish no filesystem, network or credential isolation for general native execution. All 29 AURA execution tools and existing providers remain available through their existing hosts. The synthetic coding demonstration streamed a proposal into the production inspector. The production dispatcher enforced exact review, scope and hashes, rejected denied, cancelled and stale operations, committed a journaled patch, independently read back its contents, produced a deterministic diff and verified recovery. A subsequent fixture turn was interrupted. The production `ICodingTaskRunner` implementation remains deferred.

- Task 09 baseline restore and build passed with zero warnings or errors. The first test attempt returned 349 passed, one failure from the temporary filesystem fixture's workspace path and one existing symbolic-link skip. Repeating the unchanged baseline returned **351 total, 350 passed, zero failed and one skip**. The filesystem fixture now creates a GUID-named temporary directory to keep its name inside the existing workspace naming policy.
Every archived entry was compared byte-for-byte by SHA-256 with the original. Task 08 and Task 09 archives were preserved.
- Git started and ended on an unborn `master` branch with no configured author identity, staged files, commits or remotes. A scan across 168 source and documentation entries found zero sensitive runtime filenames, 16 pre-existing synthetic test pattern hits and zero new hits. The work used no provider credits and added no dependencies or bundled binaries.

### Final verification

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
$env:KYNOVELT_TEST_CAPTURE_CODEX='1'
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task09a-final.trx'
```

Restore and build succeeded with **zero warnings and errors**. All nine solution projects plus the process fixture built. The suite had **373 total, 372 passed, zero failed and one existing symbolic-link privilege skip**. `ExecutionProof.Tests` ran 297 cases with 296 passed and one skipped. `KYNOVELT.Desktop.Tests` ran 76 cases with 76 passed. This adds 22 cases to the reproduced baseline. Both test project folders contain `TestResults/task09a-final.trx`. The capture switch writes Task 09A rendered PNGs to the desktop test build directory.

The compiled WPF application opened `AURA — Workspace`. Computer Use located the window and reported that desktop inspection was unapproved. The six rendered WPF fixture captures were inspected separately, including the unavailable state, device code and cancel, synthetic connection and usage, minimum-width dark theme, reviewed patch, and verified diff. [Visual evidence](NATIVE_CODEX.md#verification-and-remaining-work)

### Focused Task 08 and 09 review

- Reused explicit handle inheritance, suspended launch, Job Object assignment before resumption, and the allowlisted environment. Added opt-in parent stdin for stdio RPC, cancellation before resumption, and an exact pre-resume process-image check for the pinned Codex executable. Existing inspection commands retain their EOF behavior. Codex holds its binary and ancestors through launch. Shutdown is limited to the owned process and Job Object.
- `ProjectGitService` now holds the authorized root lease through child startup and passes `--no-optional-locks` to suppress optional index writes. The regression test checks the launched arguments and an unchanged index digest. Existing diff and status hardening still disables external diff and text conversion, fsmonitor, hooks and network protocols. Repository-local filtering and Git metadata indirection need separate containment verification. Task 13 should also review executable hash-to-launch binding in older terminal and Git callers. [Git status refresh behavior](https://git-scm.com/docs/git-status#_background_refresh) · [Git attributes and filters](https://git-scm.com/docs/gitattributes#_filter)
- Traced project context, patch and recovery to their existing handle-relative workspace and dispatcher. Approvals bind immutable actions and are single-use. The Codex process receives no project path, context, credential, continuation or approval. The offline patch test confirms denied and cancelled requests leave the file untouched and the approved journaled edit and restoration are verified independently.

### Changed files

- Added `src/KYNOVELT.Tools/CodexInstallation.cs`, `CodexOwnedProcess.cs`, `CodexRpc.cs`, `CodexAppServer.cs` and `src/KYNOVELT.Desktop/CodexWorkspace.cs`. Updated desktop `ProjectsView.xaml`, `ProjectsView.xaml.cs` and `WorkspaceViewModel.cs`, plus the Tools project, `WindowsProcessNative.cs`, `AuthorizedWorkspace.cs`, `ProjectGitService.cs` and the general policy label in `ProjectDetector.cs`.
- Added `tests/Fixtures/ProcessFixture/CodexRpcFixture.cs`, `tests/KYNOVELT.ExecutionProof.Tests/CodexAppServerTests.cs` and `tests/KYNOVELT.Desktop.Tests/CodexWorkspaceTests.cs`. Updated the fixture entry point, coding and filesystem regression tests and the existing WPF render harnesses.
- Added this milestone's integration guide, ADR 0015 and six screenshots. Updated `AGENTS.md`, architecture, tracker, requirements, permissions, threat model, coding workspace, account, storage and terminal guides, and ADRs 0007 and 0014.

The remaining Native Codex work belongs in Task 13 live integration and security verification. Confirm sign-in and usage with an authorized eligible account, then prove native tool, filesystem, credential and network mediation before enabling any turn. Task 10 remains unopened.

## Task 09 coding and project workspace verification

Task 09 adds a read-first coding and software project workspace across `KYNOVELT.Core`, `KYNOVELT.Storage`, `KYNOVELT.Tools`, and `KYNOVELT.Desktop`: deterministic multi-stack project detection (`ProjectDetector`), bounded local indexing/search/line-numbered preview (`ProjectIndexer`), deterministic line diffs (`ProjectDiff`), `-c`-hardened read-only Git inspection (`ProjectGitService`), bounded user-selected context snapshots (`ProjectContextBuilder` implementing `IProjectWorkspaceContext`), change/recovery tracking (`ProjectChangeTracker`), 5 new `ProjectTool` operations (bringing the full desktop tool surface to 29 tools across 16 filesystem + 8 terminal/application + 5 project tools), non-secret `LocalState.RecentProjects` (`SavedProject`), and the WPF `Projects` workspace (`ProjectsView`, `ProjectWorkspace.cs`). Task 09A `ICodingTaskRunner` contracts are defined in `ProjectContracts.cs` with implementation deferred; live BYOK and ChatGPT plan verification remain deferred.

The starting repository at `AURA` had Task 08's verified baseline of 324 tests (323 passed, 1 skipped), nine solution projects, an unborn `master` branch, and no configured Git author identity or remote.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
$env:KYNOVELT_TEST_CAPTURE='1'
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task09.trx'
```

Restore (exit 0) and build (exit 0) succeeded with **zero warnings and zero errors**, building all nine solution projects plus the `ProcessFixture` test helper (`10` build targets). The verified suite (exit 0) contains **351 total cases, 350 passed, zero failed, and one existing symbolic-link skip**: `ExecutionProof.Tests` reported 277 total, 276 passed, and one existing skip (`DanglingSymbolicLinkCannotRedirectCreation`), including 16 new `CodingWorkspaceTests` (`tests\ExecutionProof.Tests\TestResults\task09.trx`); `KYNOVELT.Desktop.Tests` reported 74 total and 74 passed, including 3 `LocalStore` `RecentProjects` tests, 8 `ProjectWorkspaceTests` (covering 6 facts/theories and 3 inline cases), and STA WPF rendering/accessibility checks in `WorkspaceTests` (`tests\KYNOVELT.Desktop.Tests\TestResults\task09.trx`).

Offline WPF rendering checks with `KYNOVELT_TEST_CAPTURE=1` verified `Projects` at `1220 x 784` Light theme, narrow `800 x 560` Dark theme, deterministic diff view, and pending `HighImpact` approval controls with zero horizontal clipping and `.env` excluded automatically. Launching the compiled desktop executable (`src\KYNOVELT.Desktop\bin\Debug\net10.0-windows\KYNOVELT.Desktop.exe`) cleanly without any AI account sign-in succeeded: UIAutomation verified `AURA — Workspace`, invoked the enabled `Projects` rail button, verified 58 live UIA descendants in `ProjectsPanel` (`ProjectsScroll`, `Build & test containment policy`, `Project workspace`, `Open read-only project`, `Open read/write project`, disabled `Refresh project`), and closed gracefully (`EXIT_CODE=0`). The `Explorer & Preview`, `Search`, `Changes & Diff`, and `Git & Context` sub-tabs are bound to `HasWorkspace` visibility and remain collapsed until a workspace is opened.

No new NuGet packages or solution projects were added (`KYNOVELT.slnx` retains nine projects). A credential and sensitive-file scan across 129 non-ignored files (excluding `bin/`, `obj/`, `TestResults/`, and `docs/screenshots/`) found zero sensitive filenames and 12 regex matches, all synthetic test strings in `ProjectWorkspaceTests.cs` (3), `CodingWorkspaceTests.cs` (3), `TerminalProcessTests.cs` (3), and `ProcessFixture/Program.cs` (3). The Git branch remains unborn with no configured author identity or remote. Standard-user Windows containment evaluation (Low Integrity, Restricted Tokens, and AppContainer/LPAC) confirmed none can safely and reliably contain arbitrary build/test/package pipelines without either breaking toolchain IPC/caches or reopening filesystem/network paths, so `dotnet-build`, `dotnet-run`, `dotnet-test`, `npm`, `python`, `node`, `cmd`, `powershell`, `pwsh`, `wscript`, and `cscript` remain disabled by policy in `CommandCatalog` and patches report `FilesystemVerified` with honest `BuildTestPolicyStatus` status (`BuildEnabled = false`, `TestEnabled = false`). Live BYOK, ChatGPT plan, and Task 09A (`codex app-server`) work remain deferred. [Coding workspace reference](CODING_WORKSPACE.md) · [Detection & indexing ADR](decisions/0011-project-detection-and-indexing.md) · [Context & change review ADR](decisions/0012-project-context-and-change-review.md) · [Git & build containment ADR](decisions/0013-git-and-build-containment.md) · [Task 09A boundary ADR](decisions/0014-task09a-coding-agent-boundary.md)

| Location | Task 09 file inventory |
| --- | --- |
| `src/KYNOVELT.Core` | `Contracts.cs`, `AgentExecution.cs`, `ProjectContracts.cs` |
| `src/KYNOVELT.Storage` | `LocalState.cs` |
| `src/KYNOVELT.Tools` | `WindowsProcessNative.cs`, `FilesystemExecution.cs`, `ProjectDetector.cs`, `ProjectIndexer.cs`, `ProjectDiff.cs`, `ProjectGitService.cs`, `ProjectContextBuilder.cs`, `ProjectChangeTracker.cs`, `ProjectTool.cs` |
| `src/KYNOVELT.Desktop` | `MainWindow.xaml`, `Models.cs`, `WorkspacePersistence.cs`, `ProjectWorkspace.cs`, `WorkspaceViewModel.cs`, `ProjectsView.xaml`, `ProjectsView.xaml.cs` |
| `tests` | `ExecutionProof.Tests/CodingWorkspaceTests.cs`, `KYNOVELT.Desktop.Tests/{LocalStoreTests.cs,ProjectWorkspaceTests.cs,WorkspaceTests.cs}` |
| Documentation and evidence | `AGENTS.md`, `ARCHITECTURE.md`, `CODING_WORKSPACE.md`, `FILESYSTEM.md`, `PERMISSIONS.md`, `PROJECT_STATE.md`, `PROVIDERS_AND_STORAGE.md`, `REQUIREMENTS.md`, `TASK_TRACKER.md`, `TERMINAL_AND_APPLICATIONS.md`, `THREAT_MODEL.md`, decisions `0011`–`0014`, and the four offline projects captures |

## Task 08 terminal, process and application control verification

Task 08 adds vetted non-interactive terminal execution, session-tracked process inspection/output/stop tools, and user-approved Windows application launch/focus/close control across `KYNOVELT.Core`, `KYNOVELT.Tools`, and `KYNOVELT.Desktop`. The console, filesystem workspaces, four BYOK protocols, and ChatGPT plan integration remain available. Live provider and account demonstrations remain deferred.

The starting repository at `AURA` had 111 non-.git authored files, nine solution projects, an unborn local branch, no remote or configured Git author identity, and a baseline of 289 tests (288 passed, 1 skipped).

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
$env:KYNOVELT_TEST_CAPTURE='1'
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task08.trx'
```

Restore (`RESTORE_EXIT=0`) and build (`BUILD_EXIT=0`) succeeded with **zero warnings and zero errors**, building all nine solution projects plus the `ProcessFixture` test helper referenced by the test projects. The verified suite (`TEST_EXIT=0`) contains **324 total cases, 323 passed, zero failed, and one existing symbolic-link skip**: `ExecutionProof.Tests` reported 261 total, 260 passed, and one existing skip (`DanglingSymbolicLinkCannotRedirectCreation`), including 30 new `TerminalProcessTests` backed by the synthetic `ProcessFixture`; `KYNOVELT.Desktop.Tests` reported 63 total and 63 passed, including five new `TerminalWorkspaceTests` and STA WPF checks in `WorkspaceTests`.

Offline WPF rendering checks verified Light theme, narrow `800 x 560` Dark theme, and pending `terminal.run` approval controls with zero horizontal clipping. Launching the compiled desktop executable (`src\KYNOVELT.Desktop\bin\Debug\net10.0-windows\KYNOVELT.Desktop.exe`) cleanly without any AI account sign-in succeeded: UIAutomation verified `AURA — Workspace`, invoked the enabled `Terminal` rail button, observed the Terminal controls, and closed gracefully (`EXIT_CODE=0`).

No new NuGet packages or solution projects were added (`KYNOVELT.slnx` retains nine projects; `tests/Fixtures/ProcessFixture` is a non-solution test-project reference). Credential and sensitive-file scans across all 111 non-ignored text files found zero `.env`, `.pfx`, `.key`, `.pem`, or `.dpapi` files and zero real credentials (matching only synthetic test fixtures/assertions in `TerminalProcessTests.cs` / `ProcessFixture/Program.cs` and documentation text). The Git branch remains unborn with no configured author identity or remote. Windows Job Object containment provides lifecycle and process-count limits only (not filesystem, network, or credential isolation), shells/interpreters/build tools remain disabled in `CommandCatalog`, secret scrubbing is heuristic, and live BYOK/ChatGPT verification remains deferred. [Terminal and applications](TERMINAL_AND_APPLICATIONS.md) · [Terminal ADR](decisions/0009-terminal-and-process-control.md) · [Application ADR](decisions/0010-windows-application-control.md)

| Location | Task 08 file inventory |
| --- | --- |
| `src/KYNOVELT.Core` | `Contracts.cs`, `ExecutionTask.cs`, `AgentExecution.cs` |
| `src/KYNOVELT.Tools` | `WindowsProcessNative.cs`, `CommandCatalog.cs`, `ApplicationCatalog.cs`, `ProcessSessionRegistry.cs`, `ProcessExecutionService.cs`, `TerminalTool.cs` |
| `src/KYNOVELT.Desktop` | `MainWindow.xaml`, `Models.cs`, `WorkspaceViewModel.cs`, `TerminalWorkspace.cs`, `TerminalView.xaml`, `TerminalView.xaml.cs` |
| `tests` | `Fixtures/ProcessFixture/{ProcessFixture.csproj,Program.cs}`, `ExecutionProof.Tests/{ExecutionProof.Tests.csproj,TerminalProcessTests.cs}`, `KYNOVELT.Desktop.Tests/{KYNOVELT.Desktop.Tests.csproj,TerminalWorkspaceTests.cs,WorkspaceTests.cs}` |
| Documentation and evidence | `AGENTS.md`, `ARCHITECTURE.md`, `PERMISSIONS.md`, `PROJECT_STATE.md`, `REQUIREMENTS.md`, `TASK_TRACKER.md`, `THREAT_MODEL.md`, `TERMINAL_AND_APPLICATIONS.md`, decisions `0009` and `0010`, and the three offline terminal captures |

## Task 07 filesystem verification

Task 07 adds trusted session-only workspace selection, 16 production filesystem tools, local file inspection and a bounded recovery journal. The existing console, four BYOK protocols and ChatGPT plan integration remain available. Live verification remains deferred.

The starting repository at `AURA` had 94 authored files, nine solution projects, no commits and no remote. SDK 10.0.404 reproduced 258 passes and one Windows symbolic-link permission skip.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
$env:KYNOVELT_TEST_CAPTURE='1'
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task07.trx'
```

Restore and build succeeded with zero warnings and errors. The verified suite contains **289 cases, 288 passed, zero failed and one existing symbolic-link skip**. ExecutionProof.Tests had 231 cases, including 230 passes and the skip. KYNOVELT.Desktop.Tests had 58 passing cases. All 30 newly added cases passed. The existing junction case now exercises the granted-workspace path as well as the original proof. The suite also tests recovery after a simulated interruption between the trash rename and publishing the verified marker.

An offline provider drove eight reviewed actions through the same desktop dispatcher. Two new files were created, one page and its metadata were read, one file was edited, a classification directory was created, and both files were moved and verified. A separate local high-impact restoration returned the second file to its original path. Denial, cancellation and emergency-stop variants preserved prior verified effects. A cancellation during a directory copy verified the source remained intact and the partial destination was reported unverified.

The compiled WPF app rendered Workspaces without a provider or active grant. The fixture rendered a local preview, before-and-after edit review, move approval with source and destination, and the recovery journal at narrow dark sizing.

No new NuGet package or project was added. The branch remains unborn with no author identity or remote. The authored-file credential pattern and sensitive-file scans found no matches. [Filesystem limits](FILESYSTEM.md) · [Architecture decision](decisions/0008-authorized-filesystem.md)

| Location | Task 07 file inventory |
| --- | --- |
| KYNOVELT.Tools | WindowsEntries.cs, AuthorizedWorkspace.cs, EntryContent.cs, FilesystemTool.cs, FilesystemExecution.cs, RecoveryJournal.cs |
| KYNOVELT.Core and providers | Contracts.cs, ExecutionTask.cs, AgentExecution.cs, HttpProvider.cs |
| KYNOVELT.Storage | LocalState.cs |
| KYNOVELT.Desktop | FilesystemWorkspace.cs, FilesystemView.xaml and code-behind, MainWindow.xaml and code-behind, WorkspaceViewModel.cs, WorkspacePersistence.cs, ChatView.xaml, Models.cs and SettingsView.xaml.cs |
| Tests | FilesystemTests.cs, ExecutionTests.cs, FilesystemWorkspaceTests.cs, WorkspaceTests.cs |
| Documentation and evidence | AGENTS.md, architecture, permissions, threat model, requirements, project state, tracker, provider and storage documentation, FILESYSTEM.md, decision 0008 and the four linked captures |

**Task 06A ChatGPT account integration is implemented and verified offline.** The desktop supports the official local public-client preview and sends stateless streamed plan requests through the shared agent. The console and four BYOK protocols remain available. Live OpenAI account registration, eligibility, inference and usage deductions remain unverified. [Account setup and deferred live walkthrough](CHATGPT_PLAN.md)

## Task 06A verification

The starting Windows repository at `AURA` had 81 authored files, nine solution projects, no commits and no remote. .NET SDK 10.0.404 reproduced 221 passing cases and one existing Windows symbolic-link permission skip.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
$env:KYNOVELT_TEST_CAPTURE='1'
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task06a.trx'
```

Restore and build succeeded with zero warnings and errors. **258 passed, zero failed, one skipped out of 259 cases.** ExecutionProof.Tests ran 206 cases with 205 passes and the existing symbolic-link skip. KYNOVELT.Desktop.Tests ran 53 cases, all passing. All 37 added cases passed. Tests cover a real loopback socket with a synthetic browser and signed ID token, consent, scope, refresh and revocation, isolated DPAPI, fixed destinations, completed streamed calls and feedback, interruption and emergency stop, streamed and HTTP usage failures, no billing fallback and safe restart. A mocked ChatGPT plan stream exercised the real dispatcher, rejected an altered approval, created and verified a real temporary file on approval, and sent the correlated result back to the fixture.

Computer Use launched the compiled app and inspected light Settings with no connected account. Offline WPF captures rendered the dark account panel at narrow width and the light composer with a fixture-verified model.

The only new direct package is `Microsoft.IdentityModel.JsonWebTokens` 8.23.0 (MIT) for ID-token validation. Its resolved transitive dependencies also declare MIT. The implementation extends KYNOVELT.Core, KYNOVELT.Providers, KYNOVELT.Storage, KYNOVELT.Desktop and both test projects, with 94 authored files across the same nine solution projects. The high-confidence credential-pattern and sensitive-file scans returned no matches in authored files. The branch remains unborn with no configured author identity or remote. [NuGet package](https://www.nuget.org/packages/Microsoft.IdentityModel.JsonWebTokens/8.23.0) · [Architecture decision](decisions/0006-chatgpt-plan-account.md) · [Future Codex app-server](decisions/0007-codex-app-server-roadmap.md)

Task 06A file inventory

| Location | Added or edited files |
| --- | --- |
| `src/KYNOVELT.Core` | `Contracts.cs` |
| `src/KYNOVELT.Providers` | `ChatGptOAuth.cs`, `ChatGptLoopback.cs`, `ChatGptPlanClient.cs`, `ResponsesProvider.cs`, `KYNOVELT.Providers.csproj` |
| `src/KYNOVELT.Storage` | `LocalState.cs` |
| `src/KYNOVELT.Desktop` | `ChatGptConnection.cs`, `ChatGptWorkspace.cs`, `ChatView.xaml` and its code-behind, `SettingsView.xaml` and its code-behind, `Models.cs`, `WorkspaceViewModel.cs`, `WorkspacePersistence.cs` |
| `tests` | `ExecutionProof.Tests/ChatGptAccountTests.cs`, `KYNOVELT.Desktop.Tests/ChatGptWorkspaceTests.cs`, `KYNOVELT.Desktop.Tests/WorkspaceTests.cs` |
| Project documentation | `AGENTS.md`, `ARCHITECTURE.md`, `REQUIREMENTS.md`, `PROJECT_STATE.md`, `TASK_TRACKER.md`, `THREAT_MODEL.md`, `PROVIDERS_AND_STORAGE.md`, `CHATGPT_PLAN.md`, decisions 0006 and 0007, the three above screenshots |

Task 06 remains the bounded multi-step execution foundation. The WPF application runs multiple provider turns and sequential actions through its shared execution task. The console supports single-turn execution. Tests use Windows file creation and independent read-back with offline provider fixtures.

## Task 06 verification

The starting checkout contained 74 authored files and nine solution projects. The baseline reproduced 190 passes, zero failures and one Windows symbolic-link skip. The implementation extends Core, all four provider adapters, Desktop, Storage and both test projects. Package references and licenses remain the same.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task06.trx'
```

Restore and build succeeded with zero warnings and errors. The final run reported **222 cases, 221 passed, zero failed and one existing skip**. The console and production library suite had 177 cases, with 176 passing and one skipped. The desktop suite had 45 passing. All 31 added cases passed. The optional `KYNOVELT_TEST_CAPTURE=1` fixture rendered the second review and a completed task in the actual WPF application classes.

The core integration test approved three distinct files across three provider turns. It independently read each file after the provider received verified structured feedback. The denial and emergency-stop cases preserved the first file and prevented later writes, approvals and provider turns. Tests cover each provider's wire format, cancellation, uncertainty, limits, credential echoes, history opt-in and completed records after restart.

Computer Use opened the compiled desktop with no runtime profile, verified the context control, exercised Ctrl+N and observed the emergency-stop latch. The rendered dark 800 × 560 fixture exposed approval buttons below the fold. The final compact layout leaves the buttons visible with a scrollable proposal preview. The light capture shows both independently verified actions.

The branch remains unborn with no remote or Git author identity. The repository credential-pattern scan found no matches. Live requests and developer keys were outside this verification. [Orchestration decision](decisions/0005-bounded-agent-continuation.md) · [Provider continuation and deferred walkthrough](PROVIDERS_AND_STORAGE.md)

## Task 05 verification

The initial tree held 61 authored files and eight projects. Task 04 reproduced 163 cases, with 162 passed and the known symbolic-link skip. Task 05 adds KYNOVELT.Storage and the MIT-licensed Microsoft System.Security.Cryptography.ProtectedData 10.0.0 package. There are now nine solution projects. The desktop persists profiles, active selection, preferences, conversations and completed outcome summaries under `%LOCALAPPDATA%\AURA`. Opted-in keys use separate DPAPI binary entries in the atomic snapshot. The console keeps session credentials.

Run from the repository root with .NET SDK 10.0.404.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task05.trx'
```

Restore and build succeeded, with zero warnings and zero errors. `ExecutionProof.Tests` reported 151 cases, 150 passed, one existing Windows symbolic-link skip and zero failures. `KYNOVELT.Desktop.Tests` reported 40 passes, zero skips and zero failures. The **191 total cases include 28 new cases, all passed**. The tests exercised real DPAPI protection, interrupted updates, corrupt storage, key replacement and deletion, saved-session restoration, exact binding, restart safety and mock provider protocols. The optional `KYNOVELT_TEST_CAPTURE=1` fixture rendered the desktop with two synthetic profiles and checked Save visibility after resizing to 800 × 560.

Computer Use launched the actual desktop and inspected light settings, the provider picker and custom route form, advanced settings, keyboard focus and a deletion confirmation. The dialog defaulted to No and was dismissed. Initial inspection exposed a Save button below the fold, so the destination and Save button now stay visible while settings scroll. The offline WPF capture shows the compact dark settings layout with synthetic profiles and masked input.

The credential scan found no matching key patterns or literal credentials in nonignored repository text. API access was mock-tested. No real credentials or live generation calls were used. The repository still has an unborn local branch and no configured remote or Git identity. [Provider capabilities, storage and deferred live test](PROVIDERS_AND_STORAGE.md)

A Task 05 follow-up moved the catalog destination into the Settings form alongside Refresh models. Computer Use verified that the running desktop shows the complete Gemini catalog URL with an empty model field. Offline tests compare all four disclosed destinations with their transport routes and cover the custom preset. Restore and build succeeded with zero warnings and errors. Both suites still report 190 passed, zero failed and one existing skip. The follow-up reports are named `task05-catalog-destination.trx`.

## Environment and repository

### Task 04 desktop verification

Work started from the 38 authored Task 03 files on an unborn local branch. The original suite reproduced 139 passes and one privilege-dependent skip. The solution now contains two executable hosts, four shared libraries and two test projects. The WPF project targets `net10.0-windows` and x64. It uses the installed WPF runtime. No application NuGet dependency was added. The desktop tests reuse Microsoft.NET.Test.Sdk 17.14.1 (MIT), xUnit 2.9.3 (Apache-2.0) and its Visual Studio runner 3.1.5 (Apache-2.0).

Run from the repository root in PowerShell.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task04.trx'
```

Restore succeeded. Build succeeded with zero warnings and zero errors. The original project reported 140 total, 139 passed and one skipped for Windows symbolic-link permissions. The desktop project reported 23 total and 23 passed. Combined results were **163 total, 162 passed, zero failed and one skipped**. Each test project keeps its own ignored `TestResults/task04.trx`. The verification run also set the test-only environment variable `KYNOVELT_TEST_CAPTURE=1` to export the compact approval view.

The suite exercised masked input clearing, destination validation, connection transitions, profile replacement, dispatcher-thread updates, duplicate submission, scoped approval, denial, cancellation, emergency stop and shutdown. The approved file contained `Desktop proof.` and the real file verifier returned its path, byte count and digest. The compact-window test invoked the bound Deny button and checked that the proposed file was absent. These tests used injected providers.

**Visual evidence.** The compiled executable launched and closed on this Windows desktop. Computer Use inspected the workspace, composer focus, history, Settings, the inspector toggle, keyboard navigation and both themes. Inspection caught a palette replacement issue. The corrected dark theme was recaptured. The compact 800 × 560 window was rendered during the offline review test. The narrow rail was widened to keep the new-conversation control legible. Settings and long approval details scroll at smaller sizes. Captures cover these states at the host's display settings.

**Desktop live demonstration, deferred.** Start the built application from this directory.

```powershell
dotnet run --project src/KYNOVELT.Desktop/KYNOVELT.Desktop.csproj --no-build
```

1. In Settings select OpenAI, Anthropic (Claude) or Google Gemini.
2. Enter the exact accessible model and review the full HTTPS destination. Enable native functions for the file demonstration. Enter the key directly in the masked field, save the profile and choose **Test saved profile**. This sends a short billable provider request. A successful check establishes text access only.
3. Return to the conversation, select the applied model and keep **Ask Me**. Send `hi`. Then send `Create welcome.txt containing Welcome to AURA.`. Each request sends only its own text.
4. Inspect the proposed path, scope, arguments and risk. Approve the intended operation and inspect the read-back path, 16 bytes and SHA-256 for the specified content. Repeat the instruction and deny the new proposal. Each task has its own isolated workspace. A text reply alone supplies no file evidence.
5. Closing the window releases the session profiles and local history. An emergency stop blocks further requests until the current operation ends and the user starts a new conversation. Files already created can remain on disk.

Live provider verification is pending. The verifier, receipt checks and file tool are shared with the console. Project, terminal, graphical action, persistent background and audio features are deferred. See [desktop host decision](decisions/0003-desktop-host.md).

The final local inventory contains 61 untracked authored files, including the original 38. The branch is unborn, the index is empty and there are zero remotes. Git could resolve neither author nor committer identity. No checkpoint was created. The pattern scan of nonignored repository text found zero common provider tokens, literal bearer credentials, private-key headers or literal secret assignments. The captured settings fields were empty and the compact review used a generated fixture credential.

### Earlier environment snapshots

- Local root is `AURA`. At inspection it contained only `.git`, with an unborn `master` branch, zero tracked files and zero configured remotes.
- Windows 11 Home Single Language x64, build 10.0.26300. Intel Core i7-13645HX, NVIDIA GeForce RTX 5060 Laptop GPU, approximately 16 GB RAM and 793 GB free on C at inspection.
- .NET SDK 10.0.404, MSBuild 18.9.15, .NET and Windows Desktop runtimes 10.0.15, Git 2.56.1.windows.1. The console targets `net10.0-windows`. The application uses the standard .NET libraries and Windows filesystem APIs.
- Test dependencies resolved from NuGet are Microsoft.NET.Test.Sdk 17.14.1, xUnit 2.9.3 and xunit.runner.visualstudio 3.1.5. No provider SDK or additional application runtime is required.

## Implemented source

| Location | Responsibility |
| --- | --- |
| `prototypes/KYNOVELT.ExecutionProof/Program.cs` | Interactive configuration, masked key input, proposal preview, approval, cancellation and status |
| `prototypes/KYNOVELT.ExecutionProof/Execution.cs` | Console composition, lazy file registration and trusted Ask Me review bridge |
| `src/KYNOVELT.Core/` | Shared provider/tool contracts, text interaction, task dispatcher, transitions, cancellation, audit events, evidence and disabled audio contracts |
| `src/KYNOVELT.Security/` | Deterministic policy, grants, trusted user controls and single-use approval receipts |
| `src/KYNOVELT.Providers/` | Three existing wire protocols, session credentials, capability checks, network deadlines and diagnostics |
| `src/KYNOVELT.Tools/` | Pinned Windows workspace, create-new, strict input validation, independent UTF-8 byte comparison and structured file evidence |
| `tests/KYNOVELT.ExecutionProof.Tests/` | Mock-provider and mock-transport tests, real temporary filesystem fixtures, junction fixture and privilege-dependent symbolic-link test |

## Task 03 verification and recovery

The starting tree had 22 untracked authored files on an unborn local master branch. The baseline reproduced 98 passed, zero failed and one skipped. Eight prototype source files moved into the production libraries. The original three test source files continue to run against those libraries through the console integration project.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task03.trx' --results-directory tests/KYNOVELT.ExecutionProof.Tests/TestResults
```

Restore succeeded. All six projects built with zero warnings and zero errors using SDK 10.0.404. The TRX records **140 cases, 139 passed, zero failed and one skipped**. All 41 new production cases passed. The original 99 contributed 98 passes and the same symbolic-link privilege skip. The normal console entry point displayed its four-provider menu and was cancelled before credential entry. No provider account or credit was used.

The tests cover mode/risk combinations, immutable scope and approval details, expiry, replay, cancellation, emergency stop, budgets, duplicate admission, invalid task completion, disabled voice input, endpoint-bound credentials, text-only models and verified file evidence. Mock providers exercise actual isolated Windows writes. Audit events, grants, deduplication and credentials are process-local. [Architecture](ARCHITECTURE.md) · [Permission policies](PERMISSIONS.md) · [Threat model](THREAT_MODEL.md)

The production projects add no NuGet packages. Existing direct test packages are Microsoft.NET.Test.Sdk 17.14.1 (MIT), xUnit 2.9.3 (Apache-2.0) and xunit.runner.visualstudio 3.1.5 (Apache-2.0), as declared in the restored package manifests.

At the end of Task 03 the local tree contained 38 untracked authored files and no staged files or remotes. The source and documentation scan found zero matches for common provider keys, private-key headers, literal bearer tokens and secret assignments. Git could resolve neither an author nor a committer identity, so the requested conditional checkpoint commit was unavailable. The files remain in the workspace. Build products and local TRX reports are ignored.

## Task 02 verification record

The following commands ran from the repository root.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'console;verbosity=normal'
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task02.trx' --results-directory tests/KYNOVELT.ExecutionProof.Tests/TestResults
dotnet run --project prototypes/KYNOVELT.ExecutionProof/KYNOVELT.ExecutionProof.csproj --no-build
```

| Check | Observed outcome |
| --- | --- |
| Restore | Exit 0. Both projects restored successfully. The final restore was up to date. |
| Build | Exit 0. Both assemblies compiled with zero warnings and zero errors. |
| First test run | Exit 1. xUnit discovered 66 cases, reported 65 failed and one skipped. Windows refused to load ExecutionProof.dll. The discovered failures did not establish application behavior. |
| Final test run | Exit 1. Windows blocked ExecutionProof.Tests.dll during discovery. The TRX records zero executed and zero passed. The ignored local result is in `tests/KYNOVELT.ExecutionProof.Tests/TestResults/task02.trx`. |
| Console startup | Exit 1. Windows blocked ExecutionProof.exe before the first prompt. |
| Diagnosis | Code Integrity events 3033 and 3077 recorded a signing-policy violation. The loader returned 0x800711C7. |
| Live provider | Pending developer configuration and a Windows environment permitted to run the build. No key was supplied or live request made. |

At the end of Task 02, repository inspection found 16 authored files and 136 ignored build, restore and test-result files. All 152 paths outside Git metadata matched the allowed locations. Reviewed the output and credential-handling code and scanned all 16 authored files for common key formats, private-key markers, literal bearer tokens and secret assignments. The scan returned zero matches. Git reported 16 untracked files, no staged files, no commits and no remotes.

Run the same build and test commands on a Windows host authorized to execute the build. Confirm the test summary before treating the filesystem and authorization paths as runtime verified. The symbolic-link fixture can skip when Windows withholds link creation privileges. The junction fixture requires ordinary local NTFS support.

## Task 02A diagnosis

The Code Integrity Operational log attributes all 122 AURA event 3077 records inspected for November 29 to the enforced base policy `VerifiedAndReputableDesktop`, GUID `{0283AC0F-FFF1-49AE-ADA1-8A933130CAD6}`. Microsoft identifies that name and GUID as the Windows 11 Smart App Control **On** policy. Windows uses the App Control policy engine to enforce it. The AURA events identify the Windows-supplied Smart App Control policy specifically. [Microsoft inbox App Control policies](https://learn.microsoft.com/en-us/windows/security/application-security/application-control/app-control-for-business/operations/inbox-appcontrol-policies)

| Blocked file | UTC on November 29 | Event 3077 record | Correlated 3033 / 3089 records |
| --- | --- | --- | --- |
| ExecutionProof.dll in the test output, first build | 16:32:24 | 136721 | 136719 / 136722 |
| ExecutionProof.Tests.dll, final Task 02 test discovery | 16:33:43 | 136741 | 136739 / 136742 |
| ExecutionProof.exe, console startup | 16:34:02 | 136746 | 136744 / 136747 |

For each row, the records share an ActivityID. Each 3077 shows requested signing level 2, validated level 1 and status `0xC0E90002`. Each paired 3089 reports zero signatures. The observed loader error was `0x800711C7`. Windows found no signature to validate for those files. The logs establish a policy denial before application code or affected test assertions could run. They do not disclose the cloud reputation score or determine whether later application tests will pass. [Microsoft event definitions](https://learn.microsoft.com/en-us/windows/security/application-security/application-control/app-control-for-business/operations/event-id-explanations)

Read-only corroboration before the Task 02A rebuild:

- `Get-MpComputerStatus` reported `SmartAppControlState = On`. The corresponding policy file was present under Windows CodeIntegrity. `CiTool.exe --list-policies --json` returned access denied (0x80070005) as the current user. The event records provide direct attribution despite that inventory limit. Other installed policies may coexist.
- `Get-AuthenticodeSignature` returned `NotSigned` for ExecutionProof.exe, both copies of ExecutionProof.dll and ExecutionProof.Tests.dll. It returned `Valid` for Microsoft's testhost.exe. The events show missing signatures on the blocked files, with no evidence of a revoked or expired signer.
- `Get-FileHash` matched the event's SHA-256 flat hash for the preserved console executable and test assembly. The preserved application DLL differed from the earlier blocked build. Its historical signature finding comes from the correlated 3089 event.
- Both SDK projects target `net10.0-windows` and contain no Authenticode signing step. The previous TRX still records a failed run with zero executions. The project files and the signed test host provide no indication of a compiler or test assertion failure causing these denials.

**Resolution.** Use an existing authorized Windows development machine or VM whose policy permits local builds, with .NET 10 and a writable local temporary directory. Another option requires access to an already authorized code-signing process trusted by Smart App Control. Sign the final application and test binaries after building and verify their Authenticode signatures before testing. Microsoft offers no individual-app approval switch for Smart App Control. No system change or purchase was made. [Microsoft signing guidance](https://learn.microsoft.com/en-us/windows/apps/develop/smart-app-control/code-signing-for-smart-app-control) · [Smart App Control FAQ](https://support.microsoft.com/en-us/windows/security/threat-malware-protection/smart-app-control-frequently-asked-questions)

**02A verification.** `dotnet restore KYNOVELT.slnx` and `dotnet build KYNOVELT.slnx --no-restore` both succeeded after the audio contract declarations were added, with zero build warnings and errors. Runtime verification stopped at the confirmed host policy boundary. No new test, console startup or live provider result is claimed. On an authorized host run the standard test command below before the interactive demonstration. The current checkout has 17 untracked authored files, an unborn master branch and no remotes.

## Task 02B and 02C verification

The developer reported a successful console launch and 66 tests with 65 passed, zero failed and one skipped in Task 02B. At the start of 02C the original suite reproduced those counts locally. The skipped dangling-symbolic-link fixture requires a Windows privilege unavailable to this process. The junction fixture ran. The Smart App Control records above describe earlier builds.

| Developer's live attempt | Observed result | What it establishes |
| --- | --- | --- |
| Gemini compatibility endpoint, Chat Completions, `gemini-3.1-flash-lite`, 30 seconds | `TimedOut` | The previous program reported one shared timeout status. This evidence does not identify the stage, network cause or model incompatibility. |
| Agent Router, `https://agentrouter.org/v1`, Chat Completions, `gpt-6.2-sol` | Two HTTP 401 responses | The endpoint rejected authentication or access for those requests. Credential validity, client authorization and model-specific protocol support remain unresolved. |

Task 02C added 33 cases to the original 66. The final suite reported **99 total, 98 passed, zero failed and one skipped**. Both new adapters passed mocked wire-format tests and end-to-end tests that made and independently verified real files with test approvals. The network, approval and connection-test paths have distinct outcomes. The console launched interactively. No live generation request was made by the coding agent.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
dotnet test KYNOVELT.slnx --no-build --no-restore --logger 'trx;LogFileName=task02c.trx' --results-directory tests/KYNOVELT.ExecutionProof.Tests/TestResults
```

Restore and build succeeded, with zero build warnings and errors. The local test report is `tests/KYNOVELT.ExecutionProof.Tests/TestResults/task02c.trx`.

## Manual live demonstration

These steps are retained for the developer's deferred live session. Task 03 uses automated verification only.

In your own interactive Windows terminal at the repository root, run the commands above, then start one session per check.

```powershell
dotnet run --project prototypes/KYNOVELT.ExecutionProof/KYNOVELT.ExecutionProof.csproj --no-build
```

1. Select `1` for OpenAI Responses, `2` for Anthropic Messages or `3` for native Gemini.
2. Enter an exact model available to your key and choose a timeout. Verify the displayed HTTPS destination and enter the provider's API key at the masked prompt. [Supported provider routes](PROVIDERS_AND_STORAGE.md#providers)
3. After entering the key, choose `2` for **Connection test**. It makes one short, tool-free model request to the displayed route and exits. It can incur provider usage. Success establishes text access for this model and credential. It leaves file execution and tool support unverified.
4. In a fresh session choose the same provider, then mode `1` for **Instruction**. Send `hi`. A text reply is displayed as quoted provider output and exits without creating a workspace.
5. Repeat in instruction mode with `Create welcome.txt containing Welcome to AURA.`. Inspect the exact path and content. Type `APPROVE` only for the intended proposal. Expect `Verified` with 16 UTF-8 bytes for that exact content, then inspect the displayed file. Repeat in a fresh session and press Enter at review to demonstrate denial. A conversational answer alone leaves the file operation unexecuted. A live verified file creation remains pending.

Each session sends credentials to its one displayed destination.

## Limits

One tool call per CLI session. One direct-child ASCII file name of up to 120 characters. Content is UTF-8 without a BOM, up to 16 KiB. Encoded arguments are capped at 128 KiB and the HTTP response at 256 KiB. Approval expires after two minutes. Asynchronous writing and verification have a 15-second deadline. Synchronous local filesystem calls remain subject to Windows I/O behavior. A write interrupted after exclusive creation can leave an empty or partial file. Examine the displayed path after an unverified outcome.

A writable local temporary directory with ordinary, accessible directory components is required. Duplicate IDs are remembered within a production task. Managed strings holding the key reside in process memory until reclaimed. The console exposes Ask Me. Approve for Me and Full Access have deterministic policy implementations and tests. The WPF host exposes all three modes. Persistent operation and voice remain planned.

**Subsequent work.** Verify live text and reviewed file execution with a user-configured provider when the developer is ready.
