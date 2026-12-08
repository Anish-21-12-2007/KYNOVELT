# KYNOVELT v2.0.0

KYNOVELT is a Windows desktop app for AI chat and work with local files, projects, apps and browser previews. Use **Chat** to ask a question. Use **Work** to give the app a task and choose what it may access. The model proposes actions; the Windows app checks permissions, performs each admitted action and reports what it could independently verify.

**Windows x64 prerelease · 8 December 2026** | [Release notes and acceptance status](docs/RELEASE_NOTES_v2.0.0.md)

### The three interfaces

![Main workspace, showing an empty Memory and Skills page](docs/media/main-workspace-fixture.png)

![Floating Work bar with its permission mode and emergency stop](docs/media/work-bar-fixture.png)

![Voice HUD showing a synthetic transcript and local controls](docs/media/voice-hud-fixture.png)

These are rendered Windows controls with isolated fixture data. No account, microphone recording or live model response appears in the images.

## Install and launch

1. In this repository’s **Releases**, select **KYNOVELT v2.0.0** and download `KYNOVELT-v2.0.0-win-x64.zip` under **Assets**, not the source-code ZIP.
2. On an interactive x64 Windows desktop, use **Extract All** into a new folder you control. Keep the files and subfolders together. The ZIP includes the .NET 10 desktop runtime; no separate .NET runtime or SDK is needed.
3. Open `Start-KYNOVELT.bat` or run `KYNOVELT.Desktop.exe` directly from the extracted folder as your normal Windows user. No administrator launch is required. If Windows or your organization blocks execution, leave those protections in place.

| Feature | What you need |
| --- | --- |
| Embedded workbench and saved-page preview | Microsoft Edge **WebView2 Runtime** (Evergreen). The ZIP includes the loader, not the runtime. If an embedded pane cannot open, check that the runtime is installed. |
| Browser Work | The **Microsoft Edge** desktop browser, separately from WebView2. Work uses a managed browser for a granted local development site or workspace preview, not your signed-in browsing session. |
| Voice (optional) | For dictation, a microphone with Windows microphone access and an installed **SAPI** speech recognizer for your language. For playback, speakers or headphones and an enabled SAPI voice. As an alternative to SAPI, **Download Offline Voice Models** fetches SenseVoice, Kokoro and Silero from the sherpa-onnx project on GitHub. Weights are not bundled; text needs none of these. |

## Try a local task without an account

Choose an empty folder on a fixed local NTFS drive, grant it **read/write**, and open **Work**. Leave permissions at **Ask Me**, enter `/starter web Demo` and choose **Run task**. Review the proposed folder, files and archive. Work creates the starter source and `Demo.zip` and inspects the ZIP. Compare the files in the folder with the results in the inspector. This command does not contact a model, build the project or run the generated code.

## What you can do

The native workspace preview uses a randomized, per-session loopback URL and accepts only the exact `Host` header for that address. Use relative links that stay inside the preview. Remote subresources are blocked; files containing known secrets and unsupported file formats are withheld. This protects the preview route; it is not a Windows sandbox.

| Area | Supported actions and limits |
| --- | --- |
| Files and ZIPs | List and search the selected folder; create, copy, move and rename entries; review edits, recoverable removal and restoration. Create, inspect or extract bounded ZIPs. Creating a new item does not replace an existing one. |
| Projects | Review a project tree or Git status/diff, edit files, check saved C#, JSON or MSBuild XML syntax, and check local links in a static website. The native editor saves changes; a preview or syntax check is not a successful build. |
| Windows and browser | Approve an installed app before launching or focusing it. Separately enroll an eligible window and choose what Work may observe or do there. Examples include Standard Calculator arithmetic and reviewed pointer or keyboard actions. In a granted local Edge preview, Work can navigate, inspect and interact with the page. This does not grant whole-desktop or unrestricted web access. |
| Terminal | Model tools can request fixed catalog commands such as installed-tool version checks. **Workbench → Open PowerShell** instead opens a shell for **you** to type in after confirming its starting directory. It runs with your Windows permissions: the folder is **not a sandbox**. A Windows Job Object manages process lifetime, not file, network or credential access. Work cannot use this shell for automatic builds, tests, scripts or packaging. |

**One foreground Work task at a time.** The main window and floating Work bar share the task; the bar is not a second worker. You can answer a clarification, inspect progress, revise, pause or cancel. A recurring schedule is a reminder, not an unattended agent. In **Agents**, choose **Review for Work…** or dismiss the occurrence. Confirming pickup only fills an empty foreground composer; review the draft and choose **Run task** separately.

## Connect a model

A provider is optional for local commands. For AI chat or natural-language Work, select a provider and model in Chat or Settings. **Check the displayed HTTPS destination before refreshing a catalog, testing a model or sending anything.** Work needs a model with local tool calls enabled. A listing in a catalog does not guarantee access.

- **Personal ChatGPT account:** Choose **Continue with ChatGPT** and complete OpenAI’s authorization in your browser at `https://auth.openai.com`. With plan usage authorized, catalog requests go to `https://api.openai.com/v1/models` and inference goes to `https://api.openai.com/v1/responses`. Eligible requests use your plan allowance or applicable credits. A limit or eligibility failure stops the request; KYNOVELT does not buy credits, switch accounts or fall back to API billing.
- **Bring your own API key (BYOK):** Choose OpenAI (`https://api.openai.com`), Anthropic Claude (`https://api.anthropic.com`) or Google Gemini (`https://generativelanguage.googleapis.com`). Enter the key in the masked Settings field, never in chat. This is a separate API profile with the provider’s own billing and limits, not your ChatGPT plan. Credentials are session-only unless you choose to remember them; remembered keys and account tokens are kept separately and protected by Windows DPAPI for the current user.

## Privacy and Stop

- **Scope:** Grant one physical folder per task, read-only unless writes are needed. Filesystem tools reject paths outside it and links or junctions that could redirect access. Reopening a recent project is not a grant. **Approve for Me** can admit routine actions; **Full Access** still respects the chosen scope, Windows permissions and mandatory reviews.
- **Sharing:** Conversation history and completed task summaries are stored under `%LOCALAPPDATA%\KYNOVELT`. Sending prior conversation context is opt-in for the selected profile. Sharing a local file page, terminal output or window image with a provider requires review. Use **Settings → Privacy & local data** to manage stored data; deleting a chat does not undo file changes.
- **Voice:** Dictation stays local by default. **Place in draft** lets you edit the transcript before sending. **Continuous conversation** is a separate opt-in: it sends finalized transcript text to the selected provider as chat, not as approval to do Work. Local speech processing does not make model inference offline.
- **Emergency Stop:** Stops active work, cancels pending reviews and blocks new requests until you start a new conversation. It cannot recall data already sent or undo actions already performed. Restart does not restore an active task, target grant or approval.

Earlier builds recorded attended ChatGPT Work and local Windows checks. **Fresh signed-in Work, live hardware voice and physical mixed-DPI acceptance on v2.0.0 are pending.** See the [release notes](docs/RELEASE_NOTES_v2.0.0.md) for what those earlier checks establish. [Work guide](docs/WORK_MODE.md) · [Filesystem and recovery](docs/FILESYSTEM.md) · [Third-party notices](docs/THIRD_PARTY.md)
