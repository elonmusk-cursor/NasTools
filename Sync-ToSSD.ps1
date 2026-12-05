<#
.SYNOPSIS
    Fast deduplicated copy/sync from NAS staging (or any folder) to your external SSD using the Master File List.
.DESCRIPTION
    1. Loads the SSD's Master File List (zero full-volume scan of the SSD!).
    2. Checks incoming files against the Master File List and within the incoming batch.
    3. Skips exact duplicates automatically.
    4. Copies only truly new files, hashes them on the fly during copy, and updates the Master File List.
.EXAMPLE
    .\Sync-ToSSD.ps1 -SourcePath D:\NAS_Staging -TargetPath S:\ -DryRun
.EXAMPLE
    .\Sync-ToSSD.ps1 -SourcePath D:\NAS_Staging -TargetPath S:\ -TargetSubDir "NAS_Imports"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SourcePath,

    [Parameter(Mandatory = $true)]
    [string]$TargetPath,

    [string]$TargetSubDir = '',

    [ValidateSet('Rename', 'Skip', 'Overwrite')]
    [string]$PathConflictPolicy = 'Rename',

    [switch]$MoveFromSource,

    [switch]$DryRun,

    [string[]]$ExcludeDirs = @('.git', 'node_modules', '.NasMasterIndex'),

    [int]$MaxInitThreads = 4
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'lib\NasToolsCommon.psm1') -Force
Initialize-FastEngine

$fullSource = [System.IO.Path]::GetFullPath($SourcePath)
$fullTarget = [System.IO.Path]::GetFullPath($TargetPath)

if (-not (Test-Path -LiteralPath $fullSource)) {
    throw "Source path does not exist: $fullSource"
}
if (-not (Test-Path -LiteralPath $fullTarget)) {
    throw "Target path does not exist: $fullTarget"
}

$meta = Get-DriveIndexMetadata -TargetPath $fullTarget
$driveIndex = $meta.DriveIndexPath
$localIndex = $meta.LocalIndexPath

# Ensure Master Index exists (sync local cache <-> drive index if one exists, otherwise build once)
if (-not (Test-Path -LiteralPath $driveIndex) -and (Test-Path -LiteralPath $localIndex)) {
    $idxDir = Split-Path -Parent $driveIndex
    if (-not (Test-Path -LiteralPath $idxDir)) { New-Item -ItemType Directory -Path $idxDir -Force | Out-Null }
    Copy-Item -LiteralPath $localIndex -Destination $driveIndex -Force
}

if (-not (Test-Path -LiteralPath $driveIndex)) {
    Write-Host "No Master File List found for $fullTarget yet. Building initial Master Index once..." -ForegroundColor Yellow
    if ($DryRun) {
        throw "DryRun stopped: target has no Master Index yet. Run .\Update-MasterIndex.ps1 -TargetPath '$fullTarget' once first."
    }
    & (Join-Path $PSScriptRoot 'Update-MasterIndex.ps1') -TargetPath $fullTarget -MaxThreads $MaxInitThreads
}

$activeIndex = Resolve-BestIndexPath -TargetPath $fullTarget

Write-Host "=== Smart Deduplicated Sync ===" -ForegroundColor Cyan
Write-Host "Source       : $fullSource"
Write-Host "Target       : $fullTarget $(if ($TargetSubDir) { "($TargetSubDir)" })"
Write-Host "Master Index : $activeIndex"
Write-Host "Mode         : $(if ($DryRun) { 'DRY RUN (no files copied)' } elseif ($MoveFromSource) { 'MOVE (copy + verify + remove source)' } else { 'COPY (safe)' })"

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$items = [NasTools.FastEngine]::CheckIncomingAgainstIndex($fullSource, $activeIndex, [string[]]$ExcludeDirs, $fullTarget, (-not $DryRun))
if (-not $DryRun -and $activeIndex -eq $driveIndex -and (Test-Path -LiteralPath $driveIndex)) {
    Copy-Item -LiteralPath $driveIndex -Destination $localIndex -Force
}

$newItems = @($items | Where-Object { $_.Status -eq 'New' })
$dupDest  = @($items | Where-Object { $_.Status -eq 'DuplicateOnDestination' })
$dupBatch = @($items | Where-Object { $_.Status -eq 'DuplicateInBatch' })
$errItems = @($items | Where-Object { $_.Status -eq 'Error' })

Write-Host ("Checked {0:N0} incoming files -> {1:N0} new, {2:N0} already on target, {3:N0} duplicate in source, {4:N0} errors." -f `
    $items.Count, $newItems.Count, $dupDest.Count, $dupBatch.Count, $errItems.Count)

if ($DryRun) {
    Write-Host ""
    Write-Host "[DRY RUN] Files that would be copied:" -ForegroundColor Yellow
    $newItems | Select-Object -First 30 | ForEach-Object {
        Write-Host ("  + {0} ({1})" -f $_.SourceRelativePath, (Format-ByteSize $_.Size))
    }
    if ($newItems.Count -gt 30) {
        Write-Host ("  ... and {0} more." -f ($newItems.Count - 30))
    }
    return
}

$copiedEntries = New-Object 'System.Collections.Generic.List[NasTools.IndexEntry]'
$copiedCount = 0
$copiedBytes = [long]0
$skippedConflict = 0
$copyErrors = 0

$destBase = if ($TargetSubDir) { Join-Path $fullTarget $TargetSubDir.Trim('\', '/') } else { $fullTarget }

foreach ($item in $newItems) {
    $relInDest = if ($TargetSubDir) {
        Join-Path $TargetSubDir.Trim('\', '/') $item.SourceRelativePath
    } else {
        $item.SourceRelativePath
    }
    $destFull = Join-Path $fullTarget $relInDest
    $overwrite = $false

    if (Test-Path -LiteralPath $destFull) {
        if ($PathConflictPolicy -eq 'Skip') {
            $skippedConflict++
            Write-Warning "Skipped path conflict: $destFull"
            continue
        } elseif ($PathConflictPolicy -eq 'Overwrite') {
            $overwrite = $true
        } else {
            # Rename with (2), (3), ...
            $dir = Split-Path -Parent $destFull
            $name = [System.IO.Path]::GetFileNameWithoutExtension($destFull)
            $ext = [System.IO.Path]::GetExtension($destFull)
            $n = 2
            do {
                $candidateName = "{0} ({1}){2}" -f $name, $n, $ext
                $destFull = Join-Path $dir $candidateName
                $n++
            } while (Test-Path -LiteralPath $destFull)

            $relInDest = $destFull.Substring($fullTarget.TrimEnd('\').Length).TrimStart('\')
        }
    }

    try {
        $entry = [NasTools.FastEngine]::CopyAndHashFile($item.SourceFullPath, $destFull, $relInDest, $overwrite)
        $copiedEntries.Add($entry)
        $copiedCount++
        $copiedBytes += $entry.Size

        if ($MoveFromSource) {
            # Verify destination size & SHA-256 match before removing source
            $destHash = [NasTools.FastEngine]::ComputeSha256($destFull)
            if ($destHash -eq $entry.Sha256) {
                Remove-Item -LiteralPath $item.SourceFullPath -Force
            } else {
                Write-Warning "Verification mismatch for $destFull; source kept."
            }
        }
    } catch {
        $copyErrors++
        Write-Warning "Failed to copy '$($item.SourceFullPath)': $($_.Exception.Message)"
    }
}

if ($copiedEntries.Count -gt 0) {
    [void][NasTools.FastEngine]::UpsertMasterIndexEntries($driveIndex, $copiedEntries)
    Copy-Item -LiteralPath $driveIndex -Destination $localIndex -Force
    try {
        $dirItem = Get-Item -LiteralPath (Split-Path -Parent $driveIndex) -Force
        $dirItem.Attributes = $dirItem.Attributes -bor [System.IO.FileAttributes]::Hidden
    } catch { }
}

$sw.Stop()
Write-Host ""
Write-Host "=== Sync Complete in $([math]::Round($sw.Elapsed.TotalSeconds, 2))s ===" -ForegroundColor Green
Write-Host ("Copied new files     : {0:N0} ({1})" -f $copiedCount, (Format-ByteSize $copiedBytes))
Write-Host ("Skipped duplicates   : {0:N0}" -f ($dupDest.Count + $dupBatch.Count))
Write-Host ("Skipped path conflict: {0:N0}" -f $skippedConflict)
Write-Host ("Copy errors          : {0:N0}" -f $copyErrors)
Write-Host ("Master Index updated : $driveIndex")
