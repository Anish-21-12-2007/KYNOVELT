# Windows x64 distribution verification - 8 December 2026

Artifact checked locally: dist/KYNOVELT-v2.0.0-win-x64.zip and its extracted sibling. This verification did not build, restore, upload or modify the release.

| Measurement | Observed |
| --- | --- |
| ZIP SHA-256 | EBA187F9C99725B367594F9600E2F48B2AFE992631529A2B7C215C528AB48355 |
| ZIP bytes | 94,930,299 |
| Regular files / uncompressed bytes | 685 / 245,862,463 |
| Versioned license and notice digest checks | 29 passed, including both Roslyn 5.9.0 MIT texts and both package-supplied RTFs |

The release script's read-only verifier and an independent Python standard-library ZIP reader agreed. The independent reader checked the positive inventory, duplicate/case collisions, regular entry types, each ZIP entry's CRC and decompressed SHA-256 against the corresponding extracted file. No unexpected file, personal-state or AI_REFERENCES directory was present. The only absent optional entries were the three WebView2 XML documentation files. Scanning the actual uncompressed entries found no literal host-profile paths (common separators/encodings) or high-confidence key signatures. This is not a claim to detect deliberately concealed secrets or a substitute for signing.

**Packaged WPF practice startup: passed.** The EXE's held bytes matched the independently hashed ZIP. CreateProcessW launched it with exactly the graphical-practice switch and a fresh marker, on a new explicitly named private desktop in a one-process kill-on-close job. The child received a minimal environment with scratch paths, no provider credentials and no inherited handles. Independent read-back found exactly one visible 570 x 520 window on that desktop, owned by PID 20656 with the matching practice marker. Only that HWND received WM_CLOSE; the owned process exited with code 0. No scratch KYNOVELT or AURA store was created. The desktop and scratch were released. No Default desktop input or real account was used.

This is not a launch of the normal workspace under a pristine Windows identity, a WebView2/voice/provider acceptance test, or clean-machine install/uninstall evidence. The full clean-profile first-run gate requires a disposable offline Windows guest as described in README.md.
