@echo off
rem Close test: opens the window on a test project whose PLC does not answer, closes it the way the X button and Yes do,
rem and checks that the program is gone. Needs selftest\gui\newproj (made by selftest-gui.cmd). Result: selftest\close_test.txt
set REPO=C:\src\PLC_Bridge
set OUT=%~dp0selftest\close_test.txt
set PLCBRIDGE_PROJECTS_FILE=%~dp0selftest\gui\projects_test.json
set PLCBRIDGE_TEST_CLOSE_YES=1
echo BEFORE %TIME% > "%OUT%"
tasklist /fi "imagename eq PlcBridge.Gui.exe" /fo csv /nh >> "%OUT%"
start "" "%REPO%\PlcBridge.Gui\bin\Release\net10.0-windows\PlcBridge.Gui.exe" "%~dp0selftest\gui\newproj\bridge.json" --close-after 8
ping -n 6 127.0.0.1 > nul
echo RUNNING %TIME% >> "%OUT%"
tasklist /fi "imagename eq PlcBridge.Gui.exe" /fo csv /nh >> "%OUT%"
ping -n 18 127.0.0.1 > nul
echo AFTER %TIME% >> "%OUT%"
tasklist /fi "imagename eq PlcBridge.Gui.exe" /fo csv /nh >> "%OUT%"
echo DONE >> "%OUT%"
