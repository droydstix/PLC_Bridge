# PlcBridge v2.12

VB.NET (.NET 10) bridge that lets an agent or a person read and write a Logix PLC over
EtherNet/IP (libplctag, no RSLinx). One core engine, three front ends:

- **Window** (`..\PlcBridge.Gui`, since v2.6): the same bridge with a status panel, undo, journal, the approval dialog,
  the gate generator and a settings editor. Run this one or the console build per `bridge.json`, not both.
- **MCP endpoint** at `http://localhost:8765/mcp` for any MCP-capable agent.
- **File mailbox** in `Projects\_plc_bridge` (`in\` -> `out\`) for sandboxed clients; `plc.py` is the CLI.

| File | What |
|---|---|
| `Program.vb` | config, startup |
| `Bridge.vb` | core: ops, write gate, lease, undo log, journal, heartbeat, mailbox |
| `Mcp.vb` | MCP endpoint (maps tools 1:1 to core ops) |
| `PlcClient.vb` | libplctag wrapper (real controller) |
| `EmuCore.vb`, `EmuExec.vb`, `EmuPlc.vb` | built-in PLC emulator |
| `L5xIndex.vb` | offline project tools (outline, routine text, search, cross-reference) |
| `Approval.vb` | person-at-the-PC approval dialog for download and mode change |
| `GateGen.vb` | gate generator: draft routine, HMI display, bridge.json for a new project (v2.7) |
| `..\PlcBridge.Gui\` | the window: `MainForm.vb`, `SettingsPanel.vb`, `ApprovalForm.vb`, `SelfTest.vb`, `GuiMain.vb` |
| `HmiFiles.vb` | FactoryTalk View ME file tools (.MER reader, display XML check/save) |
| `..\PlcBridge.S5k\` | helper process for the Studio 5000 tools (Logix Designer SDK) |
| `agent\` | ready-made Claude Code agent definition and MCP config |
| `..\PlcBridgeTests\` | fake PLC + end-to-end test suite |

## Run
1. Open `PlcBridge.vbproj` in Visual Studio -> Build (NuGet pulls `libplctag`).
2. Laptop on the machine network. PLC address is in `Projects\_plc_bridge\bridge.json`.
3. Double-click `Projects\_plc_bridge\run-bridge.cmd`. Leave the window open; Ctrl+C stops it.

`Projects\_plc_bridge\build-bridge.cmd` rebuilds from the command line and writes `build.log`.

The log line `MCP endpoint http://localhost:8765/mcp` confirms the endpoint is up. If the port is
taken the bridge logs the error and carries on with the mailbox only.

## The window (PlcBridge.Gui, v2.6 to v2.9)
`PlcBridge.Gui.exe [path\to\bridge.json]`. `Projects\_plc_bridge\run-gui.cmd` starts it on the real PLC,
`Projects\_plc_bridge_emu\run-gui-emulator.cmd` on the emulator. Minimizing sends it to the tray; closing stops the bridge
(lease dropped, PLC disarms).

| Where | What |
|---|---|
| Band (v2.9) | amber = EMULATOR, red = REAL PLC with its address. **Switch to:** moves the window to another project: this bridge stops and the window reopens on the other bridge.json. Each project keeps its own undo list, journal, port and settings. |
| Top panel | target, PLC link, write mode, armed, lease, heartbeat, MCP, online tools, undo count, last error. **Drop lease** stops an agent's writes within 2 s. |
| Activity | every call: time, source, op, result, ms |
| Writes (undo) | each write request and the values it would go back to; **Revert selected / Revert ALL** (same gate as an agent: lease + armed) |
| Journal | the journal, and a box to add a note |
| Log | the bridge log |
| New project (gate) | the gate generator, see below |
| Projects and settings | list of the bridge.json files on this PC (open one in a new window, add, new, remove) and an editor for this window's bridge.json |

Download and mode change approvals appear as a dialog in this window (type the target address). Without the window the
console build falls back to a PowerShell dialog.

**Settings editor.** Saves to `bridge.json` only (old file kept as `bridge.json.bak`, standard comments rewritten); the
running bridge keeps its settings until **Restart the bridge**. A save that loosens anything (online tools on, open mode,
no arming, no lease, a pattern removed from the never-written list) lists what it loosens and asks first, and is noted in
the journal. The project list is `%APPDATA%\PlcBridge\projects.json`.

**Self-test.** `Projects\_plc_bridge_emu\selftest-gui.cmd` builds the window and runs `--selftest` on the emulator: every
tab, a journal note, a write and its revert, drop lease, the approval dialog four ways (right word, wrong word, refuse,
time-out), tray, gate generator, settings editor, project list, band and picker, and at the end a real switch to a test project (`switched.png`). 37 checks; result and pictures in
`_plc_bridge_emu\selftest\gui\`. It uses a test project list and a copy of the settings, not the real files.

Other switches: `--snapshot <png> [--exit]`, `--tab <n>`, `--gate-l5x <file>`, `--selftest-write <tag> <json value>`.

## Claude Desktop and other stdio clients (v2.10)
Some MCP clients start a local server as a program and talk over stdin/stdout instead of HTTP. For those:

    PlcBridge.exe --mcp-stdio http://localhost:8766/mcp [token]

It only relays to the bridge that is already running at that address (window or console); it holds no PLC connection.
Claude Desktop: Settings > Developer > Edit Config, add the entry from `Projects\_plc_bridge_emu\claude_desktop_snippet.json`
to `mcpServers`, quit and reopen Claude Desktop. Start the bridge first. `test-relay.cmd` checks the relay.

## Gate generator (v2.7)
For a Logix project that has no gate yet. Tab **New project (gate)**, or ops `gate_inspect` / `gate_generate`.
Input: a whole-controller L5X export. Output, all DRAFT, nothing imported or downloaded:
the routine L5X (10 rungs: arm / disarm from HMI buttons, heartbeat watchdog, armed time limit, machine permit),
a note with the JSR rung to add, a FactoryTalk View ME display, a starting `bridge.json` (locked) and a README.

## PLC side (writes only)
Import the gate routine (`B11_LLM_Bridge`) and add its JSR. Reads work without it.
The routine unlatches `LLM_Enable` on power-up, after 30 min armed, or 2 s without a heartbeat.

## Offline project tools (new in v2.2)
Read a controller L5X export; no PLC and no Studio 5000 needed. Set `project.l5x` in `bridge.json`
(blank uses `emulator.l5x`). The file is re-read when it changes on disk.

| tool | what |
|---|---|
| `project_outline` | controller, tasks, programs and routines, AOIs, UDTs, modules; names the export file and its save time |
| `get_routine` | rungs with comments, or ST lines, of one routine (`program` only if the name is not unique) |
| `find_logic` | regex over every rung and ST line; `comments: true` also searches rung comments |
| `describe_tag` | type, description, alias target, aliases pointing at it, and which rungs write it and read it |

`describe_tag` classifies by instruction: OTE/OTL/OTU, MOVE destination, math destination, timers and
so on are writes; an operand of an add-on instruction is reported `read+write` because the export
cannot say which. Tags used only through an alias are found under the alias name, not the base tag.
The export is a snapshot: `project_outline` shows its save time, and the running controller may be newer.

## Studio 5000 tools (offline since v2.2, online since v2.4)
Run by `PlcBridge.S5k.exe`, a separate helper that calls the Logix Designer SDK. PlcBridge starts it
per job and stops it on timeout (`studio5000.timeoutS`, default 900 s). One job at a time.

| tool | what |
|---|---|
| `s5k_info` | installed SDK version and every operation it offers |
| `s5k_export_l5x` | `.ACD` -> full `.L5X`; the ACD is not changed |
| `s5k_partial_export` | one routine/program/AOI/tag/UDT, chosen by XPath, to an L5X |
| `s5k_partial_import` | import an L5X into a **copy** of the ACD saved under a new name |

- The four tools above never go online. Nothing touches source protection, safety signatures,
  safety lock or the SD card.
- `s5k_partial_import` never edits the source ACD, refuses an existing `save_as`, and deletes the
  copy if the import fails.
- XPaths are written without a leading slash, e.g.
  `Controller/Programs/Program[@Name='P']/Routines/Routine[@Name='R']` (the helper strips one if given).
- Checked on SDK 2.1.974 with Studio 5000 v36: a full export of a mid-size project takes about a minute.
  The SDK's Build check needs v37, so it is not offered.
- Paths must be inside `studio5000.roots` (default: the parent of the folder holding `bridge.json`).
- The helper finds the SDK by reflection at run time, so it is not tied to one SDK version;
  `s5k_info` shows what the installed one really has.
- Building the helper needs the Logix Designer SDK installed (its NuGet package
  `RockwellAutomation.LogixDesigner.CSClient` comes with the SDK, not from nuget.org).
  `build-bridge.cmd` builds it second and logs to `build_s5k.log`; if that fails PlcBridge still builds.

### Online tools (new in v2.4)
Off unless `"studio5000": { "allowOnline": true }`.

| tool | what | approval |
|---|---|---|
| `s5k_online_status` | controller mode at a communications path; whether the project can go online (it must match the controller) | none, read only |
| `s5k_upload` | upload the running program into a **new** `.ACD` | none, read only for the controller |
| `s5k_download` | download a project; replaces the running program | none since v2.11 |
| `s5k_set_mode` | Run / Program / Test | none since v2.11 |

**v2.11 (2026-12-01): the machine permit and the approval dialog are removed.** `s5k_download` and `s5k_set_mode`
(Run included) act as soon as a client calls them; `studio5000.allowOnline` is the only switch left, and
`permitTag` / `approvalTimeoutS` are ignored. The preflight (target, mode) is still journaled. Whoever asks the
agent decides when the machine is safe. Hardwired safety and the controller keyswitch are not affected.
The rest of this section describes v2.5 to v2.10 and is kept for reference. `permit_test.py` and the approval
checks in the test suite are out of date.

Machine permit (new in v2.5): the dialog proves someone is at the PC, which may not be at the machine
(remote desktop, a VM). So before the dialog the bridge reads `studio5000.permitTag`
(`LLM_Online_Permit`) over its own tag connection. A person at the machine sets it with an HMI button;
the controller clears it after 60 s. The bridge never writes it and `write_tags` refuses it.

| permit | what happens |
|---|---|
| set | the dialog is shown and says the permit was given |
| not set | refused at once, nobody is asked |
| cannot be read | refused at once, nobody is asked |
| controller has no such tag, or the bridge's tag connection is another controller or the emulator | the dialog alone decides, and it says nobody at the machine confirmed; the result has `machine_permit.state = "unavailable"` |


How approval works:
- The helper opens a throw-away copy of the project, sets the path, reads the controller mode, then
  stops and waits. PlcBridge shows a dialog on its own desktop with the target, the project file and
  its date, the mode now and what was asked. The person types the target address (the last part of
  the communications path) and clicks Approve.
- Anything else is NO: Refuse, a wrong word, closing the dialog, or no answer in
  `approvalTimeoutS` (default 60, 10 to 300). The helper then exits without touching the controller.
- The dialog is not reachable through MCP or the mailbox, and there is no setting that skips it.
  If PowerShell cannot show the typed dialog on a PC, a plain Yes/No box (default No) is used and
  the result says `"method": "yes-no"`.
- `s5k_download` needs Program mode. If the controller is running it refuses unless
  `stop_controller` is passed, and then the dialog says the machine will stop. The mode is read
  again after approval. The controller is never returned to Run by a download.
- `s5k_set_mode` to the mode the controller is already in does nothing and asks nobody.
- The keyswitch still rules: in RUN or PROG the controller refuses remote mode changes.
- `comm_path` is written as Studio 5000 shows it (e.g. `AB_ETHIP-1\192.168.1.10`); omit it to use the
  path saved in the project.
- Every request and every approval or refusal is written to the journal.
- `PlcBridge.exe --approval-demo` shows the dialog with sample text and touches nothing.

## FactoryTalk View ME tools (new in v2.3, files only)
Read and check HMI files directly. View Studio is not needed and nothing is sent to a terminal.

| Tool | What |
|---|---|
| `hmi_outline` | displays, global objects, alarm setup and RSLinx shortcuts in a `.MER` or application folder, with tag-reference counts |
| `hmi_tags` | the `[Shortcut]Tag` references and which displays use each; filter by display or regex |
| `hmi_check` | HMI vs the PLC export: references whose tag is not in the L5X, and `HMI_*` PLC tags no screen uses |
| `hmi_xml_check` | a display XML before import: well-formed, Gfx-ME schema, duplicate names, tags outside `{ }`, multistate indicator connection name, tags missing from the L5X |
| `hmi_xml_save` | writes `<name>.xml` (UTF-8) + `BatchImport_<name>.xml` (UTF-16) after the same check; refuses on problems unless `force` |

Config: `"hmi": { "file": "<default .MER or app folder>", "schemaDir": "<folder with Gfx-MEnn.xsd>" }`.
`schemaDir` blank = the View Studio install folder. Paths must be inside the same folders as the
Studio 5000 tools (`studio5000.roots`).

Limits:
- Tags are found by pattern in the binary. Display layout, captions and navigation are not decoded.
- `hmi_check` compares base tag names only (no members, no array bounds), against two snapshots.
- `.APA` is not read (7-Zip container). Use the `.MER` or the application folder.
- Importing a display and building a runtime are still done in View Studio.

## Emulator (new in v2.1)
PlcBridge can run with no PLC: it loads a controller L5X export and executes the logic itself.
Everything else (tools, write gate, lease, undo, journal) works the same, and the project's own
gate routine (`B11_LLM_Bridge`) runs inside the emulation.

Start it with `Projects\_plc_bridge_emu\run-emulator.cmd`. It is a separate instance: port **8766**,
its own `bridge.json`, undo log and journal, so emulated writes never mix with the real machine's.
Point it at another export by editing `emulator.l5x` in that `bridge.json` (path relative to the file).

**It is an approximation, not Logix Echo.** Use it to check logic flow and to rehearse a test
before the bench. Do not sign off timing, motion or drive behaviour on it.

What it emulates:
- Tasks: continuous and periodic. Programs run in scheduled order; the scan repeats every `scanMs` (10 ms).
- Ladder: XIC XIO OTE OTL OTU ONS OSR OSF, TON TOF RTO CTU CTD RES, MOVE/MOV CLR, EQ NE GT GE LT LE
  (old and new mnemonics), LIMIT CMP, ADD SUB MUL DIV MOD NEG ABS TRUNC SQR CPT MVM, COP CPS FLL,
  JSR, NOP AFI, branches.
- Structured text: assignment, IF/ELSIF/ELSE, CASE with ranges, FOR/WHILE/REPEAT, EXIT, expressions,
  TONR TOFR SCL, and calls to the instructions above.
- Add-on instructions: Input/Output/InOut parameters, local tags, default values, Prescan (once),
  Logic, EnableInFalse, nested AOIs.
- Data: UDTs, arrays, aliases, bit addressing, STRING, initial values from the export.
  Timers use real elapsed milliseconds.
- Module tags the export does not define (`Flex_I_O:1:I...`) are created untyped on first use and start at 0.

Stand-ins, not models of the real device:
- **PowerFlex 525**: Active follows Start/Stop, output frequency ramps at 30 Hz/s to the command, Ready on, no faults.
- **Motion** (MSO MSF MAFR MAJ MAS MAM MAH): one constant-speed axis; no accel, no faults, no gearing.
- **MSG**: always "done" one scan after it is enabled; no data moves.
- **GSV**: Module EntryStatus (16#4000, or 0 when set offline with `sim_module`) and WallClockTime only.

Not emulated (listed by `sim_status` with a count when the logic uses them): PIDE, FBD/SFC routines,
event tasks, SSV, other GSV classes, anything not named above. Such an instruction is skipped and the
rung continues.

Known differences from a controller: arithmetic is done in double precision and rounded on store
(REAL compares are single precision); no minor/major faults (divide by zero gives 0, a bad array
index is reported as a runtime error and that rung stops); no prescan of ladder outputs; no I/O
update timing; servo drive, robot and camera data are just tags you set.

Emulator-only ops / tools:

| op | what |
|---|---|
| `sim_status` | what loaded, scan time, instructions not emulated, runtime errors by rung |
| `sim_set` | `{"sets":[{"name":"Flex_I_O:1:I.Pt16.Data","value":1}]}` force any tag, inputs included; no lease or arming |
| `sim_module` | `{"name":"DR805_ESC_PF525","online":false}` module online state for GSV |

In emulator mode reads know every member's type, so UDT members need no `"type"`, and a
structure reads back as JSON instead of hex.

## Lease (new in v2)
The bridge only sends the heartbeat **while a client holds a lease**. v1 sent it whenever the
bridge was running, so the PLC stayed armed even if the agent had died.

1. Client calls `lease_acquire` -> heartbeat starts.
2. A person sets `LLM_Enable` -> `LLM_Active` = 1.
3. Client passes the lease id on every call; each call renews it. A watch started with a lease
   keeps it alive while the watch runs.
4. No call for `leaseTtlS` (default 120 s), or `lease_release`, or the bridge stops -> heartbeat
   stops -> PLC unlatches `LLM_Enable` within 2 s. A person must re-arm.

Arming with no lease held does nothing useful: the PLC drops `LLM_Enable` again after 2 s.
One holder at a time. Reads never need a lease. Set `"requireLease": false` for v1 behavior.

## Write gate
- `mode`: `open` = any tag not on `blocklist`; `locked` = only `lockedAllow` (`^LLM_`).
- Writes and reverts need a lease and `LLM_Active` = 1 (`requireArmed`).
- Blocklist default: module I/O/config (`:O :I :C`), `o_*` output aliases, anything `safety`,
  the LLM_ arm/heartbeat tags. One blocked tag rejects the whole request.
- Every write: read old -> write -> read back, logged to `logs\writes_YYYYMMDD.csv`.

## State that survives a restart (`state\`)
- `undo.json`: every write's old values. `revert` works after a bridge crash or restart.
- `journal.jsonl`: one line per event. Leases, writes and reverts are logged automatically;
  agents add notes and findings. A new session reads it to pick up where the last one stopped.

Watch progress is held in memory only; the CSV stays in `out\`.

## Ops
Mailbox: JSON in `in\<id>.json`, reply in `out\<id>.json`. MCP: same arguments, tool name in brackets.

| op [MCP tool] | example |
|---|---|
| status [status] | `{"op":"status"}` (also `out\status.json` every 2 s) |
| read [read_tags] | `{"op":"read","tags":["Pitch_in",{"name":"Arr[0]","type":"dint","count":4}]}` |
| list [list_tags] | `{"op":"list","scope":"Program:P01_Example","filter":"Pos_","limit":200}` |
| write [write_tags] | `{"op":"write","lease":"L..","writes":[{"name":"Pos_Min_mm","value":5.0}]}` |
| revert [revert] | `{"op":"revert","lease":"L..","request":"<id>"}` or `"all":true` |
| watch [watch_start] | `{"op":"watch","tags":["A","B"],"interval_ms":100,"duration_s":10}` -> `out\<id>.csv` |
| watch_get [watch_get] | `{"op":"watch_get","watch":"<id>","rows":20}` |
| lease_acquire | `{"op":"lease_acquire","holder":"me","ttl_s":120}` |
| lease_renew / lease_release | `{"op":"lease_renew","lease":"L.."}` |
| journal_read / journal_add | `{"op":"journal_add","text":"...","kind":"finding"}` |

Types: bool sint usint int uint dint udint lint real lreal string raw. Base tags are typed
from `@tags`; UDT members need `"type"`. Structures read as `raw` hex.

## MCP endpoint
- Streamable HTTP, JSON responses, POST only, bound to loopback. Foreign `Origin` headers get 403.
- Speaks protocol `2026-07-28` (stateless) and the older `initialize`-based versions
  `2025-03-26` to `2025-11-25` on the same URL.
- Optional shared secret: set `mcp.token`; clients send `Authorization: Bearer <token>`.
- There is no MCP session. The lease id is the only cross-call state and travels as a tool argument.

### Connect a Claude Code agent
1. Copy `agent\mcp.json` to `.mcp.json` in the folder Claude Code runs in (or merge the entry).
2. Copy `agent\plc-bridge.md` to `.claude\agents\plc-bridge.md` in that folder.
3. Start the bridge, start Claude Code, approve the `plcbridge` server, then ask for the
   `plc-bridge` agent.

## Tests
`..\PlcBridgeTests` builds the same source against a fake in-memory PLC (including the B11
stale-heartbeat logic) and runs 87 checks: both protocol eras, lease, arming, blocklist, undo
across a crash, journal, watch, mailbox CLI, PLC offline.
`emu_unit.py` adds 46 checks of the emulator's instructions against a small synthetic export.
`permit_test.py` adds 15 checks of the machine permit against the fake PLC and fake SDK together.
A further suite (not in this repo, it needs a real project export) adds 54 checks of the offline project tools and of the Studio 5000 ops, online
tools and approval included, against `s5kfake`, a stand-in for the SDK and the controller. The test
build defines `TESTHOOKS`, which lets a file stand in for the person at the dialog; the real build
does not contain that code.
The HMI tools and the gate generator have their own suites (23 and 24 checks); they need real machine files and are not in this repo.

```
cd PlcBridgeTests\testbuild && dotnet build
set PLC_PY=<path>\scripts\real_plc\plc.py
python ..\run.py
```
Stop the real bridge first (same port).

The window has its own 35-check self-test (above), run on the laptop.

## Not done yet
The Python suites have not been re-run since v2.10 (see the v2.11 note above).
Since v2.12 (2026-12-07) everything targets .NET 10; the Rockwell SDK's own programs still want .NET 8, see "`.NET and the Rockwell SDK`" in the top-level README. One real MCP client has been connected (Claude Desktop, on the emulator).
