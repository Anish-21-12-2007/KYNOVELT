# Third-party notices

KYNOVELT is distributed here as source. Restore obtains the NuGet packages listed in the project files. Each package retains the license and notices delivered by its publisher. Offline WebHUD assets are bundled as described below.

| Dependency | Use | Terms listed by NuGet |
| --- | --- | --- |
| [Microsoft.IdentityModel.JsonWebTokens 8.23.0](https://www.nuget.org/packages/Microsoft.IdentityModel.JsonWebTokens/8.23.0) | Token validation and processing | MIT |
| [System.Security.Cryptography.ProtectedData 10.0.0](https://www.nuget.org/packages/System.Security.Cryptography.ProtectedData/10.0.0) | Current-user Windows DPAPI | MIT |
| [AvalonEdit 6.3.1.120](https://www.nuget.org/packages/AvalonEdit/6.3.1.120) | Native WPF source editor, syntax highlighting and search panel | MIT, AvalonEdit Contributors |
| [Markdig 1.6.0](https://www.nuget.org/packages/Markdig/1.6.0) | Render assistant Markdown in native WPF | BSD 2-Clause |
| [Whisper.net 1.9.1](https://www.nuget.org/packages/Whisper.net/1.9.1), Whisper.net.Runtime and Whisper.net.Runtime.Cuda.Windows | Local speech recognition with user-provided weights | MIT, see the packages for native component notices |
| [Vortice.MediaFoundation 3.8.3](https://www.nuget.org/packages/Vortice.MediaFoundation/3.8.3) | Windows Media Foundation recording and MP4 read-back | MIT |
| [NAudio.Core and NAudio.Wasapi 2.2.1](https://github.com/naudio/NAudio/releases/tag/v2.2.1) | Windows microphone capture | MIT |
| [AngleSharp 1.11.1](https://www.nuget.org/packages/AngleSharp/1.11.1) | Parse saved HTML before preparing the bounded local preview | MIT |
| [Microsoft.CodeAnalysis.CSharp 5.9.0](https://www.nuget.org/packages/Microsoft.CodeAnalysis.CSharp/5.9.0) and Microsoft.CodeAnalysis.Common | Parse bounded C# source locally; no emit, execution, analyzers, project evaluation or reference resolution | MIT |
| [Microsoft.Web.WebView2 1.0.4370.26](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4370.26) | Embedded Windows renderer for the saved page preview | Microsoft license in package `LICENSE.txt`, with third-party notices in `NOTICE.txt` |
| [System.Speech 10.0.15](https://www.nuget.org/packages/System.Speech/10.0.15) | Optional Windows SAPI voice controls | MIT |
| [org.k2fsa.sherpa.onnx 1.13.8](https://www.nuget.org/packages/org.k2fsa.sherpa.onnx/1.13.8) | Optional local voice runtime | Apache-2.0 |
| [Microsoft.NET.Test.Sdk 17.14.1](https://www.nuget.org/packages/Microsoft.NET.Test.Sdk/17.14.1) | Automated test execution | MIT |
| [xUnit.net 2.9.3](https://www.nuget.org/packages/xunit/2.9.3) and [xUnit runner 3.1.5](https://www.nuget.org/packages/xunit.runner.visualstudio/3.1.5) | Test framework and runner | Apache-2.0. The transitive [xunit.abstractions 2.0.3 package](https://www.nuget.org/packages/xunit.abstractions/2.0.3) lists a separate legacy license reference. |

The resolved dependency graph also includes Microsoft IdentityModel, .NET and Visual Studio test platform packages and [Newtonsoft.Json](https://www.nuget.org/packages/Newtonsoft.Json/13.0.3), which list MIT terms in their NuGet manifests. Run `dotnet list KYNOVELT.slnx package --include-transitive` after restore to inspect the resolved package versions.

The .NET SDK, Windows Desktop runtime, and locally installed applications such as Codex and Claude Code are obtained separately and retain their upstream terms. A future binary distribution will require reviewing and including the notices for what it actually ships. [Native Codex notes](NATIVE_CODEX.md#installation-and-user-flow)

## Offline WebHUD assets

The desktop copies the bundled JavaScript and accompanying MIT notices into its output. Optional speech model artifacts have their own terms and require separate review for redistribution.

| Asset | Retained notice |
| --- | --- |
| three.js | [LICENSE-three.txt](../src/KYNOVELT.Desktop/WebHud/ai-core/LICENSE-three.txt) |
| Monaco Editor | [LICENSE-monaco.txt](../src/KYNOVELT.Desktop/WebHud/monaco/LICENSE-monaco.txt) |
| xterm.js | [LICENSE-xterm.txt](../src/KYNOVELT.Desktop/WebHud/xterm/LICENSE-xterm.txt) |

## Saved page preview dependencies

AngleSharp ships separately through NuGet. Revision `268dc077bf8a2aa435c2373a40b452c446e24109` is recorded in the 1.11.1 package manifest. Package SHA-256 `4106BF8AFD184D05D104727FA408264E6483045975BDC374177BD4FC6ECDA40F`. [NuGet package](https://www.nuget.org/packages/AngleSharp/1.11.1)

The WebView2 SDK provides the managed control and native loader. Preview uses the separately installed Microsoft Edge WebView2 Runtime. Package SHA-256 `1C0DACAC84B70109B3FD42F90C53A0BA942ABC3A87590D7A4E0CCD86E4A06CF4`. A future binary distribution needs to review the applicable SDK and runtime redistribution terms and carry the notices it ships. [WebView2 SDK](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4370.26) · [Runtime distribution](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution)

## AvalonEdit notice

AvalonEdit `6.3.1.120` records upstream revision `862415d51eddc9eac93f462dbc522ffbf929cd52`. The NuGet package SHA-256 observed in this checkout is `8AC3E5AA2BB6178D92CBE72C7900A683FAB0AEE66A8EAFA481611C444DBEE3E3`. The package declares no NuGet dependencies for its selected Windows target and uses the Windows Desktop framework.

~~~text
MIT License

Copyright (c) AvalonEdit Contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
~~~
