<#
.SYNOPSIS
    Checks incoming files against a target drive's Master File List WITHOUT scanning the target drive.
.EXAMPLE
    .\Check-Incoming.ps1 -SourcePath D:\NAS_Staging -TargetPath S:\
.EXAMPLE
    .\Check-Incoming.ps1 -SourcePath D:\NAS_Staging -IndexPath .\indexes\MySSD.master.csv
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SourcePath,

    [string]$TargetPath,

    [string]$IndexPath,

    [string[]]$ExcludeDirs = @('.git', 'node_modules', '.NasMasterIndex'),

    [string]$ReportCsvPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'lib\NasToolsCommon.psm1') -Force
Initialize-FastEngine

$fullSource = [System.IO.Path]::GetFullPath($SourcePath)
if (-not (Test-Path -LiteralPath $fullSource)) {
    throw "Source path does not exist: $fullSource"
}

if (-not $IndexPath) {
    if (-not $TargetPath) {
        throw "Provide either -TargetPath (e.g. S:\) or -IndexPath (e.g. .\indexes\...master.csv)."
    }
    $IndexPath = Resolve-BestIndexPath -TargetPath $TargetPath
}

if (-not (Test-Path -LiteralPath $IndexPath)) {
    throw "Master Index not found at '$IndexPath'. Run Update-MasterIndex.ps1 on the target drive once first."
}

Write-Host "=== Fast Pre-Copy Duplicate Check (Using Master File List) ===" -ForegroundColor Cyan
Write-Host "Source       : $fullSource"
Write-Host "Master Index : $IndexPath"
Write-Host "Checking incoming files without scanning target volume..." -ForegroundColor Yellow

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$lazyTarget = if ($TargetPath -and (Test-Path -LiteralPath $TargetPath)) { [System.IO.Path]::GetFullPath($TargetPath) } else { $null }
$items = [NasTools.FastEngine]::CheckIncomingAgainstIndex($fullSource, $IndexPath, [string[]]$ExcludeDirs, $lazyTarget, [bool]$lazyTarget)
$sw.Stop()

$newItems    = @($items | Where-Object { $_.Status -eq 'New' })
$dupDest     = @($items | Where-Object { $_.Status -eq 'DuplicateOnDestination' })
$dupBatch    = @($items | Where-Object { $_.Status -eq 'DuplicateInBatch' })
$needsCheck  = @($items | Where-Object { $_.Status -eq 'NeedsTargetCheck' })
$errItems    = @($items | Where-Object { $_.Status -eq 'Error' })

[long]$newBytes = 0
foreach ($x in $newItems) { $newBytes += $x.Size }
[long]$savedBytes = 0
foreach ($x in $dupDest) { $savedBytes += $x.Size }
foreach ($x in $dupBatch) { $savedBytes += $x.Size }

Write-Host ""
Write-Host "=== Check Complete in $([math]::Round($sw.Elapsed.TotalSeconds, 2))s ===" -ForegroundColor Green
Write-Host ("Total incoming files     : {0:N0}" -f $items.Count)
Write-Host ("New (unique) files       : {0:N0} ({1})" -f $newItems.Count, (Format-ByteSize $newBytes)) -ForegroundColor Cyan
Write-Host ("Duplicates on target     : {0:N0}" -f $dupDest.Count) -ForegroundColor Yellow
Write-Host ("Duplicates inside source : {0:N0}" -f $dupBatch.Count) -ForegroundColor Yellow
if ($needsCheck.Count -gt 0) {
    Write-Host ("Needs target plugged in  : {0:N0} (size matched unhashed entry on offline target)" -f $needsCheck.Count) -ForegroundColor Magenta
}
Write-Host ("Copy bandwidth/space saved: {0}" -f (Format-ByteSize $savedBytes)) -ForegroundColor Green
Write-Host ("Errors                   : {0:N0}" -f $errItems.Count)

if ($dupDest.Count -gt 0) {
    Write-Host ""
    Write-Host "Sample duplicates already on target (showing up to 15):" -ForegroundColor Yellow
    $dupDest | Select-Object -First 15 | ForEach-Object {
        Write-Host ("  [SKIP] {0}  ==already at==>  {1}" -f $_.SourceRelativePath, $_.ExistingMatchPath)
    }
}

if ($dupBatch.Count -gt 0) {
    Write-Host ""
    Write-Host "Sample duplicates within source folder (showing up to 15):" -ForegroundColor Yellow
    $dupBatch | Select-Object -First 15 | ForEach-Object {
        Write-Host ("  [SKIP] {0}  ==same as==>  {1}" -f $_.SourceRelativePath, $_.ExistingMatchPath)
    }
}

if ($ReportCsvPath) {
    $dir = Split-Path -Parent $ReportCsvPath
    if ($dir -and -not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    $items | Select-Object Status, SourceRelativePath, Size, ExistingMatchPath, Sha256, ErrorMessage |
        Export-Csv -LiteralPath $ReportCsvPath -NoTypeInformation -Encoding UTF8
    Write-Host ""
    Write-Host "Detailed CSV report saved to: $ReportCsvPath" -ForegroundColor Cyan
}
