[CmdletBinding(DefaultParameterSetName = 'Plan')]
param(
    [ValidateSet('Release')][string]$Configuration = 'Release',
    [ValidateSet('win-x64')][string]$Runtime = 'win-x64',
    [string]$OutputDir = '',
    [Parameter(ParameterSetName = 'Build')][switch]$FinalBuild,
    [Parameter(ParameterSetName = 'Verify')][switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'packaging/Package.Policy.ps1')
. (Join-Path $PSScriptRoot 'packaging/Package.Transaction.ps1')
$repoRoot = Split-Path -Parent $PSScriptRoot
$destination = Get-PackageDestination $repoRoot $OutputDir
if ($VerifyOnly) {
    Test-PackageBundle $destination (Get-PackagePolicy $repoRoot)
} elseif ($FinalBuild) {
    $cache = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages'
    New-KynoveltPackage $repoRoot $destination $cache (Get-Item Function:Invoke-PackagePublish).ScriptBlock
} else {
    Write-Host "Plan only: $Configuration $Runtime -> $destination (new bundle only). No files written."
    Write-Host 'Use -VerifyOnly for read-back, or -FinalBuild only after release authorization.'
}
