@echo off
rem Builds PlcBridge.Gui, then runs the window's own self-test on the emulator (about 1 minute; the window opens and closes by itself).
rem Results: selftest\gui\selftest_gui.txt and pictures. Uses a test project list, not the real one.
set REPO=C:\src\PLC_Bridge
echo START %DATE% %TIME% > "%~dp0build_gui.log"
dotnet build "%REPO%\PlcBridge.Gui\PlcBridge.Gui.vbproj" -c Release -v q -nologo >> "%~dp0build_gui.log" 2>&1
set RC=%ERRORLEVEL%
echo EXIT=%RC% >> "%~dp0build_gui.log"
if not "%RC%"=="0" goto :eof
if exist "%~dp0selftest\gui" rmdir /s /q "%~dp0selftest\gui"
mkdir "%~dp0selftest\gui"
set PLCBRIDGE_PROJECTS_FILE=%~dp0selftest\gui\projects_test.json
rem When the self-test ends the window switches itself to the test project made during the run; that window saves switched.png and closes.
set PLCBRIDGE_SELFTEST_SWITCH=%~dp0selftest\gui\newproj\bridge.json
set "PLCBRIDGE_SWITCH_ARGS=--snapshot "%~dp0selftest\gui\switched.png" --exit"
start "" "%REPO%\PlcBridge.Gui\bin\Release\net10.0-windows\PlcBridge.Gui.exe" "%~dp0bridge.json" --gate-l5x "%~dp0project.L5X" --selftest "%~dp0selftest\gui" --selftest-write Example_Setpoint 37.5
