@echo off
setlocal
cd /d "%~dp0"

:MENU
cls
echo ============================================================
echo   NasTools - Windows NAS, Duplicate Scan ^& Master Index Sync
echo ============================================================
echo.
echo   1. Setup Windows NAS (Internal Staging / External SSD)
echo   2. Full Duplicate File Scan (Read-Only Report)
echo   3. Build / Update Master File List for a Drive
echo   4. Fast Pre-Copy Check (Using Master File List)
echo   5. Smart Sync to External SSD (Skip Duplicates)
echo   6. Czkawka Media ^& Cached Scan (Similar Photos / Music / Broken)
echo   0. Exit
echo.
set /p CHOICE=Select an option [0-6]: 

if "%CHOICE%"=="1" goto SETUP_NAS
if "%CHOICE%"=="2" goto SCAN_DUPS
if "%CHOICE%"=="3" goto UPDATE_INDEX
if "%CHOICE%"=="4" goto CHECK_INCOMING
if "%CHOICE%"=="5" goto SYNC_SSD
if "%CHOICE%"=="6" goto CZKAWKA_SCAN
if "%CHOICE%"=="0" goto END
goto MENU

:SETUP_NAS
echo.
echo Modes: StagingOnly (Option 2), ExternalSsdOnly (Option 1), Both
set /p NAS_MODE=Enter Mode [StagingOnly]: 
if "%NAS_MODE%"=="" set NAS_MODE=StagingOnly
set /p NAS_USER=Create dedicated local NAS username (blank to skip, e.g. nasuser): 
set "SSD_ARG="
if /i "%NAS_MODE%"=="ExternalSsdOnly" set /p SSD_LETTER=Enter External SSD drive letter (e.g. S): 
if /i "%NAS_MODE%"=="Both" set /p SSD_LETTER=Enter External SSD drive letter (e.g. S): 
if defined SSD_LETTER set "SSD_ARG=-SsdDriveLetter %SSD_LETTER%"
set "USER_ARG="
if not "%NAS_USER%"=="" set "USER_ARG=-CreateNasUser %NAS_USER%"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Setup-NAS.ps1" -Mode %NAS_MODE% %SSD_ARG% %USER_ARG%
set "SSD_LETTER="
pause
goto MENU

:SCAN_DUPS
echo.
set /p SCAN_PATH=Enter drive or folder to scan (e.g. E:\ or S:\): 
if "%SCAN_PATH%"=="" goto MENU
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Scan-Duplicates.ps1" -Paths "%SCAN_PATH%" -OpenReport
pause
goto MENU

:UPDATE_INDEX
echo.
set /p IDX_PATH=Enter drive or folder to index (e.g. S:\ or E:\): 
if "%IDX_PATH%"=="" goto MENU
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-MasterIndex.ps1" -TargetPath "%IDX_PATH%"
pause
goto MENU

:CHECK_INCOMING
echo.
set /p SRC_PATH=Enter source folder to check [D:\NAS_Staging]: 
if "%SRC_PATH%"=="" set SRC_PATH=D:\NAS_Staging
set /p TGT_PATH=Enter target drive (e.g. S:\): 
if "%TGT_PATH%"=="" goto MENU
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Check-Incoming.ps1" -SourcePath "%SRC_PATH%" -TargetPath "%TGT_PATH%"
pause
goto MENU

:SYNC_SSD
echo.
set /p SRC_PATH=Enter source folder [D:\NAS_Staging]: 
if "%SRC_PATH%"=="" set SRC_PATH=D:\NAS_Staging
set /p TGT_PATH=Enter target SSD drive (e.g. S:\): 
if "%TGT_PATH%"=="" goto MENU
set /p SUB_DIR=Optional subfolder on SSD (blank for root, e.g. NAS_Imports): 
set /p DRY_ASK=Run Dry-Run preview first? (Y/N) [Y]: 
if "%DRY_ASK%"=="" set DRY_ASK=Y
set "DRY_FLAG="
if /i "%DRY_ASK%"=="Y" set "DRY_FLAG=-DryRun"
set "SUB_FLAG="
if not "%SUB_DIR%"=="" set "SUB_FLAG=-TargetSubDir "%SUB_DIR%""
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Sync-ToSSD.ps1" -SourcePath "%SRC_PATH%" -TargetPath "%TGT_PATH%" %SUB_FLAG% %DRY_FLAG%
pause
goto MENU

:CZKAWKA_SCAN
echo.
echo Modes: SimilarImages, SimilarMusic, ExactCached, SimilarVideos, BrokenFiles, EmptyFolders
set /p CZK_MODE=Enter Mode [SimilarImages]: 
if "%CZK_MODE%"=="" set CZK_MODE=SimilarImages
set /p CZK_PATH=Enter folder or drive to scan (e.g. E:\pic or F:\): 
if "%CZK_PATH%"=="" goto MENU
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Scan-MediaCzkawka.ps1" -Paths "%CZK_PATH%" -Mode %CZK_MODE% -OpenReport
pause
goto MENU

:END
endlocal
