@echo off
rem Checks the Claude Desktop relay (PlcBridge.exe --mcp-stdio) against whichever bridge windows are running.
rem Result: selftest\relay_test.txt
set EXE=C:\src\PLC_Bridge\PlcBridge\bin\Release\net10.0\PlcBridge.exe
set OUT=%~dp0selftest\relay_test.txt
echo %DATE% %TIME% > "%OUT%"
echo --- emulator 8766 >> "%OUT%"
echo {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"status","arguments":{}}}| "%EXE%" --mcp-stdio http://localhost:8766/mcp >> "%OUT%" 2>&1
echo. >> "%OUT%"
echo --- real 8765 >> "%OUT%"
echo {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"status","arguments":{}}}| "%EXE%" --mcp-stdio http://localhost:8765/mcp >> "%OUT%" 2>&1
echo. >> "%OUT%"
echo DONE >> "%OUT%"
