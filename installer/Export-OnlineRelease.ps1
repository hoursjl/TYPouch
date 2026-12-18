<#
.SYNOPSIS
Create GitHub Release manifests and component archives from a verified package stage.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][version]$Version,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [version]$ComponentVersion,
    [string]$ModelRoot,
    [string]$OcrManifest,
    [string]$OcrArchive
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($Version.Build -lt 0 -or $Version.Revision -ge 0 -or
    ($ComponentVersion -and ($ComponentVersion.Build -lt 0 -or $ComponentVersion.Revision -ge 0))) {
    throw 'Release and component versions must have three numeric parts.'
}
if ($ComponentVersion -and (!$ModelRoot -or !$OcrManifest -or !$OcrArchive)) {
    throw 'Component export requires verified model and OCR inputs.'
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$utf8 = [Text.UTF8Encoding]::new($false)
$destination = Join-Path $OutputDirectory "TYPouch-$Version-online"
if (Test-Path -LiteralPath $destination) { throw "Online release output already exists: $destination" }
$stage = $destination + '.pending-' + [Guid]::NewGuid().ToString('N')
$componentsPath = Join-Path $stage 'components'
$appPath = Join-Path $stage 'app'
New-Item -ItemType Directory -Path $appPath | Out-Null

function Get-ReleaseAsset([string]$Path) {
    $file = Get-Item -LiteralPath $Path
    if ($file.Length -le 0 -or $file.Length -gt 512MB) { throw "Unsupported release asset size: $Path" }
    $digest = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Output "STAGE=online-asset NAME=$($file.Name) BYTES=$($file.Length) SHA256=$digest" | Out-Host
    [ordered]@{ name = $file.Name; bytes = $file.Length; sha256 = $digest }
}

function Write-Catalog([string]$Path, [System.Collections.IDictionary]$Catalog) {
    [IO.File]::WriteAllText($Path, ($Catalog | ConvertTo-Json -Depth 8) + "`n", $utf8)
}

function Add-PackToArchive([IO.Compression.ZipArchive]$Archive, [string]$ModelRoot, [string]$Id) {
    $root = Join-Path $ModelRoot $Id
    $manifest = Join-Path $root 'model.json'
    $metadata = [IO.File]::ReadAllText($manifest) | ConvertFrom-Json
    foreach ($relative in ($metadata.files + @('model.json'))) {
        $name = $relative.Replace('\', '/')
        $entry = $Archive.CreateEntry("$Id/$name", [IO.Compression.CompressionLevel]::Optimal)
        # Use a fixed ZIP timestamp so unchanged model packs stay reproducible.
        $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
        $inputFile = [IO.File]::OpenRead((Join-Path $root $relative))
        try {
            $entryStream = $entry.Open()
            try { $inputFile.CopyTo($entryStream) }
            finally { $entryStream.Dispose() }
        } finally { $inputFile.Dispose() }
    }
}

$installer = Join-Path $OutputDirectory "TYPouch-$Version-Light-Setup-win-x64.exe"
$app = [ordered]@{ schema = 1; channel = 'stable'; version = "$Version"; installer = (Get-ReleaseAsset $installer) }
Write-Catalog (Join-Path $appPath 'typouch-update-win-x64.json') $app

if (!$ComponentVersion) {
    [IO.Directory]::Move($stage, $destination)
    Write-Output "STAGE=online-release-complete VERSION=$Version DIRECTORY=$destination"
    return
}

New-Item -ItemType Directory -Path $componentsPath | Out-Null
$components = [ordered]@{}
$ocrDestination = Join-Path $componentsPath "TYPouch-ocr-$ComponentVersion-win-x64.zip"
Copy-Item -LiteralPath $OcrArchive -Destination $ocrDestination
$components['ocr'] = [ordered]@{ version = "$ComponentVersion"; archive = (Get-ReleaseAsset $ocrDestination)
    manifestSha256 = (Get-FileHash -LiteralPath $OcrManifest -Algorithm SHA256).Hash.ToLowerInvariant() }

$runtimeDigest = (Get-FileHash -LiteralPath (Join-Path $modelRoot 'runtime/model.json') -Algorithm SHA256).Hash.ToLowerInvariant()
foreach ($id in @('opus-mt-en-zh', 'opus-mt-zh-en')) {
    $archivePath = Join-Path $componentsPath "TYPouch-$id-$ComponentVersion-win-x64.zip"
    Write-Output "STAGE=online-component-archive ID=$id VERSION=$ComponentVersion"
    $archive = [IO.Compression.ZipFile]::Open($archivePath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        Add-PackToArchive $archive $modelRoot $id
        Add-PackToArchive $archive $modelRoot 'runtime'
    } finally { $archive.Dispose() }
    $components[$id] = [ordered]@{ version = "$ComponentVersion"; archive = (Get-ReleaseAsset $archivePath)
        manifestSha256 = (Get-FileHash -LiteralPath (Join-Path $modelRoot "$id/model.json") -Algorithm SHA256).Hash.ToLowerInvariant()
        runtimeSha256 = $runtimeDigest }
}
Write-Catalog (Join-Path $componentsPath 'typouch-components-win-x64.json') ([ordered]@{ schema = 1; components = $components })
[IO.Directory]::Move($stage, $destination)
Write-Output "STAGE=online-release-complete VERSION=$Version DIRECTORY=$destination"
