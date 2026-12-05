# NasTools — Windows NAS, Duplicate Scanner & Master File List Sync

Zero-dependency Windows 10 toolkit in `D:\Softwares\NasTools` using native SMB + compiled C#/.NET SHA-256 indexing.

> **Desktop App (Recommended):** Double-click `D:\Softwares\NasTools\NasTools-GUI.cmd` to open the sleek NasTools desktop window (Home, Smart Sync, Find Duplicates, Drive Catalog, Phone & Mac Sharing).
>
> **Terminal Menu / CLI:** Double-click `D:\Softwares\NasTools\NasTools.cmd` or run PowerShell scripts with `powershell -ExecutionPolicy Bypass -File .\ScriptName.ps1 ...`.

---

## 1. Choosing Your NAS Setup (Option 1 vs Option 2)

| Feature | Option 1: Direct External SSD as NAS | Option 2 (Recommended): Internal `D:\NAS_Staging` as NAS + Smart Sync |
|---|---|---|
| **Always available when PC is on?** | Only while SSD is plugged in | Yes (`D:\` has ~535 GB free) |
| **Safe from accidental unplugging?** | Risky if phone/Mac is writing | Completely safe |
| **Duplicate check before SSD copy?** | Manual | Automatic via Master File List |
| **Best when** | SSD stays permanently plugged into PC | You unplug/store the SSD or carry it around |

You can configure **Option 2**, **Option 1**, or **Both** with `Setup-NAS.ps1`.

### Run NAS Setup (Requests UAC Admin Prompt)

**Recommended (Option 2 + dedicated local NAS login for Mac/iPad/Android):**
```powershell
cd D:\Softwares\NasTools
.\Setup-NAS.ps1 -Mode StagingOnly -CreateNasUser nasuser
```

**Or configure Both (Internal `NAS_Inbox` + Direct `ExternalSSD` when plugged in as `S:`):**
```powershell
.\Setup-NAS.ps1 -Mode Both -SsdDriveLetter S -CreateNasUser nasuser
```
> **Tip:** Before sharing an external SSD directly, pin its drive letter in **Disk Management** (`Win+X` → Disk Management → right-click SSD → *Change Drive Letter and Paths* → pick `S:`) so Windows always mounts it on `S:\`.

### Connecting Your Devices (Same Wi-Fi)
*(Current PC: `DESKTOP-ARVQD4J`, Wi-Fi IP observed at setup: `192.168.1.41`)*
- **Windows:** Open File Explorer → `\\192.168.1.41\NAS_Inbox`
- **Mac (Finder):** Press `Cmd + K` → `smb://192.168.1.41/NAS_Inbox` → Registered User (`nasuser` or your Windows user)
- **iPad / iPhone (Built-in Files app):** Open **Files** → `...` → **Connect to Server** → `smb://192.168.1.41/NAS_Inbox`
- **Android:** Use **CX File Explorer** or **Solid Explorer** → Network → **SMB** → Host `192.168.1.41`, Share `NAS_Inbox`

### Optional: Access Outside Home Wi-Fi (Lowest Priority)
Install **Tailscale** (free personal plan) on this PC and your Mac/iPad/Android/Windows devices. Keep using the exact same SMB share (`smb://<PC-Tailscale-IP>/NAS_Inbox`) securely over WireGuard without opening router ports.

---

## 2. Full Duplicate File Scan (Read-Only Report Only)

Scans a drive using **Size grouping → 64 KB Head+Tail QuickHash → Full SHA-256** and generates both a CSV and searchable HTML report without moving or deleting any files:

```powershell
# Scan E:\ drive and open HTML report
.\Scan-Duplicates.ps1 -Paths E:\ -OpenReport

# Scan External SSD (e.g. S:\) once plugged in
.\Scan-Duplicates.ps1 -Paths S:\ -OpenReport
```
Reports are saved to `D:\Softwares\NasTools\reports\`.

### Optional: Czkawka Similar Photos, Music, Videos & Cached Scans
If `windows_czkawka_cli.exe` (`winget install qarmin.czkawka.cli`) is installed, **Find Duplicates** in the GUI (and `Scan-MediaCzkawka.ps1` / Option `6` in `NasTools.cmd`) also unlocks:
- **Exact Duplicates — Czkawka Fast Cached (BLAKE3)** (persists hashes across runs)
- **Similar Photos** (perceptual match across resized/re-saved/WhatsApp photos)
- **Similar Music** (by ID3 tags or audio fingerprint)
- **Similar Videos** (requires `ffmpeg`), **Broken / Corrupt Files**, and **Empty Folders**

---

## 3. Master File List & Fast Copy (No Full Volume Re-Scan)

### Step A: Build the Master File List Once
Plug in your external SSD (e.g. `F:\` or `S:\`) and choose either:

1. **Fast Metadata Mode (seconds–minutes, recommended for large drives):**
   ```powershell
   .\Update-MasterIndex.ps1 -TargetPath F:\ -MetadataOnly
   ```
   Indexes every file's path, size, and modified time immediately. Later, when you check or sync new files, any file with a matching size is hashed lazily on demand and saved into the Master Index automatically.

2. **Full SHA-256 Mode (slower once, enables 100% offline duplicate checks when SSD is unplugged):**
   ```powershell
   .\Update-MasterIndex.ps1 -TargetPath F:\
   ```

Both modes save the Master File List to:
1. `F:\.NasMasterIndex\nas_master_index.csv` (hidden folder on the SSD)
2. `D:\Softwares\NasTools\indexes\<DriveId>.master.csv` (cached mirror on your PC)

If you ever add files to `F:\` manually without `Sync-ToSSD.ps1`, re-running `Update-MasterIndex.ps1` skips unchanged files and **only processes newly added or changed files**.

### Step B: Check Incoming Files Without Scanning the SSD
Even if `S:\` has 2 TB of files (or isn't even plugged in yet!), check `D:\NAS_Staging` against the cached Master File List in seconds:
```powershell
.\Check-Incoming.ps1 -SourcePath D:\NAS_Staging -TargetPath S:\
```

### Step C: Smart Deduplicated Copy to External SSD
Preview first (`-DryRun`), then copy only new unique files and update the Master File List on the fly:
```powershell
# Preview
.\Sync-ToSSD.ps1 -SourcePath D:\NAS_Staging -TargetPath S:\ -TargetSubDir "NAS_Imports" -DryRun

# Copy new files only (skips duplicates already on SSD or inside staging)
.\Sync-ToSSD.ps1 -SourcePath D:\NAS_Staging -TargetPath S:\ -TargetSubDir "NAS_Imports"
```
Add `-MoveFromSource` if you want files removed from `D:\NAS_Staging` after SHA-256-verified copy to the SSD.
