# scripts

Launchers, builders and self-tests. They were written to sit in a **project folder** (the folder with that project's `bridge.json`), not here: `%~dp0` in them means "the project folder".

To use one: copy it into your project folder and change `C:\src\PLC_Bridge` to where you cloned this repo.

- `real_plc/`: build (`build-bridge.cmd`, `build-gui.cmd`, or both with `build-all.cmd`), stand-alone folder (`publish.cmd`), run, approval dialog demo, and `plc.py` (file-mailbox client).
- `emulator/`: run on the emulator, window self-test, close / relay / no-argument start checks, Claude Desktop snippet, headless agent test.
