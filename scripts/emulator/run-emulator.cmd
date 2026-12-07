@echo off
title PlcBridge EMULATOR
rem Runs PlcBridge against the built-in PLC emulator (no machine). MCP endpoint: http://localhost:8766/mcp
set EXE=C:\src\PLC_Bridge\PlcBridge\bin\Release\net10.0\PlcBridge.exe
if not exist "%EXE%" set EXE=C:\src\PLC_Bridge\PlcBridge\bin\Debug\net10.0\PlcBridge.exe
if not exist "%EXE%" (
  echo PlcBridge.exe not built yet - run _plc_bridge\build-bridge.cmd
  pause
  exit /b 1
)
"%EXE%" "%~dp0bridge.json"
pause
