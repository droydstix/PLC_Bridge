@echo off
rem Shows the PlcBridge approval dialog with sample text. Touches nothing. The answer is written to selftest\approval_demo.txt.
set EXE=C:\src\PLC_Bridge\PlcBridge\bin\Release\net10.0\PlcBridge.exe
if not exist "%~dp0selftest" mkdir "%~dp0selftest"
del /q "%~dp0selftest\approval_demo.txt" 2>nul
"%EXE%" --approval-demo "%~dp0selftest\approval_demo.txt" > "%~dp0selftest\approval_demo_console.log" 2>&1
