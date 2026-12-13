# Desktop upgrade · 13 December 2026

## Voice

Choose Automatic recognition to use Whisper Large-v3-Turbo. Place either `ggml-large-v3-turbo-q8_0.bin` or `ggml-large-v3-turbo.bin` in `%LOCALAPPDATA%\KYNOVELT\models\whisper`. The quantized file wins within a folder. The standard installation also checks `%USERPROFILE%\EVERYTHING\KYNOVELT\AI_REFERENCES\IMPROVEMENT` for those exact files if the first folder has neither. It opens the file in place. The app does not install weights, run code from the reference folders or send audio to a new service.

Whisper.net selects a compatible local runtime with CUDA preferred. The recognizer keeps the loaded model in memory across utterances, retries a failed decode with GPU use disabled and applies the vocabulary as the initial prompt. Explicit Small English and Parakeet selections remain available. Existing opt-in cloud transcription applies to ordinary speech. Permission decisions use only the local recognizer.

When Voice Mode is listening and unmuted in Ask mode, a reviewable approval card queues a short announcement through the configured speech engine. Kokoro is preferred when installed. After playback and a short echo guard, one utterance can answer within nine seconds. Say **approve**, **yes**, **allow**, **confirm** or **go ahead** to allow once. Say **deny**, **no**, **cancel** or **stop** to reject that card. Ambiguous speech or a timeout leaves the card for manual review. This never authorizes future actions. Clarifications still need a typed answer.

**Nearby people and audio playback can issue a command.** Speech recognition does not establish speaker identity. Mute the microphone or leave Voice Mode when you need exclusively manual reviews. Check the exact card before speaking, especially for sharing or deletion.

## Computer Use

The six monitor gestures accept the last approved image coordinates. Full Access can also use `space=screen` for physical virtual-desktop pixels, including negative origins. Use the same image dimensions and observation ID for either mode. Desktop and overlay gestures require no enrolled window. The host checks scope, expiration, display geometry, the interactive desktop and protected surfaces. Cursor and button read-back confirm delivery. Observe the application again to verify an intended effect.

The planner removes graphical routes for recognized file-only objectives when native file search is available. Deletion still uses the authorized recovery path. A filename alone does not establish duplicate content.

Chrome receives validated profile arguments, a user-derived destination when available and fixed startup flags. The browser can ignore startup switches, particularly if already running. For a recognized address bar, typing an absolute HTTP(S) URL submits Enter after checking focus again. Page readiness still requires observation. Explicit editor exit requests close matching main windows normally and check for surviving editor processes. Windows integrity restrictions and save prompts can prevent exit. No process tree is force-killed.

## Workspace motion

New conversations show a moving ribbon above the greeting. Quick actions enter in sequence. Page changes, settings sections, the workbench, selected conversations and timeline details have short transitions. Button labels respond to hover and press inside fixed click targets. A check mark briefly replaces Copy after a successful clipboard write.

During a task, the chat header and floating bar show moving dots. A line travels across the composer while the current conversation is working. These indicators describe activity, not percentage complete. The ribbon and task indicators stop when hidden, unloaded or minimized. Lite mode keeps these three signals still. The new motion also respects Windows animation and high contrast settings.

## Screen recording

With Computer Use enabled, ask to start a screen recording. The active monitor is the default. An optional rectangle uses physical x, y, width and height. Use even dimensions up to 3840 × 2160. Recording is silent. The host captures the composited desktop, masks recognized protected surfaces and sends frames to the Windows Media Foundation H.264 encoder at up to 30 fps. Frame rate depends on the machine. Check what is visible before recording because masking cannot identify every sensitive document.

Use **Stop** on the floating timer or ask to stop recording. The host finalizes the local MP4 and reopens its video stream before reporting the saved path. Look in `%USERPROFILE%\Videos\KYNOVELT Recordings`. An existing recording is never overwritten. Recording can continue after the initiating task completes. Emergency stop, session restrictions, disabling Computer Use, tray hiding and shutdown request finalization. An interrupted file can be incomplete.

## Verification scope

The regression suite uses an isolated Downloads folder, scripted provider replies, synthetic speech recognition and synthesis, test-owned native windows, and generated RGB frames encoded into an actual MP4. The voice model discovery test uses placeholder files in a temporary folder. No live provider, credential, model download or real desktop recording is needed. WPF layout images are offline fixtures. The release build command and observed results are in the local review report.
