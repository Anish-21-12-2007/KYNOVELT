# KYNOVELT v3.0.1

15 December 2026 · Windows x64 · .NET 10

This release redesigns the desktop workspace around the current task. Start with a question, follow the latest actions, then expand any step to inspect what happened.

## What changed

- **Home and navigation.** A new orbital graphic, animated wave and matching light and dark themes frame the composer. Four shortcuts open common workflows. The sidebar makes space for the workbench on small screens.
- **Activity.** The latest four steps show tool icons and elapsed time. Open the full timeline for step details, command output and verification evidence.
- **Floating controls.** The task bar keeps the current step, pause, stop and review controls together. A separate recording timer moves away from the bar when space is tight. The screen outline leaves the underlying app clickable.
- **Voice Core.** Expand the compact panel for a larger, level-responsive visual, the current caption, microphone controls and a shortcut back to typing. Voice settings show which speech engine is available.
- **System monitor.** The sidebar displays CPU and RAM readings from Windows. Sampling pauses when the sidebar is hidden or the window is minimized. Missing GPU utilization now appears as unavailable.
- **Motion.** The desktop reuses rendered layers and grouped vector paths. Lite mode reduces animation. These changes do not set a memory cap.

This is a visual update. The existing provider, authorization, voice and recording engines remain in place. The [gallery](https://github.com/Anish-21-12-2007/KYNOVELT/tree/v3.0.1#inside-the-workspace) uses isolated WPF fixtures with example activity. The examples do not represent live provider sessions or microphone recordings.

## Windows package

Download `KYNOVELT-v3.0.1-win-x64.zip` and its matching `.sha256` file. Compare the following PowerShell result with the digest below, extract the full archive into a new folder and open `KYNOVELT.Desktop.exe` as a standard user. See the [user guide](https://github.com/Anish-21-12-2007/KYNOVELT/blob/v3.0.1/docs/USER_GUIDE.md) for setup and shortcuts.

```powershell
Get-FileHash .\KYNOVELT-v3.0.1-win-x64.zip -Algorithm SHA256
```

```text
24B7F66453DC2CC0392C0AA6149B1C252416FABD820093FD2818E3023661DC84  KYNOVELT-v3.0.1-win-x64.zip
```

The package verifier checked 724 entries and the archive contains 243,914,754 bytes. An independent SHA-256 calculation matched the verifier. The executable reports product version 3.0.1 and file version 3.0.1.0.

## Verification

Debug and Release builds of the solution completed with zero warnings and zero errors. The serial Release test run produced these results.

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Execution proof | 554 | 0 | 1 |
| Desktop layout | 31 | 0 | 0 |
| Desktop | 467 | 0 | 1 |
| Voice | 85 | 0 | 2 |
| **Total** | **1,137** | **0** | **4** |

Windows did not grant symbolic link creation. The dedicated Windows Calculator test requires opt-in. The Parakeet and Whisper integration tests require separate official model fixtures.

### Memory observations

| Isolated Release scenario | Working set |
| --- | ---: |
| Empty desktop after 2.5 seconds | 310.1 MiB |
| Same process after 32 WPF renders | 292.6 MiB |
| Peak observed in a separate seven-view walkthrough | 406.7 MiB |

The walkthrough rendered a sample conversation, Agents, Memory, Computer Use, Terminal, the floating bar and Voice Core. No WebView2 descendants appeared in 48 process snapshots across the two runs. These figures cover native UI rendering with isolated data. They exclude live model inference, embedded browsing and recording workloads. The optional embedded preview can start WebView2.
