# 0005. Use one execution task for bounded multi-step objectives

Accepted for Task 06.

The desktop runs one host-owned ExecutionTask per objective. Core sends a contextual request through IAgentProvider, validates batch limits and correlation, and schedules each proposal through the existing dispatcher. RegisteredTools exposes the declarations selected by the host. Tool implementations own validation, risk and independent verification. The host retains the authorization scope and UserAuthority, and Security consumes a fresh decision or immutable approval receipt for every admitted action. For file.create the desktop only grants the isolated task workspace.

Continue after verified actions and bounded definite errors. Feedback uses status, a failure category, a fixed summary, independent-verification state and a byte count where applicable. The dispatcher keeps full local evidence for the user. A denial, expiry, replay, cancellation, uncertain side effect or task limit stops scheduling. No provider retry is automatic. A batch requires valid correlation, room for all results and a remaining provider turn before it can start. A stop during a batch can leave verified earlier effects, and the rest of the batch is abandoned locally.

Each adapter formats results using its native protocol. Responses replays ordered output items in a stateless request with store disabled. Chat Completions replays assistant tool calls and correlated tool messages. Gemini replays model parts unchanged and emits ordered functionResponse parts, echoing only native IDs that were present. Anthropic replays original assistant content blocks and an immediate user message containing tool_result blocks. Provider-private metadata stays in memory with that task and is excluded from UI and storage.

Context defaults to the current objective, registered schema and current task continuation. An off-by-default checkbox permits recent completed ordinary chat pairs from the same conversation for the selected provider configuration. The first request can remove whole older pairs to satisfy its byte budget. After that request, the context prefix and complete tool/result pairs stay intact. AURA stops if they no longer fit.

Desktop outcomes include individual action cards with status, timestamps and local verification evidence. Local storage uses additive optional fields in its version 1 manifest so existing profiles, transcripts and summaries remain readable. Task and approval state, private provider metadata and reviewed payloads stay in memory. Startup restores Ask Me, with context sharing off and no active task. The console continues to offer the original single-turn flow.

[Provider formats and context](../PROVIDERS_AND_STORAGE.md) · [Permission enforcement](../PERMISSIONS.md) · [Verification results](../PROJECT_STATE.md)
