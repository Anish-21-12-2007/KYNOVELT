# Changelog

## v3.0.1 — 15 December 2026

- Redesigned the native WPF workspace in dark and light themes, with live CPU and memory indicators and a responsive composer.
- Added recent action timings to the chat timeline and the floating task bar. Kept the full step list and review controls accessible.
- Added an expanded Voice Core, reduced motion in Lite mode and improved the placement of the recording timer on narrow screens.

[Release notes](docs/RELEASE_NOTES_v3.0.1.md)

## v3.0.0 — 13 December 2026

[Unified agent, voice and recording release](docs/RELEASE_NOTES_v3.0.0.md)

## v2.7.0

- Added masked monitor vision, direct window switching, and verified graceful close for eligible desktop apps.
- Added resumable English voice downloads, Parakeet fallback, and an audio-reactive WPF voice core.
- Updated the Windows x64 package inventory and refreshed the README with isolated WPF screenshots.

[Release notes](docs/RELEASE_NOTES_v2.7.0.md)

## v2.0.1 — 9 December 2026 (Windows x64 prerelease)

- Debug and Release built without warnings or errors. All 892 distinct tests passed across the default desktop and the separately authorized Administrator check. See the [verification record](docs/VERIFICATION_v2.0.1.md).
- Native tests require a quiet input handoff and independently verify the occluding window. Unconfirmed pointer arrival and discarded UI Automation observations now give more specific, non-sensitive reasons.

- The desktop and proof suites now copy the exact process fixture built for their configuration, including when MSBuild outputs are redirected. The WPF rendering tests use bounded child processes so one test cannot shut down another test's application.
- The WPF layout project is now part of the [solution test command](README.md#build-and-test-from-source). The prerelease recorded Layout separately. New checkout results belong to the revision tested, not to the published ZIP.
- Replaced links to internal handoffs with public milestone summaries and verification records where available.
- Wired the optional attended field-repair diagnostic into the test build. It compares the exact host binaries and uses one synthetic field folder for the trusted picker and independent checker. It never signs in or approves a tool action on the operator's behalf.

## v2.0.0 — 8 December 2026 (Windows x64 prerelease)

- Shipped a self-contained desktop ZIP with Chat, foreground Work, a project editor, local browser previews and optional voice. See the [release notes](docs/RELEASE_NOTES_v2.0.0.md) for supported workflows and limits.
- The [release test record](docs/V2_VERIFICATION.md) retains the Desktop failures and Windows privilege skip. The separate [package record](scripts/packaging/VERIFICATION-v2.0.0.md) identifies the ZIP by SHA-256 and records a practice-window launch, not a clean-profile launch of the normal workspace.
