# PLC_Bridge

PlcBridge lets an AI agent (Claude, Gemini, Codex, a local model) read and write a Rockwell Logix PLC through a gate: blocklist, lease and heartbeat, arming by a person at the HMI, undo for every write, and a journal. Since v2.11 download and mode change are NOT approved by a person: `studio5000.allowOnline` is the only switch (see `PlcBridge/README.md`). It includes an emulator that runs an L5X export, so things can be tried with no PLC connected.

VB.NET, .NET 10, Windows. Current version: 2.12.0.

| Folder | What it is |
|---|---|
| `PlcBridge/` | Core, console build, MCP endpoint, stdio relay (`--mcp-stdio`), emulator, gate generator. `README.md` is the full reference. |
| `PlcBridge.Gui/` | The window (same core sources plus the forms). |
| `PlcBridge.S5k/` | Helper process for the Studio 5000 tools. Needs the Logix Designer SDK installed to build. |
| `PlcBridgeTests/` | Python test suites that run against a fake PLC and a fake SDK. Written for a Linux sandbox; the paths at the top of each file need adjusting. Suites that need real machine files are not included. |
| `scripts/` | The `.cmd` launchers, builders and self-tests. See `scripts/README.md` before using them. |

Start here: **[PlcBridge/SETUP_GUIDE.md](PlcBridge/SETUP_GUIDE.md)** (PC setup, then connecting each kind of agent).

## Build

```
dotnet build PlcBridge.Gui/PlcBridge.Gui.vbproj -c Release
dotnet build PlcBridge/PlcBridge.vbproj -c Release
dotnet build PlcBridge.S5k/PlcBridge.S5k.vbproj -c Release     (needs the Logix Designer SDK)
```

`scripts/real_plc/publish.cmd` makes the stand-alone folder (no .NET needed on the target PC). The published folder contains Rockwell's SDK client DLL, so it is not kept in this repo. Do not redistribute it.

## .NET and the Rockwell SDK

Rockwell's Logix Designer SDK 2.x is itself built for .NET 8 (end of life November 2026). PlcBridge runs on .NET 10; for the `s5k_*` tools the SDK's own two programs must be able to run on the PC as well:

- **`FtspAdapter.exe`** (32-bit, started by the helper): needs an x86 .NET runtime, version 8 or newer. The helper sets `DOTNET_ROLL_FORWARD=Major` for it, so .NET 10 x86 is enough. Symptom when no x86 runtime fits: `An unknown error has occurred` after about 100 s.
- **Logix Designer SDK Service** (`LdSdkServer.exe`, a 32-bit Windows service): needs x86 .NET Runtime, Windows Desktop Runtime and ASP.NET Core Runtime, version 8. If only newer ones are installed, add `"rollForward": "Major",` under `"tfm": "net8.0",` in `C:\Program Files (x86)\Rockwell Software\Studio 5000\Logix Designer SDK\LdSdkServer.runtimeconfig.json` (as administrator) and restart the service. Not supported by Rockwell; a repair or update of the SDK undoes it. Symptoms: `Could not reach LdSdkService` (service stopped) or `Unable to complete connection to LdSdkService` (service running without its runtime).

## Status

Tested: emulator, window self-test, Claude Desktop through the relay, and one real controller (tag read/write through the gate, upload, partial import, download, mode change). The Python suites have not been re-run since v2.10; `permit_test.py` describes the gates removed in v2.11. Use at your own risk: this writes to machine controllers. Have a qualified controls engineer review the gate routine before it goes into any PLC.

No machine programs, HMI files or project settings are stored here. `PlcBridge/bridge.json` is the default template.
