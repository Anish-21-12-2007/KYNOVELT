# Permission policy

A grant names one registered tool and one exact resource scope. The host creates grants from a trusted user selection. For the console, the resource is the new isolated workspace displayed for review. Grants are immutable for the authority's lifetime. The dispatcher obtains the operation's risk from trusted registration and the actual scope from the tool validator. The first mode is Ask Me.

| Mode | Routine, granted | Sensitive, granted | High impact, granted | Unknown risk or outside grant |
| --- | --- | --- | --- | --- |
| Ask Me | Review | Review | Review | Deny |
| Approve for Me | Permit | Review | Review | Deny |
| Full Access | Permit | Permit | Review | Deny |

Full Access has no widening effect on the set of registered tools, resource grants, Windows rights or execution budgets. High-impact operations always require explicit foreground review in all three modes.

## Approval authority

- The trusted host retains the `UserAuthority` object. It supplies the narrower `IActionPolicy` to the task. Provider transports, model messages and tool results have no reference to the authority. A new authority created elsewhere cannot approve a challenge from this session.
- A review identifies the task, action, tool, deterministic risk, scope, exact target and payload. The challenge includes its policy decision, mode and expiry. The trusted review UI displays actual details before accepting input.
- Only trusted interaction code can issue a receipt for a pending, unexpired review. Receipt and challenge are independent identifiers. The task must present the matching receipt and exact action to consume it. Denied, forged, stale, changed and already-consumed requests fail closed. Cancellation and completed reviews clean up pending challenges.
- The same single-use consumption step applies to automatic permits. A trusted mode change invalidates all outstanding decisions. Consumption admits an action under the mode active at that instant. Emergency stop signals work that has already entered execution.
- The console uses Ask Me only. The WPF mode menu exposes all three policies. Choosing Full Access opens a local confirmation defaulting to No. Each new conversation restores Ask Me. During active work the mode is locked. No tool or prompt can select them. Mode changes do not elevate the process or alter operating system security.

A denial or expired review creates no target file. A failed write or interrupted verification after creation can leave a file in the workspace. The application must report that outcome for inspection.

Multi-step tasks evaluate each proposal independently, including multiple calls from the same provider response. Each approval binds to one validated action. A user denial, policy denial or expired review ends the objective before another proposal can run. Earlier verified outcomes remain inspectable. Emergency stop cancels the active provider request, pending review and cooperative tool I/O, and requires a new conversation to reopen desktop admission.

## Unified non-vision tool composition

Task 13C.2 composes all compatible non-vision scopes into one `CompositeToolRegistry` and one `UserAuthority` grant table for ordinary `IAgentProvider` (`multiStep`) Chat objectives:

- **Additive authorized scopes**: When `ActiveWorkspace` (`scope`) is open, `FilesystemTool` and `ProjectTool` (plus host-only `ProjectContextReview` if `IncludeProjectContext` is opted in) are registered. When `AllowTerminalExecution || AllowApplicationControl` is enabled, `TerminalTool` is added (with isolated `FileCreate` only when `scope == null`). When `ComputerUseEnabled && ForegroundGraphics` is true, an authorized `CalculatorWindows` (`CalculatorTool`) and/or `GraphicalSession` (`GraphicalTool`) is added automatically without requiring separate manual objective-start flags. If no workspace, terminal/app, or graphical scope is authorized, the objective falls back to an isolated `FileCreate` workspace.
- **Registry collision and mutual-exclusion checks**: `CompositeToolRegistry` verifies uniqueness of both `ToolSchema.Name` and `ToolSchema.WireName` across all child registries, and `FileCreate` (`file.create`) is never combined with `FilesystemTool` (`file.create`). All 36 native tools and 2 host-only review tools (`project.authorize_context`, `vision.authorize_image`) have distinct names and wire names.
- **Strict Vision isolation**: When a Vision objective (`visionIntent` with `graphicalSession != null`) starts, KYNOVELT registers `VisionGroundedTool` plus the host-only `vision.authorize_image` review step only, excluding filesystem, project, terminal, application, and Calculator declarations.
- **Zero idle inference or capture**: Enabling scopes or hiding to tray never starts inference, polling, or screenshot capture while idle.

## Filesystem grants and risk

The WPF picker grants one selected root per objective. A read-only grant removes write declarations and provides no write scope. Routine actions include create-new, metadata and bounded enumeration. Sensitive actions include edit, copy, move and rename. If the user enables file-page sharing, Full Access permits bounded, scrubbed reads to the selected provider. Ask Me and Approve for Me review each transfer. Recoverable removal and restoration require explicit approval in every mode. Recovery checks the currently trusted workspace identity and current object state. Restart restores no filesystem grants. [Tool-by-tool policy](FILESYSTEM.md)

## Terminal and application grants

Task 13B requires a HighImpact review when a terminal run will share bounded stdout or stderr. The preview shows the exact command and HTTPS provider destination. A local-only run retains its Sensitive policy and separate `process.output` still requires HighImpact approval. Denying the inline review prevents the command from launching. [Audit findings](SECURITY_AUDIT.md#findings-and-disposition)

Enabling terminal execution (`AllowTerminalExecution`) or application control (`AllowApplicationControl`) in the trusted `Terminal` view adds session-only grants for `terminalScope` (the active workspace or isolated session root) and `applicationScope` (`applications://approved`). None of these toggles, catalog approvals, or tracked process handles persist across restarts, and all session toggles lock during active execution.

In a general Computer Use task, `desktop.switch_window` can request foreground focus for an eligible window by name or task reference. `desktop.close_window` and `desktop.close_app` require HighImpact approval of the exact windows, send a normal Windows close request and independently check window destruction. An app's save or confirmation dialog still needs the user's decision.

- **Risk levels**: `process.status` and `application.list` are `Routine`. A local-only `terminal.run`, `application.launch`, `application.focus`, and `application.close` are `Sensitive`. A `terminal.run` that shares output, `process.output`, and `process.stop` are `HighImpact` and always require explicit approval, including in `FullAccess`.
- **Dual application approval**: `application.launch` requires both an `applicationScope` grant and `ApprovedByUser = true` in `ApplicationCatalog` (default `false` on discovery, with `AllowArguments = false` by default). Models cannot modify the catalog or approve entries.
- **Immutable identity & emergency stop**: `TerminalTool.Validate` binds the pinned `.exe` SHA-256 into `ActionDetails`; execution re-pins and fails closed if the binary changed after review. Calling emergency stop invokes `ExecutionTask.Stop()` and `ProcessSessionRegistry.EmergencyStop()`, terminating the session Job Object and latching further process launches closed until a new thread/reset. [Terminal and applications](TERMINAL_AND_APPLICATIONS.md) · [Terminal ADR](decisions/0009-terminal-and-process-control.md) · [Application ADR](decisions/0010-windows-application-control.md)

## Coding and project workspace grants

The [local Editor and typed CLI](EDITOR_AND_TYPED_CLI.md) derive authorization from an already-picked, session-only workspace. A save is HighImpact in every mode, with an immutable diff, before/after digests and revalidation at the journal boundary. The typed CLI registers only its selected read/static diagnostic and cancels through the same objective. Local CLI search and Git diff retain HighImpact review; an unattended command cannot choose its own grant or network destination.

Opening a project uses the same session-only `AuthorizedWorkspace` grant (`Open read-only` or `Open read/write`), bringing the full desktop tool surface to 29 workspace/terminal/project tools (16 filesystem + 8 terminal/application + 5 `ProjectTool` actions). `LocalState.RecentProjects` persists non-secret `SavedProject` metadata only; startup grants no project access, and reopening a recent project always requires a fresh user selection of read-only or read/write access.

- `project.overview` and `project.git_status` are Routine. The Sensitive `project.patch` requires a writable grant and uses the journaled edit path. When file-page sharing is enabled, Full Access permits bounded `project.search_text` and `project.git_diff` results to the selected provider. Ask Me and Approve for Me review each read.
- **Local-only browsing and explicit context opt-in**: Tree browsing, local filename/text search, line-numbered preview, and diff inspection run locally without provider requests. Sending selected code slices (`ProjectContextBuilder` / `IProjectWorkspaceContext`) in a Chat objective is disabled by default (`IncludeProjectContext = false`), resets on project, profile, or thread switches, and discloses selected file count, UTF-8 byte usage against `192 KiB`, and the active HTTPS destination before submission.
- **Disabled build/test runners**: `dotnet-build`, `dotnet-run`, `dotnet-test`, `npm`, `python`, `node`, and shell entries stay `Enabled = false` in `CommandCatalog`, so Full Access never enables arbitrary build/test execution. [Coding workspace](CODING_WORKSPACE.md) · [Context & change review ADR](decisions/0012-project-context-and-change-review.md) · [Git & build containment ADR](decisions/0013-git-and-build-containment.md)

## Native Codex

The Native Codex panel provides explicit user controls for an isolated account and catalog session. It receives no KYNOVELT execution grants or approval receipts. Codex approval requests do not cover every action its sandbox already permits. Therefore Ask Me, Approve for Me and Full Access all leave native turns and tools disabled. Unexpected server requests receive a rejection. A synthetic native patch follows KYNOVELT's existing workspace and policy path only in offline demonstration tests. [Native Codex permission analysis](NATIVE_CODEX.md)

## Graphical grants and persistent Computer Use preference

Practice and Calculator objectives retain their explicit scope-bound `ui.*` grants (`ui://<guid>` for practice controls or `ui://calculator/<guid>` for Calculator) and immutable receipts. `ui.tree` is `Routine`. The five practice mutations and `ui.calculate` are `Sensitive`. [Graphical control](GRAPHICAL_CONTROL.md)

The WPF desktop host offers task-scoped general application tools in Chat and Work. `desktop.list_windows` discloses app names and temporary aliases. Launch and focus revalidate an eligible window against its verified process or package identity. A task may follow a new eligible window of the same pinned process. Other windows require fresh discovery and focus.

Full Access permits routine observation and input on eligible windows. Coordinate clicks use the current UI Automation control to identify high-impact actions and recheck it before input. Protected system windows, credentials, and secure desktops retain their existing blocks. On a vision-capable route, Full Access permits each eligible masked window screenshot through the same single-use task, window, image, and provider binding. The automatic path rejects credential surfaces and other recognized protected windows before transfer. Ask Me and Approve for Me show the exact masked image for review. Explicit practice-window vision objectives keep their per-image review in all modes. [Terminal and applications](TERMINAL_AND_APPLICATIONS.md)

The Computer Use capsule and Voice Mode can keep general desktop tasks available while the main window is minimized. The user opens those companion controls explicitly. The capsule's Read Only mode offers only observation tools to commands from the capsule or its voice companion. Routine reviews can use the visible capsule. Reviews that require exact foreground preview, including approved image transfers, open in the main workspace. Hiding to the tray or restricting the Windows session clears companion authority and stops capture.

- **Persistent preference and temporary targets**. The WPF host stores the explicit Computer Use preference in `LocalState.Behavior`. Target bindings, approvals, and active tasks expire in memory. Turning Computer Use off immediately revokes desktop, practice, and Calculator access.
- **Mixed-task revocation fail-closed**: If graphical or Calculator access is revoked mid-task (via minimize, hide to tray, lock, sleep, display change, or explicit revocation) before interaction (`attempted == 0`), `GraphicalTool.ExecuteAsync` and `CalculatorTool.Validate` / `CalculatorTool.ExecuteAsync` (`CalculatorWindows.IsDisposed`) fail closed with `ExecutionStatus.Rejected` and `FailureKind.ScopeOrPermission`. Dedicated graphical/vision runs (`dedicatedGraphicalWork`) stop immediately, whereas mixed-scope objectives with remaining non-graphical scopes can continue their non-graphical steps cleanly within budget.

## Image-sharing permission

Full Access can automatically share masked monitor and window captures with the selected model during a general Computer Use task. The trusted mode confirmation discloses screenshot sharing. Protected surfaces stay masked and the transfer remains bound to the exact image, provider and request.

Project context selection prepares a snapshot for the next objective. A host-only HighImpact review shows the exact bounded context, objective, destination, profile and model. An approval allows only that immutable snapshot for the active objective. The model receives no context-approval tool. Image review remains a separate HighImpact decision. [Audit findings](SECURITY_AUDIT.md#findings-and-disposition)

The optional second practice observation gets a separate immutable HighImpact review after a verified effect. Calculator has its own explicit grant and single Sensitive `ui.calculate` declaration. The action binds the proposed arithmetic and current window/control state. Graphical authorization is revoked on hide, minimize, lock, sleep and display changes. [Task 13A boundary](RELEASE_READINESS.md)

A vision objective adds one host-only `vision.authorize_image` HighImpact decision. All three modes require a separate explicit approval of the actual final PNG and its exact destination and request. The receipt binds the task, authorized scope, observed window and controls, image digest, profile, provider, model, endpoint and request data. It does not authorize a subsequent capture. The model cannot request sharing directly. Stale state, cancellation, revocation or receipt reuse stops the request. If a provider proposes a grounded state change, its Sensitive action is evaluated independently. [Vision guide](VISION_CONTROL.md)

## Background operation and session boundaries

Closing the desktop window hides to the system tray only when `CloseToTray` is explicitly enabled (after first-time user confirmation) and the notification area host is available; otherwise closing exits cleanly. Only an already-authorized non-graphical objective continues running while hidden in the tray; pausing availability blocks new objectives without altering prior permissions. Pending `Sensitive` and `HighImpact` approvals never auto-approve while hidden: tray notifications display generic non-sensitive alerts (`Waiting for approval` / action required) and always require the user to restore the foreground window and review/decide in trusted WPF controls (`ForegroundGraphics`). `SystemEvents` session lock, power sleep/resume, display change, and session ending invalidate active UI Automation practice-window and Calculator grants and cancel unapproved visual/graphical reviews, requiring explicit foreground re-authorization. [Background operation](BACKGROUND_OPERATION.md) · [Lifecycle & tray ADR](decisions/0018-background-lifecycle-and-tray.md)
