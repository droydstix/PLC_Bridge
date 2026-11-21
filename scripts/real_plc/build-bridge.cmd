@echo off
rem Builds PlcBridge and its Studio 5000 helper (Release). Results: build.log and build_s5k.log next to this file.
set REPO=C:\src\PLC_Bridge
cd /d "%REPO%\PlcBridge"
echo START %DATE% %TIME% > "%~dp0build.log"
dotnet --version >> "%~dp0build.log" 2>&1
dotnet build PlcBridge.vbproj -c Release -nologo >> "%~dp0build.log" 2>&1
echo EXIT=%ERRORLEVEL% >> "%~dp0build.log"
rem The helper needs the Logix Designer SDK's NuGet package. If this part fails, PlcBridge itself is still built.
cd /d "%REPO%\PlcBridge.S5k"
echo START %DATE% %TIME% > "%~dp0build_s5k.log"
dotnet nuget list source >> "%~dp0build_s5k.log" 2>&1
dotnet build PlcBridge.S5k.vbproj -c Release -nologo >> "%~dp0build_s5k.log" 2>&1
echo EXIT=%ERRORLEVEL% >> "%~dp0build_s5k.log"
