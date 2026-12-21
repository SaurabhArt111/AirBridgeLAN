@echo off
setlocal EnableExtensions DisableDelayedExpansion
title AirBridge LAN - build installer
cd /d "%~dp0"

rem  Usage:   Publish-AirBridge.bat            (x64, for normal Intel/AMD PCs)
rem           Publish-AirBridge.bat arm64      (for Snapdragon / ARM PCs)
rem
rem  Result:  dist\AirBridgeLAN-Setup-x64.exe   <- copy THIS ONE FILE to the other PC and run it
rem           dist\AirBridgeLAN-x64.zip         <- same app as a plain zip (no installer)

set "PLAT=x64"
set "RID=win-x64"
set "ARCHALLOWED=x64compatible"
if /i "%~1"=="arm64" set "PLAT=ARM64"
if /i "%~1"=="arm64" set "RID=win-arm64"
if /i "%~1"=="arm64" set "ARCHALLOWED=arm64"

set "PROJ=%~dp0src\AirBridge.App\AirBridge.App.csproj"
set "DIST=%~dp0dist"
set "PUB=%~dp0dist\publish-%PLAT%"
set "ZIP=%~dp0dist\AirBridgeLAN-%PLAT%.zip"

echo.
echo  ================================================
echo    AirBridge LAN - build installer (%PLAT%)
echo  ================================================
echo.

if not exist "%PROJ%" (
    echo [ERROR] Run this file from inside the AirBridgeLAN folder.
    pause
    exit /b 1
)

rem ---- find Visual Studio's MSBuild (the XAML compiler needs Visual Studio's C++ tools)
set "PF86=%ProgramFiles(x86)%"
set "VSWHERE=%PF86%\Microsoft Visual Studio\Installer\vswhere.exe"
set "VSPATH="
if exist "%VSWHERE%" for /f "usebackq delims=" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Workload.ManagedDesktop Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSPATH=%%i"
if not defined VSPATH goto no_vs
set "MSBUILD=%VSPATH%\MSBuild\Current\Bin\MSBuild.exe"
if not exist "%MSBUILD%" goto no_vs

rem ---- 1. publish
echo [1/4] Publishing the app (Release, %PLAT%, self-contained) ...
if exist "%PUB%" rmdir /s /q "%PUB%"
"%MSBUILD%" "%PROJ%" /restore /nologo /v:minimal /t:Publish /p:Configuration=Release /p:Platform=%PLAT% /p:RuntimeIdentifier=%RID% /p:SelfContained=true "/p:PublishDir=%PUB%"
if errorlevel 1 goto publish_failed
if not exist "%PUB%\AirBridge.exe" goto publish_failed

set "FILES=?"
for /f %%c in ('dir /s /b /a-d "%PUB%" ^| find /c /v ""') do set "FILES=%%c"
echo       Done. The publish folder has %FILES% files - that is normal for a self-contained WinUI app.

rem ---- 2. zip
echo [2/4] Making the zip ...
if exist "%ZIP%" del /q "%ZIP%"
powershell -NoProfile -ExecutionPolicy Bypass -Command "Compress-Archive -Path '%PUB%\*' -DestinationPath '%ZIP%' -Force"
if errorlevel 1 echo       (zip failed - the installer below is still fine)

rem ---- 3. Inno Setup (one-file installer)
echo [3/4] Looking for Inno Setup ...
call :find_iscc
if defined ISCC goto have_iscc
where winget >nul 2>&1
if errorlevel 1 goto no_inno
echo       Not found. Installing Inno Setup with winget ...
winget install --id JRSoftware.InnoSetup -e --silent --accept-package-agreements --accept-source-agreements
call :find_iscc
if not defined ISCC goto no_inno

:have_iscc
echo [4/4] Building the single-file installer ...
"%ISCC%" /Q "/DSourceDir=%PUB%" "/DOutDir=%DIST%" "/DArch=%PLAT%" "/DArchAllowed=%ARCHALLOWED%" "%~dp0installer\AirBridge.iss"
if errorlevel 1 goto inno_failed

echo.
echo  ================================================
echo    DONE
echo      Installer: %DIST%\AirBridgeLAN-Setup-%PLAT%.exe
echo      Zip:       %ZIP%
echo.
echo    On the OTHER PC: copy the Setup .exe over (USB stick or cable),
echo    run it, accept the UAC prompt. Nothing else needs to be installed there.
echo    The file is not code-signed, so Windows SmartScreen may say "Windows protected
echo    your PC": click "More info" and then "Run anyway".
echo  ================================================
start "" explorer "%DIST%"
echo.
pause
exit /b 0

:find_iscc
set "ISCC="
if exist "%PF86%\Inno Setup 6\ISCC.exe" set "ISCC=%PF86%\Inno Setup 6\ISCC.exe"
if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if exist "%LocalAppData%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LocalAppData%\Programs\Inno Setup 6\ISCC.exe"
goto :eof

:no_vs
echo [ERROR] Visual Studio with the .NET and C++ workloads was not found.
echo         Run Setup-AirBridge.bat first, then run this file again.
pause
exit /b 1

:publish_failed
echo.
echo [ERROR] Publish failed. Copy the first lines that contain the word "error" if you need help.
pause
exit /b 1

:no_inno
echo.
echo [NOTE] Inno Setup could not be installed automatically, so there is no Setup.exe yet.
echo        The zip is ready: %ZIP%
echo        Copy the zip to the other PC, extract it, and run AirBridge.exe.
echo        (For a single-file installer, install Inno Setup 6 from https://jrsoftware.org/isdl.php and run this file again.)
start "" explorer "%DIST%"
pause
exit /b 0

:inno_failed
echo.
echo [ERROR] The installer could not be built. The zip is still usable: %ZIP%
pause
exit /b 1
