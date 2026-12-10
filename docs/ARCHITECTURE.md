# KYNOVELT architecture

KYNOVELT is a Windows-first modular monolith. The x64 WPF desktop and the original interactive console share the provider, authorization, dispatch and file verification libraries.

| Project | Owns | References |
| --- | --- | --- |
| KYNOVELT.Core | Interaction contracts, provider replies, registered tool schemas (`AllowRepeatedExecution`), action context, task and action lifecycle (`ExecutionFailed`), coding workspace interfaces (`IProjectWorkspaceContext`, `ICodingTaskRunner`, `BuildTestPolicyStatus`), verification evidence, errors and in-memory events | .NET 10 |
| KYNOVELT.Security | Explicit grants, deterministic risk policy, trusted mode changes and single-use approval receipts | Core |
| KYNOVELT.Providers | Provider configuration, four BYOK protocols, vetted catalogs, separate ChatGPT OAuth and streaming transport, safe diagnostics | Core and Microsoft.IdentityModel |
| KYNOVELT.Tools | Isolated proof workspace, physical NTFS grants, bounded filesystem actions, recovery journal, vetted command/application catalogs, Job Object process execution, deterministic project detection/indexing/diff/Git inspection (`ProjectTool`), and independent verification | Core and Windows filesystem/process APIs |
| `KYNOVELT.Storage` | Versioned desktop state, `ApplicationSettings` non-secret behavior preferences, `RecentProjects` (`SavedProject`) non-secret metadata, atomic snapshots, DPAPI credentials, trusted per-user data directory and writer lease | Providers and Windows DPAPI |
| `ExecutionProof` | Console input, credential entry, Ask Me review and composition of the libraries | All four libraries |
| `KYNOVELT.Desktop` | WPF shell, conversation, workspaces, projects, terminal and application controls, background lifecycle (`Win32TrayHost`, `Win32GlobalShortcutHost`, `SingleInstanceCoordinator`, `RegistryStartupRegistration`, `WindowsSessionMonitor`), settings, history, inspector, trusted approval and cancellation | All four libraries and WPF |
| KYNOVELT.Desktop.Tests | STA dispatcher and rendered-control integration tests using offline providers | Desktop and its project references |
| ExecutionProof.Tests | Protocol fixtures, real local filesystem regression tests and production foundation tests | The console and its project references |

Windows filesystem interop lives beside its only consumer. A future shared Windows adapter can be extracted when a second tool needs it. Storage owns the versioned local snapshot, atomic updates and current-user credential protection. Desktop owns the WPF host and its session lifetime.

## From message to evidence

The desktop groups local turns by conversation. Each submission creates one production task and scope. Core schedules sequential proposals through the existing dispatcher. The workspace view model marshals approvals to the WPF dispatcher and presents progress, action cards and verification evidence. Task history reopens the completed summary in the inspector. The active model and route belong to a saved profile with an optional session connection. Draft settings take effect after Save. [Multi-step orchestration](decisions/0005-bounded-agent-continuation.md)

1. The host creates a task, grants access to specific tool/resource pairs and supplies a trusted review channel. The console grants only its own isolated workspace. Its creation is lazy, so a greeting opens no directory.
2. A text turn sends a provider request under a network deadline and a task cancellation token. A conversational reply returns to the host. A native tool proposal enters dispatch. The reserved voice channel is rejected before provider communication.
3. The task atomically claims the provider's call ID and allocates an application action ID. Unknown tools fail. The registered tool validates arguments and returns immutable resource scope, target and payload. The file validator enforces its schema independently of provider-side schema handling.
4. Policy evaluates the registered tool's risk and the validated scope. Human review, when required, covers the exact immutable action. Dispatch consumes authorization once, checks cancellation and enters Running. An action context supplies the task/action identity, task deadline and cancellation token to the tool.
5. The file tool rechecks target availability, creates a new entry relative to a held workspace handle, writes and flushes UTF-8 bytes, then compares an independent read of the exact path with the expected bytes. Successful results include a typed read-back record with path, byte count and SHA-256 of the matched bytes. The task associates the result with the action. A tool's claimed success without matching evidence yields Unverified.

Graphical tools use the same schema, validation, risk, execution and evidence contracts. The host registers trusted implementations and retains graphical authorization. Providers use their existing native function adapters. [Graphical control](GRAPHICAL_CONTROL.md)

## Lifecycle and limits

An active task can accept multiple host-submitted turns or native proposals. Completing the task requires that all pending turns and actions have finished. A stopped, expired or completed task cannot dispatch further work. The host can stop an active task during provider communication, human review or execution. Dispose the task after its active calls have returned.

| Action state | Normal successors |
| --- | --- |
| Proposed | AwaitingApproval, Approved, Denied, Failed, Cancelled |
| AwaitingApproval | Approved, Denied, Failed, Cancelled |
| Approved | Running, Cancelled |
| Running | Verified, Failed, Cancelled, Unverified |
| Verified, Failed, Denied, Cancelled, Unverified | Terminal |

The default task budget is ten minutes with up to 32 provider turns and 32 claimed proposals. The same configurable step limit bounds each count. A busy or malicious provider cannot extend the budget with repeated greetings or new invalid actions. A valid call ID stays claimed after rejection, denial, cancellation or verification failure. Application-generated task/action IDs link results to time-stamped, sequenced events. Registered tool name, mode, policy decision and failure class appear when available. The event snapshot omits file payloads, conversation content and credentials.

Execution is cooperative. Stop prevents new admissions and signals running operations. A side effect interrupted after dispatch may already exist, and an uncertain outcome remains Unverified. Provider deadlines, human review deadlines and overall task expiry have separate outcomes. The desktop's bounded loop runs only during a user-started objective.

| Desktop limit | Default |
| --- | --- |
| Provider turns | 8, with the final turn available for reporting |
| Dispatched actions | 8, scheduled sequentially |
| Task duration | 5 minutes |
| Provider request | Active profile timeout, 120 seconds by default |
| Review | 2 minutes per action, subject to remaining task time |
| Context and provider output | 192 KiB per request and 96 KiB per reply, measured in UTF-8 JSON |
| Failed or rejected actions | 2 per task |
| Automatic network or dispatched action retries | 0 |

The limits bound provider usage and effect count. Initial history is limited to recent completed chat pairs. The engine removes whole older pairs if necessary before the first request. Active continuation and correlated results remain intact. When the next full exchange would exceed capacity, the task stops before accepting more side effects. The separate console flow retains its original budget.

## Provider and interaction boundaries

The host selects the provider identity, versioned HTTPS base URL, protocol, exact model, text/native-function capabilities, supported reasoning-setting names, timeout and opaque credential reference. The connection checks these before sending. A text-only profile omits tools and rejects an unsolicited call. Reasoning controls require exact model and route support. The V1.0.0 BYOK host enables fixed official OpenAI, Gemini and Anthropic routes. The adapters support Chat Completions, Responses, native Gemini and native Anthropic Messages. Saved profiles from unsupported providers remain outside runtime selection and credential loading. The supported Gemini models have provider-specific thinking controls. Anthropic Messages exposes an output-token limit.

Session credentials bind to a reference, provider identity, destination, protocol and model. Only the provider module resolves that binding for transport. Each host owns its trusted credential input surface and never puts the secret in a configuration object. Audio contracts are reserved in Core, with no registrations, capture, listening or synthesis.

See [permission behavior](PERMISSIONS.md), the [threat model](THREAT_MODEL.md) and the [project verification record](PROJECT_STATE.md).

Saved profiles, active selection, theme, conversations and final outcome summaries live in a per-user local snapshot. Profile authorization and credential changes remain trusted desktop operations. Each objective can send its own native continuation and tool feedback. Chat, Work and provider-backed Voice turns send bounded recent turns and verified app summaries from the active conversation to the selected profile by default. Settings offers a persistent opt-out. Startup restores preferences with Ask Me and no pending work. [Local storage and provider decision](decisions/0004-local-storage-and-providers.md)

## ChatGPT plan boundary

The account flow uses the system browser, a matching IPv4 loopback callback and OpenAI-issued registration. The WPF host owns account selection, opt-in, renewal, sign-out and the distinct DPAPI vault. Model discovery and eligible stateless streaming go directly to OpenAI's fixed resource. The plan adapter implements the same agent provider contract and submits only fully parsed proposals from a completed stream. It shares the existing budget, dispatcher, approvals, emergency stop and independent verification. API-key presets retain their protocols and configuration. [Account decision](decisions/0006-chatgpt-plan-account.md) · [Provider setup](CHATGPT_PLAN.md)

Task 09A adds a separate Native Codex session from Projects. `KYNOVELT.Tools` owns release identity, suspended Windows launch, the stdio protocol and typed account and catalog calls. `KYNOVELT.Desktop` owns user intent, browser launch, cancellation and presentation. Native threads and tool execution require a verified mediation boundary before `ICodingTaskRunner` can be implemented for production. The Task 06A account adapter still uses its own OAuth and HTTP transport. [Native Codex](NATIVE_CODEX.md) · [Restricted session ADR](decisions/0015-native-codex-restricted-session.md)

## Task 07 filesystem boundary

The WPF host exposes a native folder picker, session grants, local previews and recovery. It registers tools and per-tool scope grants only for the selected root. Core reserves bounded provider feedback and continues to own dispatch, per-action review and verification admission. KYNOVELT.Tools independently inspects Windows object identities and data. A separate recovery journal under the trusted data directory retains originals and verified operation metadata. A local recovery request uses the same dispatcher without involving a provider. [Filesystem decision](decisions/0008-authorized-filesystem.md) · [Tool registry and limits](FILESYSTEM.md)

## Task 08 terminal and application control

`TerminalTool` registers up to eight tools (`terminal.run`, `process.status`, `process.output`, `process.stop`, `application.list`, `application.launch`, `application.focus`, `application.close`) under `terminalScope` and `applicationScope`. When `AllowTerminalExecution` or `AllowApplicationControl` is enabled in the desktop `Terminal` view, `WorkspaceViewModel` combines filesystem and terminal declarations through `CompositeToolRegistry` and issues matching session `ScopeGrant`s without persisting any terminal/application toggle or catalog approval to `LocalStore`.

`ExecutionTask` supports `ToolSchema.AllowRepeatedExecution` (enabled for read-only inspection tools `process.status`, `process.output`, `application.list`, and `application.focus`) and `ExecutionStatus.ExecutionFailed` (`ToolFeedback` reports definite execution failures cleanly without mislabeling them as unverified). `ProcessExecutionService` and `WindowsProcessNative` launch vetted `.exe` targets directly via `CreateProcessW` with `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`, an allowlisted environment block, SHA-256 revalidation between `Validate` and launch, and a session `SafeJobHandle` (`KILL_ON_JOB_CLOSE`, `ACTIVE_PROCESS = 16`). `ProcessSessionRegistry` captures up to 64 KiB per stream, retains `SafeProcessHandle` identity metadata against PID reuse, implements `IEmergencyStop` for coordinated process termination, and populates the eight typed `VerificationEvidence` subtypes (`ProcessExecutionEvidence`, `ProcessStatusEvidence`, `ProcessOutputEvidence`, `ProcessStopEvidence`, `ApplicationListEvidence`, `ApplicationLaunchEvidence`, `ApplicationWindowEvidence`, `ApplicationCloseEvidence`). [Terminal and applications](TERMINAL_AND_APPLICATIONS.md) · [Terminal ADR](decisions/0009-terminal-and-process-control.md) · [Application ADR](decisions/0010-windows-application-control.md)

## Task 09 coding and project workspace

`ProjectTool` adds five coding workspace tools (`project.overview`, `project.search_text`, `project.git_status`, `project.git_diff`, `project.patch`) alongside `FilesystemTool` (16 tools) and `TerminalTool` (8 tools) for a 29-tool desktop surface, emitting five typed `VerificationEvidence` subtypes (`ProjectOverviewEvidence`, `ProjectSearchEvidence`, `ProjectGitStatusEvidence`, `ProjectGitDiffEvidence`, `ProjectPatchEvidence`). `ProjectDetector` and `ProjectIndexer` run deterministically over `AuthorizedWorkspace` + `EntryLease` + `WindowsEntries` without executing project scripts or build hooks. `ProjectContextBuilder` implements `IProjectWorkspaceContext` (`KYNOVELT.Core/ProjectContracts.cs`) to pack user-selected slices within `192 KiB` UTF-8 while placing secret-looking or credential files in `ExcludedFiles`; `project.search_text` and `project.git_diff` are `HighImpact` and require `approvedReadDestination`. `project.patch` commits exclusively through `FilesystemExecution.CommitJournaledFileEdit`, preserving `RecoveryId` in `ToolFeedback.From` for `ProjectChangeTracker` and `filesystem.recover`. `ProjectGitService` reuses `WindowsProcessNative` and `ProcessSessionRegistry` with `-c`-hardened read-only `git.exe` arguments inside the pinned root, while general build/test/shell runners remain disabled in `CommandCatalog` (`BuildTestPolicyStatus` reports `BuildEnabled = false`, `TestEnabled = false` after evaluating Low Integrity, Restricted Tokens, and AppContainer/LPAC). `LocalState.RecentProjects` persists non-secret `SavedProject` metadata only, `GuardedProvider` scrubs credentials in objectives as well as instructions, and `ICodingTaskRunner` defines the provider-independent contract for Task 09A. [Coding workspace](CODING_WORKSPACE.md) · [Detection & indexing ADR](decisions/0011-project-detection-and-indexing.md) · [Context & change review ADR](decisions/0012-project-context-and-change-review.md) · [Git & build containment ADR](decisions/0013-git-and-build-containment.md) · [Task 09A boundary ADR](decisions/0014-task09a-coding-agent-boundary.md)

## Graphical computer control

`KYNOVELT.Tools` owns the six graphical tool declarations, session references, bounded worker and typed evidence. `KYNOVELT.Desktop` owns the trusted picker, process handle and HWND binding, Windows UI Automation adapter, and local display. A dedicated graphical objective snapshots the granted scope into `UserAuthority` and exposes only the graphical registry through the ordinary provider adapters. UIA patterns are verified by independent control-state reads. The shared dispatcher preserves explicit trusted pre-effect rejections and cancellations and treats interrupted in-flight effects as unverified. [Graphical control](GRAPHICAL_CONTROL.md)

## Reviewed visual observations

Task 13A adds a separate Calculator scope with only `ui.calculate`. The desktop holds the packaged process and hosted window identities, and the shared dispatcher evaluates typed arithmetic. Vision can optionally capture a second practice observation after an independently verified first effect. The second request has its own HighImpact approval and fresh semantic references within the same task deadline. Window presentation and Windows session changes revoke graphical scope and cancel active graphical work. [Release boundaries](RELEASE_READINESS.md) · [Task 13A decision](decisions/0020-release-scope-calculator-and-vision.md)

The desktop captures and masks the authorized practice client area, then displays the exact encoded PNG for review. `KYNOVELT.Tools` binds the observation and its UIA snapshot to a host-only HighImpact approval. `KYNOVELT.Core` schedules that review in the existing execution task and carries the single-use image receipt to the existing provider. `KYNOVELT.Providers` serializes it for the configured BYOK protocol. The one returned proposal uses the existing semantic dispatcher, policy and independent UIA verification. The provider receives no screen-capture or image-sharing declaration. Task 11 admits one observation, one request and at most one effect. [Vision guide](VISION_CONTROL.md) · [Observation decision](decisions/0017-reviewed-vision-observations.md)

## Persistent background operation and shortcuts

`KYNOVELT.Storage` adds non-secret `ApplicationSettings` (`Behavior`) to `LocalState`. `KYNOVELT.Desktop` separates background infrastructure behind `ITrayHost`, `IGlobalShortcutHost`, `IStartupRegistration`, and `ISessionLifecycleSource` (`BackgroundServices`), using Win32 `Shell_NotifyIconW` / `RegisterHotKey`, per-user `Mutex` + `PipeOptions.CurrentUserOnly` named-pipe activation (`SingleInstanceCoordinator`), `HKCU\...\Run` opt-in startup (`RegistryStartupRegistration`), and `SystemEvents` session/power/display invalidation (`WindowsSessionMonitor`), while unit tests inject headless null hosts unless explicitly testing Win32 hosts. [Background operation](BACKGROUND_OPERATION.md) · [Lifecycle & tray ADR](decisions/0018-background-lifecycle-and-tray.md) · [Shortcuts, IPC, startup & session ADR](decisions/0019-shortcuts-ipc-startup-and-session.md)
