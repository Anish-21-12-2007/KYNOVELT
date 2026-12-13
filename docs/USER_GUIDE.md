# KYNOVELT v3.0.0 User Guide

This guide covers installing, configuring, and using **KYNOVELT v3.0.0** on Windows 11.

---

## 1. System Requirements & Running KYNOVELT

- **OS:** Windows 11 x64 (recommended for Mica backdrop) or Windows 10 x64 (22H2+)
- **CPU / GPU:** x64 processor; optional NVIDIA CUDA GPU for accelerated Whisper Large-v3-Turbo inference
- **Runtime (Source Builds):** .NET 10 SDK (x64)
- **WebView2:** Not required at startup (**0 WebView2 processes**). Only needed if you open embedded browser/preview panes.

### Option A: Run from the Release ZIP (Recommended)
1. Download `KYNOVELT-v3.0.0-win-x64.zip` and `KYNOVELT-v3.0.0-win-x64.zip.sha256` from [GitHub Releases](https://github.com/Anish-21-12-2007/KYNOVELT/releases).
2. Verify the checksum in PowerShell:
   ```powershell
   Get-FileHash .\KYNOVELT-v3.0.0-win-x64.zip -Algorithm SHA256
   ```
3. Extract the archive to a new folder (for example `C:\Apps\KYNOVELT`) and launch `KYNOVELT.Desktop.exe`.

### Option B: Run from Source
```powershell
dotnet build KYNOVELT.slnx -c Release
dotnet run --project src/KYNOVELT.Desktop/KYNOVELT.Desktop.csproj -c Release --no-build
```

---

## 2. Connecting Your Model Provider

Open **Settings → Providers** (or click **Connect AI** in the top bar):

- **OpenAI / OpenAI-Compatible Profiles:** Select **OpenAI** (or custom OpenAI-compatible endpoint), enter your model ID (such as `gpt-6-luna`), and paste your API key into the masked password box.
- **Anthropic Claude / Google Gemini:** Built-in BYOK presets are available in the provider selector.
- **ChatGPT Plan Sign-In:** Use **Continue with ChatGPT** for the official browser-driven sign-in flow.
- **Credential Storage:** Credentials are **session-only by default**. Opting in to **Remember key** encrypts the key with Windows DPAPI for your current Windows user only.

---

## 3. Permission Modes & Elevation

KYNOVELT enforces every model action through its local security dispatcher. Models cannot grant themselves permissions.

| Mode | Behavior | Best For |
| :--- | :--- | :--- |
| **Read** | Read-only inspection; no file writes, CLI execution, or GUI control. | Safe codebase Q&A and exploration. |
| **Ask** | Prompts before actions. Supports **Hands-Free Voice Approval** (say *"allow"*, *"approve"*, *"deny"*, or *"always"* while Voice Mode is active). | Interactive desktop & coding tasks with step-by-step control. |
| **Full** (`Full Access`) | Permits routine file, CLI, and enabled Computer Use actions within your authorized scope. High-impact actions still prompt unless Owner Mode is enabled. | Trusted multi-step autonomous workflows. |
| **Zero-Approval Owner Mode** | Opt-in toggle in **Settings → Permissions & Apps** (applies only in **Full Access**). Skips routine in-app confirmation prompts on your personal PC while Windows UAC/security boundaries remain active. | Hands-off personal PC automation. |

### Running as Administrator
Windows UIPI prevents standard-user apps from sending input to elevated windows (such as Task Manager, elevated terminals, or admin installers). If you need KYNOVELT to automate an elevated app, click **Restart KYNOVELT as Administrator** in **Settings → Permissions & Apps**.

---

## 4. Voice Setup (Whisper Turbo, Parakeet & Kokoro TTS)

Open **Settings → Voice & Audio** to configure offline speech recognition and synthesis:

1. **Whisper Large-v3-Turbo (Optional High-Accuracy Model):**
   - Download `ggml-large-v3-turbo-q8_0.bin` and place it in:
     ```text
     %LOCALAPPDATA%\KYNOVELT\models\whisper\ggml-large-v3-turbo-q8_0.bin
     ```
   - KYNOVELT automatically detects the model and uses CUDA when available, falling back to CPU cleanly.
2. **Parakeet TDT / Voice Pack:**
   - Click **Download KYNOVELT Voice Pack** to install the offline English Parakeet TDT STT and Kokoro TTS weights.
3. **Custom Vocabulary & Names:**
   - Add domain terms, project names, or corrections (one per line, or `heard -> intended` such as `git hub -> GitHub`) in **Custom Vocabulary & Names** to bias transcription accuracy.
4. **3-Second Mic Diagnostic:**
   - Click **3-second Mic Diagnostics Test** to verify your microphone input level (peak dBFS) and active STT engine before starting a voice session.

---

## 5. Example Unified Prompts

With **Full Access** and **Computer Use + Vision** enabled, try prompts like:

- **Desktop Automation:**
  > *"Open Notepad, write a short release checklist, and save it to Desktop as checklist.txt."*
- **Chrome Profiles & Web Navigation:**
  > *"Open Chrome with my Work profile and navigate to https://github.com/Anish-21-12-2007/KYNOVELT."*
- **Coding + Live Preview:**
  > *"Create a dark-mode portfolio page in website/, start a local HTTP server, open it in Edge, take a screenshot to verify the layout, and then stop the server."*
- **Native MP4 Screen Recording:**
  > *"Start a screen recording, open Calculator and compute 42 * 19, then stop the recording."*

---

## 6. Quick Troubleshooting

| Symptom | Cause | Fix |
| :--- | :--- | :--- |
| Mouse/keyboard actions don't reach an app | Target window is running as Administrator | Use **Restart KYNOVELT as Administrator** in **Settings → Permissions & Apps**. |
| Voice recognition misses custom names | Model lacks domain context | Add names or `wrong -> right` rules in **Settings → Voice & Audio → Custom Vocabulary & Names**. |
| Whisper Turbo not listed as active | Model file missing or misnamed | Verify `ggml-large-v3-turbo-q8_0.bin` is in `%LOCALAPPDATA%\KYNOVELT\models\whisper\`. |
| Vision capture skips or shows blank | Target minimized or screen locked | Keep the desktop unlocked and target window visible on the active monitor. |
| Embedded browser preview fails to open | Edge WebView2 Runtime missing | Install the Microsoft Edge WebView2 Evergreen Runtime (only needed for embedded previews). |
