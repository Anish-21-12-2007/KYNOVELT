function Get-PackageDestination([string]$RepoRoot, [string]$OutputDir) {
    Assert-PhysicalPath $RepoRoot
    $dist = Join-Path $RepoRoot 'dist'
    if (Test-Path -LiteralPath $dist) { Assert-PhysicalPath $dist }
    if (!$OutputDir) { $OutputDir = 'KYNOVELT-v2.0.0-win-x64' }
    $value = $OutputDir.Replace('/', '\')
    $leaf = [IO.Path]::GetFileName($value)
    if ($leaf.Length -gt 70 -or $leaf -notmatch '\AKYNOVELT-(?:v[0-9]+\.[0-9]+\.[0-9]+-)?win-x64(?:-[a-z0-9]+(?:[._-][a-z0-9]+)*)?\z') { throw 'Expected a KYNOVELT win-x64 release label.' }
    $full = Join-Path $dist $leaf
    if ($value -notin $leaf, "dist\$leaf", $full) { throw 'Output must be a direct child of this repository''s dist directory.' }
    return $full
}

function Assert-NewPackagePath([string]$Path) {
    foreach ($candidate in $Path, "$Path.zip") {
        if (Test-Path -LiteralPath $candidate) { throw 'Output already exists. Choose a fresh release label; nothing will be replaced.' }
    }
}

function New-PackageScratch([string]$Parent) {
    Assert-PhysicalPath $Parent
    $path = Join-Path $Parent ('.kp-' + [Guid]::NewGuid().ToString('N'))
    (New-Item -ItemType Directory -Path $path -ErrorAction Stop).FullName
}

function Remove-PackageScratch([string]$Parent, [string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::GetDirectoryName($full) -ine [IO.Path]::GetFullPath($Parent) -or [IO.Path]::GetFileName($full) -cnotmatch '\A\.kp-[0-9a-f]{32}\z') {
        throw 'Refusing cleanup outside the owned scratch directory.'
    }
    Assert-PhysicalPath $full
    function Remove-ScratchEntry([IO.FileSystemInfo]$Item) {
        if ($Item -is [IO.DirectoryInfo] -and !($Item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            foreach ($child in $Item.GetFileSystemInfos()) { Remove-ScratchEntry $child }
        }
        $Item.Delete()
    }
    Remove-ScratchEntry ([IO.DirectoryInfo]::new($full))
}

function Copy-PackageSupplements([string]$App, [string]$Cache, $Policy) {
    Assert-PhysicalPath $App
    [void](New-Item -ItemType Directory -Path (Join-Path $App 'licenses') -ErrorAction Stop)
    foreach ($name in $Policy.Copies.Keys) {
        $source = $Policy.Copies[$name]
        if ($source.StartsWith('@')) { $source = Join-Path (Join-Path $PSScriptRoot 'notices') $source.Substring(1) }
        elseif (![IO.Path]::IsPathRooted($source)) { $source = Join-Path $Cache $source }
        Assert-PhysicalPath $source
        Assert-PackageStreams $source $name
        $path = Join-Path $App $name
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
        $inputStream = [IO.File]::OpenRead($source)
        try {
            $output = [IO.File]::Open($path, 'CreateNew', 'Write', 'None')
            try { $inputStream.CopyTo($output) } finally { $output.Dispose() }
        } finally { $inputStream.Dispose() }
    }
}

function Invoke-PackagePublish([string]$Project, [string]$Stage, [string]$App, [string]$Cache) {
    Assert-PhysicalPath $Project
    Assert-PhysicalPath $Cache
    $sdk = (Get-Command dotnet.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $temp = Join-Path $Stage 'tmp'
    [void][IO.Directory]::CreateDirectory($temp)
    $config = Join-Path $Stage 'nuget.config'
    [IO.File]::WriteAllText($config, '<configuration><packageSources><clear/></packageSources></configuration>')
    $settings = @{
        DOTNET_CLI_HOME = $Stage; DOTNET_CLI_TELEMETRY_OPTOUT = '1'; DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
        DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'; DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'; DOTNET_NOLOGO = '1'
        TEMP = $temp; TMP = $temp; NUGET_PACKAGES = (Join-Path $Stage 'packages'); NUGET_SCRATCH = $temp
        NUGET_HTTP_CACHE_PATH = (Join-Path $Stage 'http'); NUGET_PLUGINS_CACHE_PATH = (Join-Path $Stage 'plugins'); NUGET_CERT_REVOCATION_MODE = 'offline'
    }
    $previous = @{}
    try {
        foreach ($key in $settings.Keys) {
            $previous.Add($key, [Environment]::GetEnvironmentVariable($key, 'Process'))
            [Environment]::SetEnvironmentVariable($key, $settings[$key], 'Process')
        }
        $arguments = @('publish', $Project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--disable-build-servers',
            '--artifacts-path', (Join-Path $Stage 'build'), '-o', $App, '--source', $Cache, "-p:RestoreConfigFile=$config",
            '-p:NuGetAudit=false', '-p:PublishReadyToRun=false', '-p:DebugType=None', '-p:DebugSymbols=false',
            '-p:CopyOutputSymbolsToPublishDirectory=false', '-p:PublishReferencesDocumentationFiles=false', '-p:GenerateRuntimeConfigDevFile=false')
        & $sdk @arguments | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Offline desktop publish failed (exit $LASTEXITCODE)." }
    } finally {
        foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process') }
    }
}

function Test-PackageBundle([string]$Bundle, $Policy) {
    Assert-PhysicalPath $Bundle
    $manifest = Get-CheckedPayload $Bundle $Policy ([IO.Path]::GetFileName($Bundle))
    $hash = Test-PackageArchive "$Bundle.zip" $manifest
    [pscustomobject]@{ Archive = "$Bundle.zip"; Entries = $manifest.Count; SHA256 = $hash }
}

function Move-CheckedPackage([string]$RepoRoot, [string]$Stage, [string]$Destination, [string]$Hash) {
    $Destination = Get-PackageDestination $RepoRoot $Destination
    $dist = [IO.Path]::GetDirectoryName($Destination)
    if ([IO.Path]::GetDirectoryName($Stage) -ine $dist -or [IO.Path]::GetFileName($Stage) -cnotmatch '\A\.kp-[0-9a-f]{32}\z') { throw 'Not an owned release stage.' }
    $zip = Join-Path $Stage 'package.zip'
    $extracted = Join-Path $Stage 'extracted'
    Assert-PhysicalPath $extracted
    Assert-PhysicalPath $zip
    [IO.File]::Move($zip, "$Destination.zip")
    try { [IO.Directory]::Move($extracted, $Destination) } catch {
        try {
            Assert-PhysicalPath "$Destination.zip"
            Assert-PhysicalPath $Stage
            if ((Get-PackageHash "$Destination.zip") -cne $Hash) { throw 'ZIP changed after promotion.' }
            [IO.File]::Move("$Destination.zip", $zip)
        } catch { Write-Warning 'Sibling promotion interrupted. Inspect the ZIP; no existing directory was removed.' }
        throw
    }
}

function New-KynoveltPackage([string]$RepoRoot, [string]$OutputDir, [string]$Cache, [scriptblock]$Publish) {
    $destination = Get-PackageDestination $RepoRoot $OutputDir
    Assert-NewPackagePath $destination
    $policy = Get-PackagePolicy $RepoRoot
    $dist = [IO.Path]::GetDirectoryName($destination)
    [void][IO.Directory]::CreateDirectory($dist)
    $stage = New-PackageScratch $dist
    try {
        $app = Join-Path $stage 'app'
        [void][IO.Directory]::CreateDirectory($app)
        & $Publish (Join-Path $RepoRoot 'src/KYNOVELT.Desktop/KYNOVELT.Desktop.csproj') $stage $app $Cache
        Copy-PackageSupplements $app $Cache $policy
        $manifest = Get-CheckedPayload $app $policy ([IO.Path]::GetFileName($destination)) (Join-Path $stage 'reviewed-hud')
        $zip = Join-Path $stage 'package.zip'
        Write-PackageArchive $zip $manifest
        $extracted = Join-Path $stage 'extracted'
        $hash = Test-PackageArchive $zip $manifest $extracted
        Assert-NewPackagePath $destination
        Move-CheckedPackage $RepoRoot $stage $destination $hash
        [pscustomobject]@{ Archive = "$destination.zip"; Entries = $manifest.Count; SHA256 = $hash }
    } finally {
        try { Remove-PackageScratch $dist $stage } catch { Write-Warning "Could not finish safe cleanup of owned scratch: $stage" }
    }
}
