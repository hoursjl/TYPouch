<#
.SYNOPSIS
Build a versioned unpacked distribution and offline Windows installer.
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
    [string]$OcrDirectory,
    [ValidateSet('Test', 'Stable')]
    [string]$Channel = 'Stable',
    [ValidateSet('Full', 'Light', 'Both')]
    [string]$Variant = 'Light',
    [ValidateSet('Unpacked', 'Installer', 'All')]
    [string]$Format = 'All',
    [string]$CompilerPath,
    [switch]$OnlineRelease,
    [string]$ComponentVersion,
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
$project = Join-Path $repoRoot 'src\TYPouch.App\TYPouch.App.csproj'
$productNotices = Join-Path $repoRoot 'THIRD-PARTY-NOTICES.txt'
$changeLog = Join-Path $repoRoot 'CHANGELOG.md'
$userGuide = Join-Path $repoRoot 'USER_GUIDE.md'
$installerScript = Join-Path $repoRoot 'installer\TYPouch.iss'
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

function Write-ModelFilesInclude([object[]]$Packs, [string]$PayloadRoot, [string]$Destination) {
    $lines = [Collections.Generic.List[string]]::new()
    $metadata = [Collections.Generic.List[object]]::new()
    foreach ($pack in $Packs) {
        foreach ($entry in $pack.Entries) {
            $relative = ($pack.Id + '/' + $entry.Relative).Replace('/', '\')
            $metadata.Add([pscustomobject]@{ Relative=$relative; SHA256=$entry.SHA256; IsMetadata=$false })
        }
    }
    # Metadata is installed only after all payload files, including repairs, have been processed.
    foreach ($pack in $Packs) {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $digest = ([BitConverter]::ToString($sha.ComputeHash($pack.MetadataBytes))).Replace('-', '').ToLowerInvariant() }
        finally { $sha.Dispose() }
        $metadata.Add([pscustomobject]@{ Relative=($pack.Id + '\model.json'); SHA256=$digest; IsMetadata=$true })
    }
    foreach ($entry in $metadata) {
        $relative = $entry.Relative
        $source = Join-Path $PayloadRoot ('data\models\' + $relative)
        $directory = [IO.Path]::GetDirectoryName($relative)
        $pascalRelative = $relative.Replace("'", "''")
        $lines.Add(('Source: "{0}"; DestDir: "{{app}}\data\models\{1}"; Flags: ignoreversion uninsneveruninstall; Tasks: offlinetranslation; Check: NeedsModelFile(''{2}'', ''{3}'')' -f
            $source, $directory.Replace('{', '{{'), $pascalRelative, $entry.SHA256.ToLowerInvariant()))
    }
    [IO.File]::WriteAllLines($Destination, $lines, [Text.UTF8Encoding]::new($true))
}

if ((Test-Within $workRoot $repoRoot) -and -not (Test-Within $workRoot (Join-Path $repoRoot 'third-party-tests-temp'))) {
    throw 'WorkDirectory inside the project must be under third-party-tests-temp.'
}
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw "Missing project: $project" }
if (-not (Test-Path -LiteralPath $productNotices -PathType Leaf)) { throw 'Missing product THIRD-PARTY-NOTICES.txt.' }
if (-not (Test-Path -LiteralPath $changeLog -PathType Leaf)) { throw 'Missing CHANGELOG.md.' }
if (-not (Test-Path -LiteralPath $userGuide -PathType Leaf)) { throw 'Missing USER_GUIDE.md.' }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET 8 SDK is required.' }
if ($Variant -ne 'Light' -and [string]::IsNullOrWhiteSpace($ModelDirectory)) { throw 'ModelDirectory is required for Full distributions.' }
if ($OnlineRelease -and ($Channel -ne 'Stable' -or $Variant -eq 'Full' -or $Format -eq 'Unpacked')) {
    throw 'OnlineRelease requires the stable channel and a Light installer.'
}
if ($ComponentVersion -and (-not $OnlineRelease -or $ComponentVersion -notmatch '\A(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)\z')) {
    throw 'ComponentVersion requires OnlineRelease and a canonical major.minor.patch version.'
}
$exportComponents = $OnlineRelease -and ($Variant -eq 'Both' -or $ComponentVersion)
if ($exportComponents -and [string]::IsNullOrWhiteSpace($ModelDirectory)) {
    throw 'ModelDirectory is required when exporting component archives.'
}
[xml]$projectXml = [IO.File]::ReadAllText($project)
$previousVersion = $projectXml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$versionProperty = if ($Channel -eq 'Stable') { 'StableVersion' } else { 'TestVersion' }
$version = ([version]$projectXml.SelectSingleNode("/Project/PropertyGroup/$versionProperty").InnerText).ToString(3)
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'App project Version must be major.minor.patch.' }
# All installers from one invocation share the selected release version.
$projectText = [IO.File]::ReadAllText($project)
$values = @{ Version = $version; FileVersion = "$version.0"; AssemblyVersion = "$version.0";
    InformationalVersion = $version; ReleaseChannel = $Channel; ReleaseDate = (Get-Date -Format 'yyyy-MM-dd') }
$values[$versionProperty] = $version
foreach ($key in $values.Keys) { $projectText = [regex]::Replace($projectText, "<$key>[^<]*</$key>", "<$key>$($values[$key])</$key>") }
if ($projectText -cne [IO.File]::ReadAllText($project)) { [IO.File]::WriteAllText($project, $projectText, [Text.UTF8Encoding]::new($false)) }
if ($version -ne $previousVersion) {
    foreach ($document in @($userGuide, (Join-Path $repoRoot 'README.md'))) {
        $content = [IO.File]::ReadAllText($document).Replace($previousVersion, $version)
        [IO.File]::WriteAllText($document, $content, [Text.UTF8Encoding]::new($false))
    }
}
$notes = [IO.File]::ReadAllText($changeLog)
if ($notes -notmatch ('(?m)^## ' + [regex]::Escape($version) + ' ')) {
    $label = if ($Channel -eq 'Stable') { '正式版' } else { '测试版' }
    $entry = "## $version — $($values.ReleaseDate)（$label）`r`n`r`n- 本次构建沿用下方已记录的功能和修复；详细修改见后续条目。`r`n`r`n"
    $notes = $notes.Insert($notes.IndexOf('## '), $entry)
    [IO.File]::WriteAllText($changeLog, $notes, [Text.UTF8Encoding]::new($false))
}
Write-Output "CHANNEL=$Channel VERSION=$version"
if ([IO.File]::ReadAllText($userGuide) -notmatch ('(?m)^适用版本：\s*' + [regex]::Escape($version) + '\s*$')) {
    throw 'USER_GUIDE.md must be reviewed and updated to the current app version before packaging.'
}

$modelPacks = @()
if ($Variant -ne 'Light' -or $exportComponents) { $modelPacks = @(Get-ValidatedModelPacks $ModelDirectory) }
if ([string]::IsNullOrWhiteSpace($OcrDirectory)) { throw 'OcrDirectory is required for the bundled or optional offline OCR component.' }
$ocrRoot = [IO.Path]::GetFullPath($OcrDirectory)
if ($ocrRoot -notmatch '^[a-zA-Z]:\\' -or [IO.DriveInfo]::new([IO.Path]::GetPathRoot($ocrRoot)).DriveType -eq [IO.DriveType]::Network) {
    throw 'OcrDirectory must be local.'
}
Assert-PackTree $ocrRoot
$ocrManifestPath = Get-SafeModelFile $ocrRoot 'ocr-runtime.json'
if ((Get-Item -LiteralPath $ocrManifestPath).Length -gt 16777216) { throw 'OCR manifest is too large.' }
$ocrManifestBytes = [IO.File]::ReadAllBytes($ocrManifestPath)
$ocrMetadata = [Text.Encoding]::UTF8.GetString($ocrManifestBytes) | ConvertFrom-Json
if ($ocrMetadata.id -cne 'dual-ocr-v1-win-x64' -or $ocrMetadata.files -isnot [Array] -or $ocrMetadata.files.Count -eq 0) { throw 'Invalid OCR manifest.' }
$ocrPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
Write-Output "STAGE=validate-ocr FILES=$($ocrMetadata.files.Count)"
foreach ($entry in $ocrMetadata.files) {
    $source = Get-SafeModelFile $ocrRoot $entry.path
    if (-not $ocrPaths.Add($source) -or $entry.sha256 -notmatch '\A[0-9a-f]{64}\z' -or
        (Get-Item -LiteralPath $source).Length -ne $entry.bytes -or
        (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ine $entry.sha256) { throw "Invalid OCR file: $($entry.path)" }
}
foreach ($required in @('python.exe', 'python312._pth', 'site\rapidocr_onnxruntime\models\ch_PP-OCRv4_det_infer.onnx',
    'python312.dll', 'site\rapidocr_onnxruntime\models\ch_ppocr_mobile_v2.0_cls_infer.onnx',
    'site\rapidocr_onnxruntime\models\ch_PP-OCRv4_rec_infer.onnx', 'wx\plugin\wxocr.dll', 'wx\host\Weixin.exe', 'wx\host\runtime\mmmojo_64.dll')) {
    if (-not $ocrPaths.Contains((Get-SafeModelFile $ocrRoot $required))) { throw "Missing OCR component: $required" }
}
foreach ($file in Get-ChildItem -LiteralPath $ocrRoot -File -Recurse) {
    if ($file.FullName -ne $ocrManifestPath -and -not $ocrPaths.Contains($file.FullName)) { throw "Undeclared OCR file: $($file.Name)" }
}
# Screenshot OCR accepts PNG only; exclude unused video and AVIF codecs after input validation.
$ocrExcluded = @('site/cv2/opencv_videoio_ffmpeg4110_64.dll',
    'site/PIL/_avif.cp312-win_amd64.pyd', 'site/PIL/AvifImagePlugin.py')
$ocrPayloadEntries = @($ocrMetadata.files | Where-Object { $_.path.Replace('\', '/') -notin $ocrExcluded })
[long]$ocrExcludedBytes = 0
foreach ($entry in $ocrMetadata.files) {
    if ($entry.path.Replace('\', '/') -in $ocrExcluded) { $ocrExcludedBytes += $entry.bytes }
}
$ocrMetadata.files = $ocrPayloadEntries
$ocrManifestBytes = [Text.UTF8Encoding]::new($false).GetBytes(($ocrMetadata | ConvertTo-Json -Depth 12))
$manifestHasher = [Security.Cryptography.SHA256]::Create()
try { $ocrReleaseHash = ([BitConverter]::ToString($manifestHasher.ComputeHash($ocrManifestBytes))).Replace('-', '') }
finally { $manifestHasher.Dispose() }
Assert-PackTree $engineRoot
$engineMetadata = Get-Content -LiteralPath (Join-Path $engineRoot 'manifest.json') -Raw | ConvertFrom-Json
foreach ($name in @('Everything.exe', 'Everything.lng', 'License.txt', 'Everything-Setup.exe')) {
    $file = Get-SafeModelFile $engineRoot $name
    $expected = [string]$engineMetadata.files.$name
    if ($expected -notmatch '\A[0-9a-fA-F]{64}\z' -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $expected) {
        throw "Bundled index integrity failed: $name"
    }
}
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
Write-Output 'DIAGNOSTICS=Runtime switch; concise by default'

$publishArgs = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '--artifacts-path', (Join-Path $stage 'build'), '-o', $publish, '--nologo',
    '-p:UseAppHost=true', '-p:PublishSingleFile=false', '-p:PublishTrimmed=false',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-p:Deterministic=true', '-p:ContinuousIntegrationBuild=true',
    "-p:PathMap=$repoRoot=/_/src", "-p:OcrManifestSHA256=$ocrReleaseHash")
& dotnet @publishArgs 2>&1 | Tee-Object -FilePath $publishLog | ForEach-Object { Write-Output $_ }
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE). Log: $publishLog" }
foreach ($required in @('TYPouch.exe', 'TYPouch.dll', 'TYPouch.deps.json', 'TYPouch.runtimeconfig.json',
        'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'PresentationFramework.dll', 'USER_GUIDE.md', 'CHANGELOG.md', 'Resources\CMUdict-LICENSE.txt')) {
    if (-not (Test-Path -LiteralPath (Join-Path $publish $required) -PathType Leaf)) {
        throw "Self-contained publish is incomplete: $required"
    }
}

if ($Format -ne 'Unpacked') {
    Write-Output "STAGE=input-host-publish VERSION=$version"
    $inputPayload = Join-Path $stage 'input-host-payload'
    $inputProject = Join-Path $repoRoot 'src/TYPouch.FlyingMouse.InputHost/TYPouch.FlyingMouse.InputHost.csproj'
    $inputSource = Join-Path (Split-Path -Parent $inputProject) 'Bootstrap.cpp'
    $inputPublishArgs = @('publish', $inputProject, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '--artifacts-path', (Join-Path $stage 'input-build'), '-o', $inputPayload, '--nologo',
        '-p:DebugType=None', '-p:DebugSymbols=false', "-p:Version=$version", "-p:PathMap=$repoRoot=/_/src")
    & dotnet @inputPublishArgs 2>&1 | Tee-Object -FilePath (Join-Path $stage 'input-host-publish.log')
    if ($LASTEXITCODE -ne 0) { throw 'Administrator input worker publish failed.' }
    foreach ($required in @('TYPouch.FlyingMouse.InputHost.exe', 'TYPouch.FlyingMouse.InputHost.dll',
            'TYPouch.FlyingMouse.InputHost.runtimeconfig.json', 'TYPouch.FlyingMouse.Core.dll', 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $inputPayload $required) -PathType Leaf)) {
            throw "Administrator input worker publish is missing $required."
        }
    }
    Copy-Item -LiteralPath $productNotices -Destination $inputPayload
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'Visual Studio Build Tools with MSVC x64 are required.' }
    $vsInstall = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vsInstall) { throw 'Visual Studio Build Tools with MSVC x64 are required.' }
    $vcvars = Join-Path $vsInstall 'VC/Auxiliary/Build/vcvars64.bat'
    $launcher = Join-Path $inputPayload 'TYPouch.InputHost.exe'
    $object = Join-Path $stage 'input-host-bootstrap.obj'
    Write-Output "STAGE=input-host-bootstrap VERSION=$version"
    $compile = 'call "{0}" && cl.exe /nologo /std:c++17 /MT /O2 /W4 /WX /DUNICODE /D_UNICODE /Fo"{1}" /Fe"{2}" "{3}" /link /SUBSYSTEM:WINDOWS /MANIFESTUAC:level=asInvoker shell32.lib ole32.lib uuid.lib' -f $vcvars, $object, $launcher, $inputSource
    & $env:ComSpec /d /c $compile 2>&1 | Tee-Object -FilePath (Join-Path $stage 'input-host-bootstrap.log')
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $launcher -PathType Leaf)) { throw 'Administrator input launcher build failed.' }
    $desktopLauncher = Join-Path $stage 'StartTYPouch.exe'
    $desktopSource = Join-Path $repoRoot 'installer/StartTYPouch.cpp'
    $desktopObject = Join-Path $stage 'start-typouch.obj'
    Write-Output "STAGE=desktop-launcher VERSION=$version"
    $compile = 'call "{0}" && cl.exe /nologo /std:c++17 /utf-8 /MT /O2 /W4 /WX /DUNICODE /D_UNICODE /Fo"{1}" /Fe"{2}" "{3}" /link /SUBSYSTEM:WINDOWS /MANIFESTUAC:level=asInvoker advapi32.lib shell32.lib user32.lib userenv.lib' -f $vcvars, $desktopObject, $desktopLauncher, $desktopSource
    & $env:ComSpec /d /c $compile 2>&1 | Tee-Object -FilePath (Join-Path $stage 'desktop-launcher.log')
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $desktopLauncher -PathType Leaf)) { throw 'Desktop launcher build failed.' }
    $desktopLauncherHash = (Get-FileHash -LiteralPath $desktopLauncher -Algorithm SHA256).Hash
    Assert-PackTree $inputPayload
    Write-Output "STAGE=input-host-installer VERSION=$version"
    $inputInstaller = Join-Path $repoRoot 'installer/TYPouch.InputHost.iss'
    $inputCompilerOutput = Join-Path $stage 'input-installer-output'
    New-Item -ItemType Directory -Path $inputCompilerOutput | Out-Null
    & $CompilerPath '/Qp' "/DAppVersion=$version" "/DPayloadDirectory=$inputPayload" "/DOutputDirectory=$inputCompilerOutput" $inputInstaller 2>&1 |
        Tee-Object -FilePath (Join-Path $stage 'input-host-installer.log')
    $inputInstallerName = "TYPouch-$version-InputHost-Setup-win-x64.exe"
    $built = Join-Path $inputCompilerOutput $inputInstallerName
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $built -PathType Leaf)) { throw 'Administrator input installer build failed.' }
    $inputHostHash = (Get-FileHash -LiteralPath $built -Algorithm SHA256).Hash
    Write-Output "STAGE=input-host-ready VERSION=$version BYTES=$((Get-Item -LiteralPath $built).Length)"
}

Write-Output 'STAGE=stage-payload'
$publishPrefix = $publish.TrimEnd('\') + '\'
foreach ($file in Get-ChildItem -LiteralPath $publish -File -Recurse) {
    $relative = $file.FullName.Substring($publishPrefix.Length)
    # Product translation helpers are allowed by exact path, never by script extension.
    $include = $relative -match '^[^\\]+\.dll$' -or
        $relative -match '^[a-z]{2,3}(?:-[a-zA-Z0-9]{2,8})*\\[^\\]+\.resources\.dll$' -or
        $relative -in @('TYPouch.exe', 'TYPouch.deps.json', 'TYPouch.runtimeconfig.json',
            'TYPouch.dll.config', 'LICENSE.txt', 'ThirdPartyNotices.txt', 'CHANGELOG.md', 'USER_GUIDE.md',
            'Resources\CMUdict-LICENSE.txt',
            'Runtime\translate_worker.py', 'Runtime\catalog.json', 'Runtime\ocr_worker.ps1',
            'Runtime\ocr_rapid_worker.py', 'Runtime\ocr_wx_worker.py', 'Runtime\ocr_wx_bridge.py')
    if (-not $include) { continue }
    $destination = Join-Path $payload $relative
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($destination)) -Force | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $destination
}

# Keep old shortcuts working with the new apphost and unchanged single-instance identity.

# Product notices live at the source root; include this exact file independently of publish content.
Copy-Item -LiteralPath $productNotices -Destination (Join-Path $payload 'THIRD-PARTY-NOTICES.txt')

# Both OCR backends share one pinned Python runtime; translation remains independent.
Write-Output "STAGE=copy-ocr FILES=$($ocrMetadata.files.Count) EXCLUDED_BYTES=$ocrExcludedBytes"
$ocrDestinationRoot = if ($Variant -eq 'Light') { Join-Path $stage 'ocr' }
    else { Join-Path $payload 'Runtime\Ocr' }
foreach ($entry in $ocrMetadata.files) {
    $source = Get-SafeModelFile $ocrRoot $entry.path
    $destination = Join-Path $ocrDestinationRoot $entry.path
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($destination)) -Force | Out-Null
    Copy-Item -LiteralPath $source -Destination $destination
    if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ine $entry.sha256) { throw "OCR changed after validation: $($entry.path)" }
}
[IO.File]::WriteAllBytes((Join-Path $ocrDestinationRoot 'ocr-runtime.json'), $ocrManifestBytes)
if ($Variant -ne 'Full') {
    # The optional component carries the same validated runtime as the Full payload.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $ocrArchiveName = "TYPouch-$version-OCR-win-x64.zip"
    $ocrArchive = Join-Path $stage $ocrArchiveName
    Write-Output "STAGE=archive-ocr FILES=$($ocrMetadata.files.Count)"
    [IO.Compression.ZipFile]::CreateFromDirectory($ocrDestinationRoot, $ocrArchive, [IO.Compression.CompressionLevel]::Optimal, $false)
    $ocrArchiveHash = (Get-FileHash -LiteralPath $ocrArchive -Algorithm SHA256).Hash
}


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
$stagedModelRoot = if ($Variant -eq 'Light') { Join-Path $stage 'component-models' } else { Join-Path $payload 'data/models' }
foreach ($pack in $modelPacks) {
    $destinationRoot = Join-Path $stagedModelRoot $pack.Id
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
$fullPayload = $payload
$variants = @($Variant)
if ($Variant -eq 'Both') { $variants = @('Full', 'Light') }
foreach ($packageVariant in $variants) {
    $payload = $fullPayload
    if ($packageVariant -eq 'Light' -and $Variant -eq 'Both') {
        $payload = Join-Path $stage 'payload-light'
        New-Item -ItemType Directory -Path $payload | Out-Null
        foreach ($entry in Get-ChildItem -LiteralPath $fullPayload -Force) {
            if ($entry.Name -notin @('data', 'Runtime')) { Copy-Item -LiteralPath $entry.FullName -Destination $payload -Recurse }
        }
        $lightRuntime = Join-Path $payload 'Runtime'
        New-Item -ItemType Directory -Path $lightRuntime | Out-Null
        foreach ($entry in Get-ChildItem -LiteralPath (Join-Path $fullPayload 'Runtime') -Force) {
            if ($entry.Name -ne 'Ocr') { Copy-Item -LiteralPath $entry.FullName -Destination $lightRuntime -Recurse }
        }
    }
    $directoryName = "TYPouch-$version-$packageVariant-win-x64-unpacked"
    $installerName = "TYPouch-$version-$packageVariant-Setup-win-x64.exe"
    [IO.File]::WriteAllText((Join-Path $payload 'portable.marker'), "TYPouch portable`n", $utf8)
    $translationNote = 'Translation runtime and both model directions are included for offline use.'
    $ocrNote = 'Both offline OCR engines are included.'
    if ($packageVariant -eq 'Light') {
        $ocrNote = "Install or update offline OCR in Settings > Screenshot, or import $ocrArchiveName. Existing OCR installations are retained on upgrade."
        if (Test-Path -LiteralPath (Join-Path $payload 'Runtime\Ocr')) { throw 'Light payload must not contain the OCR runtime.' }
        $translationNote = 'Translation engine is not included. Use Settings to download or import it before translating. Existing installed models are retained on upgrade.'
        if (Test-Path -LiteralPath (Join-Path $payload 'data\models')) { throw 'Light payload must not contain translation model data.' }
    }
    $portableNotes = @"
TYPouch $version $packageVariant unpacked distribution ($Channel)
Diagnostic logging: concise by default; enable detailed debug logging in Settings > General > Diagnostic logs.

Start TYPouch.exe from a writable folder. No .NET installation is required.
$translationNote
$ocrNote
The official Everything engine and its initialization component are bundled.
Existing compatible indexing services are reused without changing their configuration.

With portable.marker, all settings, skins, logs and models are in data/ beside the EXE.
Both installer variants share the same application identity and preserve personal data on upgrade.
Disable autostart before moving this unpacked directory.
Formal releases use the versioned Full or Light Setup EXE. No ZIP is generated.
SHA256SUMS.txt covers the original payload, excluding this manifest itself.
"@
    [IO.File]::WriteAllText((Join-Path $payload 'UNPACKED.txt'), ($portableNotes -replace "`r`n", "`n") + "`n", $utf8)
    Copy-Item -LiteralPath $changeLog -Destination (Join-Path $payload 'CHANGELOG.md') -Force
    $notes = [IO.File]::ReadAllText($changeLog) -replace '(?m)^#{1,6}\s*', ''
    [IO.File]::WriteAllText((Join-Path $payload 'RELEASE-NOTES.txt'), $notes, [Text.UTF8Encoding]::new($true))
    [string[]]$names = @(Get-ChildItem -LiteralPath $payload -File -Recurse | ForEach-Object {
        $_.FullName.Substring($payload.Length + 1).Replace('\', '/')
    } | Where-Object { $_ -ne 'SHA256SUMS.txt' })
    [Array]::Sort($names, [StringComparer]::Ordinal)
    $hashLines = foreach ($name in $names) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $payload $name) -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $name"
    }
    [IO.File]::WriteAllText((Join-Path $payload 'SHA256SUMS.txt'), ($hashLines -join "`n") + "`n", $utf8)

    # Publish clean test directories while preserving earlier local evidence and installed models.
    if ($Format -ne 'Installer') {
        $unpacked = Join-Path $outputRoot $directoryName
        $pending = $unpacked + '.pending-' + [Guid]::NewGuid().ToString('N')
        New-Item -ItemType Directory -Path $pending | Out-Null
        foreach ($entry in Get-ChildItem -LiteralPath $payload -Force) {
            Copy-Item -LiteralPath $entry.FullName -Destination $pending -Recurse
        }
        $previous = $null
        try {
            if (Test-Path -LiteralPath $unpacked) {
                Assert-NoReparsePath $unpacked
                $backup = $unpacked + '.previous-' + [Guid]::NewGuid().ToString('N')
                Move-Item -LiteralPath $unpacked -Destination $backup
                $previous = $backup
            }
            Move-Item -LiteralPath $pending -Destination $unpacked
        } catch {
            if ($previous -and -not (Test-Path -LiteralPath $unpacked)) {
                Move-Item -LiteralPath $previous -Destination $unpacked
            }
            throw
        }
        if ($previous) {
            $resolved = (Resolve-Path -LiteralPath $previous).ProviderPath
            if (-not (Test-Within $resolved $outputRoot) -or $resolved -ne $previous) {
                throw 'Refusing to delete a directory outside the packaging output.'
            }
            Assert-NoReparsePath $resolved
            if (Get-ChildItem -LiteralPath $resolved -Force -Recurse -Attributes ReparsePoint) {
                throw 'Refusing to delete an unpacked directory containing a reparse point.'
            }
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
        Write-Output "STAGE=unpacked-complete VARIANT=$packageVariant DIRECTORY=$unpacked VERSION=$version"
    }
    if ($Format -ne 'Unpacked') {
        Write-Output "STAGE=installer-start VARIANT=$packageVariant VERSION=$version"
        $compilerOutput = Join-Path $stage ("installer-output-" + $packageVariant)
        New-Item -ItemType Directory -Path $compilerOutput | Out-Null
        $modelInclude = Join-Path $stage ("model-files-" + $packageVariant + '.iss')
        $includedPacks = @()
        if ($packageVariant -eq 'Full') { $includedPacks = $modelPacks }
        Write-ModelFilesInclude $includedPacks $payload $modelInclude
        $compilerArgs = @('/Qp', "/DAppVersion=$version", "/DReleaseChannel=$Channel", "/DPackageVariant=$packageVariant", "/DModelFilesInclude=$modelInclude",
            "/DPayloadDirectory=$payload", "/DOutputDirectory=$compilerOutput", "/DInputHostInstaller=$built", "/DInputHostSHA256=$inputHostHash",
            "/DDesktopLauncher=$desktopLauncher", "/DDesktopLauncherSHA256=$desktopLauncherHash", $installerScript)
        & $CompilerPath @compilerArgs 2>&1 | Tee-Object -FilePath (Join-Path $stage ("installer-" + $packageVariant + '.log')) | ForEach-Object { Write-Output $_ }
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
        Write-Output "STAGE=installer-complete VARIANT=$packageVariant EXE=$destination VERSION=$version BYTES=$((Get-Item -LiteralPath $destination).Length) SHA256=$digest"
    }
}
if ($Variant -ne 'Full') {
    $destination = Join-Path $outputRoot $ocrArchiveName
    $pendingArchive = $destination + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    Copy-Item -LiteralPath $ocrArchive -Destination $pendingArchive
    if (Test-Path -LiteralPath $destination -PathType Leaf) { [IO.File]::Replace($pendingArchive, $destination, [NullString]::Value) }
    else { [IO.File]::Move($pendingArchive, $destination) }
    [IO.File]::WriteAllText(($destination + '.sha256'), "$ocrArchiveHash  $ocrArchiveName`n", $utf8)
    Write-Output "STAGE=ocr-component-complete ZIP=$destination BYTES=$((Get-Item -LiteralPath $destination).Length) SHA256=$ocrArchiveHash"
}
if ($Channel -eq 'Stable' -and $Format -ne 'Unpacked') {
    & (Join-Path $repoRoot 'installer/Export-ReleaseHistory.ps1') -ChangeLog $changeLog -OutputDirectory $outputRoot -Version $version
}
if ($OnlineRelease) {
    $releaseAssets = @{ Version = $version; OutputDirectory = $outputRoot }
    if ($exportComponents) {
        $releaseAssets.ComponentVersion = if ($ComponentVersion) { $ComponentVersion } else { $version }
        $releaseAssets.ModelRoot = $stagedModelRoot
        $releaseAssets.OcrManifest = Join-Path $ocrDestinationRoot 'ocr-runtime.json'
        $releaseAssets.OcrArchive = $ocrArchive
    }
    & (Join-Path $repoRoot 'installer/Export-OnlineRelease.ps1') @releaseAssets
}
if (-not $KeepWork) {
    $resolvedStage = [IO.Path]::GetFullPath($stage)
    if (-not (Test-Within $resolvedStage $workRoot) -or
        [IO.Path]::GetFileName($resolvedStage) -notmatch '^p-[0-9a-f]{12}$') {
        throw 'Refusing to clean a path outside this packaging run.'
    }
    Assert-NoReparsePath $resolvedStage
    Remove-Item -LiteralPath $resolvedStage -Recurse -Force
}
