@echo off
rem Starts the window with NO project argument, the way a taskbar pin does, and saves a picture of what opens.
rem Uses the self-test's project list (run selftest-gui.cmd first). Result: selftest\noarg.png
set REPO=C:\src\PLC_Bridge
set PLCBRIDGE_PROJECTS_FILE=%~dp0selftest\gui\projects_test.json
if exist "%~dp0selftest\noarg.png" del "%~dp0selftest\noarg.png"
start "" "%REPO%\PlcBridge.Gui\bin\Release\net10.0-windows\PlcBridge.Gui.exe" --snapshot "%~dp0selftest\noarg.png" --exit
