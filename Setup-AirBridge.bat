@echo off
setlocal EnableExtensions DisableDelayedExpansion
title AirBridge LAN - developer setup
cd /d "%~dp0"

rem ======================= settings you may edit =======================
rem Leave empty to auto-detect this PC (x64 or ARM64). Or set to x64 / ARM64.
set "FORCE_PLATFORM="
rem =====================================================================

echo.
echo  ================================================
echo    AirBridge LAN - one-click developer setup
echo  ================================================
echo.

if not exist "%~dp0AirBridgeLAN.sln" (
    echo [ERROR] AirBridgeLAN.sln was not found next to this file.
    echo         Put Setup-AirBridge.bat in the AirBridgeLAN folder and run it again.
    pause
    exit /b 1
)

rem ---------------------------------------------------------------
rem  1. Administrator rights (needed to install tools; the app itself runs without them)
rem ---------------------------------------------------------------
net session >nul 2>&1
if errorlevel 1 goto elevate
goto admin_ok

:elevate
echo [1/6] Asking for administrator rights...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs -Wait"
exit /b

:admin_ok
echo [1/6] Running as administrator ... OK

rem ---------------------------------------------------------------
rem  2. Which CPU? winget available?
rem ---------------------------------------------------------------
set "ARCH=%PROCESSOR_ARCHITECTURE%"
if defined PROCESSOR_ARCHITEW6432 set "ARCH=%PROCESSOR_ARCHITEW6432%"
set "PLAT=x64"
if /i "%ARCH%"=="ARM64" set "PLAT=ARM64"
if defined FORCE_PLATFORM set "PLAT=%FORCE_PLATFORM%"
echo [2/6] This PC: %ARCH%   Build platform: %PLAT%

set "HAVE_WINGET="
where winget >nul 2>&1
if not errorlevel 1 set "HAVE_WINGET=1"

rem ---------------------------------------------------------------
rem  3. .NET 10 SDK (long-term support until November 2028; global.json pins the build to it)
rem ---------------------------------------------------------------
set "PATH=%ProgramFiles%\dotnet;%PATH%"
call :has_dotnet
if defined DOTNET_OK goto dotnet_ready

if not defined HAVE_WINGET goto no_winget
echo [3/6] Installing .NET 10 SDK with winget ...
winget install --id Microsoft.DotNet.SDK.10 -e --silent --accept-package-agreements --accept-source-agreements
set "PATH=%ProgramFiles%\dotnet;%PATH%"
call :has_dotnet
if not defined DOTNET_OK goto fail_dotnet

:dotnet_ready
rem The app ships with the .NET runtime of this SDK, so pick up the monthly security update if there is one.
echo       Checking for .NET security updates ...
if defined HAVE_WINGET winget upgrade --id Microsoft.DotNet.SDK.10 -e --silent --accept-package-agreements --accept-source-agreements >nul 2>&1
echo [3/6] .NET 10 SDK ... OK
goto vs_step

rem ---------------------------------------------------------------
rem  4. Visual Studio with the C++ tools that the WinUI XAML compiler needs
rem ---------------------------------------------------------------
:vs_step
set "PF86=%ProgramFiles(x86)%"
set "VSWHERE=%PF86%\Microsoft Visual Studio\Installer\vswhere.exe"
set "VS_RANGE=[18.0,)"
set "VSSETUP=%PF86%\Microsoft Visual Studio\Installer\setup.exe"

set "REQ=Microsoft.VisualStudio.Workload.ManagedDesktop Microsoft.VisualStudio.Workload.NativeDesktop Microsoft.VisualStudio.Component.VC.Tools.x86.x64"
set "ADD=--add Microsoft.VisualStudio.Workload.ManagedDesktop --add Microsoft.VisualStudio.Workload.NativeDesktop --add Microsoft.VisualStudio.Component.VC.Tools.x86.x64 --includeRecommended"
if /i "%PLAT%"=="ARM64" set "REQ=%REQ% Microsoft.VisualStudio.Component.VC.Tools.ARM64"
if /i "%PLAT%"=="ARM64" set "ADD=%ADD% --add Microsoft.VisualStudio.Component.VC.Tools.ARM64"

call :find_vs
if defined VSPATH goto vs_ready

set "ANYVS="
if exist "%VSWHERE%" for /f "usebackq delims=" %%i in (`call "%VSWHERE%" -latest -products * -version "%VS_RANGE%" -property installationPath`) do set "ANYVS=%%i"
if defined ANYVS goto vs_modify
goto vs_install

:vs_modify
echo [4/6] Visual Studio found at:
echo         %ANYVS%
echo       but the .NET + C++ build components are not all installed.
echo       Adding them now. This can take 10-30 minutes.
call :need_vs_closed
"%VSSETUP%" modify --installPath "%ANYVS%" %ADD% --passive --norestart --wait
set "RC=%errorlevel%"
if "%RC%"=="3010" set "REBOOT=1"
if not "%RC%"=="0" if not "%RC%"=="3010" goto fail_vs
goto vs_verify

:vs_install
if not defined HAVE_WINGET goto no_winget
echo [4/6] Visual Studio 2026 not found (.NET 10 needs it; an older Visual Studio can stay installed). Installing Visual Studio 2026 Community with winget.
echo       This downloads several GB and can take 20-60 minutes.
winget install --id Microsoft.VisualStudio.Community -e --accept-package-agreements --accept-source-agreements --override "--passive --norestart --wait %ADD%"
set "RC=%errorlevel%"
if "%RC%"=="3010" set "REBOOT=1"

:vs_verify
call :find_vs
if not defined VSPATH goto fail_vs

:vs_ready
echo [4/6] Visual Studio + C++ tools ... OK
echo         %VSPATH%
if defined REBOOT echo       NOTE: Windows asked for a restart. Restart this PC if the build below fails.

rem ---------------------------------------------------------------
rem  5. Restore NuGet packages and build
rem ---------------------------------------------------------------
rem Safety check: an outdated project file (WinForms/WPF switches) causes error MC6000.
findstr /i /c:"UseWindowsForms" /c:"UseWPF" /c:"WindowsForms" "%~dp0src\AirBridge.App\AirBridge.App.csproj" >nul 2>&1
if not errorlevel 1 goto old_project
set "MSBUILD=%VSPATH%\MSBuild\Current\Bin\MSBuild.exe"
if not exist "%MSBUILD%" goto fail_vs
echo.
echo [5/6] Restoring packages and building the app (Debug, %PLAT%) ...
"%MSBUILD%" "%~dp0src\AirBridge.App\AirBridge.App.csproj" /restore /m /nologo /v:minimal /p:Configuration=Debug /p:Platform=%PLAT%
if errorlevel 1 goto build_failed
echo [5/6] Build ... OK
set "BUILD_STATE=Build succeeded."
goto open_vs

:build_failed
set "BUILD_STATE=BUILD FAILED - Visual Studio will still open so you can see the errors."
echo.
echo [5/6] The build failed. See the messages above.
echo       Copy the first lines that contain the word "error" if you need help.

rem ---------------------------------------------------------------
rem  6. Open Visual Studio on the solution
rem ---------------------------------------------------------------
:open_vs
echo.
echo [6/6] Opening Visual Studio ...
call :need_vs_closed
rem Remove Visual Studio's cached per-user state so AirBridge.App becomes the startup project.
if exist "%~dp0.vs" rmdir /s /q "%~dp0.vs"
start "" "%VSPATH%\Common7\IDE\devenv.exe" "%~dp0AirBridgeLAN.sln"

echo.
echo  ================================================
echo    %BUILD_STATE%
echo  ================================================
echo   In Visual Studio:
echo     1. Platform box (top toolbar)  -^>  %PLAT%
echo     2. Startup project             -^>  AirBridge.App  (right-click it, Set as Startup Project)
echo     3. Press F5 to run. Windows asks for permission when you start Transfer Mode, not before.
echo     4. To publish: right-click AirBridge.App, then Publish.
echo  ================================================
echo.
pause
exit /b 0


rem ===============================================================
rem  helpers
rem ===============================================================
:has_dotnet
set "DOTNET_OK="
where dotnet >nul 2>&1
if errorlevel 1 goto :eof
dotnet --list-sdks 2>nul | findstr /b /r /c:"10\." >nul
if not errorlevel 1 set "DOTNET_OK=1"
goto :eof

:find_vs
set "VSPATH="
if not exist "%VSWHERE%" goto :eof
for /f "usebackq delims=" %%i in (`call "%VSWHERE%" -latest -products * -version "%VS_RANGE%" -requires %REQ% -property installationPath`) do set "VSPATH=%%i"
goto :eof

:need_vs_closed
tasklist /fi "imagename eq devenv.exe" 2>nul | find /i "devenv.exe" >nul
if errorlevel 1 goto :eof
echo.
echo   Visual Studio is currently open. Save your work and close it,
echo   then press any key to continue.
pause >nul
goto need_vs_closed

rem ===============================================================
rem  failures
rem ===============================================================
:no_winget
echo.
echo [ERROR] "winget" (App Installer) is not available on this PC, so tools cannot be installed automatically.
echo         Install these by hand, then run this file again:
echo           - .NET 10 SDK:  https://dotnet.microsoft.com/download/dotnet/10.0
echo           - Visual Studio 2026 Community: https://visualstudio.microsoft.com/downloads/
echo             with the workloads ".NET desktop development" and "Desktop development with C++"
echo         winget comes from "App Installer" in the Microsoft Store.
pause
exit /b 1

:fail_dotnet
echo.
echo [ERROR] The .NET 10 SDK could not be installed or found. Install the .NET 10 SDK from
echo         https://dotnet.microsoft.com/download/dotnet/10.0   and run this file again.
pause
exit /b 1

:fail_vs
echo.
echo [ERROR] Visual Studio / the C++ build tools could not be set up (code %RC%).
echo         Open "Visual Studio Installer" -^> Modify, and tick:
echo           - ".NET desktop development"
echo           - "Desktop development with C++"
if /i "%PLAT%"=="ARM64" echo           - Individual components: "MSVC - C++ ARM64/ARM64EC build tools (Latest)"
echo         Install, then run this file again.
pause
exit /b 1

:old_project
echo.
echo [ERROR] src\AirBridge.App\AirBridge.App.csproj is an OLD version (it still mentions WinForms/WPF).
echo         Replace the whole AirBridgeLAN folder with the latest AirBridgeLAN.zip, then run this file again.
pause
exit /b 1
