# PLC_Bridge

PlcBridge lets an AI agent (Claude, Gemini, Codex, a local model) read and write a Rockwell Logix PLC through a gate: blocklist, lease and heartbeat, arming by a person at the HMI, undo for every write, a journal, and person-approved download and mode change. It includes an emulator that runs an L5X export, so things can be tried with no PLC connected.

VB.NET, .NET 8, Windows. Current version: 2.10.2.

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

## Status

Tested: emulator, window self-test, Claude Desktop through the relay. Not yet run against a real controller. Use at your own risk: this writes to machine controllers. Have a qualified controls engineer review the gate routine before it goes into any PLC.

No machine programs, HMI files or project settings are stored here. `PlcBridge/bridge.json` is the default template.
