# 0001. One reviewed file creation per console session

**Accepted for Task 02 on 2026-11-29.**

## Provider boundary

Use .NET HTTP and JSON libraries behind `IAiProvider`. A single non-streaming Chat Completions request contains the model, two messages and one function schema. Omit optional vendor-specific controls. The wire name `file_create` maps to AURA's `file.create` because OpenAI restricts function names to letters, digits, underscores and hyphens. A text reply or a batch cannot dispatch a tool. [Chat Completions API](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create)

Show the final HTTPS destination before key entry. Disable redirects and cookies. Use ordinary TLS validation. Input the key at a masked console prompt and hold it in process memory for one run. Present static diagnostic messages and numeric HTTP status codes. Keep response bodies, reason phrases and HTTP headers out of diagnostics.

## Authorization and state

The execution engine claims the provider's tool-call ID once per session, resolves the registered tool, validates the input and passes an immutable proposal to an injected permission policy. The console composition root selects Ask Me. Only the local approval component reads a decision. The same proposal goes to execution. Policy implementations and the approval UI can change independently of the engine. Applications embedding the engine and their injected components are trusted code.

## Filesystem boundary and evidence

Create a random directory in the user's local temporary directory. Inspect and hold directory handles from the drive root through the workspace. Refuse reparse points in that chain. Restrict the tool to one short ASCII leaf name. Create relative to the held workspace handle using Windows `NtCreateFile`, `FILE_CREATE` and reparse restrictions. This ties the write to the directory object and gives existing entries atomic collision protection. Windows interop is confined to `Workspace.cs`. [Microsoft NtCreateFile reference](https://learn.microsoft.com/en-us/windows/win32/api/winternl/nf-winternl-ntcreatefile)

Flush the write and retain its handle with sharing limited to readers. Open the displayed path independently and compare the length and every UTF-8 byte. A failed or interrupted check after creation leaves evidence in the workspace and returns an unverified outcome. The verified status describes the contents at the time of read-back. Retain the temporary directory for local inspection. Automated fixtures clean up only their own entries.

## Consequences

The prototype intentionally handles a single instruction, proposal and file per process. Duplicate protection is process-local. Provider compatibility depends on support for native function tools. Permission-mode switching, persistent operation, multi-action planning and voice remain future work.

## Task 02C amendment

Choose the wire protocol before reading a credential. Each adapter translates its provider's response into either conversational text or one structured tool request. Text is quoted at the console and has no path to the registry. AURA creates a workspace only when the registry resolves the file tool. A native proposal enters the existing schema validation, duplicate check, Ask Me decision, exclusive creation and read-back lifecycle.

| Protocol | Request | Accepted action |
| --- | --- | --- |
| Chat Completions | Bearer credential, messages and a nested function definition | One assistant tool call with ID and JSON-string arguments |
| OpenAI Responses | Bearer credential, input, top-level instructions, flat function definition and `store: false` | A completed response with one function-call item, using its call ID and JSON-string arguments |
| Gemini generateContent | API key header, model in the URL, user content parts, system instruction and function declarations | A completed candidate with one functionCall containing an arguments object |

Use the Gemini call ID when present, otherwise the response ID. If both are absent the adapter assigns a local SHA-256 identifier derived from the received call JSON. It detects replays of that exact payload in the same engine instance. Intermediate reasoning is excluded from displayed text. Multiple tool calls, incomplete results and unknown tool types cannot dispatch actions. [OpenAI function calling](https://developers.openai.com/api/docs/guides/function-calling) · [Google function calling](https://ai.google.dev/gemini-api/docs/function-calling)

The optional connection test omits tools and checks for a text reply through the selected protocol. It does not instantiate an execution engine. Every session uses the selected route without redirects, automatic retries, cross-provider fallback or client impersonation. Error codes and recognized provider error fields select fixed local diagnostic sentences. Response bodies, authorization headers and reason phrases stay out of diagnostics.

The network budget is configurable from 1 to 120 seconds and defaults to 120. Once AURA previews a validated proposal, the application grants a separate two-minute review window. A user cancellation, provider timeout and approval timeout are distinct outcomes.

The Agent Router preset follows its hosted Codex guide for the Responses route. An older published guide uses Chat Completions. The public catalog lists `gpt-6.2-sol` with endpoint type `openai`. The available documentation establishes neither a route-specific tool-call guarantee for that model nor an AURA client entitlement. Require an exact account-supported model and use the protocol authorized for the user's client. [Current hosted guide](https://agentrouter.org/docs/codex.html) · [Earlier guide](https://github.com/agentrouter-org/docs/blob/main/codex.md) · [Provider catalog](https://agentrouter.org/api/pricing)
