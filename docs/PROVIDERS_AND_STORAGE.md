# Provider setup and local data

## Providers

| Preset | Generation protocol and URL | Model discovery |
| --- | --- | --- |
| Google Gemini | Native Gemini at `https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent` | GET `/v1beta/models`, filtered to generateContent models |
| OpenAI | Responses at `https://api.openai.com/v1/responses`, with Chat Completions available under Advanced | GET `/v1/models` |
| Anthropic Claude API | Native Messages at `https://api.anthropic.com/v1/messages`, with `x-api-key` and version `2023-06-01` | GET `/v1/models` |
| ChatGPT plan account | Eligible browser-authorized account, stateless streaming Responses at `https://api.openai.com/v1/responses` | Account catalog at `https://api.openai.com/v1/models` (`visibility == "list"`) |

The catalog sends an authenticated request only when you press **Refresh models**. Settings shows its HTTPS destination even while the model field is empty. The BYOK catalog fetches up to five pages where pagination is available. A listed ID does not guarantee model access or tool compatibility. BYOK profiles allow an exact manual ID when a model is missing and use text with optional native functions. The Advanced section offers documented Gemini thinking levels for the supported exact models and an Anthropic output-token limit. Other adapters use their provider defaults.

The ChatGPT plan adapter (`ChatGptOAuth`, `ChatGptPlanClient`, `ChatGptConnection`) surfaces 10 official display states (`Not connected`, `Signing in`, `Plan usage permission required`, `Connected`, `Model available`, `Usage limit reached`, `Temporarily rate limited`, `Session expired`, `Account ineligible`, `Connection failed`), sends `id_token_hint` on returning sign-in, enforces bounded per-call HTTP timeouts, accepts HTTP `200`/`204` revocation responses, performs at most one bounded refresh retry on HTTP `401`, separates HTTP `429` quota exhaustion (`LimitReached`) from temporary rate limits (`RateLimited` with bounded `Retry-After`), and parses SSE internally (case-insensitive `text/event-stream`, single-space trim, `[DONE]` handling, `256 KiB` encrypted-reasoning terminal event cap). Prominent **Continue with ChatGPT**, inline model selection, and **Manage usage** controls appear directly in Chat, with zero automatic credit purchase, API-key fallback, or account switching. [ChatGPT plan integration](CHATGPT_PLAN.md)

Use credentials issued for the intended API. Claude Code sign-in and Codex subscription sign-in are separate from API keys. KYNOVELT sends credentials only to the selected official route and refuses redirects. Catalog refresh uses the selected preset's fixed official catalog route.

[Gemini models](https://aistudio.google.com/api-reference/models) · [Gemini thinking](https://aistudio.google.com/docs/thinking) · [OpenAI models](https://developers.openai.com/api/reference/resources/models/methods/list) · [Anthropic Messages](https://platform.claude.com/docs/en/api/messages/create) · [Anthropic model list](https://platform.claude.com/docs/en/api/models/list)

## Unsupported saved profiles

Saved Agent Router, OpenRouter and custom profiles from development builds remain inactive. KYNOVELT excludes them from both profile pickers and skips their credential records when opening provider sessions. A prior active selection from an unsupported provider is cleared. Users can select a supported profile explicitly. Existing settings and unrelated DPAPI records remain in local storage.

Task 13C.7 recorded an HTTP 401 client rejection from Agent Router. Task 13C.8 removed support for selecting that provider and cleared the temporary testing credential and its binding from the development installation. Both checkpoints are summarized in the [task tracker](TASK_TRACKER.md).

## Native continuation and context

| Protocol | How KYNOVELT sends the next step |
| --- | --- |
| OpenAI Responses | Sends original inputs and ordered output items, including encrypted reasoning items when supplied. Appends `function_call_output` items with the original `call_id`. Requests use `store: false`. |
| OpenAI Chat Completions | Replays the assistant's `tool_calls` and sends one `tool` message per `tool_call_id`. |
| Native Gemini | Replays the original model content and thought signatures. Sends ordered `functionResponse` parts with the original function name and native ID when present. |
| Anthropic Messages | Preserves original assistant blocks and immediately follows with user `tool_result` blocks containing the corresponding `tool_use_id` and `is_error`. |
| ChatGPT plan Responses | Replays native completed output items including the declared function namespace, correlates results with the original call IDs, and uses `stream: true` and `store: false` on each bounded request. |

The current objective and its native exchanges go to the selected provider. **Send recent turns and verified action summaries** is on by default for Chat, Work and provider-backed Voice. It includes up to eight completed turns from the active conversation, subject to the context budget. The local setting persists across sessions and applies to all profiles. Dedicated graphical, Calculator and vision objectives keep their separate context rules. Task records, approval receipts, verifier paths and native state from previous tasks remain local to their original uses. KYNOVELT stops with a provider error if the selected route rejects the continuation.

[OpenAI conversation state](https://developers.openai.com/api/docs/guides/conversation-state) · [OpenAI function calling](https://developers.openai.com/api/docs/guides/function-calling) · [Gemini GenerateContent](https://aistudio.google.com/api-reference/generate-content) · [Gemini thinking](https://aistudio.google.com/docs/thinking) · [Anthropic tool results](https://platform.claude.com/docs/en/agents-and-tools/tool-use/handle-tool-calls)

## Local data

On the first start after upgrading from AURA, KYNOVELT moves the previous local application-data directory if the new directory does not exist. The previous desktop must be closed. The move preserves recovery objects and the protected snapshot. Under the writer lease, KYNOVELT renames the prior snapshot to `workspace.kynovelt`. Existing KYNOVELT data takes precedence. Older protection labels and OpenAI-issued registration IDs remain valid. The startup registration switches to the new executable for a recognized legacy entry with a saved startup opt-in.

KYNOVELT uses `%LOCALAPPDATA%\KYNOVELT\workspace.kynovelt` for the active snapshot, `workspace.pending` for a replacement in progress and `workspace.lock` for the writer lease. The manifest `state.json` (`LocalState`, `Version = 1`) inside the archive contains noncredential profile metadata, the selected profile, the theme, conversation titles and messages, final run summaries, up to 24 validated non-secret `RecentProjects` (`SavedProject` with `Id`, `Name`, `RootPath`, `Kind`, `LastOpenedUtc` and zero permission or writable-grant fields), and `Behavior` (`ApplicationSettings`: `CloseToTray`, `LaunchAtStartup`, `StartHiddenInTray`, `EnableGlobalShortcuts`, `OpenShortcut`, `EmergencyStopShortcut`, `EnableApprovalNotifications`, `TrayHideExplained`, and `ComputerUseEnabled`, defaulting to `false`). Optional credential blobs are separate `credentials/{profile-id}.dpapi` entries. A profile with a session-only key restores its configuration and asks for a key after restart. `GuardedProvider` rejects session credentials appearing in both `instruction` and `request.Objective` before sending a provider request. [Coding workspace](CODING_WORKSPACE.md)

ChatGPT installation identity, registration metadata and explicitly remembered OAuth tokens live in the separate `accounts/chatgpt.dpapi` entry. Startup leaves account models unverified and inactive until user selection. Identity, plan scope and expiry govern fixed OpenAI requests. The vault is protected even for registrations that keep tokens only in memory. [Account storage and disconnection](CHATGPT_PLAN.md)

Filesystem, terminal, application, and graphical/Calculator target scopes (`AuthorizedWorkspace`, `AllowTerminalExecution`, `AllowApplicationControl`, `GraphicalSession`, `CalculatorWindows`, `ScopeGrant`s, and `ApprovalRequest`s) are held strictly in memory and never persisted in `state.json`—even when `ComputerUseEnabled` is persisted as `true`. The workspace sends bounded tool declarations and feedback through the selected adapter, including the ChatGPT plan provider. Approved file text stays in the current continuation, apart from text a provider subsequently quotes in its reply. Local previews and full paths in verification evidence remain local. The per-user recovery directory holds a bounded journal and recoverable file objects. Clearing profiles and conversation data through Settings preserves those objects. [Filesystem tools and storage](FILESYSTEM.md)

KYNOVELT stores transcripts as readable local data under the Windows account. Completed task summaries include action outcomes, timestamps and the available read-back evidence. Optional fields extend the existing manifest format. Native continuation items and reviewed arguments stay in memory for the current task. Local deletion removes records from the active snapshot. Files already produced by approved tools remain on disk. An interrupted operation can lose an unsaved objective or leave an unverified workspace file. Startup restores Ask Me and leaves unfinished work idle.

**Privacy & local data** in Settings provides confirmed actions for removing a key, deleting a profile, deleting the selected conversation, clearing history and clearing stored KYNOVELT data. Removing a key also disconnects that profile for the current session. Use **Edit active profile** to rename a profile, replace a credential or change the model. A new model, protocol or provider requires a newly entered key. To recover from corrupted global storage, use **Clear stored app data** after deciding whether to retain a copy outside KYNOVELT.

## Deferred live walkthrough

From the repository root, start the built desktop in an interactive Windows desktop session with a temporary synthetic workspace and explicitly authorized test credentials/accounts:

```powershell
dotnet run --project src/KYNOVELT.Desktop/KYNOVELT.Desktop.csproj --no-build
```

1. In **Settings**, choose **New profile**, select an authorized provider and enter the API key directly into KYNOVELT. Choose whether to remember it. Refresh models or enter the exact model ID. Enable native functions only for a model verified to accept them. Review the destination and select **Save new profile**.
2. Choose **Test saved profile** to send one short text request, which may incur provider use. The result verifies text access for that exact configuration. It provides no tool execution evidence.
3. Return to the conversation, select the saved profile and send `hi`. In **Ask Me**, request two files with different names and contents. Inspect and approve each exact proposal. Look for a verified path, byte count and SHA-256 on each action card, then check the final summary and provider reply.
4. Restart KYNOVELT to check the theme, history, `ComputerUseEnabled` preference (with zero restored target grants), and active profile. A remembered key should be available with an untested connection state. A session-only profile should ask for a key. Startup should show **Ask Me** and **Idle**.
5. For ChatGPT plan live checks, follow the 12-step walkthrough in [ChatGPT plan deferred live walkthrough](CHATGPT_PLAN.md#deferred-live-walkthrough).

Official endpoints and request formats were verified against documentation. Automated coverage uses synthetic keys, mock transport and isolated Windows storage. Live OpenAI, Anthropic and Gemini API-key verification remains pending. [Task 13C.6](RELEASE_READINESS.md#task-13c6-live-gate) verified live ChatGPT plan text inference on that build.

## Native Codex account and catalog state

Native Codex owns a separate managed ChatGPT session. It uses per-session runtime directories under KYNOVELT's per-user storage root and verified in-memory credentials in the owned process. BYOK keys and Task 06A/13C.2 credentials have no native transport path. Codex connected status, code, usage and catalog selections remain session-only and are cleared on disconnection; native coding turns and tools remain disabled, and there is no billing fallback. [Native Codex](NATIVE_CODEX.md)

## Vision capability and storage

BYOK profiles can store an explicit image-input capability for the exact configured model and route. The capability resets when editing the model, endpoint or protocol. The four adapters serialize inline PNG data only with a single-use receipt tied to that configuration, isolated from unified non-vision Chat tools. A text connection check does not establish image support. An unsupported model or incompatible route terminates the vision task without switching models, providers or billing. ChatGPT plan and Native Codex decline image inputs. KYNOVELT stores completed execution summaries and local evidence. Images, pending reviews and raw visual analysis remain out of the saved workspace and credential vaults. [Provider wire matrix and verification](VISION_CONTROL.md#capability-matrix)
