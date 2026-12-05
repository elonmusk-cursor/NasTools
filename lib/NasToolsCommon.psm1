function Initialize-FastEngine {
    if (-not ([System.Management.Automation.PSTypeName]'NasTools.FastEngine').Type) {
        $csPath = Join-Path $PSScriptRoot 'FastIndexer.cs'
        if (-not (Test-Path -LiteralPath $csPath)) {
            throw "FastIndexer.cs not found at: $csPath"
        }
        $source = Get-Content -LiteralPath $csPath -Raw -Encoding UTF8
        Add-Type -TypeDefinition $source -Language CSharp
    }
}

function Format-ByteSize {
    param([long]$Bytes)
    if ($Bytes -lt 1KB) { return "$Bytes B" }
    if ($Bytes -lt 1MB) { return ("{0:N2} KB" -f ($Bytes / 1KB)) }
    if ($Bytes -lt 1GB) { return ("{0:N2} MB" -f ($Bytes / 1MB)) }
    if ($Bytes -lt 1TB) { return ("{0:N2} GB" -f ($Bytes / 1GB)) }
    return ("{0:N2} TB" -f ($Bytes / 1TB))
}

function Get-DriveIndexMetadata {
    param(
        [Parameter(Mandatory = $true)]
        [string]$TargetPath
    )

    $full = [System.IO.Path]::GetFullPath($TargetPath)
    $root = [System.IO.Path]::GetPathRoot($full)
    $driveLetter = $root.TrimEnd('\', ':')

    $volLabel = ""
    $serial = ""
    try {
        $vol = Get-CimInstance -ClassName Win32_LogicalDisk -Filter "DeviceID='${driveLetter}:'" -ErrorAction SilentlyContinue
        if ($vol) {
            if ($vol.VolumeName) { $volLabel = ($vol.VolumeName -replace '[^a-zA-Z0-9_-]', '_') }
            if ($vol.VolumeSerialNumber) { $serial = $vol.VolumeSerialNumber }
        }
    } catch { }

    $safeId = if ($serial) {
        if ($volLabel) { "${volLabel}_${serial}" } else { "Drive_${driveLetter}_${serial}" }
    } else {
        "Path_" + (($full -replace '[^a-zA-Z0-9_-]', '_').Trim('_'))
    }

    $toolRoot = Split-Path -Parent $PSScriptRoot
    $localIndexDir = Join-Path $toolRoot 'indexes'
    if (-not (Test-Path -LiteralPath $localIndexDir)) {
        New-Item -ItemType Directory -Path $localIndexDir -Force | Out-Null
    }

    $localIndexPath = Join-Path $localIndexDir "$safeId.master.csv"
    $driveIndexDir = Join-Path $full '.NasMasterIndex'
    $driveIndexPath = Join-Path $driveIndexDir 'nas_master_index.csv'

    return [PSCustomObject]@{
        TargetRoot     = $full
        DriveLetter    = $driveLetter
        VolumeLabel    = $volLabel
        SerialNumber   = $serial
        SafeId         = $safeId
        LocalIndexPath = $localIndexPath
        DriveIndexPath = $driveIndexPath
    }
}

function Resolve-BestIndexPath {
    param(
        [Parameter(Mandatory = $true)]
        [string]$TargetPath,
        [string]$ExplicitIndexPath
    )

    if ($ExplicitIndexPath) {
        return $ExplicitIndexPath
    }

    $meta = Get-DriveIndexMetadata -TargetPath $TargetPath
    $hasLocal = Test-Path -LiteralPath $meta.LocalIndexPath
    $hasDrive = Test-Path -LiteralPath $meta.DriveIndexPath

    if ($hasLocal -and $hasDrive) {
        $localTime = (Get-Item -LiteralPath $meta.LocalIndexPath).LastWriteTimeUtc
        $driveTime = (Get-Item -LiteralPath $meta.DriveIndexPath).LastWriteTimeUtc
        if ($driveTime -gt $localTime) { return $meta.DriveIndexPath }
        return $meta.LocalIndexPath
    }
    if ($hasDrive) { return $meta.DriveIndexPath }
    return $meta.LocalIndexPath
}

Export-ModuleMember -Function Initialize-FastEngine, Format-ByteSize, Get-DriveIndexMetadata, Resolve-BestIndexPath
