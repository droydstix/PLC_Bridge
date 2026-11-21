@echo off
rem Builds PlcBridge.Gui (the bridge with a window). Log: build_gui.log in this folder.
set REPO=C:\src\PLC_Bridge
echo START %DATE% %TIME% > "%~dp0build_gui.log"
dotnet build "%REPO%\PlcBridge.Gui\PlcBridge.Gui.vbproj" -c Release -v q -nologo >> "%~dp0build_gui.log" 2>&1
echo EXIT=%ERRORLEVEL% >> "%~dp0build_gui.log"
