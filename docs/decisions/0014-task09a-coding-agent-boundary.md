# 0014. Define provider-independent coding workspace contracts for Task 09A

Accepted for Task 09. Task 09A implements a restricted account and catalog session under [ADR 0015](0015-native-codex-restricted-session.md). The production coding runner remains deferred.

## Context

Task 09 delivers bounded local project detection, indexing, context building, safe Git inspection, deterministic diffing, and journaled patching within AURA's existing `ExecutionTask` dispatcher and provider boundary. Task 09A is planned to evaluate integrating an external coding runner such as `codex app-server` (introduced in ADR `0007`). Introducing provider-specific Codex types or launching an app-server child process in Task 09 would couple AURA's core workspace abstractions to an unverified external protocol and bypass AURA's permission mediation guarantees.

## Decision

1. **Provider-independent Task 09A contracts in `KYNOVELT.Core`**
   `src/KYNOVELT.Core/ProjectContracts.cs` defines the shared boundary between AURA's project workspace services and any future coding-task runner:
   - `BuildTestPolicyStatus(bool BuildEnabled, bool TestEnabled, string Summary)`: Reports exact build/test policy availability alongside outcomes.
   - `ProjectContextItem` and `ProjectContextSnapshot`: Immutable bounded context slices (`WorkspaceRoot`, `WorkspaceIdentity`, `Writable`, `DetectedKind`, `Frameworks`, `Items`, `ExcludedFiles`, `TotalBytes`, `ApprovedDestination`).
   - `IProjectWorkspaceContext`: Exposes `WorkspaceRoot`, `WorkspaceIdentity`, `Writable`, `DetectedKind`, and `BuildBoundedContextAsync(selections, maxBytes, approvedDestination, cancellation)` without any provider SDK or process types. `ProjectContextBuilder` (`KYNOVELT.Tools`) implements this interface in Task 09.
   - `CodingTaskRequest(Objective, Context, History, RequestTimeout, Limits)` and `CodingTaskOutcome(Outcome, BuildTestStatus, RunnerId)`: Encapsulate multi-turn coding task inputs and outcomes using AURA's existing `AgentOutcome` and `AgentLimits`.
   - `ICodingTaskRunner`: Exposes `RunnerId`, `RunObjectiveAsync(request, tools, policy, approval, cancellation, progress)`, and `InterruptAsync(cancellation)` so any runner operates strictly against `IToolRegistry`, `IActionPolicy`, and `IApprovalChannel`.

2. **No `codex app-server` process or dependency in Task 09**
   Task 09 registers no Codex CLI binary, starts no `codex app-server` child process, and adds no JSON-RPC wire types to `KYNOVELT.Core`, `KYNOVELT.Providers`, or `KYNOVELT.Tools`.

3. **Unresolved requirements before enabling Task 09A**
   Consistent with ADR `0007`, a Task 09A `ICodingTaskRunner` implementation cannot enable native side effects or observational workspace reads until all of the following are verified on Windows:
   - **Non-bypassable AURA permission mediation**: External runners such as `codex app-server` enforce their own internal sandbox/approval rules and can execute already-allowed actions without emitting a server approval request. Task 09A must guarantee that `AskMe`, `ApproveForMe`, and `FullAccess` (including mandatory `HighImpact` review) are enforced deterministically by AURA before any read, write, Git, or process action runs.
   - **Exact immutable approval binding**: Proposals must translate into immutable `ActionDetails` with single-use receipt consumption, expiry, and replay protection; child approval payloads remain untrusted.
   - **Token and environment isolation**: Any short-lived ChatGPT/OpenAI child credential must stay isolated from descendant tool subprocesses, command lines, Git, config files, and diagnostics, with AURA retaining OAuth refresh ownership.
   - **Cancellation, containment, and independent verification**: `InterruptAsync` must issue `turn/interrupt` and enforce bounded process-tree cleanup, mark interrupted unknown effects as `Uncertain`, and route every workspace mutation through AURA's independent `VerificationEvidence` and `RecoveryJournal`.

## Consequences

- Task 09's `ProjectContextBuilder` and Desktop project workspace already satisfy `IProjectWorkspaceContext`, avoiding rework when Task 09A is evaluated.
- AURA's single-dispatcher authority (`UserAuthority` -> `IActionPolicy` -> `IApprovalChannel` -> `ITool` -> `VerificationEvidence`) remains unbroken throughout Task 09.

[Codex app-server roadmap](0007-codex-app-server-roadmap.md) · [Coding workspace reference](../CODING_WORKSPACE.md) · [Permission policy](../PERMISSIONS.md)
