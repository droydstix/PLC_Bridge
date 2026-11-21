@echo off
rem Force-stops every PlcBridge window (PlcBridge.Gui.exe). The heartbeat stops with it, so the PLC disarms. Use the window's own Exit when you can.
taskkill /f /im PlcBridge.Gui.exe > "%~dp0stop_gui.log" 2>&1
