# KYNOVELT

![KYNOVELT home with a new conversation and a short row of task shortcuts](docs/assets/home.png)

**KYNOVELT is a native Windows workspace for AI-assisted tasks.** Ask a question, work on a project, or control an authorized app. Open the timeline to see what ran, how long it took and what KYNOVELT verified.

[Windows releases](https://github.com/Anish-21-12-2007/KYNOVELT/releases) · [v3.0.1 release notes](docs/RELEASE_NOTES_v3.0.1.md) · [User guide](docs/USER_GUIDE.md) · [Permissions](docs/PERMISSIONS.md)

## Getting started

1. Choose a Windows x64 ZIP and its matching `.sha256` file from [GitHub Releases](https://github.com/Anish-21-12-2007/KYNOVELT/releases). Compare the digest with `Get-FileHash .\KYNOVELT-v3.0.1-win-x64.zip -Algorithm SHA256` for v3.0.1.
2. Extract the complete ZIP into a fresh folder and run `KYNOVELT.Desktop.exe` as a standard user.
3. Select **Connect AI**. Choose an eligible ChatGPT account or configure a provider with an API key. Check the destination and model in **Settings → Providers**.
4. Start in **Ask**. For project work, choose the folder and decide whether to allow writes. Review each proposed action before it runs.

## Inside the workspace

**Follow a task.** The activity row shows the latest steps. Expand it to read the complete list, then select a step for details, verification evidence or bounded command output. An elapsed time alone does not establish success.

![An offline example of a patch, a build, an app launch and a screen observation](docs/assets/chat-timeline.png)

**Keep working in another app.** Select **Floating bar** for a compact task input. When Computer Use is active, a click-through outline marks the monitor. The recording timer has its own Stop button.

![Floating task bar with elapsed step time, pause and stop controls beside the recording indicator](docs/assets/hud-capsule.png)

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/assets/voice-core.png" alt="Expanded Voice Core showing a spoken reply and microphone controls" /><br />
      <strong>Voice Core</strong><br />
      Expand the compact orb to read a caption, mute the microphone, interrupt playback or switch back to typing.
    </td>
    <td width="50%" valign="top">
      <img src="docs/assets/home-light.png" alt="The light theme with the same task shortcuts" /><br />
      <strong>Appearance and motion</strong><br />
      Choose a light or dark theme. Select the CPU and memory indicators to open System monitor and choose Lite for less motion.
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/assets/voice-settings.png" alt="Voice settings with the current speech recognizer and speaker" /><br />
      <strong>Voice and audio</strong><br />
      Check the current engine, test your microphone and add words that speech recognition often misses.
    </td>
    <td width="50%" valign="top">
      <img src="docs/assets/permissions-owner.png" alt="Permission settings with Owner Mode off" /><br />
      <strong>Permission controls</strong><br />
      Review app, input, terminal and sharing settings. Full Access and the separate Owner Mode option broaden what can run without an additional prompt.
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/assets/computer-use-capsule.png" alt="An example application review in the floating bar" /><br />
      <strong>Action review</strong><br />
      Select Review to see the full proposal. Use the one-time approval when you only intend to authorize one action.
    </td>
    <td width="50%" valign="top">
      <img src="docs/assets/self-built-website.png" alt="The sample website included in the repository" /><br />
      <strong>Example project</strong><br />
      Explore the <a href="website/index.html">sample website</a> created with the file, command and preview tools.
    </td>
  </tr>
</table>

The desktop screenshots come from isolated WPF fixtures. Model responses, task activity, voice playback and the recording example use synthetic data.

## What KYNOVELT can do

- Inspect, search and patch project files, review diffs and run supported developer commands. The [unified agent guide](docs/UNIFIED_AGENT.md) explains command limits, background jobs and verification.
- Launch eligible apps, inspect a screen and interact with authorized windows. Review [Computer Use](docs/GRAPHICAL_CONTROL.md) and [vision sharing](docs/VISION_CONTROL.md) before enabling them.
- Record MP4 screen video and control the recording from the floating timer.
- Use local speech recognition and speech playback. See [voice model setup](docs/USER_GUIDE.md) for Whisper Large-v3-Turbo, Parakeet and Kokoro.

## v3.0.1 verification

Debug and Release built with **0 errors and 0 warnings**. The Release suite passed **1,137 tests**, including all 31 layout checks, with **4 skips** and **0 failures**.

In an isolated Release run, the desktop process used 310.1 MiB of working memory at idle and 292.6 MiB after 32 WPF renders. A separate walkthrough of seven views peaked at 406.7 MiB. Neither run showed a WebView2 child process. Actual memory use varies with the task, display and loaded models. See the [measurement details and skipped tests](docs/RELEASE_NOTES_v3.0.1.md).

## Build and test from source

Use x64 Windows, the .NET 10 SDK and an unlocked interactive desktop. The native tests use real fixture windows. Let the suite run serially without interacting with those windows.

```powershell
dotnet restore KYNOVELT.slnx
dotnet build KYNOVELT.slnx -c Debug --no-restore
dotnet build KYNOVELT.slnx -c Release --no-restore
dotnet test KYNOVELT.slnx -c Release --no-build --no-restore -m:1
.\src\KYNOVELT.Desktop\bin\Release\net10.0-windows\KYNOVELT.Desktop.exe
```

[Architecture](docs/ARCHITECTURE.md) · [Project state](docs/PROJECT_STATE.md) · [Packaging](scripts/packaging/README.md) · [Third-party notices](docs/THIRD_PARTY.md)
