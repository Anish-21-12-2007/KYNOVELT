# KYNOVELT requirements

## Product and platform

KYNOVELT turns conversational instructions into authorized, independently verified Windows actions. Use C# and .NET 10, a modular monolith and a WPF desktop interface. Maintain a zero development budget. The product must work independently of the developer's computer.

The final application combines AI coding-agent workflows, terminal and command execution, graphical Windows computer use and persistent background operation that users enable and control. Text is the first interaction mode for all four capabilities. Task 02 exercises only a single text-directed file creation.

## Providers and privacy

Users choose a provider and model. They can bring their own API key and pay its usage charges, or use an eligible ChatGPT account with official plan permission and their own applicable allowance or credits. KYNOVELT requires neither a developer-operated backend nor an KYNOVELT account. Developer telemetry and analytics are excluded. Send only the context required for the task. Local AI integration is deferred until V2.0.0. Keep Ollama, LM Studio, Gemini CLI and additional language runtimes out of this proof.

V1.0.0 offers built-in API-key presets for **OpenAI**, **Anthropic (Claude)** and **Google Gemini**, plus separate **Continue with ChatGPT** account sign-in. Selecting an API-key preset supplies its official endpoint and protocol defaults. Users enter their own API key and select a model. Keep personal credentials and developer account identifiers out of all presets.

V1.0.0 uses fixed preset endpoints. Legacy custom, Agent Router and OpenRouter profiles remain inactive. Internal compatible transports remain available for future provider development. Expose and transmit only controls supported by the chosen provider and model. Verify native tool support before treating a model as execution-capable.

Anthropic API access requires credentials authorized for the API. A Claude Code sign-in is a separate authentication context. OpenAI API access likewise has its own credentials and billing, separate from ChatGPT account sign-in. The desktop supports native Gemini, OpenAI Responses and Chat Completions, and Anthropic Messages. The model selector switches between available saved profiles. Reasoning controls appear only for documented model and protocol combinations.

## Permissions

| Mode | Required behavior | Task 02 scope |
| --- | --- | --- |
| Ask Me | Obtain explicit user approval for each proposed computer action. | Console and production policy exercised by automated tests. Live provider demonstration pending. |
| Approve for Me | Deterministic application policy may approve routine low-risk actions. Sensitive and high-impact operations require confirmation. | Production policy and trusted WPF mode selection implemented and tested. |
| Full Access | The user explicitly authorizes broader autonomy within Windows permissions. UAC, protected resources and mandatory high-impact safeguards still apply. | Production policy and trusted WPF mode selection implemented and tested. |

Only trusted user input may change modes. A model, document, webpage, screenshot or terminal response cannot authorize execution. The permission decision belongs to the application.

Models cannot grant themselves additional privileges. Keep an emergency stop under user control during interactive and background execution. The production task implements cooperative emergency stop and bounded, in-memory action events. Results and verification evidence link to those events by task and action identity. The desktop exposes a visible emergency stop. Durable audit history and a global shortcut remain future work.

## Future interaction

V1.0.0 is text-only. Voice is deferred to V1.1.0 or V2.0.0. Local models remain deferred to V2.0.0. Native Codex app-server supports a restricted account and catalog session in Task 09A. Claude Code and Antigravity account integrations remain beyond V1.0.0.

Support chat and voice with switching through trusted text, voice, shortcuts and manual controls. Provide explicit microphone activation, visible activity indicators, user-controlled listening, optional persistent background operation and emergency stop. Users may select an audio-capable provider, separate speech recognition and synthesis providers, or compatible installed Windows speech services. These capabilities are planned.

Complete and test the full text-based execution system before enabling voice. Keep voice disabled until its own implementation and verification milestone also passes. Task 02A reserves three internal provider contracts for transcription to text, synthesis from text and native audio input producing a structured tool proposal. Future integrations must route proposals through the same validation, permissions, execution and verification lifecycle. A transcript or a provider response alone cannot approve an action.

## Task 02 proof

Obtain one native tool proposal from a configurable HTTPS Chat Completions provider. Validate its arguments and target, show the exact proposed action, obtain approval, create one new text file in an isolated workspace and independently verify its bytes. Fail closed on unsupported tools, ambiguous responses, invalid arguments, denied permissions and unsafe paths. Support cancellation, deadlines, duplicate prevention and truthful reporting of partially completed actions.

The proof includes automated tests using mocks. Live evidence requires an actual configured provider and an interactive approval. WPF, command execution, application automation, voice capture and unrestricted computer control are outside Task 02.

## Task 03 foundation

Code-based and graphical actions must enter the same registered-tool, scope, permission, budget and verification lifecycle. A host can submit more than one action to a task under a bounded execution budget. The first registry contains only the Windows create-new file tool. Future isolated process execution, desktop interaction and persistent operation each require a separate authorized implementation. [Architecture](ARCHITECTURE.md) · [Threat model](THREAT_MODEL.md)

## Task 04 desktop

Provide an x64 WPF host with a keyboard-accessible conversation workspace, provider and model selection, settings, task history, a collapsible inspector and a visible stop control. Label session-only and single-turn behavior. Distinguish untested configuration, a verified text connection, a model reply and verified action evidence. Display exact arguments, destination and scope before human review. Keep Full Access confirmation local to the user. Closing the window cancels work and releases session resources. The dedicated secure-storage milestone owns credential persistence. Projects, terminal, computer use and voice remain unavailable in this milestone.

## Task 05 persistence and provider management

Persist named profiles, their selected model and capabilities, active selection, theme, conversations and final outcome summaries locally. Persist API credentials only when explicitly remembered and use current-user encryption bound to the intended configuration. Offer confirmed deletion for conversations, history, credentials, profiles and application data. Model catalogs are user-initiated. Generation remains single-turn. Verified connection state, permissions, pending tasks and approval receipts expire with the session. [Provider and storage details](PROVIDERS_AND_STORAGE.md)

## Task 06 bounded objectives

Use one production task to schedule native calls sequentially, return correlated results and request further reasoning until a defined stop condition. Set distinct provider, action, context, output, approval and overall time budgets. Scope and authorization remain host-owned. Plans have informational value and grant no permissions. Show independent evidence and individual outcomes, including partial completion and uncertainty. Default to bounded context sharing for recent completed turns from the active conversation, with a persistent opt-out for Chat, Work and Voice. Persist completed task summaries while keeping provider continuation data and authorization in memory. [Execution design](decisions/0005-bounded-agent-continuation.md)

## Task 06A ChatGPT account and plan usage

Use the official public-client OAuth flow in the system browser. Verify OpenAI identity and plan scopes, then load the account catalog and verify model access separately. Allow the user to decline consent, explicitly remember the session in a dedicated DPAPI vault, renew it, manage usage, disconnect or remove local account data. Keep API-key providers available and billing methods explicit. End a denied, ineligible, unavailable or limited task without automatically routing it elsewhere. Do not infer plan eligibility from payment or show fabricated usage values. Use only supported streaming and local tool formats. Voice remains disabled, with independent provider selection planned for its later milestone. The separate Native Codex app-server accepts explicitly initiated browser device sign-in and uses the child process in-memory credential store. Claude Code and Antigravity account integrations are deferred beyond V1.0.0. [Account integration](CHATGPT_PLAN.md) · [Codex roadmap](decisions/0007-codex-app-server-roadmap.md)

## Task 07 filesystem tools

Provide scoped read, metadata, search, edit, create, copy, rename, move, recoverable removal and inspection for ordinary local Windows filesystem objects. Use trusted read-only or read/write grants and bind approvals to reviewed physical identities, preconditions and destinations. A local preview stays in KYNOVELT. Each provider content transfer requires explicit high-impact review of the selected target, page and destination. Retain prior objects and a bounded journal, verify restoration independently and fail closed on conflicts, unsupported objects or cross-volume recovery. [Filesystem behavior](FILESYSTEM.md)

## Task 08 terminal and Windows application control

Expose vetted non-interactive terminal execution (`CommandCatalog`), session-tracked process inspection/output/stop (`ProcessSessionRegistry`, `ProcessExecutionService`), and user-approved local `.exe` application launch, focus, and graceful `WM_CLOSE` (`ApplicationCatalog`, `TerminalTool`) through the shared dispatcher. Keep session toggles (`AllowTerminalExecution`, `ShareTerminalOutput`, `AllowApplicationControl`) and per-app approvals (`ApprovedByUser = false`, `AllowArguments = false` by default) in memory only. Keep shells, script interpreters, and build/test runners disabled in `CommandCatalog` until stronger OS isolation exists. Pin executables by canonical path and SHA-256, revalidate identity between `Validate` and launch, protect against PID reuse with retained `SafeProcessHandle` checks, require high-impact approval for `process.output` and `process.stop`, and disclose that Windows Job Object containment provides lifecycle and process-count limits only. [Terminal and applications](TERMINAL_AND_APPLICATIONS.md) · [Terminal ADR](decisions/0009-terminal-and-process-control.md) · [Application ADR](decisions/0010-windows-application-control.md)

## Task 09 coding and project workspace

Provide a read-first software project workspace (`ProjectsView`, `ProjectWorkspace.cs`) built on the authorized filesystem, recovery journal, and vetted process boundaries across 29 desktop tools (16 filesystem + 8 terminal/application + 5 `ProjectTool` actions: `project.overview`, `project.search_text`, `project.git_status`, `project.git_diff`, `project.patch`). Support deterministic multi-stack detection (`ProjectDetector`), bounded local indexing/search/line-numbered preview (`ProjectIndexer`), deterministic unified diffs and `ProjectChangeTracker`, `-c`-hardened read-only Git inspection (`ProjectGitService`), non-secret `LocalState.RecentProjects` (`SavedProject` without restored authorization), explicit opt-in bounded user-selected context (`ProjectContextBuilder` implementing `IProjectWorkspaceContext`), `HighImpact` review for provider-returned text search and Git diffs, and `project.patch` commits via `FilesystemTool`'s shared journaled edit path (`CommitJournaledFileEdit`). Keep general build/test/shell runners disabled in `CommandCatalog` after standard-user Windows containment evaluation (`BuildTestPolicyStatus` reports `BuildEnabled = false`, `TestEnabled = false`, and patches stop at `FilesystemVerified`), and prepare provider-independent `ICodingTaskRunner` contracts (`ProjectContracts.cs`) for Task 09A. Restricted Codex connectivity is delivered in Task 09A. Mouse/keyboard UI automation and vision computer use (Tasks 10-11), background operation (Task 12), live integration/security verification (Task 13), and V1.0.0 release (Task 14) remain separate milestones; voice and local models remain deferred. [Coding workspace](CODING_WORKSPACE.md) · [Detection & indexing ADR](decisions/0011-project-detection-and-indexing.md) · [Context & change review ADR](decisions/0012-project-context-and-change-review.md) · [Git & build containment ADR](decisions/0013-git-and-build-containment.md) · [Task 09A boundary ADR](decisions/0014-task09a-coding-agent-boundary.md)

## Native Codex integration

Verify a supported official Windows release before launch. Provide a separate, user-started stdio session for account status, browser device authorization, usage and catalog-returned model and reasoning choices. Preserve per-user credential isolation and lifetime. Enable native objectives only after KYNOVELT can enforce its exact action review, project scope and transmission rules across reads, side effects, external tools and descendants. Keep the production turn surface disabled until that evidence exists. [Native Codex](NATIVE_CODEX.md)

## Windows graphical control and vision boundary

Task 13A supports one explicitly authorized Standard Windows Calculator with one typed arithmetic action per objective. Vision defaults to one image. A separate trusted opt-in allows a second individually reviewed practice image after a verified first effect. Cancel and revoke graphical authority when KYNOVELT hides or minimizes, and on lock, sleep or display change. [Early release capability matrix](RELEASE_READINESS.md)

Support trusted activation, explicit per-window session grants, identity review, revocation and emergency stop. Declare only semantic operations whose effects can be characterized, validate the window and the observed control again before effects, and verify with a separate read. Task 10 supports the first-party practice window and one local preview without provider access. Task 11 allows one reviewed, bounded PNG and one grounded semantic action in that same window. Each transfer requires explicit review of exact image content and the configured route, model and destination in all permission modes. General apps, physical input and secure desktop stay outside the supported surface. The user interface stays text-based. [Graphical control](GRAPHICAL_CONTROL.md) · [Reviewed vision](VISION_CONTROL.md)

## Persistent Windows operation, system tray and shortcuts

Support long-lived desktop execution under standard user privileges with explicit window presentation and execution lifecycle states, Win32 system tray integration with graceful fallback when the notification area is unavailable, opt-in close-to-tray with first-time explanation, generic foreground-only pending-approval notifications, optional conflict-reported `RegisterHotKey` global shortcuts without keylogging hooks, pause vs emergency-stop vs clean exit distinction, per-user single-instance activation IPC, opt-in HKCU Run startup (default disabled), Windows session/power/display grant invalidation, and bounded shutdown cleanup. Keep V1.0.0 text-based and maintain zero developer telemetry, accounts, or backend dependencies. [Background operation](BACKGROUND_OPERATION.md) · [Lifecycle & tray ADR](decisions/0018-background-lifecycle-and-tray.md) · [Shortcuts, IPC, startup & session ADR](decisions/0019-shortcuts-ipc-startup-and-session.md)
