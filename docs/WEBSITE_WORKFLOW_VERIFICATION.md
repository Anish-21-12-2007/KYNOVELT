# Static website workflow verification

7 December 2026. Work can create a static website under an authorized project root, check its local references, use findings to repair missing files, and verify a matching ZIP. Editor renders saved pages from that site in a private WebView2 pane beside the source. [Editor guide](EDITOR_AND_TYPED_CLI.md#preview-a-saved-page) · [Work Mode](WORK_MODE.md)

## Observed workflow

| Check | Result |
| --- | --- |
| Create, diagnose and repair | The test submitted a two-page **Trail atlas** objective. Work used an offline provider fixture, and the real dispatcher authorized and created the folder, entry and CSS. The first site check reported a missing `atlas/notes.html`. The fixture used that exact observation to name the next file action. The second check reported a clean reachable set. |
| Verify and package | The final reviewed objective independently checked the site's local references and compared the ZIP against its source folder. Both criteria passed. The test also decompressed the three entries and compared them with the expected source and the on-disk files. The 603-byte ZIP is retained at `TestResults/website-workflow/deliverable/trail-atlas.zip`. |
| Inspect in the actual Editor | The ZIP was extracted into a disposable project and opened read-only in a WPF host using the tested Desktop assembly. The **Website preview** button opened the side-by-side pane. The browser read back the **Trail atlas** heading at a `476 × 204` viewport. Selecting `notes.html` rendered **Route notes** at `476 × 206`. The footer reported two pages and one shared stylesheet. |
| Revoke | Emergency Stop closed the inline pane, disabled reopening and left the source editor visible. The isolated application then closed. |
| Standalone browser | The Browser tool blocked the `file:` URL by policy. Standalone link clicks remain unverified. The static fragment and file target checks and the Editor page-selector smoke ran independently. |

No provider traffic was sent. The test exercised the production tools, authorization, filesystem, ZIP and WPF renderer with synthetic inputs. A live ChatGPT or Codex model run requires its own evidence.

## Scope and safeguards

- The site starts at the chosen saved HTML entry. References can resolve from nested pages within that entry folder. The host uses the authorized project boundary and handle-relative paths, with bound limits for pages, references, files and bytes. HTML content and the approved output use the existing credential filters.
- The model-facing website check always requires HighImpact review for the exact diagnostic output and selected destination. A fresh scan compares the file identities and contents with the reviewed digest before releasing the result. The first desktop attempt exposed an evidence target mismatch. The tool now supplies the exact approved target and a snapshot SHA-256. The dispatcher continues to require an exact target match.
- A completed check can return findings for repair. The final `websiteReferences` criterion recomputes the scan. It covers local page, fragment, linked stylesheet and supported raster references. External links are counted without a request. Active features and CSS resource references are outside the supported static subset.
- The Editor holds the scanned files against writes until it freezes the selected page projection. The private browser renders that snapshot separately. The page selector navigates saved pages, and the existing detachable window shows the full read-back. Project changes and Emergency Stop release the preview. The app grants no new shell, SDK runner, deployment or general browser authority.

## Verification files

Retained evidence in `TestResults/website-workflow` includes the successful `website-proof-final.trx` and `website-desktop-final.trx`, the earlier failure reports, the full suite results, and the visual smoke host source. The focused runs passed five proof cases and two Desktop cases, including real WebView2. Restore and build on .NET SDK `10.0.404` finished with zero warnings and errors.

| Current build | Passed | Failed | Skipped | TRX |
| --- | ---: | ---: | ---: | --- |
| ExecutionProof, standard user | 470 | 0 | 1 | `ExecutionProof-full.trx` |
| Desktop, first full run | 257 | 5 | 0 | `Desktop-full.trx` |
| Desktop, first focused native rerun | 0 | 5 | 0 | `desktop-native-focused.trx` |
| Notepad, isolated recheck | 1 | 0 | 0 | `desktop-native-attended-notepad.trx` |
| Desktop, complete repeat | 262 | 0 | 0 | `Desktop-foreground-repeat.trx` |
| ExecutionProof, owner Administrator | 1 | 0 | 0 | `symbolic-link.trx` |

The first full run and focused native rerun recorded three Windows foreground activation failures, a Full Access fixture timeout, and a Calculator timeout. A subsequent isolated Notepad run passed. A complete Desktop repeat with serialized xUnit collections and the same assembly passed all 262 identities. It included real Calculator, the new Work workflow and the actual WebView2 renderer. Both full Desktop reports contain the same test IDs, names and assembly path. The cause of the earlier timeouts remains unconfirmed. No native assertions changed.

**733 distinct cases passed on this build.** The final standard-user evidence contains 732 passes and one expected privilege skip. The owner ran only `KYNOVELT.Tests.ExecutionTests.DanglingSymbolicLinkCannotRedirectCreation` in Administrator PowerShell. That TRX matched the skipped row by test ID `be9a6919-1668-5850-e3c2-8c9d310af63c`, method, assembly path and SHA-256. The runner reported 41 ms. Earlier and focused runs are retained as evidence and add no test identities to the count.

| Frozen artifact | SHA-256 |
| --- | --- |
| `KYNOVELT.ExecutionProof.Tests.dll` | `62A2BF6C4FD4F268A5BDE9AD653E7E2686B4B971599A8EE8D1E87061EBE09F50` |
| `KYNOVELT.Desktop.Tests.dll` | `57D0CCE9924236603679926AEBC2786C604FEC8CF60894D612246ECA87EC7825` |
| `KYNOVELT.Desktop.dll` | `F5DB82CD3F5E6FB51071A97B95CF3B6A1337688F1AD9C9777426DAF6ADED54A3` |
| `KYNOVELT.Tools.dll` | `909320B83C7F276425189A450ABA5D3D1863BB20A0FC2E539E1E07073BB7CAA4` |
| `trail-atlas.zip` | `DD53A0270B2D9F3567C6B28E90EB0F6D736612457641EF6998FEF713D3986A37` |

The smoke host and test processes exited. The build, synthetic ZIP and verification records remain local. The checkout remains on `main` at `edfd6e7`. Nothing was staged, committed, pushed or published.
