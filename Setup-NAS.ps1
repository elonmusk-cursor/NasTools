<#
.SYNOPSIS
    Configures Windows 10 SMB File Sharing (NAS) for internal staging (Option 2), external SSD (Option 1), or both.
.DESCRIPTION
    Run as Administrator (the script will offer to elevate via UAC if not already elevated).
    Configures:
      - SMBv2/v3 server + Windows Firewall "File and Printer Sharing" (Private network only)
      - Optional dedicated local NAS user (recommended for Mac / iPad / Android if you log in with a PIN)
      - Option 2 share: D:\NAS_Staging -> \\<PC>\NAS_Inbox
      - Option 1 share: <SSD>:\      -> \\<PC>\ExternalSSD (if -SsdDriveLetter is provided)
.EXAMPLE
    .\Setup-NAS.ps1 -Mode StagingOnly
.EXAMPLE
    .\Setup-NAS.ps1 -Mode Both -SsdDriveLetter S -CreateNasUser nasuser
#>
[CmdletBinding()]
param(
    [ValidateSet('StagingOnly', 'ExternalSsdOnly', 'Both')]
    [string]$Mode = 'StagingOnly',

    [string]$StagingPath = 'D:\NAS_Staging',

    [string]$StagingShareName = 'NAS_Inbox',

    [string]$SsdDriveLetter = '',

    [string]$SsdShareName = 'ExternalSSD',

    [string]$CreateNasUser = '',

    [string]$PasswordFilePath = '',

    [string]$ResultLogPath = '',

    [switch]$NoPause
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Write-SetupLog {
    param(
        [string]$Message,
        [string]$Color = 'White'
    )
    Write-Host $Message -ForegroundColor $Color
    if ($ResultLogPath) {
        try {
            $logDir = Split-Path -Parent $ResultLogPath
            if ($logDir -and -not (Test-Path -LiteralPath $logDir)) {
                New-Item -ItemType Directory -Path $logDir -Force | Out-Null
            }
            $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $Message
            Add-Content -LiteralPath $ResultLogPath -Value $line -Encoding UTF8
        } catch { }
    }
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator
)

if (-not $isAdmin) {
    Write-SetupLog "Administrator privileges are required to configure SMB shares and firewall rules." "Yellow"
    $argList = @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', ('"{0}"' -f $PSCommandPath),
        '-Mode', $Mode,
        '-StagingPath', ('"{0}"' -f $StagingPath),
        '-StagingShareName', ('"{0}"' -f $StagingShareName)
    )
    if ($SsdDriveLetter)   { $argList += @('-SsdDriveLetter', $SsdDriveLetter, '-SsdShareName', ('"{0}"' -f $SsdShareName)) }
    if ($CreateNasUser)    { $argList += @('-CreateNasUser', ('"{0}"' -f $CreateNasUser)) }
    if ($PasswordFilePath) { $argList += @('-PasswordFilePath', ('"{0}"' -f $PasswordFilePath)) }
    if ($ResultLogPath)    { $argList += @('-ResultLogPath', ('"{0}"' -f $ResultLogPath)) }
    if ($NoPause)          { $argList += '-NoPause' }

    Write-SetupLog "Requesting UAC elevation..." "Cyan"
    $proc = Start-Process -FilePath 'powershell.exe' -ArgumentList $argList -Verb RunAs -Wait -PassThru
    exit $proc.ExitCode
}

if ($ResultLogPath) {
    try {
        $logDir = Split-Path -Parent $ResultLogPath
        if ($logDir -and -not (Test-Path -LiteralPath $logDir)) {
            New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        }
        Set-Content -LiteralPath $ResultLogPath -Value ("[{0}] Starting Windows NAS Setup ({1})" -f (Get-Date -Format 'HH:mm:ss'), $Mode) -Encoding UTF8
    } catch { }
}

try {
    Write-Host "=== Windows NAS Setup ($Mode) ===" -ForegroundColor Cyan

    # 1. Verify Private network profile
    $profiles = Get-NetConnectionProfile | Where-Object { $_.InterfaceAlias -notlike '*Bluetooth*' }
    foreach ($prof in $profiles) {
        if ($prof.NetworkCategory -eq 'Public') {
            Write-SetupLog "Switching network '$($prof.Name)' ($($prof.InterfaceAlias)) from Public to Private..." "Yellow"
            Set-NetConnectionProfile -InterfaceIndex $prof.InterfaceIndex -NetworkCategory Private
        } else {
            Write-SetupLog "Network '$($prof.Name)' ($($prof.InterfaceAlias)) is $($prof.NetworkCategory)." "Green"
        }
    }

    # 2. Ensure LanmanServer & SMB2/3 enabled & Firewall rules active
    Set-Service -Name LanmanServer -StartupType Automatic
    if ((Get-Service -Name LanmanServer).Status -ne 'Running') {
        Start-Service -Name LanmanServer
    }
    Set-SmbServerConfiguration -EnableSMB2Protocol $true -Force

    Enable-NetFirewallRule -DisplayGroup 'File and Printer Sharing' -ErrorAction SilentlyContinue
    Get-NetFirewallRule -DisplayGroup 'File and Printer Sharing' -ErrorAction SilentlyContinue |
        Where-Object { $_.Profile -match 'Private' } |
        Enable-NetFirewallRule -ErrorAction SilentlyContinue
    Write-SetupLog "SMB service and Private firewall rules enabled." "Green"

    # 3. Determine authorized Windows account(s)
    $currentAccount = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
    $authorizedAccounts = @($currentAccount)

    if ($CreateNasUser) {
        $secPwd = $null
        if ($PasswordFilePath) {
            try {
                if (-not (Test-Path -LiteralPath $PasswordFilePath)) {
                    throw "Password file not found: $PasswordFilePath"
                }
                Add-Type -AssemblyName System.Security
                $b64 = (Get-Content -LiteralPath $PasswordFilePath -Raw -Encoding UTF8).Trim()
                $encBytes = [Convert]::FromBase64String($b64)
                $plainBytes = [System.Security.Cryptography.ProtectedData]::Unprotect(
                    $encBytes,
                    $null,
                    [System.Security.Cryptography.DataProtectionScope]::CurrentUser
                )
                $plainText = [System.Text.Encoding]::UTF8.GetString($plainBytes)
                [Array]::Clear($plainBytes, 0, $plainBytes.Length)
                $secPwd = ConvertTo-SecureString -String $plainText -AsPlainText -Force
                $plainText = $null
            } finally {
                if (Test-Path -LiteralPath $PasswordFilePath) {
                    Remove-Item -LiteralPath $PasswordFilePath -Force -ErrorAction SilentlyContinue
                }
            }
        }

        $existingUser = Get-LocalUser -Name $CreateNasUser -ErrorAction SilentlyContinue
        if (-not $existingUser) {
            if (-not $secPwd) {
                $secPwd = Read-Host "Enter password for new local NAS user '$CreateNasUser'" -AsSecureString
            }
            New-LocalUser -Name $CreateNasUser -Password $secPwd -FullName 'NAS Access User' -Description 'Dedicated SMB NAS login' -PasswordNeverExpires | Out-Null
            Write-SetupLog "Created local NAS user '$CreateNasUser'." "Green"
        } else {
            if ($secPwd) {
                Set-LocalUser -Name $CreateNasUser -Password $secPwd
                Write-SetupLog "Updated password for existing local NAS user '$CreateNasUser'." "Green"
            } else {
                Write-SetupLog "Local user '$CreateNasUser' already exists; reusing it." "Yellow"
            }
        }
        $authorizedAccounts += "$env:COMPUTERNAME\$CreateNasUser"
    } elseif ($PasswordFilePath -and (Test-Path -LiteralPath $PasswordFilePath)) {
        Remove-Item -LiteralPath $PasswordFilePath -Force -ErrorAction SilentlyContinue
    }

    $authorizedAccounts = $authorizedAccounts | Select-Object -Unique

    function Set-NasShare {
        param(
            [string]$ShareName,
            [string]$FolderPath,
            [string[]]$Accounts
        )

        if (-not (Test-Path -LiteralPath $FolderPath)) {
            New-Item -ItemType Directory -Path $FolderPath -Force | Out-Null
        }

        # Grant NTFS Modify/FullControl on NTFS volumes (exFAT/FAT32 have no NTFS ACLs; SMB share permissions apply instead)
        $driveRoot = [System.IO.Path]::GetPathRoot([System.IO.Path]::GetFullPath($FolderPath)).TrimEnd('\')
        $disk = Get-CimInstance -ClassName Win32_LogicalDisk -Filter "DeviceID='$driveRoot'" -ErrorAction SilentlyContinue
        if ($disk -and $disk.FileSystem -eq 'NTFS') {
            $acl = Get-Acl -LiteralPath $FolderPath
            foreach ($acct in $Accounts) {
                $rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
                    $acct,
                    'FullControl',
                    'ContainerInherit,ObjectInherit',
                    'None',
                    'Allow'
                )
                $acl.AddAccessRule($rule)
            }
            Set-Acl -LiteralPath $FolderPath -AclObject $acl
        } elseif ($disk) {
            Write-SetupLog "Note: '$FolderPath' uses $($disk.FileSystem) (no NTFS ACLs); access is controlled via SMB share permissions." "Gray"
        }

        $existingShare = Get-SmbShare -Name $ShareName -ErrorAction SilentlyContinue
        if ($existingShare) {
            if ($existingShare.Path -ne $FolderPath) {
                Remove-SmbShare -Name $ShareName -Force
                $existingShare = $null
            }
        }

        if (-not $existingShare) {
            New-SmbShare -Name $ShareName -Path $FolderPath -FullAccess $Accounts -Description "NasTools Share ($FolderPath)" | Out-Null
            Write-SetupLog "Created SMB share '$ShareName' -> $FolderPath" "Green"
        } else {
            foreach ($acct in $Accounts) {
                Grant-SmbShareAccess -Name $ShareName -AccountName $acct -AccessRight Full -Force | Out-Null
            }
            Write-SetupLog "Updated SMB share '$ShareName' -> $FolderPath" "Green"
        }
    }

    # 4. Create requested shares
    if ($Mode -in @('StagingOnly', 'Both')) {
        Set-NasShare -ShareName $StagingShareName -FolderPath $StagingPath -Accounts $authorizedAccounts
    }

    if ($Mode -in @('ExternalSsdOnly', 'Both')) {
        if (-not $SsdDriveLetter) {
            $SsdDriveLetter = Read-Host "Enter the External SSD drive letter (e.g. S)"
        }
        $letter = $SsdDriveLetter.Trim().TrimEnd(':', '\').ToUpper()
        $ssdRoot = "${letter}:\"
        if (-not (Test-Path -LiteralPath $ssdRoot)) {
            Write-SetupLog "WARNING: External SSD drive '$ssdRoot' is not currently mounted. Plug it in and re-run for ExternalSSD share." "Yellow"
        } else {
            Set-NasShare -ShareName $SsdShareName -FolderPath $ssdRoot -Accounts $authorizedAccounts
        }
    }

    # 5. Print connection details
    $lanIp = (Get-NetIPAddress -AddressFamily IPv4 |
        Where-Object { $_.InterfaceAlias -notlike '*Loopback*' -and $_.IPAddress -notlike '169.254.*' } |
        Select-Object -First 1 -ExpandProperty IPAddress)
    if (-not $lanIp) { $lanIp = '<PC-LAN-IP>' }

    Write-Host ""
    Write-SetupLog "=== NAS Ready! ===" "Cyan"
    Write-SetupLog "Authorized Login(s): $($authorizedAccounts -join ', ')"
    Write-SetupLog "PC Hostname        : $env:COMPUTERNAME"
    Write-SetupLog "Wi-Fi / LAN IP     : $lanIp"
    Write-Host ""
    if ($Mode -in @('StagingOnly', 'Both')) {
        Write-SetupLog "Staging Share ($StagingShareName): \\$lanIp\$StagingShareName | smb://$lanIp/$StagingShareName" "Yellow"
    }
    if ($Mode -in @('ExternalSsdOnly', 'Both') -and $SsdDriveLetter) {
        Write-SetupLog "Direct SSD Share ($SsdShareName): \\$lanIp\$SsdShareName | smb://$lanIp/$SsdShareName" "Yellow"
    }
    Write-SetupLog "SUCCESS: Windows NAS setup completed." "Green"

    if (-not $NoPause) {
        Write-Host ""
        Write-Host "Tip: Reserve IP $lanIp for this PC in your router DHCP settings so the address never changes." -ForegroundColor Gray
        Read-Host "Press Enter to close"
    }
} catch {
    $errMsg = $_.Exception.Message
    Write-SetupLog "ERROR: $errMsg" "Red"
    if (-not $NoPause) {
        Read-Host "Setup failed. Press Enter to close"
    }
    exit 1
}
