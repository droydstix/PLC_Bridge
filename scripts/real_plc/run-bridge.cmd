@echo off
title PlcBridge
set EXE=C:\src\PLC_Bridge\PlcBridge\bin\Release\net10.0\PlcBridge.exe
if not exist "%EXE%" set EXE=C:\src\PLC_Bridge\PlcBridge\bin\Debug\net10.0\PlcBridge.exe
if not exist "%EXE%" (
  echo PlcBridge.exe not built yet - open PlcBridge.vbproj in Visual Studio and Build.
  pause
  exit /b 1
)
"%EXE%" "%~dp0bridge.json"
pause
