[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ChangeLog,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][version]$Version
)

$ErrorActionPreference = 'Stop'
$notes = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $ChangeLog).Path)
$entries = @{}
foreach ($section in [regex]::Split($notes, '(?m)(?=^## )')) {
    if ($section -notmatch '^## ([0-9]+\.[0-9]+\.[0-9]+)[^\r\n]*（正式版）[ \t]*(?:\r?\n|$)') { continue }
    $number = [version]$Matches[1]
    if ($number -lt [version]'1.0.0' -or $number -gt $Version) { continue }
    if ($entries.ContainsKey($number)) { throw "Duplicate release history entry for $number." }
    $entries.Add($number, $section.TrimEnd())
}
if (!$entries.ContainsKey([version]'1.0.0') -or !$entries.ContainsKey($Version)) {
    throw "Release history must include 1.0.0 and $Version."
}

$sections = @('# TYPouch 版本更新记录') + @($entries.Keys | Sort-Object -Descending | ForEach-Object { $entries[$_] })
$destination = Join-Path (Resolve-Path -LiteralPath $OutputDirectory).Path 'TYPouch-VERSION-HISTORY.md'
[IO.File]::WriteAllText($destination, ($sections -join "`r`n`r`n") + "`r`n", [Text.UTF8Encoding]::new($false))
Write-Output "STAGE=release-history VERSION=$Version ENTRIES=$($entries.Count) FILE=$destination"
