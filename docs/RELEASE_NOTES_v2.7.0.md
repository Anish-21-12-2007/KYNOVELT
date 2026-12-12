# KYNOVELT v2.7.0

## Desktop and Computer Use

- Native Windows 11 WPF workspace with Mica, native caption hit testing, an action timeline, and lazy WebView2 loading.
- Masked monitor capture in Full Access, DPI-aware pointer coordinates, multi-window handoff, and direct focus and graceful close for eligible apps.
- Exact review for high-impact actions, independent outcome checks, and a floating capsule with an active screen-edge aura.
- ChatGPT sign-in with a temporary copyable browser link and separate API-key provider profiles.

## Voice

- Offline Whisper Small EN and Parakeet TDT recognition, Silero activity detection, and Kokoro speech synthesis.
- Interrupted model downloads can retry and resume when the server confirms the same artifact. The English voice installer tries Parakeet TDT when Whisper installation fails.
- The Voice & Audio page shows the active recognizer, input level, and microphone diagnostic transcript. Recognition skips near-silent input. The native voice core responds to microphone and playback levels.
- Optional OpenAI cloud transcription uses an eligible API profile after an explicit session opt-in.

See the [build instructions](../README.md#build-from-source) and [Windows package verification](../scripts/packaging/README.md). The README screenshots use synthetic fixture data.

The browser-use reference informed checking the newly active browser surface after a handoff. UFO informed keeping name matching separate from final window identity checks. WPF UI provided a reference for physical-pixel caption hit testing. KYNOVELT uses its existing native C# window discovery, Windows UI Automation and WPF controls.

## Verification

The Debug and Release solution builds reported zero warnings and zero errors. The standard-user Release suite recorded 1,017 passes, zero failures, and one skip for a test requiring symbolic-link privileges. This run included the live Windows Calculator check and the official Whisper and Parakeet English audio fixtures. The idle WPF fixture measured 247.6 MiB working set and 175.3 MiB private bytes at 2.5 seconds. Eleven snapshots found zero WebView2 child processes. Physical speech recognition accuracy and live signed-in browser workflows remain unverified.

The packaged microphone diagnostic reported 48 kHz stereo input and correctly skipped recognition on silence. The Windows x64 package passed exact inventory and independent archive read-back checks with 691 entries. Its SHA-256 is `A5376C76E17522D2CCB699C8B94C13BB4CF51710E8F90B36E59C2541EA4337F7`.
