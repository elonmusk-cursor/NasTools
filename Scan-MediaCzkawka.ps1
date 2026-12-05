<#
.SYNOPSIS
    Runs Czkawka CLI (read-only) for fast cached exact duplicates, similar photos, music, videos, broken files, or empty folders.
.EXAMPLE
    .\Scan-MediaCzkawka.ps1 -Paths E:\pic -Mode SimilarImages -OpenReport
.EXAMPLE
    .\Scan-MediaCzkawka.ps1 -Paths E:\Music -Mode SimilarMusic -MusicMethod TAGS
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string[]]$Paths,

    [ValidateSet('ExactCached', 'SimilarImages', 'SimilarMusic', 'SimilarVideos', 'BrokenFiles', 'EmptyFolders')]
    [string]$Mode = 'SimilarImages',

    [int]$MaxThreads = 4,

    [ValidateRange(0, 40)]
    [int]$ImageMaxDiff = 15,

    [ValidateSet(8, 16, 32, 64)]
    [int]$ImageHashSize = 16,

    [ValidateSet('TAGS', 'CONTENT')]
    [string]$MusicMethod = 'TAGS',

    [string[]]$ExcludeDirs = @(
        '$RECYCLE.BIN', 'System Volume Information', '.NasMasterIndex',
        '.Spotlight-V100', '.fseventsd', '.Trashes', '.TemporaryItems'
    ),

    [string]$ReportDir = '',

    [switch]$OpenReport
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $ReportDir) {
    $ReportDir = Join-Path $PSScriptRoot 'reports'
}
if (-not (Test-Path -LiteralPath $ReportDir)) {
    New-Item -ItemType Directory -Path $ReportDir -Force | Out-Null
}

function Find-CzkawkaExe {
    $candidates = @('windows_czkawka_cli.exe', 'czkawka_cli.exe')
    foreach ($c in $candidates) {
        $cmd = Get-Command $c -ErrorAction SilentlyContinue
        if ($cmd) { return $cmd.Source }
    }
    $localWinGet = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Links\windows_czkawka_cli.exe'
    if (Test-Path -LiteralPath $localWinGet) { return $localWinGet }
    $pkgRoot = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages'
    if (Test-Path -LiteralPath $pkgRoot) {
        $found = Get-ChildItem -Path $pkgRoot -Filter 'windows_czkawka_cli.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    $localTool = Join-Path $PSScriptRoot 'tools\windows_czkawka_cli.exe'
    if (Test-Path -LiteralPath $localTool) { return $localTool }
    return $null
}

$czkExe = Find-CzkawkaExe
if (-not $czkExe) {
    throw "windows_czkawka_cli.exe not found. Install via: winget install qarmin.czkawka.cli"
}

$resolved = @()
foreach ($p in $Paths) {
    $full = [System.IO.Path]::GetFullPath($p)
    if (-not (Test-Path -LiteralPath $full)) { throw "Path not found: $full" }
    $resolved += $full
}

$subcmd = switch ($Mode) {
    'ExactCached'   { 'dup' }
    'SimilarImages' { 'image' }
    'SimilarMusic'  { 'music' }
    'SimilarVideos' { 'video' }
    'BrokenFiles'   { 'broken' }
    'EmptyFolders'  { 'empty-folders' }
}

$ts = Get-Date -Format 'yyyyMMdd_HHmmss'
$jsonOut = Join-Path $ReportDir ("czkawka_{0}_{1}.json" -f $Mode.ToLowerInvariant(), $ts)

$argList = @($subcmd, '-d') + $resolved

$excludedPaths = @()
foreach ($r in $resolved) {
    $cleanRoot = $r.TrimEnd('\')
    foreach ($ex in $ExcludeDirs) {
        $cand = "$cleanRoot\$ex"
        if (Test-Path -LiteralPath $cand) { $excludedPaths += $cand }
    }
}
if ($excludedPaths.Count -gt 0) {
    $argList += @('-e') + $excludedPaths
}

if ($MaxThreads -gt 0) { $argList += @('-T', $MaxThreads) }
if ($Mode -eq 'ExactCached') { $argList += @('-t', 'BLAKE3', '-u') }
elseif ($Mode -eq 'SimilarImages') { $argList += @('-s', $ImageMaxDiff, '-c', $ImageHashSize) }
elseif ($Mode -eq 'SimilarMusic') { $argList += @('-s', $MusicMethod) }

$argList += @('-W', '-N', '-M', '-p', $jsonOut)

Write-Host "=== Czkawka Read-Only Scan ($Mode) ===" -ForegroundColor Cyan
Write-Host ("Engine : " + $czkExe)
Write-Host ("Targets: " + ($resolved -join ', '))

$sw = [System.Diagnostics.Stopwatch]::StartNew()
& $czkExe @argList
$exitCode = $LASTEXITCODE
$sw.Stop()

if ($exitCode -ne 0 -and $exitCode -ne 11) {
    throw "Czkawka exited with error code $exitCode"
}

Write-Host ("Scan finished in {0:N2}s" -f $sw.Elapsed.TotalSeconds) -ForegroundColor Green
Write-Host ("JSON report saved: " + $jsonOut) -ForegroundColor Cyan

if ($OpenReport) {
    Start-Process explorer.exe -ArgumentList ("/select,`"{0}`"" -f $jsonOut)
}
