# KYNOVELT v2.0.0 release verification

Windows x64, 8 December 2026. The Release solution build passed with zero warnings and zero errors. The product assemblies and Windows application manifest use version 2.0.0. The Default desktop was both the test thread desktop and the input desktop. An available desktop alone does not guarantee foreground activation or valid screen capture.

| Suite | Direct observation |
| --- | --- |
| ExecutionProof | 528 passed, no failures, one symbolic-link privilege skip. No Administrator result for these binaries. |
| Desktop | 301 passed, 14 failed, no skips in the full sweep of 315. The real Calculator and synthetic multi-stage source repair passed. |
| Voice | 37 passed, none failed or skipped. Synthetic recognition/playback tests, not microphone or acoustic acceptance. |
| Separate layout suite | 10 Release cases passed. The 1280×820 and compact HUD layouts were rendered with fixture data. |

The 14 Desktop failures were nine image-review waits, three native foreground/occlusion/input checks, one WebView2 initialization timeout, and one WPF application-lifetime collision in the test host. They are not counted as passing. An earlier green build is not evidence for this one. Do not rely on unattended graphical control; stop if a window cannot be safely identified or brought forward.

The repair fixture received a failed reviewed checklist, obtained a C# parser diagnostic and the file fingerprint, applied a journaled patch, and rechecked the original criteria. The harness separately reopened the repaired source and JSON. This exercises the real dispatcher and disk writes with a **scripted provider**. It does not demonstrate authenticated model intelligence. Source syntax checks do not build or run user code.

Each user supplies their own supported provider connection. Fresh attended account-powered project creation/repair, reviewed live-model screenshot reasoning, physical two-way speech and barge-in, a second physical DPI configuration, and first-run setup in a clean Windows user profile are not certified by this release. Native Codex coding turns and general model-driven host shells/builds/tests are not enabled.
