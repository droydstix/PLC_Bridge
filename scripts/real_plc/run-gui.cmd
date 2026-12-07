@echo off
rem PlcBridge with a window, on the REAL PLC (this folder's bridge.json). Do not run run-bridge.cmd at the same time.
start "" "C:\src\PLC_Bridge\PlcBridge.Gui\bin\Release\net10.0-windows\PlcBridge.Gui.exe" "%~dp0bridge.json"
