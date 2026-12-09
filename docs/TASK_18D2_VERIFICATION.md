# Task 18D.2 Windows isolation evaluation

7 December 2026. The Windows Home evaluation ran as a standard user on Windows 11 Home Single Language x64, build `26300`, with 15.7 GiB RAM, .NET SDK `10.0.404` and .NET runtime `10.0.15`. Windows Sandbox and its compute service were unavailable on this host. No VM was provisioned. [Windows Sandbox requirements](https://learn.microsoft.com/en-us/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-install)

**Decision.** The evaluation is complete on this host. Neither configuration met the requirements for an SDK build/test runner. Standard AppContainer failed the credential-isolation criterion. The less-privileged configuration successfully used the direct Roslyn compiler but could not start the SDK and MSBuild paths required for 18D.3.

## Independent observations

Each run used a new synthetic project, a host-only sibling file, a separate file readable by `ALL APPLICATION PACKAGES`, a disposable HKCU value, one DPAPI-encrypted dummy value, a loopback TCP listener and a current-user named pipe. The host compared a standard-user control with AppContainer and the package opt-out configuration. Temporary ACL grants applied only to synthetic files and folders, with no network capabilities granted. The suspended runner checked the app-container token bit before resuming and assigned each child to a kill-on-close Job Object.

| Check | Standard-user control | Standard AppContainer | AppContainer with package opt-out |
| --- | --- | --- | --- |
| Scratch input and output | Read and write | Read and write | Read and write |
| Host-only file and creation of sibling | Read and write | Both denied | Both denied |
| File open via the `ALL APPLICATION PACKAGES` grant | Read | Read | Denied |
| Synthetic host HKCU marker | Read | Security exception | Security exception |
| Host-created DPAPI CurrentUser dummy | Decrypted | **Decrypted on repeated runs** | Decrypt failed on repeated runs with `0x8007000E` |
| Inherited standard I/O and separate unpublished handle | Expected stdout recorded, marker not read via unpublished handle | Same | Same |
| Host loopback TCP and named pipe | Host confirmed both connections | Host confirmed neither connection | Host confirmed neither connection |
| Extra process with a one-process Job limit | No successful additional process | No successful additional process | No successful additional process |
| Direct Roslyn compile of a fixed C# library | Produced verified DLL | Produced verified DLL | Produced verified DLL |
| SDK build with the broker environment | NuGet initialization failure | Same NuGet failure | CLI and direct MSBuild failed on registry access |

Windows reported the AppContainer token bit for both container configurations. The dedicated LPAC token query returned Win32 error 87. The successful launch with the documented package opt-out and the differential read denial for the package-group fixture established the tested policy behavior. The loopback test used only local endpoints. AppContainer timed out on TCP, and the opt-out case failed socket initialization. Those observations leave general network egress and other credential services unverified. The DPAPI result concerns a fixture blob supplied to the child. No actual credential files or accounts were used. [Process creation attributes](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute)

## Toolchain compatibility and teardown

The ambient standard-user control restored and built the same package-free SDK project against an empty source list in 1.54 seconds with zero warnings and errors. Under the broker’s narrower environment, both the standard control and standard AppContainer reached NuGet and failed with `ConfigurationDefaults` and null `path1`. That comparison leaves the exact missing environment dependency unverified. The opt-out configuration failed earlier. The `dotnet` CLI attempted a Windows time-zone registry read during startup, and direct `MSBuild.dll` failed on a registry read in its logger. The registry ACLs stayed in place. Those runs produced no SDK artifact.

The direct compiler path used the installed Roslyn `5.9.0-1.26529.119` and one explicit .NET reference assembly. The host reopened each DLL and verified that the fixed fixture method returned 42. The repeat measured 0.31 s and 28.7 MiB peak job commit for the control, 0.35 s and 28.4 MiB for AppContainer, and 0.30 s and 28.3 MiB for the opt-out configuration. These are launch-to-exit samples on the development host. No SDK build/test suite, clean-machine deployment, reviewed input mirror, or general output import was accepted by this experiment.

The opt-out deadline check terminated a waiting child after 500 ms and reported zero active Job processes. The probe removed its synthetic registry marker and both disposable profiles. No matching probe process remained. Synthetic scratch files and diagnostic logs were retained for reproduction. The public Codex snapshot was read to compare its explicit filesystem policy and elevated identity/firewall provisioning. No setup scripts from it ran and no OS features or firewall rules were changed. [Existing containment decision](decisions/0013-git-and-build-containment.md)

## Evidence and regression

The local run kept its results under ignored `TestResults/18D2` and its fixtures and interop source in `Probe`. The relevant logs are `installed-toolchain-repeat.txt`, `installed-toolchain-verified.txt`, `ambient-control.txt`, `probe-build.txt`, and `policy-regression.trx`. The following commands document that run on the pinned SDK and runtime; the probe and logs are not shipped in a source checkout:

```powershell
dotnet build 'TestResults/18D2/Probe/IsolationProbe.csproj' --nologo
if ($LASTEXITCODE -ne 0) { throw 'Probe build failed' }
dotnet 'TestResults/18D2/Probe/bin/Debug/net10.0-windows/IsolationProbe.dll'
```

No KYNOVELT production source, solution projects or release tests changed. The 730-test saved-page preview baseline still matches the four recorded binary hashes. Nine focused typed-CLI and disabled-command regressions passed on that build without failures or skips. The probe build reported zero warnings and errors. [Frozen build hashes](SAVED_PAGE_PREVIEW_VERIFICATION.md#regression-and-administrator-reconciliation)

**Next gate.** Keep 18D.3 blocked until a backend passes the complete SDK build/test and isolation checks. A disposable Windows VM on a supported host is a separate candidate. The local direct-compiler result can inform a narrower toolchain design. General builds, tests, shells and native Codex turns stay disabled. Live model, reviewed screenshot reasoning and mixed-DPI acceptance remain separate. [Build containment decision](decisions/0013-git-and-build-containment.md)
