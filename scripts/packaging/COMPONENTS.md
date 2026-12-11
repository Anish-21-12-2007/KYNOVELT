# Binary component notices: Windows x64

The licenses directory is organized by component and version. Read the actual license and third-party files beside each component. The three.js, Monaco, and xterm.js notices stay with their WebHud assets. No model weights or test packages are included.

- Roslyn CSharp and Common 5.9.0: copyright .NET Foundation and Contributors; package metadata also credits Microsoft Corporation. Each includes the upstream MIT text and its own unmodified NuGet ThirdPartyNotices.rtf. The build-only analyzers are not shipped.
- AngleSharp and AvalonEdit: upstream MIT texts; copyright 2013-2026 AngleSharp and AvalonEdit Contributors respectively. AvalonEdit also credits AlphaSierraPapa for the SharpDevelop Team in its package metadata.
- Microsoft IdentityModel: Microsoft Corporation, MIT. Microsoft.Extensions, System.Speech, Microsoft.Bcl.Cryptography, ProtectedData and the .NET / Windows Desktop runtimes carry their respective .NET terms and available package notices. The framework supplies the ProtectedData assembly.
- Markdig 1.6.0: Alexandre Mutel, BSD 2-Clause. The notice is pinned to the source revision recorded in the NuGet package.
- NAudio.Core and NAudio.Wasapi 2.2.1: Mark Heath and contributors, MIT. The notice comes from the v2.2.1 release source.
- WebView2 SDK and loader: the package's Microsoft LICENSE.txt and NOTICE.txt apply. The separately installed Edge WebView2 browser runtime is not shipped here.
- sherpa-onnx managed and win-x64 native: Copyright 2019-2023 Xiaomi Corporation; The Next-gen Kaldi development team. Apache License 2.0. The bundled ONNX Runtime DLL identifies itself as Microsoft ONNX Runtime 1.28.2; its MIT license and third-party notices are included separately.

## Sources for texts absent from the NuGet packages

These records are for provenance. Packaging does not download them. License text uses LF line endings; files supplied inside the NuGet packages are copied byte-for-byte.

- Roslyn: https://github.com/dotnet/roslyn/blob/35d9211b841e7613c1d2f8f5af6d628ace696c4c/License.txt
- AngleSharp: https://github.com/AngleSharp/AngleSharp/blob/268dc077bf8a2aa435c2373a40b452c446e24109/LICENSE
- AvalonEdit: https://github.com/icsharpcode/AvalonEdit/blob/862415d51eddc9eac93f462dbc522ffbf929cd52/LICENSE
- IdentityModel: https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/blob/8b16f418b3d587416d293e9ba34c5d310781cdb3/LICENSE.txt
- sherpa-onnx: https://github.com/k2-fsa/sherpa-onnx/blob/v1.13.8/LICENSE
- ONNX Runtime: https://github.com/microsoft/onnxruntime/blob/v1.28.2/LICENSE and https://github.com/microsoft/onnxruntime/blob/v1.28.2/ThirdPartyNotices.txt
