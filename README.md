# KYNOVELT

KYNOVELT is a Windows desktop workspace for AI conversations and reviewed computer tasks. This repository is a **development preview** for building and testing the application from source.

## Chat and Work Mode

- **Chat** is for questions, explanations, and ordinary conversation.
- **Work Mode** lets a tool-capable model propose a sequence of local actions under the permissions you grant. The execution inspector shows what was proposed, approved, completed, and verified.
- The **floating Work window** keeps task input, progress, pause, cancel, and Emergency Stop accessible. The tray and configurable global shortcut can reopen the workspace or floating window. Authorized non-graphical work can continue in the background within its task budget. Idle availability does not send requests.

Enable **Computer Use**, choose a model that supports native tool calls, and select **Work Mode**. Start with **Ask Me**. The trash button beside a conversation deletes that conversation and its task history after confirmation. [Work Mode guide](docs/WORK_MODE.md)

## Computer execution

| Capability | What the preview supports |
| --- | --- |
| Windows apps | Discover installed applications through Windows registrations, Start Menu entries, and known native CLI installations. Approve an exact app before launching it. Local checks covered Codex and Claude Code launches. A live ChatGPT task launched Character Map and verified the window. |
| Files and folders | Work inside one explicitly authorized local NTFS workspace or an isolated scratch workspace. Supported operations include search, creation, copy, move, rename, reviewed edits and reads, and recoverable removal where available. Live ChatGPT tasks created and verified files and folders. |
| ZIP archives | Create, inspect, extract, and copy bounded ZIP archives inside an authorized workspace. Automated tests verify output and reject unsafe paths, collisions, and excessive expansion. Live ZIP execution remains unverified. |
| Graphical actions | Verified Windows Standard Calculator arithmetic and semantic actions in KYNOVELT’s practice window. Live ChatGPT execution verified a Calculator result. |
| Coding workspaces | Inspect local projects, review diffs, and apply scoped, journaled edits. |

[Filesystem and recovery](docs/FILESYSTEM.md) · [Windows apps and terminal](docs/TERMINAL_AND_APPLICATIONS.md) · [Verification record](docs/PROJECT_STATE.md)

## Permissions and privacy

KYNOVELT runs locally on Windows. The selected AI provider handles inference. A model proposes actions, while the application validates targets, handles approval, executes admitted actions, and checks the result. Workspace and app grants expire when KYNOVELT exits. Remembered sign-in and API keys are opt-in and protected by Windows DPAPI for the current user. Recent conversation context is opt-in. Sharing a local text page or image requires review.

| Mode | What happens |
| --- | --- |
| **Ask Me** | Review proposed actions before they execute. |
| **Approve for Me** | Admit routine actions within the current grant and review higher-risk actions. |
| **Full Access** | Allow broader supported execution within the grants you chose. Mandatory reviews and Windows protections still apply. |

**Emergency Stop** cancels active work and blocks new requests until reset. A Windows Job Object manages the lifetime of owned processes. It does not isolate their access to files, networks, or credentials. [Permissions](docs/PERMISSIONS.md) · [Threat model](docs/THREAT_MODEL.md)

## Connect a provider

| Authentication | Supported providers |
| --- | --- |
| Account sign-in | **Sign in with ChatGPT** opens the official browser authorization flow. Model access and inference depend on an eligible account and available plan allowance or applicable credits. |
| API key | **OpenAI**, **Anthropic (Claude)**, or **Google Gemini**. Choose the provider in Settings and enter your own key in the masked field. Keys are session-only unless you choose to remember them. Provider billing and limits apply. |

Live ChatGPT sign-in, model discovery, inference, and reviewed actions have been exercised. API-key transports are covered by automated fixtures. Live requests have not been verified across all three API-key providers. KYNOVELT is an independent project. [ChatGPT setup](docs/CHATGPT_PLAN.md) · [API profiles and storage](docs/PROVIDERS_AND_STORAGE.md)

## Build and run

Use an interactive x64 Windows desktop, the **.NET 10 SDK**, and a standard Windows user account. Run the commands from the repository root in PowerShell.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx --no-restore
dotnet run --project .\src\KYNOVELT.Desktop\KYNOVELT.Desktop.csproj --no-build --no-restore
```

Run both test projects from the solution. To include the opt-in Calculator test, first open a scratch Windows Calculator in English Standard mode.

```powershell
$env:KYNOVELT_TEST_CALCULATOR = '1'
dotnet test KYNOVELT.slnx --no-build --no-restore
```

The standard-user full-suite run passed **559 of 560** cases with zero failures and one symbolic-link privilege skip. The project owner reported passing that one case in a separate Administrator PowerShell run. The two runs together cover 560 successful cases. The application itself runs as a standard user. [Verification details](docs/PROJECT_STATE.md)

## Development status

General third-party graphical control and WhatsApp messaging are unavailable. Models can review and edit files inside authorized projects. General model-driven builds, project test runs, and executable packaging are unavailable. Browser rendering of generated HTML, live ZIP execution, live vision, installer signing, and clean-machine installation remain unverified. Future work focuses on independently verified app interactions, tightly contained build and test workflows, and installer verification.

This source preview has no project license file. Third-party dependencies retain their own terms. [Dependency notices](docs/THIRD_PARTY.md) · [Architecture](docs/ARCHITECTURE.md) · [Release readiness](docs/RELEASE_READINESS.md)
