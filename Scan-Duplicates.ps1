<#
.SYNOPSIS
    Scans one or more drives/folders for exact duplicate files (read-only report only).
.EXAMPLE
    .\Scan-Duplicates.ps1 -Paths E:\
.EXAMPLE
    .\Scan-Duplicates.ps1 -Paths D:\NAS_Staging, E:\ -OpenReport
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string[]]$Paths,

    [string[]]$ExcludeDirs = @(
        'Windows', 'Windows.old', 'Windows.old(1)', 'Windows10Upgrade',
        'WindowsApps', 'Program Files', 'Program Files (x86)', 'WpSystem',
        'WUDownloadCache', 'PerfLogs', '.git', 'node_modules'
    ),

    [switch]$IncludeEmptyFiles,

    [int]$MaxThreads = 4,

    [string]$ReportDir = '',

    [switch]$OpenReport
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $ReportDir) {
    $ReportDir = Join-Path $PSScriptRoot 'reports'
}

Import-Module (Join-Path $PSScriptRoot 'lib\NasToolsCommon.psm1') -Force
Initialize-FastEngine

if (-not (Test-Path -LiteralPath $ReportDir)) {
    New-Item -ItemType Directory -Path $ReportDir -Force | Out-Null
}

$resolvedPaths = @()
foreach ($p in $Paths) {
    $full = [System.IO.Path]::GetFullPath($p)
    if (-not (Test-Path -LiteralPath $full)) {
        throw "Path does not exist: $full"
    }
    $resolvedPaths += $full
}

Write-Host "=== Duplicate File Scan (Read-Only) ===" -ForegroundColor Cyan
Write-Host ("Targets     : " + ($resolvedPaths -join ', '))
Write-Host ("Threads     : " + $MaxThreads)
Write-Host ("Empty files : " + ($(if ($IncludeEmptyFiles) { 'Included' } else { 'Skipped' })))
Write-Host "Scanning file sizes, quick hashes, and full SHA-256 for matches..." -ForegroundColor Yellow

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$result = [NasTools.FastEngine]::FindDuplicates(
    [string[]]$resolvedPaths,
    [string[]]$ExcludeDirs,
    [bool]$IncludeEmptyFiles,
    $MaxThreads
)
$sw.Stop()

$timestamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$csvPath = Join-Path $ReportDir "duplicates_$timestamp.csv"
$htmlPath = Join-Path $ReportDir "duplicates_$timestamp.html"

# Build CSV rows
$csvRows = New-Object System.Collections.Generic.List[object]
foreach ($grp in $result.Groups) {
    $idx = 0
    foreach ($file in $grp.Files) {
        $idx++
        $dt = [DateTime]::FromFileTimeUtc($file.LastWriteUtcTicks).ToLocalTime()
        $csvRows.Add([PSCustomObject]@{
            GroupId         = $grp.GroupId
            CopyIndex       = $idx
            FileCount       = $grp.FileCount
            SizeBytes       = $grp.SizeBytes
            SizeReadable    = Format-ByteSize $grp.SizeBytes
            WastedBytes     = $grp.WastedBytes
            WastedReadable  = Format-ByteSize $grp.WastedBytes
            Sha256          = $grp.Sha256
            FullPath        = $file.FullPath
            LastModified    = $dt.ToString('yyyy-MM-dd HH:mm:ss')
        })
    }
}

if ($csvRows.Count -gt 0) {
    $csvRows | Export-Csv -LiteralPath $csvPath -NoTypeInformation -Encoding UTF8
} else {
    "GroupId,CopyIndex,FileCount,SizeBytes,SizeReadable,WastedBytes,WastedReadable,Sha256,FullPath,LastModified" |
        Set-Content -LiteralPath $csvPath -Encoding UTF8
}

# Build HTML report
$enc = { param($s) [System.Net.WebUtility]::HtmlEncode([string]$s) }
$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('<!DOCTYPE html>')
[void]$sb.AppendLine('<html lang="en"><head><meta charset="utf-8"><title>Duplicate Scan Report</title>')
[void]$sb.AppendLine('<style>')
[void]$sb.AppendLine('body{font-family:Segoe UI,Arial,sans-serif;margin:24px;background:#0f172a;color:#e2e8f0}')
[void]$sb.AppendLine('h1{margin:0 0 8px;color:#38bdf8} .meta{color:#94a3b8;margin-bottom:20px;font-size:14px}')
[void]$sb.AppendLine('.cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(180px,1fr));gap:12px;margin-bottom:20px}')
[void]$sb.AppendLine('.card{background:#1e293b;border:1px solid #334155;border-radius:8px;padding:14px}')
[void]$sb.AppendLine('.card .label{font-size:12px;color:#94a3b8;text-transform:uppercase}.card .val{font-size:22px;font-weight:700;margin-top:4px;color:#f8fafc}')
[void]$sb.AppendLine('input#filter{width:100%;max-width:520px;padding:10px 12px;border-radius:6px;border:1px solid #475569;background:#1e293b;color:#f8fafc;margin-bottom:16px;font-size:14px}')
[void]$sb.AppendLine('.grp{background:#1e293b;border:1px solid #334155;border-radius:8px;margin-bottom:12px;overflow:hidden}')
[void]$sb.AppendLine('.grp-hdr{background:#0b1324;padding:10px 14px;display:flex;justify-content:space-between;flex-wrap:wrap;gap:8px;font-size:13px;border-bottom:1px solid #334155}')
[void]$sb.AppendLine('.badge{background:#0284c7;color:#fff;padding:2px 8px;border-radius:999px;font-weight:600}')
[void]$sb.AppendLine('.waste{color:#fbbf24;font-weight:600} ul{list-style:none;margin:0;padding:8px 14px}')
[void]$sb.AppendLine('li{padding:4px 0;font-family:Consolas,monospace;font-size:13px;border-bottom:1px dashed #293548;word-break:break-all}')
[void]$sb.AppendLine('li:last-child{border-bottom:none} .dt{color:#94a3b8;font-size:12px;margin-left:8px}')
[void]$sb.AppendLine('</style></head><body>')
[void]$sb.AppendLine('<h1>Duplicate File Scan Report (Read-Only)</h1>')
[void]$sb.AppendLine("<div class='meta'>Targets: $(& $enc ($resolvedPaths -join ', ')) | Generated: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') | Duration: $([math]::Round($sw.Elapsed.TotalSeconds, 2))s</div>")
[void]$sb.AppendLine('<div class="cards">')
[void]$sb.AppendLine("<div class='card'><div class='label'>Total Files Scanned</div><div class='val'>$($result.TotalFilesScanned)</div></div>")
[void]$sb.AppendLine("<div class='card'><div class='label'>Total Data Scanned</div><div class='val'>$(Format-ByteSize $result.TotalBytesScanned)</div></div>")
[void]$sb.AppendLine("<div class='card'><div class='label'>Duplicate Groups</div><div class='val'>$($result.Groups.Count)</div></div>")
[void]$sb.AppendLine("<div class='card'><div class='label'>Extra Duplicate Files</div><div class='val'>$($result.TotalDuplicateFiles)</div></div>")
[void]$sb.AppendLine("<div class='card'><div class='label'>Reclaimable Space</div><div class='val'>$(Format-ByteSize $result.TotalWastedBytes)</div></div>")
[void]$sb.AppendLine('</div>')
[void]$sb.AppendLine('<input id="filter" type="text" placeholder="Filter by file path, folder, or SHA-256..." oninput="filterGroups(this.value)">')
[void]$sb.AppendLine('<div id="groups">')

if ($result.Groups.Count -eq 0) {
    [void]$sb.AppendLine('<p>No exact duplicate files found!</p>')
} else {
    foreach ($grp in $result.Groups) {
        $sizeText = Format-ByteSize $grp.SizeBytes
        $wasteText = Format-ByteSize $grp.WastedBytes
        [void]$sb.AppendLine("<div class='grp' data-search='$(& $enc ($grp.Sha256 + ' ' + (($grp.Files | ForEach-Object { $_.FullPath }) -join ' ')))'>")
        [void]$sb.AppendLine("<div class='grp-hdr'><div><span class='badge'>Group #$($grp.GroupId)</span> &nbsp; $($grp.FileCount) copies &bull; $sizeText each &bull; <span class='waste'>Reclaimable: $wasteText</span></div><div style='color:#94a3b8;font-family:Consolas,monospace'>SHA-256: $($grp.Sha256.Substring(0,16))...</div></div>")
        [void]$sb.AppendLine('<ul>')
        foreach ($f in $grp.Files) {
            $dt = [DateTime]::FromFileTimeUtc($f.LastWriteUtcTicks).ToLocalTime().ToString('yyyy-MM-dd HH:mm:ss')
            [void]$sb.AppendLine("<li>$(& $enc $f.FullPath)<span class='dt'>($dt)</span></li>")
        }
        [void]$sb.AppendLine('</ul></div>')
    }
}

[void]$sb.AppendLine('</div>')
[void]$sb.AppendLine('<script>function filterGroups(q){q=q.toLowerCase();document.querySelectorAll(".grp").forEach(g=>{g.style.display=g.getAttribute("data-search").toLowerCase().includes(q)?"":"none";});}</script>')
[void]$sb.AppendLine('</body></html>')
[System.IO.File]::WriteAllText($htmlPath, $sb.ToString(), [System.Text.UTF8Encoding]::new($true))

Write-Host ""
Write-Host "=== Scan Complete in $([math]::Round($sw.Elapsed.TotalSeconds, 2))s ===" -ForegroundColor Green
Write-Host ("Files scanned      : {0:N0} ({1})" -f $result.TotalFilesScanned, (Format-ByteSize $result.TotalBytesScanned))
Write-Host ("Empty files skipped: {0:N0}" -f $result.EmptyFilesSkipped)
Write-Host ("Access errors      : {0:N0}" -f $result.AccessErrors)
Write-Host ("Duplicate groups   : {0:N0}" -f $result.Groups.Count)
Write-Host ("Extra copies       : {0:N0}" -f $result.TotalDuplicateFiles)
Write-Host ("Reclaimable space  : {0}" -f (Format-ByteSize $result.TotalWastedBytes)) -ForegroundColor Yellow

if ($result.Groups.Count -gt 0) {
    Write-Host ""
    Write-Host "Top 5 Largest Duplicate Groups:" -ForegroundColor Cyan
    $result.Groups | Select-Object -First 5 | ForEach-Object {
        Write-Host ("  Group #{0}: {1} copies x {2} (Wasted: {3})" -f $_.GroupId, $_.FileCount, (Format-ByteSize $_.SizeBytes), (Format-ByteSize $_.WastedBytes))
        $_.Files | ForEach-Object { Write-Host ("    - " + $_.FullPath) -ForegroundColor Gray }
    }
}

Write-Host ""
Write-Host "Reports saved:" -ForegroundColor Cyan
Write-Host "  CSV  : $csvPath"
Write-Host "  HTML : $htmlPath"

if ($OpenReport) {
    Start-Process $htmlPath
}
