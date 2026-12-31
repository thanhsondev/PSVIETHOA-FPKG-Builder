# ps5upload cheat engine parts

Unmodified copies of the parts of the cheat engine in [phantomptr/ps5upload](https://github.com/phantomptr/ps5upload) 14.0.18 (commit `9a84179`, 29 Dec 2026) that make no console calls, licensed under the GNU GPL 3.0 or later (`../../LICENSE`):

| File | What it does |
|---|---|
| `cheats_plan` | Applies one cheat as a whole or not at all: state of each place, write order, undo |
| `cheats_session` | Status of each switched-on cheat while a game runs: waiting, applied, failed, changed |
| `cheats_guard` | Pauses a game that closes right after its cheats were applied |
| `game_patch` | Reads XML game patches (PS-Game-Patch format) |
| `xml_encoding`, `cheats_json`, `cheats_xml_attr`, `atomic_file`, `appinfo_version` | Reading the files, saving settings, picking the installed version |

`tests/` holds ps5upload's own self-tests of these parts; `host/test_cheats.py` compiles and runs them.

The engine in `src/cheats*.c` is ported from ps5upload's `payload/src/cheats.c`, which is itself ported from [elf-arsenal](https://git.etawen.dev/soniciso/elf-arsenal) by soniciso and contributors (GPL-3.0-or-later).
