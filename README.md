# KYNOVELT

**A native Windows 11 AI computer-use workspace — unified agent + CLI execution, full-desktop vision, neural voice, and native MP4 recording.**

![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square)
![WPF / Windows 11 Mica](https://img.shields.io/badge/UI-WPF%20%2F%20Windows%2011%20Mica-0078D4?style=flat-square)
![0 WebView2](https://img.shields.io/badge/Startup-0%20WebView2-10B981?style=flat-square)
![Release](https://img.shields.io/badge/Release-v3.0.0-8B5CF6?style=flat-square)

**v3.0.0** · [User Guide](docs/USER_GUIDE.md) · [Unified Agent](docs/UNIFIED_AGENT.md) · [Release Notes](docs/RELEASE_NOTES_v3.0.0.md) · [GitHub Releases](https://github.com/Anish-21-12-2007/KYNOVELT/releases)

![KYNOVELT Windows 11 Mica Home Canvas](docs/assets/home.png)

## Flagship v3.0.0 Capabilities

- **Unified Agent + CLI Engine:** Single execution loop combining native shell/CLI (`cli.run`, background jobs), user-space file/code tools (`fs.glob`, `fs.grep`, `fs.patch`), and live Windows GUI automation with zero mode switching.
- **Full-Desktop Vision & Direct Control:** Composited monitor capture (overlay-tolerant), DPI-aware physical mouse/drag/keyboard input, named Chrome profile + URL automation, and rolling screenshot pruning (84% smaller vision payloads).
- **Native MP4 Screen Recorder:** Built-in screen recording with a floating timer and Stop pill.
- **Neural Voice & Hands-Free Approvals:** Offline Whisper Large-v3-Turbo (CUDA/CPU) + Parakeet fallback, Custom Vocabulary biasing, Markdown-free Kokoro TTS, and spoken voice approvals in `Ask` mode.
- **Native Windows 11 Mica Architecture:** Pure WPF with 60 FPS GPU-accelerated motion, 0 WebView2 processes at startup, and opt-in Zero-Approval Owner Mode.

## Visual Gallery

<table>
  <tr>
    <td width="50%">
      <img src="docs/assets/chat-timeline.png" alt="Unified Agent + CLI Timeline" /><br />
      <sub><strong>Unified Agent + CLI Timeline</strong> — Expandable CLI, Patch, and Vision badges with step timers and bounded output.</sub>
    </td>
    <td width="50%">
      <img src="docs/assets/voice-core.png" alt="Audio-Reactive KYNOVELT Voice Core" /><br />
      <sub><strong>Audio-Reactive Voice Core</strong> — Floating orb with 32-band frequency visualizer and live transcript caption.</sub>
    </td>
  </tr>
  <tr>
    <td width="50%">
      <img src="docs/assets/computer-use-capsule.png" alt="Floating Computer Use HUD Capsule" /><br />
      <sub><strong>Floating Computer Use HUD Capsule</strong> — Compact command bar with permission mode, voice toggle, and inline Ask approvals.</sub>
    </td>
    <td width="50%">
      <img src="docs/assets/voice-settings.png" alt="Voice & Audio Settings" /><br />
      <sub><strong>Voice &amp; Audio Settings</strong> — Whisper Large-v3-Turbo / Parakeet selector, Custom Vocabulary biasing, and 3-second Mic Diagnostic.</sub>
    </td>
  </tr>
  <tr>
    <td width="50%">
      <img src="docs/assets/permissions-owner.png" alt="Permissions & Owner Mode Settings" /><br />
      <sub><strong>Permissions &amp; Owner Mode</strong> — Granular Desktop &amp; Computer Use controls, Admin elevation, and opt-in Zero-Approval Owner Mode.</sub>
    </td>
    <td width="50%">
      <img src="docs/assets/self-built-website.png" alt="Autonomously Built KYNOVELT Website" /><br />
      <sub><strong>Autonomously Built Website</strong> — Dark-mode landing page scaffolded, served, and visually verified by KYNOVELT itself.</sub>
    </td>
  </tr>
</table>

*All app screenshots are rendered from isolated WPF fixtures—no personal chats, OAuth tokens, API keys, or private desktop notifications are included.*

## Autonomously Built Website

KYNOVELT scaffolded, served, and visually verified [website/index.html](website/index.html) from a single prompt using its Unified Agent + CLI loop, local file/code tools, and active-monitor vision.

![KYNOVELT Autonomously Built Website](docs/assets/self-built-website.png)

## Quick Start

### Prerequisites
- Windows 11 x64 (or Windows 10 22H2+ x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (x64) when building from source
- Standard user permissions (optional **Restart as Administrator** in Settings for automating elevated apps)

### Download & Run (Release ZIP)
1. Download `KYNOVELT-v3.0.0-win-x64.zip` from [GitHub Releases](https://github.com/Anish-21-12-2007/KYNOVELT/releases) and verify its SHA-256 against `KYNOVELT-v3.0.0-win-x64.zip.sha256`.
2. Extract to a clean folder and launch `KYNOVELT.Desktop.exe`.

### Build, Test & Run from Source

```powershell
# Build Release
dotnet build KYNOVELT.slnx -c Release

# Run full test suite
dotnet test KYNOVELT.slnx -c Release --no-build -m:1

# Run WPF layout tests
dotnet test tests/KYNOVELT.Desktop.Layout.Tests/KYNOVELT.Desktop.Layout.Tests.csproj -c Release --no-build

# Launch KYNOVELT Desktop
dotnet run --project src/KYNOVELT.Desktop/KYNOVELT.Desktop.csproj -c Release --no-build
```

## Documentation

- [User Guide](docs/USER_GUIDE.md) — Setup, providers, permission modes, Whisper Turbo voice, example prompts, and troubleshooting
- [Unified Agent Guide](docs/UNIFIED_AGENT.md) — Unified Agent + CLI tools, workspace boundaries, and verification
- [Release Notes (v3.0.0)](docs/RELEASE_NOTES_v3.0.0.md) — Everything new in `v3.0.0`, test verification, and package SHA-256
- [Permissions](docs/PERMISSIONS.md) · [Vision Control](docs/VISION_CONTROL.md) · [Packaging](scripts/packaging/README.md) · [Third-Party Notices](docs/THIRD_PARTY.md)
