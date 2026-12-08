# KYNOVELT v2.0.0

**Windows x64 prerelease · 8 December 2026**  
**Release asset:** `KYNOVELT-v2.0.0-win-x64.zip`

This prerelease brings Chat, the floating Work bar, a project editor, a local browser preview and optional voice into one Windows desktop workspace. A reply is not evidence that a task succeeded. The Work inspector distinguishes a proposal from an approved action and shows which results the app verified, which failed and which remain unverified.

## Install

Download the named asset, not the source archive. Extract the **entire ZIP** to a new folder and open `Start-KYNOVELT.bat` or `KYNOVELT.Desktop.exe` as a standard Windows user. This is a self-contained .NET 10 `win-x64` application, not an installer. Keep the executable, runtime, WebHud assets and notices together.

- **Embedded panes:** Install the Microsoft Edge WebView2 Runtime (Evergreen) if missing. For browser automation, install the Microsoft Edge desktop browser as well; it is distinct from the embedded runtime.
- **Optional voice:** Windows SAPI dictation needs a compatible recognition language and permitted microphone. SAPI playback needs an enabled voice and an output device. The voice panel offers a separate, user-initiated download of sherpa-onnx weights for SenseVoice recognition, Kokoro synthesis and Silero voice-activity detection. These are not in the ZIP and are not needed for text use.

## Workflows

The native workspace preview serves supported files at a randomized loopback URL for the session and checks the exact `Host` header. Links must be relative and stay inside the preview. It blocks remote subresources and withholds known secrets and unsupported formats. This is a preview boundary, not an OS sandbox.

| Workflow | What this prerelease offers |
| --- | --- |
| Local files and projects | Choose a read-only or writable workspace. Search, create, edit, copy, move or rename files; review recoverable removal and restoration. Create, inspect and extract bounded ZIPs. Inspect Git changes, check supported source syntax and static website references, and preview saved pages. `/starter web Demo` needs a writable workspace but no provider. |
| Windows and local Edge pages | Launch or focus an explicitly approved app. Enroll an eligible window separately for observation and permitted input, including Standard Calculator arithmetic. Browser Work can serve a granted workspace preview, inspect a local page and act on observed controls. It does not inherit your personal browser session. |
| Voice and conversation | The main chat, Work bar and voice panel can show the same streaming reply. Dictate locally into a draft or request local playback. **Continuous conversation** is opt-in for the current conversation and provider: finalized transcript text becomes a chat turn, not a tool authorization. |
| Scheduling | One foreground Work objective can be active. A due recurring reminder waits in **Agents**; missed intervals coalesce into one pickup. **Review for Work…** stages the goal in an empty composer after confirmation. It neither contacts the model nor runs tools. Choose **Run task** separately or dismiss the occurrence. |

## Permissions and data

The filesystem grant covers **one chosen physical folder on a fixed local NTFS drive per task**. It does not grant the whole PC or follow links and junctions outside the boundary. A remembered project is not a remembered grant. Start with **Ask Me**. Changing permission mode never grants a new target or waives mandatory reviews.

**PowerShell is manual, not sandboxed.** The workbench shows a starting directory and asks before opening an interactive shell. Commands you type run with your Windows user rights, including access beyond that directory. Its Job Object controls process lifetime only. Model tools may propose fixed catalog diagnostics; there is no automatic general shell, build, test, package or arbitrary project-script runner. A verified file edit is not a verified build.

**Choose the network route explicitly.** An eligible personal ChatGPT account uses **Continue with ChatGPT** in the official browser flow (`https://auth.openai.com`); plan inference goes to `https://api.openai.com/v1/responses`. A BYOK profile uses your separate OpenAI, Anthropic Claude or Google Gemini API key and billing. Check the HTTPS destination shown in the app before model discovery or inference. There is no automatic account switch, credit purchase or paid API fallback. Remembering credentials is optional and uses Windows current-user DPAPI.

History and completed evidence are stored per Windows user. Sending recent chat history is opt-in; sending local file text, terminal output or window images requires review. **Emergency Stop** cancels active work and pending approvals and blocks new requests until a new conversation. It does not undo a file change or recall a provider request. Restart does not resume unfinished work or restore grants and approvals.

## Acceptance status

| Evidence | What it establishes |
| --- | --- |
| **Preview and repair checks** | Focused source checks and an independently checked repair fixture exercised the production path. This is fixture evidence, not a live authenticated task or verification of the release ZIP. |
| **Earlier attended account run — 7 December 2026** | A previous build signed in with a personal ChatGPT account, received a model reply, asked for clarification and created a reviewed file with independent read-back. The overall objective was **partially completed**: file content was verified, but preservation of pre-existing files was not established by that run. |
| **Local and fixture evidence — earlier checkpoints** | Recorded Windows checks exercised Calculator, PowerShell output and local page rendering. A local integration run used a credential-free provider fixture to show streamed text across the three views. An offline speech queue exercised sentence playback logic, not a physical microphone or speakers. BYOK transport fixtures are not authenticated provider runs. |
| **Pending on v2.0.0** | Fresh authenticated ChatGPT Work and reviewed image transfer; live BYOK requests across the three providers; microphone, speaker and acoustic interruption on real hardware; physical mixed-DPI and attended cross-application input; and clean-machine installation and launch of this release ZIP. Prior results do not certify the release binary or guarantee model entitlement. |

[Installation and first local task](../README.md#install-and-launch) · [Release verification, including failed and skipped cases](V2_VERIFICATION.md) · [Filesystem and recovery](FILESYSTEM.md) · [Third-party notices](THIRD_PARTY.md)
