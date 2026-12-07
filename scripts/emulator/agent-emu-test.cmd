@echo off
rem First run of a real MCP client against PlcBridge: Claude Code (headless) on the EMULATOR bridge, port 8766. No PLC involved.
rem Starts the console bridge for 5 minutes, runs the agent with only the plcbridge-emu tools, saves what it answered.
rem Results: selftest\agent\agent_answer.txt, agent_err.txt, run.log
set REPO=C:\src\PLC_Bridge
set OUT=%~dp0selftest\agent
if not exist "%OUT%" mkdir "%OUT%"
set LOG=%OUT%\run.log
echo START %DATE% %TIME% > "%LOG%"
set CLAUDE=%USERPROFILE%\.local\bin\claude.exe
if not exist "%CLAUDE%" (echo claude.exe not found at %CLAUDE% >> "%LOG%" & exit /b 1)
"%CLAUDE%" --version >> "%LOG%" 2>&1
start "PlcBridge EMULATOR (agent test)" /min "%REPO%\PlcBridge\bin\Release\net10.0\PlcBridge.exe" "%~dp0bridge.json" --exit-after 300
ping -n 8 127.0.0.1 > nul
curl -s -m 5 -o "%OUT%\mcp_probe.txt" -w "probe http %%{http_code}\n" -X POST -H "Content-Type: application/json" -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}" http://localhost:8766/mcp >> "%LOG%" 2>&1
cd /d "%OUT%"
echo AGENT START %TIME% >> "%LOG%"
type "%~dp0agent_prompt.txt" | "%CLAUDE%" -p --mcp-config "%~dp0mcp_emu.json" --strict-mcp-config --allowedTools "mcp__plcbridge-emu" --disallowedTools "Bash,Write,Edit,NotebookEdit,WebFetch,WebSearch" --max-turns 40 > "%OUT%\agent_answer.txt" 2> "%OUT%\agent_err.txt"
echo AGENT EXIT=%ERRORLEVEL% %TIME% >> "%LOG%"
echo DONE >> "%LOG%"
