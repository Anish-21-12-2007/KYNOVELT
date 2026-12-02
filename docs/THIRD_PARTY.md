# Third-party notices

KYNOVELT is distributed here as source. Restore obtains the NuGet packages listed in the project files. This repository contains no bundled dependency binaries. Each package retains the license and notices delivered by its publisher.

| Dependency | Use | Terms listed by NuGet |
| --- | --- | --- |
| [Microsoft.IdentityModel.JsonWebTokens 8.23.0](https://www.nuget.org/packages/Microsoft.IdentityModel.JsonWebTokens/8.23.0) | Token validation and processing | MIT |
| [System.Security.Cryptography.ProtectedData 10.0.0](https://www.nuget.org/packages/System.Security.Cryptography.ProtectedData/10.0.0) | Current-user Windows DPAPI | MIT |
| [Microsoft.NET.Test.Sdk 17.14.1](https://www.nuget.org/packages/Microsoft.NET.Test.Sdk/17.14.1) | Automated test execution | MIT |
| [xUnit.net 2.9.3](https://www.nuget.org/packages/xunit/2.9.3) and [xUnit runner 3.1.5](https://www.nuget.org/packages/xunit.runner.visualstudio/3.1.5) | Test framework and runner | Apache-2.0. The transitive [xunit.abstractions 2.0.3 package](https://www.nuget.org/packages/xunit.abstractions/2.0.3) lists a separate legacy license reference. |

The resolved dependency graph also includes Microsoft IdentityModel, .NET and Visual Studio test platform packages and [Newtonsoft.Json](https://www.nuget.org/packages/Newtonsoft.Json/13.0.3), which list MIT terms in their NuGet manifests. Run `dotnet list KYNOVELT.slnx package --include-transitive` after restore to inspect the resolved package versions.

The .NET SDK, Windows Desktop runtime, and locally installed applications such as Codex and Claude Code are obtained separately and retain their upstream terms. A future binary distribution will require reviewing and including the notices for what it actually ships. [Native Codex notes](NATIVE_CODEX.md#installation-and-user-flow)
