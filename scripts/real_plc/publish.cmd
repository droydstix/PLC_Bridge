@echo off
rem Makes the stand-alone PlcBridge folder: runs on a PC with no .NET installed. Also zips it and tries it once.
rem Result:  dist\PlcBridge\   dist\PlcBridge_<version>.zip   log: publish.log   try-out: dist\test\
rem The folder is built beside the normal builds, so an open PlcBridge window does not get in the way.
setlocal
set REPO=C:\src\PLC_Bridge
set DIST=%~dp0dist
set OUT=%DIST%\PlcBridge
set LOG=%~dp0publish.log
echo START %DATE% %TIME% > "%LOG%"
set VER=0
for /f tokens^=2^ delims^=^" %%v in ('findstr /c:"Public Const Version" "%REPO%\PlcBridge\Program.vb"') do set VER=%%v
echo VERSION=%VER% >> "%LOG%"
if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%OUT%"

echo --- window >> "%LOG%"
dotnet publish "%REPO%\PlcBridge.Gui\PlcBridge.Gui.vbproj" -c Release -r win-x64 --self-contained true -o "%OUT%" -nologo -v q >> "%LOG%" 2>&1
echo EXIT_GUI=%ERRORLEVEL% >> "%LOG%"
echo --- console and relay >> "%LOG%"
dotnet publish "%REPO%\PlcBridge\PlcBridge.vbproj" -c Release -r win-x64 --self-contained true -o "%OUT%" -nologo -v q >> "%LOG%" 2>&1
echo EXIT_CONSOLE=%ERRORLEVEL% >> "%LOG%"
rem needs the Logix Designer SDK on this PC; without it the folder still works, minus the s5k tools
echo --- studio 5000 helper >> "%LOG%"
dotnet publish "%REPO%\PlcBridge.S5k\PlcBridge.S5k.vbproj" -c Release -r win-x64 --self-contained true -o "%OUT%" -nologo -v q >> "%LOG%" 2>&1
echo EXIT_S5K=%ERRORLEVEL% >> "%LOG%"

rem no project settings travel with the program
if exist "%OUT%\bridge.json" del "%OUT%\bridge.json"
copy /y "%REPO%\PlcBridge\SETUP_GUIDE.md" "%OUT%\" >nul
copy /y "%REPO%\PlcBridge\README.md" "%OUT%\" >nul
if exist "%REPO%\PlcBridge\agent" xcopy /e /i /y /q "%REPO%\PlcBridge\agent" "%OUT%\agent" >nul

echo --- contents >> "%LOG%"
dir /b "%OUT%\*.exe" "%OUT%\*.md" "%OUT%\Rockwell*.dll" "%OUT%\plctag*.dll" "%OUT%\bridge.json" >> "%LOG%" 2>&1

rem try-out: first start with no project known (makes a new one), and the relay against the emulator window if it is open
if exist "%DIST%\test" rmdir /s /q "%DIST%\test"
mkdir "%DIST%\test"
set PLCBRIDGE_PROJECTS_FILE=%DIST%\test\projects.json
set PLCBRIDGE_FIRSTRUN_NEW=%DIST%\test\newproj
start "" /wait "%OUT%\PlcBridge.Gui.exe" --snapshot "%DIST%\test\firstrun.png" --exit
echo EXIT_FIRSTRUN=%ERRORLEVEL% >> "%LOG%"
echo {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"dist-test","version":"1"}}} | "%OUT%\PlcBridge.exe" --mcp-stdio http://localhost:8766/mcp > "%DIST%\test\relay.txt" 2>&1

echo --- zip >> "%LOG%"
if exist "%DIST%\PlcBridge_%VER%.zip" del "%DIST%\PlcBridge_%VER%.zip"
tar -a -c -f "%DIST%\PlcBridge_%VER%.zip" -C "%DIST%" PlcBridge >> "%LOG%" 2>&1
echo EXIT_ZIP=%ERRORLEVEL% >> "%LOG%"
dir "%DIST%\*.zip" | findstr /i zip >> "%LOG%"
echo DONE %DATE% %TIME% >> "%LOG%"
