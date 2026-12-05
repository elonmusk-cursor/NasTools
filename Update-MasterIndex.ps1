<#
.SYNOPSIS
    Builds or incrementally updates the Master File List (SHA-256 index) for a drive or folder.
.DESCRIPTION
    First run hashes files once and saves the Master File List to both:
      1) <TargetPath>\.NasMasterIndex\nas_master_index.csv
      2) NasTools\indexes\<DriveId>.master.csv (local PC cache)
    Subsequent runs check (RelativePath, Size, LastWriteTimeUtc) and only hash newly added or modified files.
.EXAMPLE
    .\Update-MasterIndex.ps1 -TargetPath S:\
.EXAMPLE
    .\Update-MasterIndex.ps1 -TargetPath E:\ -MaxThreads 2
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$TargetPath,

    [string[]]$ExcludeDirs = @(
        'Windows', 'Windows.old', 'Windows.old(1)', 'Windows10Upgrade',
        'WindowsApps', 'Program Files', 'Program Files (x86)', 'WpSystem',
        'WUDownloadCache', 'PerfLogs', '.git', 'node_modules'
    ),

    [int]$MaxThreads = 4,

    [switch]$MetadataOnly,

    [string]$IndexPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'lib\NasToolsCommon.psm1') -Force
Initialize-FastEngine

$fullTarget = [System.IO.Path]::GetFullPath($TargetPath)
if (-not (Test-Path -LiteralPath $fullTarget)) {
    throw "Target path does not exist: $fullTarget"
}

$meta = Get-DriveIndexMetadata -TargetPath $fullTarget
$primaryIndex = if ($IndexPath) { $IndexPath } else { $meta.DriveIndexPath }

# If drive index does not exist yet but local cached index exists, seed from local cache first
if (-not $IndexPath -and -not (Test-Path -LiteralPath $meta.DriveIndexPath) -and (Test-Path -LiteralPath $meta.LocalIndexPath)) {
    $driveIdxDir = Split-Path -Parent $meta.DriveIndexPath
    if (-not (Test-Path -LiteralPath $driveIdxDir)) {
        New-Item -ItemType Directory -Path $driveIdxDir -Force | Out-Null
    }
    Copy-Item -LiteralPath $meta.LocalIndexPath -Destination $meta.DriveIndexPath -Force
}

Write-Host "=== Master File List Indexer ===" -ForegroundColor Cyan
Write-Host "Target        : $fullTarget"
Write-Host "Drive Index   : $primaryIndex"
if (-not $IndexPath) {
    Write-Host "Local Mirror  : $($meta.LocalIndexPath)"
}
$modeLabel = if ($MetadataOnly) { "Metadata-Only (fast walk; hashes computed lazily on future size matches)" } else { "Full SHA-256 (unchanged files reuse cached hashes)" }
Write-Host "Mode          : $modeLabel" -ForegroundColor Yellow

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$res = [NasTools.FastEngine]::BuildOrUpdateMasterIndex(
    $fullTarget,
    $primaryIndex,
    [string[]]$ExcludeDirs,
    $MaxThreads,
    (-not $MetadataOnly)
)
$sw.Stop()

# Mirror to local index cache if using default paths
if (-not $IndexPath) {
    Copy-Item -LiteralPath $meta.DriveIndexPath -Destination $meta.LocalIndexPath -Force
    # Mark .NasMasterIndex folder hidden so it stays out of the way in Explorer
    try {
        $dirItem = Get-Item -LiteralPath (Split-Path -Parent $meta.DriveIndexPath) -Force
        $dirItem.Attributes = $dirItem.Attributes -bor [System.IO.FileAttributes]::Hidden
    } catch { }
}

Write-Host ""
Write-Host "=== Master Index Updated in $([math]::Round($sw.Elapsed.TotalSeconds, 2))s ===" -ForegroundColor Green
Write-Host ("Total indexed files : {0:N0} ({1})" -f $res.TotalFiles, (Format-ByteSize $res.TotalBytes))
Write-Host ("Reused from cache   : {0:N0}" -f $res.ReusedFromIndex)
$newLabel = if ($MetadataOnly) { "Newly indexed (meta)" } else { "Newly hashed        " }
Write-Host ("{0}: {1:N0}" -f $newLabel, $res.NewlyHashed)
Write-Host ("Removed missing     : {0:N0}" -f $res.RemovedMissing)
Write-Host ("Errors              : {0:N0}" -f $res.Errors)
