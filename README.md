# KYNOVELT

KYNOVELT is a native Windows 11 workspace for AI chat, local projects, voice, and computer use. The model proposes actions. KYNOVELT checks your permissions, runs admitted actions, and records the result in Chat or Work.

**v2.7.1** · [Releases](https://github.com/Anish-21-12-2007/KYNOVELT/releases) · [Release notes](docs/RELEASE_NOTES_v2.7.1.md)

![KYNOVELT home and empty task canvas](docs/assets/home.png)

## Interface & Capabilities

| Chat & unified execution timeline | Voice & Audio settings |
| --- | --- |
| ![Chat with an expanded multi-step execution timeline](docs/assets/chat-timeline.png) | ![Voice settings showing Parakeet TDT and the microphone diagnostic](docs/assets/voice-settings.png) |
| **Floating Computer Use capsule** | **Audio-reactive Voice Core** |
| ![Floating command capsule with permission and voice controls](docs/assets/computer-use-capsule.png) | ![KYNOVELT Voice Core showing concentric rings and a live caption](docs/assets/voice-core.png) |
| **Autonomously built website** | |
| ![Landing page autonomously built and previewed by KYNOVELT](docs/assets/self-built-website.png) | |

The app screenshots use isolated WPF fixtures. Account information, microphone recordings, and personal chat history are excluded.

## Autonomously Built Website

KYNOVELT scaffolded, served, and visually verified [website/index.html](website/index.html) from a single prompt using its Unified Agent + CLI loop, local file/code tools, and active-monitor vision.

## What you can do

- **Unified Agent + CLI loop.** Run multi-step desktop and developer tasks in one conversation—inspecting files, applying journaled patches, running vetted CLI commands and background servers, and inspecting expandable CLI, Patch, and Vision activity badges.
- **Chat and Work.** Send follow-up requests with conversation context, inspect an action timeline, and keep workbench tabs closed until you need them.
- **Computer Use & active-monitor vision.** Find, focus, and use eligible Windows apps in sequence, launch named Chrome profiles, and control the desktop mouse directly. Full Access can attach active-monitor captures to a vision-capable model while the floating capsule and screen-edge aura show live progress.
- **Offline voice.** Use Whisper Small EN or Parakeet TDT for English recognition and Kokoro for speech synthesis. Voice & Audio includes a three-second microphone diagnostic. Optional cloud transcription requires a configured OpenAI API profile.
- **Native Windows workspace.** The .NET 10 and WPF shell uses Windows 11 Mica and native caption hit testing with **0 WebView2 processes** at idle startup. Embedded browser and preview panes load WebView2 on demand.

## Install and run

Download the Windows x64 package from [GitHub Releases](https://github.com/Anish-21-12-2007/KYNOVELT/releases), verify its SHA-256 against the release checksum, and extract it to a new folder. Open `KYNOVELT.Desktop.exe` as a standard Windows user. The self-contained package includes the .NET runtime. Embedded browser and preview features require the Edge WebView2 Evergreen Runtime.

For model access, use [ChatGPT sign-in](docs/CHATGPT_PLAN.md) or configure an [OpenAI, Anthropic, or Google Gemini API profile](docs/PROVIDERS_AND_STORAGE.md). Local Work commands and offline voice can run without a provider account. Download optional voice weights from **Settings → Voice & Audio**.

## Build from source

Use Windows 11 x64, the x64 .NET 10 SDK, and PowerShell. Run the commands from the repository root on an unlocked, dedicated Windows desktop for tests that exercise foreground windows.

~~~powershell
dotnet build KYNOVELT.slnx -c Debug
dotnet build KYNOVELT.slnx -c Release
dotnet test KYNOVELT.slnx -c Release --no-build -m:1
dotnet run --project src/KYNOVELT.Desktop/KYNOVELT.Desktop.csproj -c Release --no-build
~~~

## Permissions and data

Full Access admits eligible masked screen captures and scoped actions. High-impact actions such as app close still require approval. Emergency Stop cancels active work and pending reviews. Credentials are session-only by default. Opt-in credential storage uses Windows DPAPI for the current user.

[Permissions](docs/PERMISSIONS.md) · [Vision](docs/VISION_CONTROL.md) · [Work guide](docs/WORK_MODE.md) · [Packaging](scripts/packaging/README.md) · [Third-party notices](docs/THIRD_PARTY.md)
