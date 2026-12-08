# Saved page preview verification

7 December 2026. This local V1.1.0 slice adds **Editor → Preview saved page**. Open a saved HTML file in a trusted project and render its static page in a private WebView2 profile. The preview works from a read-only grant and uses no KYNOVELT model or external server. [Editor guide](EDITOR_AND_TYPED_CLI.md)

## Execution and evidence

| Check | Observed result |
| --- | --- |
| Static projection | Three focused cases passed. They exercised the safe HTML and asset subset, exact saved-file validation, forbidden paths, DOM limits and cancellation. |
| WebView2 integration | Runtime `158.0.4370.61` rendered a synthetic page at an `846 × 543` viewport. The test independently read the document marker, title, H1, computed H1 color and loaded PNG. The private profile was active and the loopback sentinel received no connection. The captured Chromium pixels show the same heading, stylesheet and raster. |
| Editor button and modal | Computer Use clicked the production **Preview saved page** button in the real WPF Editor, hosted with scratch project and storage roots and the tested Desktop DLL. The modal showed the styled **Harbor field notes** heading, a `968 × 466` viewport, one stylesheet, the title and first heading, and separate source and projection digests. **Close** returned to Editor. Reopening kept the source digest and generated a fresh projection digest. |
| Stop and cleanup | **Emergency stop** closed the reopened modal, latched the stopped status and disabled another preview. The automated browser test waited for its browser process to exit. The interactive scratch host and its browser also exited. |

Evidence is under `TestResults/saved-page-preview`. `projection.trx` and `render-exact-origin.trx` contain the focused results. `saved-page.png` captures Chromium content from the automated renderer fixture. The modal was inspected separately through the real Editor. The retained `modal-smoke` project can reproduce the same scratch Editor layout against the frozen binaries.

Early renderer attempts are retained under the same results directory. `render.trx` shows the composition-control host abort when `Microsoft.Windows.SDK.NET` was unavailable. The standard WPF WebView2 control replaced it. `render-hwnd.trx` and `render-intercepted.trx` show navigation attempts which reached their deadline. The final renderer intercepts the exact nonce-bound HTTPS URL at a reserved `.invalid` host and verified the rendered snapshot in both the focused run and the complete Desktop suite.

## Regression and Administrator reconciliation

Solution restore and build succeeded on .NET SDK `10.0.404` with **zero warnings and errors**. Both test projects ran serially at standard privilege on Windows build `26300`, with `KYNOVELT_TEST_CALCULATOR=1` and `KYNOVELT_LIVE_WINDOW_TEST=0`. The 18D.1 result of 726 distinct passing identities is historical.

| Current build | Passed | Failed | Skipped | TRX |
| --- | ---: | ---: | ---: | --- |
| ExecutionProof, standard user | 468 | 0 | 1 | `ExecutionProof-full.trx` |
| Desktop, standard user | 261 | 0 | 0 | `Desktop-full.trx` |
| ExecutionProof, owner Administrator | 1 | 0 | 0 | `symbolic-link.trx` |

**730 distinct cases passed on this build.** The single full Desktop invocation passed, including the real Windows Calculator test and the real WebView2 test. No focused passes were added to the count. The owner ran only `KYNOVELT.Tests.ExecutionTests.DanglingSymbolicLinkCannotRedirectCreation` under Administrator. The TRX matched the standard `NotExecuted` row, test ID `be9a6919-1668-5850-e3c2-8c9d310af63c`, method, assembly path and saved DLL SHA-256. The Administrator runner reported `40 ms`.

| Build artifact | SHA-256 |
| --- | --- |
| `KYNOVELT.ExecutionProof.Tests.dll` | `7E898EDF462C5E64B4660258E750F4D8954701B1046D2C1D9FBC80BF3C1A0237` |
| `KYNOVELT.Desktop.Tests.dll` | `C7F851357D9A70BDA866B8C76BF3FF6CC121DCDE85445CBFDFD23DAACFCC35EB` |
| `KYNOVELT.Desktop.dll` | `FAB25A88DC2D44C2187D50433F5055F75016D7B120117082C0DAA091FD58E631` |
| `KYNOVELT.Tools.dll` | `6ADAA95EDD3552968412FCFEF45D4F09710784C4B675C3583B846F514CE369D4` |

## Authority and scope

- The trusted Editor reopens the saved file in its scoped workspace and checks the observed file identity and digest. The static projection and eligible assets are bounded. The browser loads only the prepared document for the current preview and reads it back using a fixed host-owned check.
- Page scripting, external requests and navigation, browser permissions, downloads, new windows and host bridges are disabled or blocked. The loopback check establishes behavior for the fixture. OS-level filesystem and network confinement need separate verification.
- The product has no model-facing preview tool. Interactive pages, live reload, general browser automation, shell execution, project build/test and native Codex turns remain outside this slice.
- Reference inventory found 22 local directories across the four research categories, including two curated lists. Read-only Playwright interception and frame lifecycle examples informed the investigation. Evaluation across the nine solution projects and the process fixture returned no `AI_REFERENCES` inputs. The tree remains Git-ignored. [Dependency notices](THIRD_PARTY.md)
- Live model-driven Computer Use, the supported screenshot-reasoning route and physical mixed-DPI acceptance still require separate evidence. The next roadmap gate for broader coding execution is **18D.2 · Evaluate Windows isolation**. [Roadmap](AGENT_UPGRADE_ROADMAP.md)

The build artifacts, TRXs and synthetic browser capture are retained locally. The modal used isolated scratch project and browser state. The command runner blocked recursive cleanup by policy, so the scratch files remain under the ignored `TestResults/saved-page-preview/modal-smoke` directory. Installed applications and owner reference files were left untouched. The checkout remains on local `main` at `edfd6e7` and nothing was pushed or published.
