[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('policy-only','build-and-verify','build-verify-and-upload')][string]$Operation)

$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$stage = Split-Path -Parent $source
if ([IO.Path]::GetFileName($source) -cne 'source' -or [IO.Path]::GetFileName($stage) -cnotmatch '\Akp-host-[0-9a-f]{32}\z' -or
    [IO.Path]::GetDirectoryName($stage) -ine [Environment]::GetFolderPath('LocalApplicationData')) { throw 'Expected a disposable hosted package stage.' }

$report = @{ passed = $false; checks = @(); message = ''; sha256 = $null }
try {
    [IO.File]::Open((Join-Path $stage 'worker.started'), 'CreateNew', 'Write', 'None').Dispose()
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or ![Environment]::Is64BitProcess) { throw 'Expected a non-admin x64 process.' }
    if ((Get-ExecutionPolicy -Scope Process) -ne 'Undefined' -or (Get-ExecutionPolicy) -notin 'RemoteSigned','Unrestricted') { throw 'Effective PowerShell policy is not suitable.' }
    Set-Location -LiteralPath $source
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    $env:DOTNET_NOLOGO = '1'
    $sdk = dotnet --version
    if ($LASTEXITCODE -ne 0 -or $sdk -cne '10.0.404') { throw 'Expected the installed SDK 10.0.404; no roll-forward.' }
    $runtimes = dotnet --list-runtimes
    if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect installed runtimes.' }
    foreach ($framework in 'Microsoft.NETCore.App','Microsoft.WindowsDesktop.App') {
        if (!($runtimes -cmatch ('^' + [regex]::Escape($framework) + ' 10\.0\.15 \['))) { throw "Missing $framework 10.0.15." }
    }
    $cache = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages'
    dotnet restore .\src\KYNOVELT.Desktop\KYNOVELT.Desktop.csproj --runtime win-x64 -p:SelfContained=true -p:RuntimeFrameworkVersion=10.0.15 --source https://api.nuget.org/v3/index.json --packages $cache --artifacts-path (Join-Path $stage 'restore') -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw 'Failed to prime the user package cache from the public NuGet feed.' }
    .\scripts\Package-Kynovelt.ps1
    $report.checks = @(.\scripts\packaging\Test-Packaging.ps1)
    $report.message = 'Policy fixture only; SDK 10.0.404 and both 10.0.15 runtimes checked. No real ZIP.'
    if ($Operation -cin 'build-and-verify','build-verify-and-upload') {
        $built = .\scripts\Package-Kynovelt.ps1 -FinalBuild
        $verified = .\scripts\Package-Kynovelt.ps1 -VerifyOnly
        $archive = Get-Item -LiteralPath 'dist/KYNOVELT-v2.0.1-win-x64.zip'
        $digest = (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256).Hash
        if ($built.SHA256 -cne $digest -or $verified.SHA256 -cne $digest -or $built.Entries -ne $verified.Entries) { throw 'Package read-back mismatch.' }
        $bundle = Join-Path $archive.DirectoryName $archive.BaseName
        $image = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $bundle 'KYNOVELT.Desktop.exe'))
        if ($image.ProductVersion -cne '2.0.1' -or $image.FileVersion -cne '2.0.1.0') { throw 'Packaged EXE version mismatch.' }
        $config = Get-Content -Raw -LiteralPath (Join-Path $bundle 'KYNOVELT.Desktop.runtimeconfig.json') | ConvertFrom-Json
        foreach ($framework in $config.runtimeOptions.includedFrameworks) {
            if ($framework.version -cne '10.0.15') { throw 'Packaged runtime version mismatch.' }
        }
        $line = [Text.Encoding]::ASCII.GetBytes("$($digest.ToLowerInvariant())  $($archive.Name)`n")
        $checksum = [IO.File]::Open("$($archive.FullName).sha256", 'CreateNew', 'Write', 'None')
        try { $checksum.Write($line, 0, $line.Length) } finally { $checksum.Dispose() }
        $report.sha256 = $digest
        $report.message = "$($verified.Entries) verified files; $($archive.Length) ZIP bytes; SHA-256 $digest"
    }
    $report.passed = $true
} catch { $report.message = $_.Exception.Message }

$pending = Join-Path $stage 'result.pending'
[IO.File]::WriteAllText($pending, ($report | ConvertTo-Json -Compress))
[IO.File]::Move($pending, (Join-Path $stage 'result.json'))
