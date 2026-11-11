<#
.SYNOPSIS
Build an unpacked test directory and a versioned offline Windows installer.
.PARAMETER ModelDirectory
Local root containing runtime, opus-mt-en-zh and opus-mt-zh-en model packs.
Use only officially tested packs supplied by the maintainer. Every declared file
is checked against model.json SHA-256 hashes; no downloads or inference are run.
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$WorkDirectory,
    [string]$ModelDirectory,
    [ValidateSet('Unpacked', 'Installer', 'All')]
    [string]$Format = 'All',
    [string]$CompilerPath,
    [switch]$KeepWork
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath($PSScriptRoot)
# Windows PowerShell 5 initializes PSScriptRoot after advanced parameter defaults.
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = Join-Path $repoRoot 'dist' }
# Keep build fixtures on the project drive, including when TEMP points to C:.
if ([string]::IsNullOrWhiteSpace($WorkDirectory)) { $WorkDirectory = Join-Path $repoRoot 'third-party-tests-temp\pkg' }
$outputRoot = [IO.Path]::GetFullPath($OutputDirectory)
$workRoot = [IO.Path]::GetFullPath($WorkDirectory)
$project = Join-Path $repoRoot 'src\TYSearch.App\TYSearch.App.csproj'
$productNotices = Join-Path $repoRoot 'THIRD-PARTY-NOTICES.txt'
$changeLog = Join-Path $repoRoot 'CHANGELOG.md'
$userGuide = Join-Path $repoRoot 'USER_GUIDE.md'
$installerScript = Join-Path $repoRoot 'installer\TYsearch.iss'
$engineRoot = Join-Path $repoRoot 'vendor\Everything'

function Test-Within([string]$Candidate, [string]$Parent) {
    return $Candidate.Equals($Parent, [StringComparison]::OrdinalIgnoreCase) -or
        $Candidate.StartsWith($Parent.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
}

# Check every ancestor before reading a file; never traverse a junction or symbolic link.
function Assert-NoReparsePath([string]$Path) {
    $ancestors = [Collections.Generic.List[string]]::new()
    for ($current = [IO.Path]::GetFullPath($Path); $current; $current = [IO.Path]::GetDirectoryName($current)) {
        $ancestors.Add($current)
    }
    $paths = $ancestors.ToArray()
    [Array]::Reverse($paths)
    foreach ($ancestor in $paths) {
        $item = Get-Item -LiteralPath $ancestor -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Model packs cannot contain reparse points: $ancestor"
        }
    }
}

function Get-SafeModelFile([string]$Root, [string]$Relative) {
    if ([string]::IsNullOrWhiteSpace($Relative) -or [IO.Path]::IsPathRooted($Relative) -or
        $Relative -match '[\p{C}<>:"|?*]') { throw "Unsafe model file path: $Relative" }
    $parts = $Relative -split '[\\/]'
    foreach ($part in $parts) {
        if ($part -in @('', '.', '..') -or $part.EndsWith('.') -or $part.EndsWith(' ') -or
            $part -match '^(?i:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]|CONIN\$|CONOUT\$)(?:\.|$)') {
            throw "Unsafe model file path: $Relative"
        }
    }
    $full = [IO.Path]::GetFullPath((Join-Path $Root ($Relative.Replace('/', '\'))))
    if (-not (Test-Within $full $Root) -or $full -eq $Root) { throw 'Model file escapes its pack.' }
    Assert-NoReparsePath $full
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { throw "Missing model file: $Relative" }
    return $full
}

function Assert-PackTree([string]$Root) {
    Assert-NoReparsePath $Root
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        foreach ($item in Get-ChildItem -LiteralPath $pending.Pop() -Force) {
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Model packs cannot contain reparse points: $($item.FullName)"
            }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
        }
    }
}

function Get-ValidatedModelPacks([string]$Directory) {
    if ([string]::IsNullOrWhiteSpace($Directory)) { throw 'ModelDirectory cannot be empty.' }
    $root = [IO.Path]::GetFullPath($Directory)
    if ($root -notmatch '^[a-zA-Z]:\\' -or
        [IO.DriveInfo]::new([IO.Path]::GetPathRoot($root)).DriveType -eq [IO.DriveType]::Network) {
        throw 'ModelDirectory must be a local directory.'
    }
    Assert-NoReparsePath $root
    foreach ($id in @('runtime', 'opus-mt-en-zh', 'opus-mt-zh-en')) {
        $packRoot = Join-Path $root $id
        if (-not (Test-Path -LiteralPath $packRoot -PathType Container)) { throw "Missing required model pack: $id" }
        Write-Output "STAGE=validate-model ID=$id" | Out-Host
        Assert-PackTree $packRoot
        $metadataPath = Get-SafeModelFile $packRoot 'model.json'
        $stream = [IO.File]::Open($metadataPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            if ($stream.Length -eq 0 -or $stream.Length -gt 16777216) { throw "Invalid model.json size: $id" }
            $metadataBytes = New-Object byte[] ([int]$stream.Length)
            $offset = 0
            while ($offset -lt $metadataBytes.Length) {
                $count = $stream.Read($metadataBytes, $offset, $metadataBytes.Length - $offset)
                if ($count -eq 0) { throw "Incomplete model.json: $id" }
                $offset += $count
            }
        } finally { $stream.Dispose() }
        $metadataJson = [Text.UTF8Encoding]::new($false, $true).GetString($metadataBytes)
        if ($metadataJson.StartsWith([string][char]0xFEFF, [StringComparison]::Ordinal)) { $metadataJson = $metadataJson.Substring(1) }
        # ConvertFrom-Json unwraps singleton arrays; require the actual JSON root to be an object.
        if (-not $metadataJson.TrimStart().StartsWith('{', [StringComparison]::Ordinal)) { throw "model.json must be an object: $id" }
        $metadata = ConvertFrom-Json -InputObject $metadataJson
        if ($metadata -isnot [pscustomobject] -or $metadata.id -cne $id -or
            $metadata.files -isnot [Array] -or $metadata.files.Count -eq 0 -or
            $metadata.checksums -isnot [pscustomobject]) { throw "Invalid model.json Files/Checksums/ID: $id" }
        $checksumMap = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
        $checksumPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($property in $metadata.checksums.PSObject.Properties) {
            $file = Get-SafeModelFile $packRoot $property.Name
            if ($property.Value -isnot [string] -or $property.Value -notmatch '\A[0-9a-fA-F]{64}\z' -or
                -not $checksumPaths.Add($file)) { throw "Invalid or duplicate checksum: $id/$($property.Name)" }
            $checksumMap.Add($property.Name, $property.Value)
        }
        if ($checksumMap.Count -ne $metadata.files.Count) { throw "Files/Checksums count mismatch: $id" }
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $entries = [Collections.Generic.List[object]]::new()
        foreach ($relative in $metadata.files) {
            if ($relative -isnot [string] -or $relative -ieq 'model.json') { throw "Invalid declared file: $id" }
            $source = Get-SafeModelFile $packRoot $relative
            if (-not $seen.Add($source) -or -not $checksumMap.ContainsKey($relative)) { throw "Duplicate file or missing exact checksum: $id/$relative" }
            $expected = $checksumMap[$relative]
            if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $expected) { throw "Model SHA256 mismatch: $id/$relative" }
            $entries.Add([pscustomobject]@{ Relative=$relative.Replace('\', '/'); Source=$source; SHA256=$expected })
            if ($entries.Count % 100 -eq 0) { Write-Output "STAGE=validate-model ID=$id HASHED=$($entries.Count)/$($metadata.files.Count)" | Out-Host }
        }
        Write-Output "STAGE=validate-model ID=$id HASHED=$($entries.Count)/$($metadata.files.Count) COMPLETE=true" | Out-Host
        [pscustomobject]@{ Id=$id; Root=$packRoot; Entries=$entries; MetadataBytes=$metadataBytes }
    }
}

if ((Test-Within $workRoot $repoRoot) -and -not (Test-Within $workRoot (Join-Path $repoRoot 'third-party-tests-temp'))) {
    throw 'WorkDirectory inside the project must be under third-party-tests-temp.'
}
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw "Missing project: $project" }
if (-not (Test-Path -LiteralPath $productNotices -PathType Leaf)) { throw 'Missing product THIRD-PARTY-NOTICES.txt.' }
if (-not (Test-Path -LiteralPath $changeLog -PathType Leaf)) { throw 'Missing CHANGELOG.md.' }
if (-not (Test-Path -LiteralPath $userGuide -PathType Leaf)) { throw 'Missing USER_GUIDE.md.' }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET 8 SDK is required.' }
if ([string]::IsNullOrWhiteSpace($ModelDirectory)) { throw 'ModelDirectory is required: distributions must support offline translation.' }
[xml]$projectXml = [IO.File]::ReadAllText($project)
$version = [string]$projectXml.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'App project Version must be major.minor.patch.' }
if ([IO.File]::ReadAllText($userGuide) -notmatch ('(?m)^适用版本：\s*' + [regex]::Escape($version) + '\s*$')) {
    throw 'USER_GUIDE.md must be reviewed and updated to the current app version before packaging.'
}

$modelPacks = @(Get-ValidatedModelPacks $ModelDirectory)
Assert-PackTree $engineRoot
$engineMetadata = Get-Content -LiteralPath (Join-Path $engineRoot 'manifest.json') -Raw | ConvertFrom-Json
foreach ($name in @('Everything.exe', 'Everything.lng', 'License.txt', 'Everything-Setup.exe')) {
    $file = Get-SafeModelFile $engineRoot $name
    $expected = [string]$engineMetadata.files.$name
    if ($expected -notmatch '\A[0-9a-fA-F]{64}\z' -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $expected) {
        throw "Bundled index integrity failed: $name"
    }
}
$directoryName = "TYsearch-$version-win-x64-unpacked"
$installerName = "TYsearch-$version-Setup-win-x64.exe"
if ($Format -ne 'Unpacked') {
    if ([string]::IsNullOrWhiteSpace($CompilerPath)) {
        $compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        if ($compiler) { $CompilerPath = $compiler.Source }
        elseif ($env:INNO_SETUP_COMPILER) { $CompilerPath = $env:INNO_SETUP_COMPILER }
        else { $CompilerPath = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe' }
    }
    if (-not (Test-Path -LiteralPath $CompilerPath -PathType Leaf)) { throw 'Inno Setup 6 compiler required; pass -CompilerPath or INNO_SETUP_COMPILER.' }
    $CompilerPath = [IO.Path]::GetFullPath($CompilerPath)
}

# A new isolated publish prevents old bin files or local data entering the payload.
$stage = Join-Path $workRoot ('p-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
if (Test-Within $outputRoot $stage) { throw 'OutputDirectory cannot be inside the temporary staging folder.' }
$publish = Join-Path $stage 'publish'
$payload = Join-Path $stage 'payload'
New-Item -ItemType Directory -Path $stage, $payload, $outputRoot -Force | Out-Null
$publishLog = Join-Path $stage 'publish.log'
Write-Output "STAGE=publish RID=win-x64 SELF_CONTAINED=true WORK=$stage"
Write-Output "PUBLISH_LOG=$publishLog"

$publishArgs = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '--artifacts-path', (Join-Path $stage 'build'), '-o', $publish, '--nologo',
    '-p:UseAppHost=true', '-p:PublishSingleFile=false', '-p:PublishTrimmed=false',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-p:Deterministic=true', '-p:ContinuousIntegrationBuild=true',
    "-p:PathMap=$repoRoot=/_/src")
& dotnet @publishArgs 2>&1 | Tee-Object -FilePath $publishLog | ForEach-Object { Write-Output $_ }
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE). Log: $publishLog" }
foreach ($required in @('TYSearch.exe', 'TYSearch.dll', 'TYSearch.deps.json', 'TYSearch.runtimeconfig.json',
        'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'PresentationFramework.dll', 'USER_GUIDE.md', 'CHANGELOG.md')) {
    if (-not (Test-Path -LiteralPath (Join-Path $publish $required) -PathType Leaf)) {
        throw "Self-contained publish is incomplete: $required"
    }
}

Write-Output 'STAGE=stage-payload'
$publishPrefix = $publish.TrimEnd('\') + '\'
foreach ($file in Get-ChildItem -LiteralPath $publish -File -Recurse) {
    $relative = $file.FullName.Substring($publishPrefix.Length)
    # Product translation helpers are allowed by exact path, never by script extension.
    $include = $relative -match '^[^\\]+\.dll$' -or
        $relative -match '^[a-z]{2,3}(?:-[a-zA-Z0-9]{2,8})*\\[^\\]+\.resources\.dll$' -or
        $relative -in @('TYSearch.exe', 'TYSearch.deps.json', 'TYSearch.runtimeconfig.json',
            'TYSearch.dll.config', 'LICENSE.txt', 'ThirdPartyNotices.txt', 'CHANGELOG.md', 'USER_GUIDE.md',
            'Runtime\translate_worker.py', 'Runtime\catalog.json')
    if (-not $include) { continue }
    $destination = Join-Path $payload $relative
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($destination)) -Force | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $destination
}

# Product notices live at the source root; include this exact file independently of publish content.
Copy-Item -LiteralPath $productNotices -Destination (Join-Path $payload 'THIRD-PARTY-NOTICES.txt')

# Copy the exact pinned upstream components, never arbitrary developer binaries.
New-Item -ItemType Directory -Path (Join-Path $payload 'engine') | Out-Null
foreach ($name in @('Everything.exe', 'Everything.lng', 'License.txt', 'Everything-Setup.exe')) {
    $destination = Join-Path $payload ('engine\' + $name)
    Copy-Item -LiteralPath (Get-SafeModelFile $engineRoot $name) -Destination $destination
    if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne [string]$engineMetadata.files.$name) {
        throw "Bundled index changed during packaging: $name"
    }
}

# Copy only validated declarations, retaining the exact validated metadata snapshot.
foreach ($pack in $modelPacks) {
    $destinationRoot = Join-Path $payload ('data\models\' + $pack.Id)
    New-Item -ItemType Directory -Path $destinationRoot -Force | Out-Null
    Write-Output "STAGE=copy-model ID=$($pack.Id) FILES=$($pack.Entries.Count)"
    $copied = 0
    foreach ($entry in $pack.Entries) {
        $source = Get-SafeModelFile $pack.Root $entry.Relative
        $destination = Join-Path $destinationRoot $entry.Relative
        New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($destination)) -Force | Out-Null
        Copy-Item -LiteralPath $source -Destination $destination
        if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $entry.SHA256) {
            throw "Model changed after validation: $($pack.Id)/$($entry.Relative)"
        }
        $copied++
        if ($copied % 100 -eq 0) { Write-Output "STAGE=copy-model ID=$($pack.Id) COPIED=$copied/$($pack.Entries.Count)" }
    }
    [IO.File]::WriteAllBytes((Join-Path $destinationRoot 'model.json'), $pack.MetadataBytes)
    Write-Output "STAGE=copy-model ID=$($pack.Id) COMPLETE=true"
}

$utf8 = New-Object Text.UTF8Encoding($false)
[IO.File]::WriteAllText((Join-Path $payload 'portable.marker'), "TYsearch portable`n", $utf8)
$portableNotes = @'
TYsearch unpacked development/test distribution

Start TYSearch.exe from a writable folder. No .NET or Python installation is required.
Translation is offline only; runtime and both model directions are included.
The official Everything engine and its initialization component are bundled.
Existing compatible indexing services are reused without changing their configuration.

With portable.marker, all settings, skins, logs and models are in data/ beside the EXE.
The per-user installer retains this layout and preserves personal data on upgrade.
Disable autostart before moving this unpacked directory.
Formal releases use the versioned Setup EXE. No ZIP is generated.
SHA256SUMS.txt covers the original payload, excluding this manifest itself.
'@
[IO.File]::WriteAllText((Join-Path $payload 'UNPACKED.txt'), ($portableNotes -replace "`r`n", "`n") + "`n", $utf8)
Copy-Item -LiteralPath $changeLog -Destination (Join-Path $payload 'CHANGELOG.md') -Force
$notes = [IO.File]::ReadAllText($changeLog) -replace '(?m)^#{1,6}\s*', ''
[IO.File]::WriteAllText((Join-Path $payload 'RELEASE-NOTES.txt'), $notes, [Text.UTF8Encoding]::new($true))

function Get-PayloadNames {
    [string[]]$names = @(Get-ChildItem -LiteralPath $payload -File -Recurse | ForEach-Object {
        $_.FullName.Substring($payload.Length + 1).Replace('\', '/')
    })
    [Array]::Sort($names, [StringComparer]::Ordinal)
    return $names
}
$hashLines = foreach ($name in Get-PayloadNames) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $payload $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $name"
}
[IO.File]::WriteAllText((Join-Path $payload 'SHA256SUMS.txt'), ($hashLines -join "`n") + "`n", $utf8)

# Publish a clean directory for testing, never an archive.
if ($Format -ne 'Installer') {
    $unpacked = Join-Path $outputRoot $directoryName
    $pending = $unpacked + '.pending-' + [Guid]::NewGuid().ToString('N')
    New-Item -ItemType Directory -Path $pending | Out-Null
    foreach ($entry in Get-ChildItem -LiteralPath $payload -Force) {
        Copy-Item -LiteralPath $entry.FullName -Destination $pending -Recurse
    }
    if (Test-Path -LiteralPath $unpacked) {
        Assert-NoReparsePath $unpacked
        # Retain previous test data instead of deleting an existing unpacked tree.
        Move-Item -LiteralPath $unpacked -Destination ($unpacked + '.previous-' + [Guid]::NewGuid().ToString('N'))
    }
    Move-Item -LiteralPath $pending -Destination $unpacked
    Write-Output "STAGE=unpacked-complete DIRECTORY=$unpacked VERSION=$version"
}
if ($Format -ne 'Unpacked') {
    Write-Output "STAGE=installer-start VERSION=$version"
    $compilerOutput = Join-Path $stage 'installer-output'
    New-Item -ItemType Directory -Path $compilerOutput | Out-Null
    $compilerArgs = @('/Qp', "/DAppVersion=$version", "/DPayloadDirectory=$payload", "/DOutputDirectory=$compilerOutput", $installerScript)
    & $CompilerPath @compilerArgs 2>&1 | Tee-Object -FilePath (Join-Path $stage 'installer.log') | ForEach-Object { Write-Output $_ }
    if ($LASTEXITCODE -ne 0) { throw "Installer compile failed ($LASTEXITCODE). Work: $stage" }
    $builtInstaller = Join-Path $compilerOutput $installerName
    if (-not (Test-Path -LiteralPath $builtInstaller -PathType Leaf)) { throw 'Installer compiler produced no expected EXE.' }
    $destination = Join-Path $outputRoot $installerName
    $pendingInstaller = $destination + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    Copy-Item -LiteralPath $builtInstaller -Destination $pendingInstaller
    if (Test-Path -LiteralPath $destination -PathType Leaf) { [IO.File]::Replace($pendingInstaller, $destination, [NullString]::Value) }
    else { [IO.File]::Move($pendingInstaller, $destination) }
    $digest = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
    [IO.File]::WriteAllText(($destination + '.sha256'), "$digest  $installerName`n", $utf8)
    Write-Output "STAGE=installer-complete EXE=$destination VERSION=$version BYTES=$((Get-Item -LiteralPath $destination).Length) SHA256=$digest"
}
if (-not $KeepWork) {
    $resolvedStage = [IO.Path]::GetFullPath($stage)
    if (-not (Test-Within $resolvedStage $workRoot) -or
        [IO.Path]::GetFileName($resolvedStage) -notmatch '^TYsearch-package-[0-9a-f]{32}$') {
        throw 'Refusing to clean a path outside this packaging run.'
    }
    Remove-Item -LiteralPath $resolvedStage -Recurse -Force
}
