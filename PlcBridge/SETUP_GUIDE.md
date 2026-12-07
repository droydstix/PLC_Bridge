# PlcBridge setup guide

For someone who has never seen PlcBridge. Two parts: get the app running on your PC, then connect an AI agent to it.

PlcBridge is a Windows program that sits between an AI agent and a Rockwell Logix PLC. The agent never talks to the PLC directly. It asks PlcBridge, and PlcBridge decides what is allowed.

```
 Agent (Claude, Gemini, Codex, local model)
        |  MCP, on this PC only (localhost)
   PlcBridge window  ---- emulator (runs your L5X export, no PLC)
        |                 or
        +---- EtherNet/IP ---- real PLC (gate routine + a person arming it)
```

## Part 1: set up the PC

### 1.1 What you need

| Item | Needed for | Without it |
|---|---|---|
| Windows 10 or 11, 64-bit | Everything | - |
| The `PlcBridge` folder (this one) | Everything | - |
| .NET | Nothing for PlcBridge itself: it is inside the folder. The Rockwell SDK needs an x86 .NET runtime, see "If something does not work". | The `s5k_*` tools fail |
| A whole-controller **L5X export** of your project | Emulator, offline tools (read routines, find logic), gate generator | Only live tag read/write works |
| **Studio 5000 Logix Designer** (the version of your project) | Importing the gate routine, downloading | You cannot arm writes on a real PLC |
| **Logix Designer SDK** | The `s5k_*` tools (export, partial import, upload, download) | Those tools answer "not available"; the rest works |
| **FactoryTalk View Studio ME** | Importing the gate display, building the runtime | The HMI file tools still read a `.MER` and check display XML |
| Network path to the PLC (EtherNet/IP) | Real PLC | Emulator only |

RSLinx is not used for tag access. The SDK version this build was made with is in `PlcBridge.S5k.deps.json`; if your installed SDK is much older or newer and the `s5k_*` tools fail, rebuild from source on your PC (`publish.cmd`).

### 1.2 Install

1. Unzip to **`C:\PlcBridge`**. Use that exact folder on every PC, so the paths in this guide are the same for everybody.
2. Start `C:\PlcBridge\PlcBridge.Gui.exe`. Pin it to the taskbar if you like.
3. First start asks: **create a new project** or open an existing `bridge.json`. Choose create, and pick a folder for the machine, for example `C:\PlcBridgeProjects\MyMachine`.

A **project** is one folder with a `bridge.json` (the settings), and next to it the undo list, journal and logs. One project per PLC. Each project has its own MCP port.

### 1.3 Set up an emulator project (do this first)

The emulator runs your exported logic inside PlcBridge. Nothing reaches a machine. Use it to learn the tools and to try things before the real PLC.

1. In Studio 5000: File > Save As > `.L5X` (whole controller).
2. In the window: **Projects and settings** tab > **New project...**, pick a new folder (for example `...\MyMachine_emu`), **Open in a new window**.
3. In that window's settings: turn the emulator on, set the L5X file, **Save**, **Restart the bridge**.
4. The band at the top must be **amber: EMULATOR**. Note the MCP address shown (for example `http://localhost:8766/mcp`).

The emulator is an approximation: no PIDE, FBD/SFC or event tasks; drives, motion and MSG are stand-ins. Never report an emulator result as a machine result.

### 1.4 Set up the real PLC project

1. In the first project's settings: set the PLC address (gateway) and path (normally `1,0`), **Save**, **Restart the bridge**. The band is **red: REAL PLC**.
2. Reading tags works now. **Writing does not**, on purpose. Writes need the gate:
   - **New project (gate)** tab: give it your L5X. It writes DRAFT files: a gate routine (`.L5X`), the JSR rung to add, an HMI display with ARM / DISARM / PERMIT buttons, and a `README_GATE.txt`.
   - A controls engineer reviews the routine, imports it in Studio 5000, adds the JSR, and downloads. Import the display in View Studio.
   - PlcBridge does not do any of that for you.
3. How a write is allowed after that: an agent takes a **lease** (PlcBridge starts the heartbeat) > a **person arms** at the HMI > writes pass the gate until the lease ends, the person disarms, or the time limit runs out. Every write is read back, logged and can be reverted from the **Writes (undo)** tab.
4. New projects start in **locked** mode: only `LLM_*` tags can be written. Opening that up is a deliberate setting, and the window lists what a change loosens before it saves.
5. Download and controller mode change are off unless you turn on the online tools. Even then a person must approve each one at this PC by typing the PLC address.

### 1.5 The window

- **Band**: amber = emulator, red = real PLC. **Switch to:** moves the window to another project (it restarts on that project; an agent connected to the emulator port is never carried over to the machine).
- **Drop lease**: stops the agent's writes at once.
- Tabs: Activity (every call, live), Writes (undo), Journal, Log, New project (gate), Projects and settings.
- Closing the window stops the bridge. Minimizing keeps it running in the tray.

## Part 2: connect an agent

PlcBridge speaks **MCP** (Model Context Protocol). Every project's window shows its address, `http://localhost:<port>/mcp`. In the examples: emulator on **8766**, real PLC on **8765**. Use your own ports.

Rules that hold for every client:

- **The PlcBridge window must be open** on that project. No window, no answer.
- Add **one entry per project** and name them so you can tell them apart (`plcbridge-emu`, `plcbridge`). The tool name then shows which target the agent is on.
- The agent runs **on the same PC**. The endpoint only listens on localhost. Do not put it on the internet or behind a tunnel.
- If `bridge.json` sets an MCP token, the client must send the header `Authorization: Bearer <token>`.
- About 34 tools are offered. The model must support tool calling.

| Client | How it connects | Tested with PlcBridge |
|---|---|---|
| Claude Desktop | relay program (stdio) | Yes, emulator, 19 Nov 2026 |
| Claude Code | URL | Not yet (endpoint answers its protocol in our tests) |
| Gemini CLI | URL | No |
| OpenAI Codex CLI | URL | No |
| ChatGPT (chatgpt.com) | cannot reach localhost | Not supported |
| LM Studio and other local-model apps | URL or relay | No |

### 2.1 Claude Desktop

Claude Desktop starts local MCP servers as a program, so it uses the small relay built into `PlcBridge.exe`. The relay only passes messages to the window; all the rules stay in the window.

1. Claude Desktop > Settings > Developer > **Edit Config** (opens `claude_desktop_config.json`).
2. Add `mcpServers` as a **top-level** key (not inside another block):

```json
{
  "mcpServers": {
    "plcbridge-emu": {
      "command": "C:\\PlcBridge\\PlcBridge.exe",
      "args": ["--mcp-stdio", "http://localhost:8766/mcp"]
    },
    "plcbridge": {
      "command": "C:\\PlcBridge\\PlcBridge.exe",
      "args": ["--mcp-stdio", "http://localhost:8765/mcp"]
    }
  }
}
```

3. Quit Claude Desktop completely and start it again. The tools appear in the chat's tools menu.

With a token: add it as a third item in `args`.

### 2.2 Claude Code

```
claude mcp add --transport http plcbridge-emu http://localhost:8766/mcp
claude mcp add --transport http plcbridge http://localhost:8765/mcp
claude mcp list
```

Add `--scope user` to have them in every folder. `agent\plc-bridge.md` in this folder is a ready agent definition with the rules in 2.7.

### 2.3 Gemini CLI

Edit `%USERPROFILE%\.gemini\settings.json`:

```json
{
  "mcpServers": {
    "plcbridge-emu": { "httpUrl": "http://localhost:8766/mcp" },
    "plcbridge":     { "httpUrl": "http://localhost:8765/mcp" }
  }
}
```

Start `gemini` and type `/mcp` to see the tools. Put the rules from 2.7 in a `GEMINI.md` file in the folder you start it from. The Gemini web and phone apps cannot be used: they run in Google's cloud and cannot reach your PC.

### 2.4 ChatGPT / OpenAI

- **ChatGPT in the browser (chatgpt.com) does not work.** Its connectors are called from OpenAI's servers and need a public HTTPS address; they cannot reach `localhost`. Do not open a tunnel to a PLC bridge to get around this.
- **Use the Codex CLI** (OpenAI's agent that runs on your PC). Edit `%USERPROFILE%\.codex\config.toml`:

```toml
[mcp_servers.plcbridge_emu]
url = "http://localhost:8766/mcp"

[mcp_servers.plcbridge]
url = "http://localhost:8765/mcp"
```

  or run `codex mcp add plcbridge_emu --url http://localhost:8766/mcp`. Inside a session `/mcp` lists the servers. Put the rules from 2.7 in an `AGENTS.md` file.

### 2.5 Local models (LM Studio, Ollama and others)

The model runs on your PC; a client app in front of it does the MCP part.

- **LM Studio** (0.3.17 or later): right sidebar > Program > Install > **Edit mcp.json** (`%USERPROFILE%\.lmstudio\mcp.json`):

```json
{
  "mcpServers": {
    "plcbridge-emu": { "url": "http://localhost:8766/mcp" },
    "plcbridge":     { "url": "http://localhost:8765/mcp" }
  }
}
```

- **Ollama** only serves the model. Use a client in front of it that supports MCP and point that client at the same URL.
- **A client that can only start a program (stdio)**: use the relay, exactly as in the Claude Desktop entry: command `C:\PlcBridge\PlcBridge.exe`, arguments `--mcp-stdio http://localhost:8766/mcp`.
- Pick a model trained for tool calling, with a context window large enough for 34 tool descriptions. Small models call tools wrongly or not at all. Stay on the emulator until you trust the model.

### 2.6 Check that it works

Ask the agent, in this order:

1. "Give me the PlcBridge status." It must name the target (emulator or the PLC address).
2. "Read the journal."
3. "Read tag `<a tag you know>`."
4. Emulator only, to try a write: "Take a lease", "sim_set `LLM_Enable` to 1" (stands in for the person at the HMI), "Write `<a setpoint>` = `<value>`", "Revert it", "Release the lease".

Each call shows in the window's **Activity** tab while it happens. If a tool answers "PlcBridge is not running at ...", the window for that project is not open.

### 2.7 Rules to give the agent

PlcBridge enforces the gate whatever the agent does. These rules make the agent behave well inside it. Put them in the client's instruction file (`CLAUDE.md`, `GEMINI.md`, `AGENTS.md`, or the system prompt):

```
You work on a machine PLC through PlcBridge.
- Start every session with status and journal_read. End it with journal_add: what was tested, changed, reverted, still open.
- Take a lease before writing. Release it when done.
- You cannot arm the PLC. A person does that at the HMI. If writes are refused as "not armed", ask the person; do not look for another way.
- Never write with an active fault unless the person tells you to.
- Revert your test writes before you finish, unless the person says to keep them.
- Try things on the emulator first. Never report an emulator result as a machine result.
- You do not change logic online. Logic changes are drafts for a person to review.
- Download and mode change need a person's approval at the PC. Say what you are about to ask for before you ask.
```

Sessions do not remember each other. The **journal** is how the next session knows what the last one did.

## If something does not work

| What you see | Cause |
|---|---|
| "PlcBridge is not running at http://localhost:..." | Window not open on that project, or wrong port in the client entry |
| Band says NO ANSWER from the PLC | Wrong address or path, PLC off, or no network route |
| Write refused: not armed | Nobody armed at the HMI, or the lease lapsed and the PLC disarmed itself |
| Write refused: blocked / locked | The tag is on the never-write list, or the project is in locked mode |
| `s5k_*` tools fail to start | Logix Designer SDK missing, or `PlcBridge.S5k.exe` not in the folder |
| Claude Desktop shows no tools | `mcpServers` not top-level, a missing comma, or the app was not fully quit |

Full reference for every tool and setting: `README.md` in this folder.

### The `s5k_*` tools fail with "unknown error" or "LdSdkService"

Rockwell's Logix Designer SDK 2.x is itself built for .NET 8 (end of life November 2026). PlcBridge runs on .NET 10; for the `s5k_*` tools the SDK's own two programs must be able to run on the PC as well:

- **`FtspAdapter.exe`** (32-bit, started by the helper): needs an x86 .NET runtime, version 8 or newer. The helper sets `DOTNET_ROLL_FORWARD=Major` for it, so .NET 10 x86 is enough. Symptom when no x86 runtime fits: `An unknown error has occurred` after about 100 s.
- **Logix Designer SDK Service** (`LdSdkServer.exe`, a 32-bit Windows service): needs x86 .NET Runtime, Windows Desktop Runtime and ASP.NET Core Runtime, version 8. If only newer ones are installed, add `"rollForward": "Major",` under `"tfm": "net8.0",` in `C:\Program Files (x86)\Rockwell Software\Studio 5000\Logix Designer SDK\LdSdkServer.runtimeconfig.json` (as administrator) and restart the service. Not supported by Rockwell; a repair or update of the SDK undoes it. Symptoms: `Could not reach LdSdkService` (service stopped) or `Unable to complete connection to LdSdkService` (service running without its runtime).
