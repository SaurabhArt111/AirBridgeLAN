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

rem ---- find Visual Studio's MSBuild (.NET 10 needs Visual Studio 2026 = 18.x; the XAML compiler needs its C++ tools)
set "PF86=%ProgramFiles(x86)%"
set "VSWHERE=%PF86%\Microsoft Visual Studio\Installer\vswhere.exe"
set "VS_RANGE=[18.0,)"
set "VSPATH="
if exist "%VSWHERE%" for /f "usebackq delims=" %%i in (`call "%VSWHERE%" -latest -products * -version "%VS_RANGE%" -requires Microsoft.VisualStudio.Workload.ManagedDesktop Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSPATH=%%i"
if not defined VSPATH goto no_vs
set "MSBUILD=%VSPATH%\MSBuild\Current\Bin\MSBuild.exe"
if not exist "%MSBUILD%" goto no_vs

rem ---- 1. publish
echo [1/5] Publishing the app (Release, %PLAT%, self-contained) ...
if exist "%PUB%" rmdir /s /q "%PUB%"
"%MSBUILD%" "%PROJ%" /restore /nologo /v:minimal /t:Publish /p:Configuration=Release /p:Platform=%PLAT% /p:RuntimeIdentifier=%RID% /p:SelfContained=true "/p:PublishDir=%PUB%"
if errorlevel 1 goto publish_failed
if not exist "%PUB%\AirBridge.exe" goto publish_failed

rem     Windows ML / DirectML come with every self-contained Windows App SDK app. AirBridge uses no AI: leave them out (about 40 MB).
for %%f in (onnxruntime.dll onnxruntime_providers_shared.dll DirectML.dll Microsoft.Windows.AI.MachineLearning.dll) do if exist "%PUB%\%%f" del /q "%PUB%\%%f"

rem     The app is English only; WinUI brings its built-in texts in about 80 other languages.
for /d %%d in ("%PUB%\*-*") do if /i not "%%~nxd"=="en-us" if exist "%%d\Microsoft.ui.xaml.dll.mui" rmdir /s /q "%%d"

rem     Which .NET is inside? This installer carries its own copy, so it is only as up to date as the SDK on this PC.
set "NETVER=unknown"
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "(Get-Item '%PUB%\coreclr.dll').VersionInfo.ProductVersion.Split('+')[0]"`) do set "NETVER=%%v"
echo       .NET runtime in this build: %NETVER%   (update monthly: winget upgrade Microsoft.DotNet.SDK.10)

set "FILES=?"
for /f %%c in ('dir /s /b /a-d "%PUB%" ^| find /c /v ""') do set "FILES=%%c"
echo       Done. The publish folder has %FILES% files - that is normal for a self-contained WinUI app.

rem ---- 2. right-click menu: native DLL + identity package (optional: the app works without it)
echo [2/5] Building the right-click menu ...
copy /y "%~dp0installer\AirBridge-Integration.ps1" "%PUB%\" >nul
"%MSBUILD%" "%~dp0src\AirBridge.ShellExt\AirBridge.ShellExt.vcxproj" /nologo /v:minimal /p:Configuration=Release /p:Platform=%PLAT% "/p:OutDir=%DIST%\shellext-%PLAT%\\" "/p:IntDir=%DIST%\shellext-%PLAT%\obj\\"
if errorlevel 1 goto menu_failed
copy /y "%DIST%\shellext-%PLAT%\AirBridge.ShellExt.dll" "%PUB%\" >nul
if errorlevel 1 goto menu_failed
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0installer\Build-ShellMenu.ps1" -PublishDir "%PUB%" -Arch %PLAT%
if errorlevel 1 echo       The entry will only appear under "Show more options" on Windows 11.
goto menu_done
:menu_failed
echo       [WARNING] The menu DLL did not build, so "Send with AirBridge" will be missing. Everything else is fine.
:menu_done

rem ---- code signing (optional): set AIRBRIDGE_SIGN to the thumbprint of your code-signing certificate before running this file
if not defined AIRBRIDGE_SIGN goto app_signed
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0installer\Sign-Files.ps1" -Thumbprint "%AIRBRIDGE_SIGN%" -Files "%PUB%\AirBridge.exe","%PUB%\AirBridge.dll","%PUB%\AirBridge.Core.dll","%PUB%\AirBridge.ShellExt.dll"
if errorlevel 1 goto sign_failed
:app_signed

rem ---- 3. zip
echo [3/5] Making the zip ...
if exist "%ZIP%" del /q "%ZIP%"
powershell -NoProfile -ExecutionPolicy Bypass -Command "Compress-Archive -Path '%PUB%\*' -DestinationPath '%ZIP%' -Force"
if errorlevel 1 echo       (zip failed - the installer below is still fine)

rem ---- 4. Inno Setup (one-file installer)
echo [4/5] Looking for Inno Setup ...
call :find_iscc
if defined ISCC goto have_iscc
where winget >nul 2>&1
if errorlevel 1 goto no_inno
echo       Not found. Installing Inno Setup with winget ...
winget install --id JRSoftware.InnoSetup -e --silent --accept-package-agreements --accept-source-agreements
call :find_iscc
if not defined ISCC goto no_inno

:have_iscc
echo [5/5] Building the single-file installer ...
"%ISCC%" /Q "/DSourceDir=%PUB%" "/DOutDir=%DIST%" "/DArch=%PLAT%" "/DArchAllowed=%ARCHALLOWED%" "%~dp0installer\AirBridge.iss"
if errorlevel 1 goto inno_failed
if not defined AIRBRIDGE_SIGN goto setup_signed
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0installer\Sign-Files.ps1" -Thumbprint "%AIRBRIDGE_SIGN%" -Files "%DIST%\AirBridgeLAN-Setup-%PLAT%.exe"
if errorlevel 1 goto sign_failed
:setup_signed
powershell -NoProfile -Command "Get-FileHash '%DIST%\AirBridgeLAN-Setup-%PLAT%.exe','%ZIP%' -Algorithm SHA256 | ForEach-Object { $_.Hash.ToLower() + '  ' + (Split-Path $_.Path -Leaf) } | Set-Content '%DIST%\SHA256SUMS-%PLAT%.txt'"
rem     The website offers this file for download: put it next to the page, ready to upload.
if not exist "%~dp0website\download" mkdir "%~dp0website\download"
copy /y "%DIST%\AirBridgeLAN-Setup-%PLAT%.exe" "%~dp0website\download\" >nul
copy /y "%DIST%\SHA256SUMS-%PLAT%.txt" "%~dp0website\download\" >nul

echo.
echo  ================================================
echo    DONE
echo      Installer: %DIST%\AirBridgeLAN-Setup-%PLAT%.exe
echo      Zip:       %ZIP%
echo      Checksums: %DIST%\SHA256SUMS-%PLAT%.txt
echo      Website:   %~dp0website   (setup file included, ready to upload)
echo.
echo    On the OTHER PC: copy the Setup .exe over (USB stick or cable),
echo    run it, accept the UAC prompt. Nothing else needs to be installed there.
echo    Unless you signed it (AIRBRIDGE_SIGN), the file is not code-signed, so Windows SmartScreen may say "Windows protected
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
echo [ERROR] Visual Studio 2026 with the .NET and C++ workloads was not found.
echo         Run Setup-AirBridge.bat first, then run this file again.
pause
exit /b 1

:sign_failed
echo.
echo [ERROR] Signing failed. Check the thumbprint in AIRBRIDGE_SIGN, or clear it to build without a signature.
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
