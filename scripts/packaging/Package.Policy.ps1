Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Assert-PhysicalPath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if ($full -notmatch '^[A-Z]:\\') { throw 'A local, non-reparse filesystem path is required.' }
    $ancestors = [Collections.Generic.Stack[string]]::new()
    for ($part = $full; $part; $part = [IO.Path]::GetDirectoryName($part)) { $ancestors.Push($part) }
    while ($ancestors.Count) {
        if ([IO.File]::GetAttributes($ancestors.Pop()) -band [IO.FileAttributes]::ReparsePoint) {
            throw 'A reparse point is not allowed in a package path.'
        }
    }
}

function Get-PackageHash([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Get-VendorHudPins {
    $pins = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $pins.Add('WebHud/ai-core/LICENSE-three.txt', '8B378EBE60E2FE500158CB0AC71CB5E8B7D92953C2ABCC63A0EB90499653B5BC')
    $pins.Add('WebHud/ai-core/three.core.js', '99E9E389BBD2F85DC7AD919E9B18379BD334697EC734DEF3DD11BCB8CB5143AC')
    $pins.Add('WebHud/ai-core/three.module.js', '42E39D95661ABC0BFF7115E02EA261B17ADE073FA4F265715B658B86F250DE96')
    $pins.Add('WebHud/monaco/LICENSE-monaco.txt', '33E4FF1A06EF62BA21788EA162564EE8165269A24A9CE6EF301837447EAB0AC6')
    $pins.Add('WebHud/monaco/ThirdPartyNotices-monaco.txt', '5B40EB9E046E24E28148B7CEBF91CE346BF839EB4CFDCD3BD21140AF2B3512BB')
    $pins.Add('WebHud/xterm/LICENSE-xterm.txt', 'B569F629D00F2626A8100DF2A1798210535621E42164DFD426A6FE5AAC7B0CCD')
    return ,$pins
}

function Assert-PackageStreams([string]$Path, [string]$Name, [switch]$AllowVendorZone) {
    $hasDefault = $false
    foreach ($stream in (Get-Item -LiteralPath $Path -Stream '*' -ErrorAction Stop)) {
        if ($stream.Stream -ceq ':$DATA') { $hasDefault = $true; continue }
        if (!$AllowVendorZone -or $stream.Stream -cne 'Zone.Identifier') { throw "Unexpected alternate stream: $Name" }
    }
    if (!$hasDefault) { throw "Missing unnamed data stream: $Name" }
}

function Read-PinnedVendorHud([string]$Path, [string]$Name, [string]$NewFile) {
    $pins = Get-VendorHudPins
    if (!$pins.ContainsKey($Name)) { throw 'Not a reviewed vendor HUD asset.' }
    Assert-PhysicalPath $Path
    $inputStream = [IO.File]::Open($Path, 'Open', 'Read', 'Read')
    try {
        Assert-PhysicalPath $Path
        if ([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]'Directory, Hidden, System, ReparsePoint') { throw "Invalid vendor asset identity: $Name" }
        Assert-PackageStreams $Path $Name -AllowVendorZone
        if ((Get-FileHash -InputStream $inputStream -Algorithm SHA256).Hash -cne $pins[$Name]) { throw "Pinned vendor bytes differ: $Name" }
        if ($NewFile) {
            Assert-PhysicalPath ([IO.Path]::GetDirectoryName($NewFile))
            $inputStream.Position = 0
            $output = [IO.File]::Open($NewFile, 'CreateNew', 'Write', 'None')
            try { $inputStream.CopyTo($output) } finally { $output.Dispose() }
            Assert-PackageStreams $NewFile $Name
            if ((Get-PackageHash $NewFile) -cne $pins[$Name]) { throw "Vendor staging read-back differs: $Name" }
        }
    } finally { $inputStream.Dispose() }
}

function Get-PackagePolicy([string]$RepoRoot) {
    $files = [Collections.Generic.Dictionary[string,bool]]::new([StringComparer]::Ordinal)
    $pins = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $copies = @{}
    $launcher = Join-Path $PSScriptRoot 'Start-KYNOVELT.bat'
    Assert-PhysicalPath $launcher
    $copies.Add('Start-KYNOVELT.bat', $launcher)
    $pins.Add('Start-KYNOVELT.bat', (Get-PackageHash $launcher))
    $packages = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $cultures = 'cs','de','es','fr','it','ja','ko','pl','pt-BR','ru','tr','zh-Hans','zh-Hant'
    foreach ($line in [IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'win-x64.files'))) {
        if (!$line -or $line.StartsWith('#')) { continue }
        if ($line.StartsWith('{culture}/')) {
            foreach ($culture in $cultures) { $files.Add($line.Replace('{culture}', $culture), $true) }
        } else { $files.Add($line.TrimStart('?'), !$line.StartsWith('?')) }
    }
    foreach ($line in [IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'notice-files.txt'))) {
        if (!$line -or $line.StartsWith('#')) { continue }
        $relative, $source, $hash = $line.Split('|')
        $name = "licenses/$relative"
        $files.Add($name, $true)
        $pins.Add($name, $hash)
        $copies.Add($name, $source)
        [void]$packages.Add($relative.Substring(0, $relative.LastIndexOf('/')))
    }
    foreach ($name in 'THIRD_PARTY.md','COMPONENTS.md') {
        $source = if ($name -eq 'THIRD_PARTY.md') { Join-Path $RepoRoot 'docs/THIRD_PARTY.md' } else { Join-Path $PSScriptRoot $name }
        Assert-PhysicalPath $source
        $files.Add("licenses/$name", $true)
        $pins.Add("licenses/$name", (Get-PackageHash $source))
        $copies.Add("licenses/$name", $source)
    }
    $hud = [Collections.Generic.Dictionary[string,bool]]::new([StringComparer]::Ordinal)
    foreach ($name in $files.Keys) { if ($name.StartsWith('WebHud/')) { $hud.Add($name.Substring(7), $true) } }
    $sourceHud = Join-Path $RepoRoot 'src/KYNOVELT.Desktop/WebHud'
    $tree = Get-PackageTree $sourceHud $hud
    $vendorPins = Get-VendorHudPins
    $vendorSources = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($name in $tree.Keys) {
        $key = "WebHud/$name"; $path = $tree[$name].FullName
        if ($vendorPins.ContainsKey($key)) {
            Read-PinnedVendorHud $path $key
            $vendorSources.Add($key, $path)
            $pins.Add($key, $vendorPins[$key])
        } else {
            Assert-PackageStreams $path $key
            $pins.Add($key, (Get-PackageHash $path))
        }
    }
    if ($vendorSources.Count -ne $vendorPins.Count) { throw 'Incomplete reviewed vendor HUD set.' }
    [pscustomobject]@{ Files = $files; Pins = $pins; Copies = $copies; Packages = $packages; VendorSources = $vendorSources }
}

function Get-PackageTree([string]$Root, $Allowed) {
    Assert-PhysicalPath $Root
    $directories = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in $Allowed.Keys) {
        for ($cut = $name.LastIndexOf('/'); $cut -ge 0; $cut = $name.LastIndexOf('/')) {
            $name = $name.Substring(0, $cut)
            if (!$directories.Add($name)) { break }
        }
    }
    $found = [Collections.Generic.Dictionary[string,IO.FileInfo]]::new([StringComparer]::Ordinal)
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push('')
    while ($pending.Count) {
        $prefix = $pending.Pop()
        $dir = [IO.DirectoryInfo]::new([IO.Path]::Combine($Root, $prefix))
        Assert-PhysicalPath $dir.FullName
        foreach ($item in $dir.GetFileSystemInfos()) {
            $name = $prefix + $item.Name
            if ($item.Attributes -band [IO.FileAttributes]'ReparsePoint, Hidden, System') { throw 'Unapproved filesystem attributes in package tree.' }
            if ($item -is [IO.DirectoryInfo]) {
                if (!$directories.Contains($name)) { throw "An unlisted directory is not distributable: $name" }
                $pending.Push("$name/")
            } else {
                if (!$Allowed.ContainsKey($name)) { throw "An unlisted file is not distributable: $name" }
                $found.Add($name, $item)
            }
        }
    }
    foreach ($name in $Allowed.Keys) {
        if ($Allowed[$name] -and !$found.ContainsKey($name)) { throw "Missing required package file: $name" }
    }
    return ,$found
}

function Test-PackageDependencies([string]$App, $Policy, [string]$ReleaseLabel) {
    $deps = [IO.File]::ReadAllText((Join-Path $App 'KYNOVELT.Desktop.deps.json')) | ConvertFrom-Json
    $rid = '.NETCoreApp,Version=v10.0/win-x64'
    if ($deps.runtimeTarget.name -cne $rid -or !$deps.targets.$rid) { throw 'Expected a .NET 10 win-x64 dependency graph.' }
    foreach ($roslyn in 'Microsoft.CodeAnalysis.Common/5.9.0','Microsoft.CodeAnalysis.CSharp/5.9.0') {
        if (!$deps.targets.$rid.PSObject.Properties[$roslyn]) { throw 'The reviewed Roslyn runtime dependency is missing.' }
    }
    if ($ReleaseLabel -match '\AKYNOVELT-v(?<version>[0-9]+\.[0-9]+\.[0-9]+)-win-x64') {
        $versionPattern = '\AKYNOVELT\.Desktop/' + [regex]::Escape($Matches.version) + '(?:-[0-9A-Za-z.-]+)?\z'
        if (!($deps.targets.$rid.PSObject.Properties.Name -cmatch $versionPattern)) { throw 'Desktop project version does not match the release label.' }
    }
    foreach ($entry in $deps.targets.$rid.PSObject.Properties) {
        if (!('runtime','native','resources','runtimeTargets' | Where-Object { $entry.Value.PSObject.Properties[$_] })) { continue }
        $library = $deps.libraries.PSObject.Properties[$entry.Name]
        if (!$library) { throw 'A shipped dependency has no library record.' }
        $id = $entry.Name -replace '^runtimepack\.', ''
        switch ($library.Value.type) {
            'project' { if ($id -notmatch '^KYNOVELT\.(Desktop|Core|Providers|Security|Storage|Tools|Voice)/') { throw 'Unexpected project dependency.' } }
            'reference' { if ($id -cnotmatch '^Microsoft\.Web\.WebView2\.(Core|Wpf|WinForms)/1\.0\.4370\.26$') { throw 'Unreviewed assembly reference.' } }
            default { if (!$Policy.Packages.Contains($id)) { throw 'A shipped dependency has no reviewed notice policy.' } }
        }
    }
    $config = ([IO.File]::ReadAllText((Join-Path $App 'KYNOVELT.Desktop.runtimeconfig.json')) | ConvertFrom-Json).runtimeOptions
    if ($config.tfm -cne 'net10.0' -or $config.includedFrameworks.name -notcontains 'Microsoft.NETCore.App' -or
        $config.includedFrameworks.name -notcontains 'Microsoft.WindowsDesktop.App' -or $config.PSObject.Properties['additionalProbingPaths']) {
        throw 'Expected a self-contained Windows Desktop runtime without private probing paths.'
    }
}

function Get-CheckedPayload([string]$App, $Policy, [string]$ReleaseLabel, [string]$VendorStage) {
    $tree = Get-PackageTree $App $Policy.Files
    if ($VendorStage) {
        Assert-PhysicalPath ([IO.Path]::GetDirectoryName($VendorStage))
        [void](New-Item -ItemType Directory -Path $VendorStage -ErrorAction Stop)
        foreach ($name in $Policy.VendorSources.Keys) {
            Read-PinnedVendorHud $tree[$name].FullName $name
            $copy = Join-Path $VendorStage $name.Replace('/', '_')
            Read-PinnedVendorHud $Policy.VendorSources[$name] $name $copy
            $tree[$name] = [IO.FileInfo]::new($copy)
        }
    }
    $manifest = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $credentials = '(?i)-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----|\b(?:sk-[\w-]{16,}|AIza[\w-]{30,}|gh[pousr]_[\w]{20,}|github_pat_[\w]{20,}|AKIA[A-Z0-9]{16}\b|eyJ[\w-]{10,}\.[\w-]{10,}\.[\w-]{10,}|Bearer\s+[\w.=-]{16,})'
    $sensitive = $credentials + '|(?i)(?:api[_-]?key|access[_-]?token|refresh[_-]?token|client[_-]?secret|password)["'']?\s*[:=]\s*["''][^"''\s]{8,}|[a-z]:[\\/]+Users[\\/]+[^\\/\s"<>]+|\bAI_REFERENCES[\\/]'
    foreach ($name in $tree.Keys) {
        $file = $tree[$name]
        if ($file.Length -le 0 -or $file.Length -gt 128MB) { throw "Unexpected size: $name" }
        Assert-PackageStreams $file.FullName $name
        $hash = Get-PackageHash $file.FullName
        if ($Policy.Pins.ContainsKey($name) -and $hash -cne $Policy.Pins[$name]) { throw "Reviewed content differs: $name" }
        if ($file.Extension -in '.dll','.exe') {
            $reader = [IO.BinaryReader]::new($file.OpenRead())
            try {
                if ($file.Length -lt 68 -or $reader.ReadUInt16() -ne 0x5a4d) { throw "Invalid binary header: $name" }
                $reader.BaseStream.Position = 60; $offset = $reader.ReadUInt32()
                if ($offset -lt 64 -or $offset -gt $file.Length - 4) { throw "Invalid PE offset: $name" }
                $reader.BaseStream.Position = $offset
                if ($reader.ReadUInt32() -ne 0x4550) { throw "Invalid PE header: $name" }
            } finally { $reader.Dispose() }
            if ($name -cmatch '^KYNOVELT\.[A-Za-z]+\.(dll|exe)$') {
                $raw = [IO.File]::ReadAllBytes($file.FullName)
                if ([regex]::IsMatch([Text.Encoding]::ASCII.GetString($raw), $credentials) -or
                    [regex]::IsMatch([Text.Encoding]::Unicode.GetString($raw), $credentials) -or
                    [regex]::IsMatch([Text.Encoding]::Unicode.GetString($raw, 1, $raw.Length - 1), $credentials)) {
                    throw "Credential signature in first-party image: $name (contents withheld)."
                }
            }
        } elseif (!$name.StartsWith('licenses/') -or $name -eq 'licenses/THIRD_PARTY.md') {
            if ($file.Length -gt 32MB -or [regex]::IsMatch([IO.File]::ReadAllText($file.FullName), $sensitive)) { throw "Sensitive or oversized text: $name (contents withheld)." }
        }
        $manifest.Add($name, [pscustomobject]@{ Path = $file.FullName; Length = $file.Length; Hash = $hash })
    }
    Test-PackageDependencies $App $Policy $ReleaseLabel
    return ,$manifest
}

function Write-PackageArchive([string]$Path, $Manifest) {
    $stream = [IO.File]::Open($Path, 'CreateNew', 'Write', 'None')
    try {
        $zip = [IO.Compression.ZipArchive]::new($stream, 'Create', $true)
        try {
            foreach ($name in ($Manifest.Keys | Sort-Object)) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $Manifest[$name].Path, $name, 'Optimal')
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
}

function Test-PackageArchive([string]$Path, $Manifest, [string]$ExtractTo) {
    Assert-PhysicalPath $Path
    if ($ExtractTo) {
        Assert-PhysicalPath ([IO.Path]::GetDirectoryName($ExtractTo))
        [void](New-Item -ItemType Directory -Path $ExtractTo -ErrorAction Stop)
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $buffer = [byte[]]::new(65536)
    try {
        if ($zip.Entries.Count -ne $Manifest.Count) { throw 'ZIP entry count differs.' }
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName
            if (!$Manifest.ContainsKey($name) -or !$seen.Add($name) -or ($entry.ExternalAttributes -band 0x410) -or
                ((($entry.ExternalAttributes -shr 16) -band 0xf000) -notin 0,0x8000)) { throw 'Unexpected ZIP path, duplicate or non-regular entry.' }
            $expected = $Manifest[$name]
            if ($entry.Length -ne $expected.Length) { throw "ZIP length differs: $name" }
            $inputStream = $entry.Open()
            $sha = [Security.Cryptography.SHA256]::Create()
            $output = $null
            try {
                if ($ExtractTo) {
                    $file = [IO.Path]::GetFullPath([IO.Path]::Combine($ExtractTo, $name))
                    if (!$file.StartsWith($ExtractTo + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'ZIP entry escapes extraction.' }
                    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
                    $output = [IO.File]::Open($file, 'CreateNew', 'Write', 'None')
                }
                $remaining = $expected.Length
                while ($remaining -gt 0) {
                    $read = $inputStream.Read($buffer, 0, [int][Math]::Min([long]$buffer.Length, $remaining))
                    if (!$read) { throw 'Short ZIP entry.' }
                    [void]$sha.TransformBlock($buffer, 0, $read, $buffer, 0)
                    if ($output) { $output.Write($buffer, 0, $read) }
                    $remaining -= $read
                }
                [void]$sha.TransformFinalBlock($buffer, 0, 0)
                if ($inputStream.ReadByte() -ne -1 -or [BitConverter]::ToString($sha.Hash).Replace('-', '') -cne $expected.Hash) { throw "ZIP bytes differ: $name" }
            } finally { if ($output) { $output.Dispose() }; $sha.Dispose(); $inputStream.Dispose() }
            if ($ExtractTo -and (Get-PackageHash $file) -cne $expected.Hash) { throw "Extracted bytes differ: $name" }
        }
    } finally { $zip.Dispose() }
    Get-PackageHash $Path
}
