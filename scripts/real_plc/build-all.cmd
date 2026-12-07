@echo off
rem Builds everything: PlcBridge, the Studio 5000 helper and the window. Logs: build.log, build_s5k.log, build_gui.log.
call "%~dp0build-bridge.cmd"
call "%~dp0build-gui.cmd"
