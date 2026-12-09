$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Package.Policy.ps1')
. (Join-Path $PSScriptRoot 'Package.Transaction.ps1')

function Assert-Test([bool]$Condition, [string]$Label) {
    if (!$Condition) { throw "Fixture failed: $Label" }
}
function Assert-Rejected([string]$CaseDescription, [scriptblock]$Operation, [string]$Expected) {
    try { & $Operation | Out-Null } catch {
        if ($_.Exception.Message -notmatch $Expected) { throw "Wrong failure for $CaseDescription : $($_.Exception.Message)" }
        return
    }
    throw "Did not reject: $CaseDescription"
}
function Write-FixtureText([string]$Path, [string]$Text) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    [IO.File]::WriteAllText($Path, $Text)
}
function Write-FixtureZip([string]$Path, [array]$Names, [array]$Values, [int]$FirstAttributes = 0) {
    $zip = [IO.Compression.ZipFile]::Open($Path, 'Create')
    try {
        for ($index = 0; $index -lt $Names.Count; $index++) {
            $entry = $zip.CreateEntry($Names[$index]); if ($index -eq 0) { $entry.ExternalAttributes = $FirstAttributes }
            $stream = $entry.Open()
            try { $bytes = [Text.Encoding]::ASCII.GetBytes($Values[$index]); $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
}

$fixture = New-PackageScratch $PSScriptRoot
try {
    $repo = Join-Path $fixture 'repo'
    $dist = Join-Path $repo 'dist'
    $outside = Join-Path $fixture 'unrelated'
    $sentinel = Join-Path $outside 'keep.txt'
    Write-FixtureText $sentinel 'must survive'
    Write-FixtureText (Join-Path $repo 'docs/THIRD_PARTY.md') 'Synthetic distribution fixture.'
    $desktop = Join-Path $repo 'src/KYNOVELT.Desktop'
    $vendorPins = Get-VendorHudPins
    $realDesktop = Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'src/KYNOVELT.Desktop'
    foreach ($relative in [IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'win-x64.files'))) {
        if ($vendorPins.ContainsKey($relative)) {
            $asset = Join-Path $desktop $relative
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($asset))
            Read-PinnedVendorHud (Join-Path $realDesktop $relative) $relative $asset
            Set-Content -LiteralPath $asset -Stream 'Zone.Identifier' -Value '[ZoneTransfer]'
        } elseif ($relative.StartsWith('WebHud/')) { Write-FixtureText (Join-Path $desktop $relative) 'Synthetic public HUD bytes.' }
    }
    $cache = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages'
    $policy = Get-PackagePolicy $repo
    $label = 'KYNOVELT-v2.0.1-win-x64'
    $destination = Get-PackageDestination $repo $label
    $libraries = @{'KYNOVELT.Desktop/2.0.1' = @{type='project'}; 'Microsoft.CodeAnalysis.Common/5.9.0' = @{type='package'}; 'Microsoft.CodeAnalysis.CSharp/5.9.0' = @{type='package'}; 'AngleSharp/1.11.1' = @{type='package'}}
    $target = @{}; foreach ($id in $libraries.Keys) { $target.Add($id, @{runtime=@{'fixture.dll'=@{}}}) }
    $rid = '.NETCoreApp,Version=v10.0/win-x64'
    $depsText = @{runtimeTarget=@{name=$rid}; targets=@{$rid=$target}; libraries=$libraries} | ConvertTo-Json -Depth 8 -Compress
    $configText = '{"runtimeOptions":{"tfm":"net10.0","includedFrameworks":[{"name":"Microsoft.NETCore.App"},{"name":"Microsoft.WindowsDesktop.App"}]}}'
    $publisher = {
        param($Project, $Stage, $App, $Cache)
        Assert-Test (@([IO.Directory]::EnumerateFileSystemEntries($App)).Count -eq 0) 'publisher starts empty'
        foreach ($name in $policy.Files.Keys) {
            if ($policy.Copies.ContainsKey($name)) { continue }
            if ($vendorPins.ContainsKey($name)) {
                $path = Join-Path $App $name
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
                [IO.File]::Copy((Join-Path $desktop $name), $path)
                Set-Content -LiteralPath $path -Stream 'Zone.Identifier' -Value '[ZoneTransfer]'
                continue
            }
            if ($name -match '\.(dll|exe)$') {
                $path = Join-Path $App $name
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
                $stub = [byte[]]::new(80); $stub[0] = 77; $stub[1] = 90; $stub[60] = 64; $stub[64] = 80; $stub[65] = 69
                [IO.File]::WriteAllBytes($path, $stub); continue
            }
            $text = if ($name.StartsWith('WebHud/')) { 'Synthetic public HUD bytes.' } elseif ($name -like '*.deps.json') { $depsText }
                elseif ($name -like '*.runtimeconfig.json') { $configText } else { 'public documentation' }
            Write-FixtureText (Join-Path $App $name) $text
        }
    }
    foreach ($bad in $outside,$repo,$dist,'..\dist\KYNOVELT-win-x64','dist\..\dist\KYNOVELT-win-x64','C:\','C:relative','\\host\share\KYNOVELT-win-x64','KYNOVELT-win-x64:ads','KYNOVELT-win-x64.','dist\*','AI_REFERENCES\KYNOVELT-win-x64') {
        Assert-Rejected 'caller path' { Get-PackageDestination $repo $bad } 'label|direct child|path'
    }
    [void](New-Item -ItemType Junction -Path $dist -Target $outside)
    Assert-Rejected 'linked dist' { Get-PackageDestination $repo $label } 'reparse'
    [IO.Directory]::Delete($dist, $false)
    $fail = { param($Project,$Stage,$App,$Cache); Write-FixtureText (Join-Path $App 'partial') 'partial'; throw 'fixture publish aborted' }
    Assert-Rejected 'interrupted publish' { New-KynoveltPackage $repo $label $cache $fail } 'fixture publish aborted'
    Assert-Test (!(Test-Path -LiteralPath $destination) -and !(Test-Path -LiteralPath "$destination.zip")) 'failed publish exposed no artifacts'
    $linkedOutput = { param($Project,$Stage,$App,$Cache); [void](New-Item -ItemType Junction -Path (Join-Path $App 'AI_REFERENCES') -Target $outside) }
    Assert-Rejected 'interrupted verification' { New-KynoveltPackage $repo $label $cache $linkedOutput } 'attributes|unlisted directory'
    Assert-Test (!(Test-Path -LiteralPath $destination) -and !(Test-Path -LiteralPath "$destination.zip")) 'failed verification exposed no artifacts'
    $intruder = Join-Path $desktop 'WebHud/AI_REFERENCES'
    [void](New-Item -ItemType Junction -Path $intruder -Target $outside)
    Assert-Rejected 'linked source content' { New-KynoveltPackage $repo $label $cache $fail } 'attributes|unlisted directory'
    [IO.Directory]::Delete($intruder, $false)
    Write-Output 'PASS: caller boundary, linked ancestors/source and failed publish.'

    $result = New-KynoveltPackage $repo $label $cache $publisher
    $independent = Test-PackageBundle $destination $policy
    foreach ($name in $vendorPins.Keys) {
        $source = Join-Path $desktop $name; $output = Join-Path $destination $name
        Assert-Test ([bool](Get-Item -LiteralPath $source -Stream 'Zone.Identifier')) 'fixture source mark preserved'
        Assert-PackageStreams $output $name
        Assert-Test ((Get-PackageHash $output) -ceq $vendorPins[$name]) 'independent vendor digest'
    }
    $unreviewed = Join-Path $desktop 'WebHud/ai-core/core.js'
    Set-Content -LiteralPath $unreviewed -Stream 'Zone.Identifier' -Value 'fixture'
    Assert-Rejected 'zone on another source file' { Get-PackagePolicy $repo } 'Unexpected alternate stream'
    [IO.File]::Delete($unreviewed); Write-FixtureText $unreviewed 'Synthetic public HUD bytes.'
    $sample = Join-Path $fixture 'sample.bin'
    $vendorName = 'WebHud/ai-core/three.module.js'
    Read-PinnedVendorHud (Join-Path $desktop $vendorName) $vendorName $sample
    Set-Content -LiteralPath $sample -Stream 'private' -Value 'fixture'
    Assert-Rejected 'unknown ADS on pinned bytes' { Read-PinnedVendorHud $sample $vendorName } 'Unexpected alternate stream'
    [IO.File]::Delete($sample); Write-FixtureText $sample 'not vendor bytes'
    Set-Content -LiteralPath $sample -Stream 'Zone.Identifier' -Value 'fixture'
    Assert-Rejected 'changed vendor bytes with zone' { Read-PinnedVendorHud $sample $vendorName } 'Pinned vendor bytes differ'
    $markedRelease = Join-Path $destination $vendorName
    Set-Content -LiteralPath $markedRelease -Stream 'Zone.Identifier' -Value 'fixture'
    Assert-Rejected 'even pinned final files cannot have ADS' { Get-CheckedPayload $destination $policy } 'Unexpected alternate stream'
    [IO.File]::Delete($markedRelease); Read-PinnedVendorHud (Join-Path $desktop $vendorName) $vendorName $markedRelease
    Write-Output 'PASS: exact six vendor streams materialized, source marks preserved; other ADS, changed bytes and marked final assets refused.'
    Assert-Test ($result.Entries -eq $policy.Files.Count -and $result.SHA256 -ceq $independent.SHA256) 'independent ZIP and folder readback'
    Assert-Rejected 'existing pair' { New-KynoveltPackage $repo $label $cache $fail } 'already exists'
    $other = Get-PackageDestination $repo 'KYNOVELT-win-x64-existing'
    Write-FixtureText "$other.zip" 'existing archive sentinel'
    Assert-Rejected 'existing ZIP only' { New-KynoveltPackage $repo $other $cache $fail } 'already exists'
    Assert-Test ([IO.File]::ReadAllText("$other.zip") -ceq 'existing archive sentinel') 'ZIP sentinel preserved'
    $collision = Get-PackageDestination $repo 'KYNOVELT-win-x64-collision'
    $staged = New-PackageScratch $dist
    try {
        $stagedZip = Join-Path $staged 'package.zip'
        [IO.File]::Copy($result.Archive, $stagedZip)
        [void][IO.Directory]::CreateDirectory((Join-Path $staged 'extracted'))
        Assert-NewPackagePath $collision
        Write-FixtureText (Join-Path $collision 'keep.txt') 'late directory sentinel'
        Assert-Rejected 'late sibling collision' { Move-CheckedPackage $repo $staged $collision $result.SHA256 } 'Move|exist|directory'
        Assert-Test (!(Test-Path -LiteralPath "$collision.zip") -and (Get-PackageHash $stagedZip) -ceq $result.SHA256) 'rolled back only our ZIP'
        Assert-Test ([IO.File]::ReadAllText((Join-Path $collision 'keep.txt')) -ceq 'late directory sentinel') 'competing folder remained untouched'
    } finally { Remove-PackageScratch $dist $staged }
    $notice = 'licenses/Microsoft.CodeAnalysis.CSharp/5.9.0/ThirdPartyNotices.rtf'
    $held = Join-Path $fixture 'notice.rtf'
    [IO.File]::Move((Join-Path $destination $notice), $held)
    Assert-Rejected 'missing Roslyn notice' { Get-PackageTree $destination $policy.Files } 'Missing required.*ThirdPartyNotices.rtf'
    [IO.File]::Move($held, (Join-Path $destination $notice))
    $badFile = Join-Path $destination 'WebHud/ai-core/workspace.kynovelt'
    foreach ($privateName in 'workspace.kynovelt','.env','auth.json','chatgpt.dpapi','personal.js','KYNOVELT.Desktop.pdb') {
        $badFile = Join-Path $destination "WebHud/ai-core/$privateName"
        Write-FixtureText $badFile 'fixture only'
        Assert-Rejected 'unlisted private or developer file' { Get-PackageTree $destination $policy.Files } 'unlisted file|attributes'
        [IO.File]::Delete($badFile)
    }
    $extra = Join-Path $destination 'AI_REFERENCES'
    [void][IO.Directory]::CreateDirectory($extra)
    Assert-Rejected 'owner tree' { Get-PackageTree $destination $policy.Files } 'unlisted directory'
    [IO.Directory]::Delete($extra, $false)
    $depPath = Join-Path $destination 'KYNOVELT.Desktop.deps.json'
    [IO.File]::WriteAllText($depPath, ('{"api_key":"sk-' + ('F' * 24) + '"}'))
    Assert-Rejected 'credential inside permitted metadata' { Get-CheckedPayload $destination $policy } 'Sensitive or oversized text'
    [IO.File]::WriteAllText($depPath, $depsText.Replace('AngleSharp/1.11.1','Unknown.Component/2.0.0'))
    Assert-Rejected 'unlicensed new dependency' { Test-PackageDependencies $destination $policy } 'no reviewed notice'
    [IO.File]::WriteAllText($depPath, $depsText)
    Assert-Rejected 'mislabelled release' { Test-PackageDependencies $destination $policy 'KYNOVELT-v9.9.9-win-x64' } 'version does not match'
    $image = Join-Path $destination 'KYNOVELT.Tools.dll'
    $original = [IO.File]::ReadAllBytes($image)
    [IO.File]::WriteAllBytes($image, [byte[]]($original + [Text.Encoding]::Unicode.GetBytes('sk-' + ('F' * 24))))
    Assert-Rejected 'embedded synthetic token' { Get-CheckedPayload $destination $policy } 'Credential signature'
    [IO.File]::WriteAllBytes($image, $original)
    Assert-Test ((Get-PackageHash $result.Archive) -ceq $result.SHA256) 'original archive preserved'
    Write-Output "PASS: $($result.Entries) synthetic entries, pinned legal texts, no overwrite, source privacy and dependency coverage."

    $samples = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($name in 'one.txt','two.txt') {
        $file = Join-Path $fixture $name; Write-FixtureText $file 'same'
        $samples.Add($name, [pscustomobject]@{ Path = $file; Length = 4L; Hash = (Get-PackageHash $file) })
    }
    $badZip = Join-Path $fixture 'bad.zip'
    foreach ($badName in '../two.txt','ONE.TXT','one.txt','private/auth.json','dir\two.txt') {
        Write-FixtureZip $badZip @('one.txt',$badName) @('same','same')
        Assert-Rejected 'malformed ZIP namespace' { Test-PackageArchive $badZip $samples } 'Unexpected ZIP'
        [IO.File]::Delete($badZip)
    }
    Write-FixtureZip $badZip @('one.txt','two.txt') @('diff','same')
    Assert-Rejected 'same-length ZIP tamper' { Test-PackageArchive $badZip $samples } 'ZIP bytes differ'
    [IO.File]::Delete($badZip)
    Write-FixtureZip $badZip @('one.txt','two.txt') @('same','same') 0x400
    Assert-Rejected 'linked ZIP entry' { Test-PackageArchive $badZip $samples } 'Unexpected ZIP'
    Assert-Test (([IO.Directory]::GetDirectories($dist,'.kp-*')).Count -eq 0) 'no leaked stages'
    Assert-Test ([IO.File]::ReadAllText($sentinel) -ceq 'must survive') 'unrelated data preserved'
    Write-Output 'PASS: ZIP traversal, aliases, duplicates, links and same-length corruption rejected. No desktop launch, account, restore or publish.'
} finally { Remove-PackageScratch $PSScriptRoot $fixture }
