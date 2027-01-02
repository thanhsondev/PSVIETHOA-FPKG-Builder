# PSVIETHOA Helper

The one PS5 payload of PSVIETHOA FPKG Builder. The app sends it to the console's ELF loader (port 9021) when a feature needs it, and everything the app does on a PS5 goes through it:

- **Installs packages by streaming.** The app serves the `.pkg` over HTTP; the helper gives the address to the console's own installer, which downloads and installs it. Nothing is copied to the console first.
- **Installs packages that are already on the PS5** or on a USB drive.
- **Files:** copy, move, delete, search and hash on the console itself; fast transfers over the control port; an FTP server on port 9146.
- **Game folders** (and `.exfat` images) on the home screen, without making a package.
- **Cheats** in the usual community formats.
- **Saves:** lists them, opens a save decrypted, writes it back, puts a backup in place, changes its owner (PS5 and PS4).
- **Dumps an installed game** into a folder, on a drive of the console or for the computer, and decrypts its executables (firmware 1.00 to 13.60).
- **Removes games and apps,** and says first where a game comes from: a package, a folder, a disk image or another tool.
- **Console:** temperatures, fan, storage, running game, launch, close, users, accounts, Remote Play, clean up, power.
- **On-console page:** an HTTP page on port 9144, open to the local network unless "Open from a phone" is turned off, with a PSVIETHOA home-screen tile. The page accepts only the commands listed in the protocol and keeps uploads in the helper inbox.

Commands arrive on port 9145. See [PROTOCOL.md](PROTOCOL.md).

Only one helper runs at a time. One that starts while another is running (from Payload Manager's autoload list, or sent by a second computer) asks its version: a newer or identical one stays and the new process ends; an older one is told to stop, unless it is busy, and the new one does nothing else until that process has ended. Two helpers working with the kernel at the same time can bring a console down.

## Build

You need the [PS5 Payload SDK](https://github.com/ps5-payload-dev/sdk) with LLVM, `make`, `curl` and `xxd`. SQLite is downloaded from sqlite.org on the first build and checked against its SHA-256.

```bash
export PS5_PAYLOAD_SDK=~/ps5-payload-sdk
make          # psviethoa-helper.elf, the file the app embeds
make host     # the same source as a program for this computer, for tests
make test     # builds that program and runs the tests in host/ against it
```

`make host` replaces Sony's libraries with small stand-ins (`host/`) and keeps the console's file system in a folder:

```bash
python3 host/fixture.py /tmp/ps5-sim
PSVH_ROOT=/tmp/ps5-sim build/host/psviethoa-helper-host
```

The helper has a version of its own, `<HelperVersion>` in `Directory.Build.props`; raise it when the helper changes. `make` puts it and a source/page SHA-256 build id in the ELF banner. The app reads that banner, so rebuild the ELF after changing the source or page.

## License and credits

GNU GPL 3.0 or later ([LICENSE](LICENSE)). The desktop app is a separate program that talks to it over the network.

| Part | From | License |
|---|---|---|
| FTP server (`third_party/ftpsrv`, unmodified) | [ftpsrv](https://github.com/ps5-payload-dev/ftpsrv), John Törnblom | GPL-3.0-or-later |
| Save owner, save safety, clean-up rules, console calls (`src/save_owner.c`, `save_sfo.c`, `saves.c`, `cleanup.c`, `sysinfo.c`) | ported from [ps5upload](https://github.com/phantomptr/ps5upload), which learned how to open saves from [garlic-savemgr](https://github.com/earthonion/garlic-savemgr) by earthonion; the owner fields after Ngô Phi Phương's work in PSVIETHOA STUDIO | GPL-3.0-or-later |
| Cheat engine (`src/cheats*.c`; `third_party/ps5upload-cheats`, unmodified) | ported from ps5upload, after elf-arsenal by soniciso and contributors | GPL-3.0-or-later |
| MC4 decryption (`third_party/tiny-aes-c`) | [tiny-AES-c](https://github.com/kokke/tiny-AES-c), kokke | Public domain (Unlicense) |
| Game folders, disk images, packages on the console (`src/games*.c`, `src/local_install.c`) | ported from ps5upload | GPL-3.0-or-later |
| Dumping a game (`src/dump.c`; `third_party/ps5upload-dump`, with five small changes listed in its README) | [ps5upload](https://github.com/phantomptr/ps5upload), a port of [ps5-app-dumper](https://github.com/EchoStretch/ps5-app-dumper) by EchoStretch and slopmaster33; the decryption after [ps5-self-pager](https://github.com/idlesauce/ps5-self-pager) by idlesauce | GPL-3.0-or-later; ps5-self-pager: Unlicense |
| Install call and credentials (`src/install.c`, `creds.c`) | after ps5upload and [PS5 Dump Forge](https://github.com/quer3q/ps5-dump-forge) | GPL-3.0-or-later |
| HTTP page and PSVIETHOA tile (`src/page.c`, `src/tile.c`) | original code, with the tile staging and safety ideas ported from [ps5upload](https://github.com/phantomptr/ps5upload) (`webui_tile.c`, `register.c`) | GPL-3.0-or-later |
| Remote Play PIN (`src/remoteplay.c`) | the calls and their answers after [linkdev](https://github.com/ps5-payload-dev/linkdev), John Törnblom; registry keys, the per-user setting of firmware 10.00 and giving up a PIN after [ps5upload](https://github.com/phantomptr/ps5upload) | GPL-3.0-or-later |
| Account slots (`src/accounts.c`) | [offact](https://github.com/ps5-payload-dev/offact), via ps5upload | GPL-3.0 |
| Fake PSN sign-in (`src/signin.c`) | which registry items and how to keep them after [ps5upload](https://github.com/phantomptr/ps5upload); the values, their places in `config.dat` and keeping the console's own file after [tom-ps5-usbnet](https://github.com/wujiezero/tom-ps5-usbnet); only the user's own slot after [PS5HomeScreenManager](https://github.com/lazyboy6791/PS5HomeScreenManager). The idea and the session file come from [np-fake-signin](https://github.com/earthonion/np-fake-signin) by earthonion, which names no license: nothing of it is in this repository, the app fetches the file when the user asks for it | GPL-3.0-or-later |
| Startup code (`third_party/sdk-crt`, with three small changes listed in its README) | [PS5 Payload SDK](https://github.com/ps5-payload-dev/sdk), John Törnblom; firmware 14.23 to 14.42 by EchoStretch | GPL-3.0-or-later |
| [SQLite](https://sqlite.org) | D. Richard Hipp and others | Public domain |
