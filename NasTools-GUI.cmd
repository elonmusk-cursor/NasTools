@echo off
setlocal
cd /d "%~dp0"

set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "EXE=%~dp0gui\NasToolsApp.exe"
set "LOGDIR=%~dp0logs"
set "ERRLOG=%LOGDIR%\gui-error.log"

if not exist "%LOGDIR%" mkdir "%LOGDIR%"

rem Check if NasToolsApp.exe needs building or rebuilding
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command ^
  "$exe = '%EXE%';" ^
  "$srcs = @('%~dp0lib\FastIndexer.cs','%~dp0gui\FolderPicker.cs','%~dp0gui\CzkawkaIntegration.cs','%~dp0gui\NasToolsHost.cs');" ^
  "if (-not (Test-Path -LiteralPath $exe)) { exit 1 }" ^
  "$t = (Get-Item -LiteralPath $exe).LastWriteTimeUtc;" ^
  "foreach ($s in $srcs) { if ((Get-Item -LiteralPath $s).LastWriteTimeUtc -gt $t) { exit 1 } }" ^
  "exit 0"

if %ERRORLEVEL% NEQ 0 (
  echo Building NasTools GUI...
  if not exist "%CSC%" (
    echo ERROR: .NET Framework C# compiler not found at %CSC% >> "%ERRLOG%"
    echo ERROR: .NET Framework C# compiler not found at %CSC%
    pause
    exit /b 1
  )

  rem Stop any lingering NasToolsApp.exe (e.g. during 15s idle shutdown) so output exe is unlocked
  tasklist /FI "IMAGENAME eq NasToolsApp.exe" 2>nul | find /I "NasToolsApp.exe" >nul
  if %ERRORLEVEL% EQU 0 (
    taskkill /IM NasToolsApp.exe /F >nul 2>&1
    timeout /t 1 /nobreak >nul
  )

  "%CSC%" /nologo /target:winexe /warnaserror /optimize+ /out:"%EXE%" ^
    /reference:System.Web.Extensions.dll ^
    /reference:System.Windows.Forms.dll ^
    /reference:System.Drawing.dll ^
    /reference:System.Security.dll ^
    /reference:System.Management.dll ^
    /reference:Microsoft.VisualBasic.dll ^
    "%~dp0lib\FastIndexer.cs" "%~dp0gui\FolderPicker.cs" "%~dp0gui\CzkawkaIntegration.cs" "%~dp0gui\NasToolsHost.cs" > "%LOGDIR%\gui-build.log" 2>&1

  if %ERRORLEVEL% NEQ 0 (
    type "%LOGDIR%\gui-build.log" >> "%ERRLOG%"
    echo Failed to build NasToolsApp.exe. See %ERRLOG%
    type "%LOGDIR%\gui-build.log"
    pause
    exit /b 1
  )
)

start "" "%EXE%"
endlocal
