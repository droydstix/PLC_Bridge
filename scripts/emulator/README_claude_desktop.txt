PlcBridge in Claude Desktop (emulator)
======================================

Claude Desktop starts local MCP servers as a program. PlcBridge.exe --mcp-stdio <url> is that program: it only relays
to the PlcBridge window that is already running, so every rule (blocklist, lease, arming, permit, approval) still applies.

1. Start the bridge:  run-gui-emulator.cmd  (amber band, MCP http://localhost:8766/mcp).
2. Claude Desktop > Settings > Developer > Edit Config. It opens claude_desktop_config.json.
   Put the "plcbridge-emu" entry from claude_desktop_snippet.json inside "mcpServers" (keep what is already there).
3. Quit Claude Desktop completely (tray icon > Quit) and open it again.
4. In a new chat, "+" > Connectors should list plcbridge-emu. Paste agent_prompt.txt as the first message.

The bridge window must be running before Claude Desktop starts the relay (it waits about 15 s for it).
For the real PLC later: a second entry named "plcbridge" with http://localhost:8765/mcp.
