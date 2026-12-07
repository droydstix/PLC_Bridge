@echo off
rem Starts the PlcBridge window on the emulator, saves a picture of it to selftest\gui.png after 5 s, and closes it.
if not exist "%~dp0selftest" mkdir "%~dp0selftest"
del /q "%~dp0selftest\gui.png" 2>nul
start "" "C:\src\PLC_Bridge\PlcBridge.Gui\bin\Release\net10.0-windows\PlcBridge.Gui.exe" "%~dp0bridge.json" --snapshot "%~dp0selftest\gui.png" --exit
