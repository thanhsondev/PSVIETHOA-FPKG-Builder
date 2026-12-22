<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/logo-dark.png" />
  <img src="docs/logo-light.png" alt="PSVIETHOA" width="200" />
</picture>

# PSVIETHOA FPKG Builder

Build PS5 FPKG and PS4 PKG files, copy them to the console over FTP and resign saves,<br />from one desktop app for macOS, Windows and Linux

[Download](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/latest) · [Quick start](#quick-start) · [Command line](#command-line) · [Changelog](CHANGELOG.md) · [Tiếng Việt](docs/README.vi.md)

[![Latest release](https://img.shields.io/github/v/release/thanhsondev/PSVIETHOA-FPKG-Builder?label=release&color=334155)](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/latest)

</div>

> [!IMPORTANT]
> **The malware reports about the macOS build are false positives.** Every flagged file inside the package is an unmodified part of [Wine](https://www.winehq.org), the open-source software that runs the Windows packaging tools on a Mac. Since version 3.4.0 the Wine files the app does not need are gone and the app's code signature is intact. [Read what we checked, and how to check it yourself](#macos-antivirus-warnings).

<p align="center">
  <img src="docs/screenshots/en-build.png" alt="The Build PKG page after a PS5 package was built and verified" width="100%" />
</p>

## What it does

| Area | Pages | Details |
|---|---|---|
| **PS5 FPKG** | Build PKG, Build Update PKG, Extract PKG, Queue | Builds debug FPKGs from an app folder, an `.exfat`, `.ffpfsc`, `.ffpfs` or `.ffpkg` image, or a `.gp5` project. Uses Sony's Publishing Tools 2.79 by default, or Drakmor's LibProsperoPkg. Each package is verified before it is reported as done. |
| **PS4 PKG** | Extract PKG, Build Base, Build Update, Build DLC, Merge Base + Update | Builds fake PKGs with orbis-pub-cmd 3.87 and LibOrbisPkg. Shows the icon, title, Content ID and version before you start, and edits `param.sfo`. |
| **ZSTD (beta)** | Pack, Unpack, Patch | Packs a PS5 game folder to about half its size with the ampr-emu-ng runtime, unpacks it byte for byte, and patches translations into a packed game. |
| **PS5 connection** | FPKG on PS5, PS5 FTP | Lists the FPKGs installed on the console and extracts single files from them. Two-pane FTP file manager with parallel transfers and resume. |
| **Saves** | Resign Save | Moves PS4 and PS5 saves to your Account ID. Decrypted saves are resigned on the computer, encrypted ones through garlic-savemgr on the PS5. |

PS5 packages are debug FPKGs and PS4 packages are fake PKGs. They install only on consoles that run the matching homebrew. The folders, images and packages you choose as a source are only read, never changed.

## Download and install

Every download is self-contained, needs no .NET installation and includes the `fpkg-cli` command-line tool. Get it only from the [Releases page](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/latest).

| Platform | File | Before the first start |
|---|---|---|
| macOS, Apple Silicon | `…-macOS-AppleSilicon.zip` | Open the app once, then choose **System Settings → Privacy & Security → Open Anyway**. Needs Rosetta 2, which the app offers to install. |
| macOS, Intel | `…-macOS-Intel.zip` | Open the app once, then choose **System Settings → Privacy & Security → Open Anyway**. |
| Windows x64 | `…-Windows-x64-Setup.exe` or `.zip` | The installer adds Dokan and the Visual C++ runtimes. The zip version installs what is missing on first use. |
| Linux x64, arm64 | `…-Linux-x64.tar.gz`, `…-Linux-arm64.tar.gz` | Run `app/PsViethoa.FpkgBuilder.App`. Needs `libssl` and `libicu`, which desktop distributions normally include. Sony SDK and PS4 builds use your distribution's Wine, and PS4 needs its 32-bit part (`wine32` or `wine:i386`). |

The app starts in English. Vietnamese is one click away in the sidebar.

## macOS antivirus warnings

Users reported on Reddit that the macOS build is flagged as malware. We checked the exact files published on the Releases page and found no malware. The detections are false positives caused by Wine.

### What is flagged

| Package, version 3.3.0 | Contains Wine | Engines that flag it on VirusTotal |
|---|---|---|
| macOS, Apple Silicon | Yes | [24 of 58](https://www.virustotal.com/gui/file/cfd5857d567a2d99d2d8def21be2b79de476ff3e5750a5bdf53cb4fec3165a6d) |
| macOS, Intel | Yes | [23 of 58](https://www.virustotal.com/gui/file/dbf6009cdb40122cf640d86b88289fbab2fd183e83a128bcf890cec9d265175b) |
| Windows, zip | No | [0 of 53](https://www.virustotal.com/gui/file/990a762cf46dea01c53056a41280b13c9d00fd84779c67f4b1c629c0c7f74e10) |
| Windows, installer | No | [1 of 65](https://www.virustotal.com/gui/file/15c861dd26c5de5123df21f82de26a27e4aa63ac893827f8471b50032e4a0106) |

VirusTotal lists 193 files inside the Apple Silicon package. It flags 62 of them, and all 62 belong to Wine. None belongs to the app or to the Sony tools.

### What we checked in 3.3.0

- The Wine files are byte for byte identical to the [Wine 11.17 build published by Gcenx](https://github.com/Gcenx/macOS_Wine_builds/releases/tag/11.17) (archive SHA-256 `c2b3a827…da770c`).
- The .NET and library files match the packages their authors publish, apart from the usual compile and signing steps. In the Apple Silicon package, the .NET runtime was the one Homebrew builds. Since 3.4.0 fix01 it is Microsoft's.
- While running, the app opened one connection, to GitHub, to look for a new version. It started no other program and installed nothing that starts with the system.

### What changed in 3.4.0

- The app ships 149 of Wine's 1,606 Windows files, only the ones the packaging tools need. The [full list](scripts/wine-keep.txt) is in the repository.
- The code signature survives unzipping. In earlier releases the zip step broke it, and macOS refused to open the downloaded app.
- The app no longer writes a `libcrypto.dylib` to your Mac, and it deletes the one that 3.3.0 wrote.
- A window at startup explains all this until you press **Don't show again**.

### What remains

The app is not notarized by Apple, so macOS blocks it the first time you open it. A few engines may still flag the remaining Wine files.

### Check it yourself

GitHub shows the SHA-256 of every file on the [Releases page](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases). Compare it with your download, then check the signature:

```bash
shasum -a 256 PSVIETHOA-FPKG-Builder-*-macOS-*.zip
codesign --verify --deep --strict "PSVIETHOA FPKG Builder.app"   # prints nothing when the signature is intact
```

The source code is in this repository. If you find a file that does not match, please [open an issue](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/issues).

## Quick start

**Build a PS5 FPKG.** Open *Build PKG*, choose the app folder or image, check the detected Content ID and version, then press **Build PKG** (Ctrl+B, or ⌘B on a Mac). For an update, use *Build Update PKG* and choose the base `.pkg` that is installed on the console.

**Build a PS4 PKG.** Open the page you need and drop the source `.pkg` or game folder on it. *Build Update* and *Merge Base + Update* also need the base package. To change the title or version, edit the *param.sfo* tab first.

**Copy files to the PS5.** Start an FTP server on the console (ftpsrv listens on port 2121), type its IP address in *PS5 FTP*, press **Connect** and drag the files across.

**Resign saves.** Enter your 16-digit Account ID, drop the saves and press **Resign all**. Encrypted saves also need the PS5's IP address and the user ID.

## Command line

```bash
fpkg-cli info                       # what works on this machine: SDK, Wine, PS4 tools, keys

# PS5 FPKG
fpkg-cli build --source "/games/PPSA12345-app" --output "/out"
fpkg-cli build --source "/games/PPSA12345-update" --sdk-reference "/out/PPSA12345-base.pkg" --output "/out"
fpkg-cli pkg-extract "/out/UP9000-PPSA12345_00-XXXX-A0100-V0100.pkg" --output "/unpacked" --include "sce_sys/**"

# PS4 PKG
fpkg-cli ps4-info    "/games/CUSA12345.pkg"
fpkg-cli ps4-extract "/games/CUSA12345.pkg" --output "/unpacked"
fpkg-cli ps4-base    "/unpacked/CUSA12345-base" --output "/out"
fpkg-cli ps4-patch   "/unpacked/CUSA12345-update" --base "/games/CUSA12345.pkg" --output "/out" --version 01.51
fpkg-cli ps4-dlc     "/unpacked/CUSA12345-dlc" --output "/out"
fpkg-cli ps4-merge   "/games/CUSA12345-patch.pkg" --base "/games/CUSA12345.pkg" --output "/out"

# ZSTD (beta)
fpkg-cli zstd-pack   "/games/PPSA12345-app" --output "/games/PPSA12345-zstd"
fpkg-cli zstd-unpack "/games/PPSA12345-zstd" --output "/games/PPSA12345-app"
```

`fpkg-cli --help` lists every option. Exit codes are `0` for success, `1` for invalid arguments, `2` for a failed job and `3` for a cancelled one. Set `FPKG_LANG=en` or `FPKG_LANG=vi` to choose the language.

## What's new

### 3.4.0 fix01

- **The Apple Silicon app starts again.** 3.4.0 crashed at launch on Macs without Homebrew's `brotli` library (#40). If you downloaded `3.4.0-macOS-AppleSilicon.zip`, replace it with `3.4.0-fix01-macOS-AppleSilicon.zip` from the [3.4.0 release](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/tag/v3.4.0). The app still shows version 3.4.0. The other downloads did not have this fault and have not changed.
- **PS4 packages on Apple Silicon.** Extracting or merging PS4 packages no longer stops with `The underlying compression routine could not be loaded correctly`. Older versions had this fault on Macs without the same library.

### 3.4

- **macOS antivirus warnings.** The unused Wine files are gone and the code signature is intact. See [macOS antivirus warnings](#macos-antivirus-warnings).
- **Smaller macOS download.** About 220 MB instead of 290 MB. The Wine environment on disk drops from about 330 MB to 80 MB.
- **English by default.** Existing installs keep Vietnamese when the computer uses Vietnamese or the Vietnam region.
- **Unknown `param.json` keys.** Keys that Publishing Tools 2.79 rejects, such as `flexContent` in Call of Duty: Modern Warfare (`PPSA01649`), are left out of the package and the build goes on. The source is not changed. By Ngô Phi Phương.
- **PS4 packages saved to an external drive on a Mac.** A finished PS4 build was reported as failed when the drive was not in a Mac format, because macOS adds hidden `._` files there. It now completes.
- **PS4 merge with mixed letter case.** *Merge Base + Update* no longer stops with `invalid attribute value targ_path` when the base and the update spell a folder differently (#32).
- **PS4 builds in parallel.** On macOS and Linux, the app and `fpkg-cli` can build PS4 packages at the same time without breaking each other's job.

Notes for every earlier version are in the [changelog](CHANGELOG.md).

## Tested on real games

<!-- tested:begin -->
Version 3.4.0 on a Mac with Apple M5 Pro, with the packages written to an external SSD. Times for PS5 FPKGs include decompressing and checking every file. The sources were compared before and after each PS5 build and had not changed.

| Job | Game | Result | Time |
|---|---|---|---|
| PS5 FPKG from an `.exfat` image | Red Dead Redemption (`PPSA30528`) | 9.8 GB package | 1 min 26 s |
| PS5 FPKG from a folder | Overcooked! All You Can Eat (`PPSA01528`) | 21 GB → 8.0 GB | 2 min 8 s |
| PS5 FPKG from a folder | Grand Theft Auto IV (`PPSA94004`) | 21 GB → 17.4 GB | 4 min 16 s |
| PS5 FPKG with unknown `param.json` keys | Call of Duty: Modern Warfare (`PPSA01649`) | 119 GB → 74.3 GB, `flexContent` left out of the package | 11 min 40 s |
| PS5 FPKG from a folder | Split Fiction (`PPSA08560`) | 161 GB → 83.4 GB | 19 min 14 s |
| PS5 update package | Grand Theft Auto IV, one added file | 221 MB update | 6 min 16 s |
| PS5 DLC packages | Overcooked, God of War Ragnarök, Baldur's Gate 3 | 13 of 13 packages | up to 12 min for 16 GB of DLC data |
| PS4 Merge Base + Update | Red Dead Redemption (`CUSA36843`, 1.00 + 1.04) | 9.7 GB package, all 152 game files identical to the originals | 4 min 13 s |
| PS4 Build Update | Red Dead Redemption 1.04 | 561,905,664 bytes, the same size as the original update | 32 s |

The fixed Apple Silicon build (3.4.0 fix01) packages games the same way. We tested it with Homebrew blocked and an empty user profile: Red Dead Redemption (PS5), both PS4 jobs, Overcooked, Grand Theft Auto IV and its update all passed, and the package sizes matched those above.

The Linux builds (x64 and arm64) were tested in containers with the built-in engine, ZSTD and DLC packages. Sony SDK and PS4 builds on Linux were not tested. The Windows build was tested through Wine, not on a Windows PC.
<!-- tested:end -->

## Screenshots

| Extract a PS4 package | Merge a PS4 base and update |
|---|---|
| ![PS4 extract page with the game preview](docs/screenshots/en-ps4-extract-xmas.png) | ![PS4 base and update merged into one package](docs/screenshots/en-ps4-merge-done-xmas.png) |

| Browse FPKGs on the PS5 | Resign saves |
|---|---|
| ![FPKGs installed on the PS5](docs/screenshots/en-remote-pkg-xmas.png) | ![Sixteen saves resigned](docs/screenshots/en-save-done-xmas.png) |

| PS5 FTP | Vice City theme |
|---|---|
| ![Two-pane FTP file manager](docs/screenshots/en-ftp-xmas.png) | ![Vice City theme](docs/screenshots/vi-vicecity.png) |

## Build from source

You need the [.NET SDK 10](https://dotnet.microsoft.com/download).

```bash
dotnet build PsViethoa.FpkgBuilder.slnx -c Release
dotnet test                                      # real Sony SDK and PS4 builds run when Wine is present
scripts/run-dev.sh                               # start the app from source (macOS, Linux)
scripts/fetch-wine.sh                            # download Wine for the packaging tools (macOS)

scripts/publish-macos.sh osx-arm64 osx-x64
scripts/publish-windows.sh
scripts/publish-linux.sh linux-x64 linux-arm64
```

<details>
<summary>Project layout</summary>

```
src/PsViethoa.FpkgBuilder.Core/     PS5 engine and Sony SDK pipeline, PS4, FTP, saves, localization
src/PsViethoa.FpkgBuilder.App/      desktop app (Avalonia)
src/PsViethoa.FpkgBuilder.Cli/      fpkg-cli
tests/PsViethoa.FpkgBuilder.Tests/  tests, synthetic fixtures only
libs/                               third-party, replaced only as a whole
  LibProsperoPkg.dll                  PS5 engine (Drakmor)
  sony-sdk/                           Publishing Tools 2.79 toolkit
  LibOrbisPkg/                        PS4 PKG, PFS and SFO (Maxton, LGPL-3.0, source included)
  orbis-pub/                          PS4 Fake PKG Tools 3.87 (CyB1K), original and fast engine
  garlic-savemgr/                     PS5 save payload (earthonion), source included
  ampr/                               ampr-emu-ng and ampr_emu runtimes (GPL-3.0-or-later)
```

</details>

## Credits and licenses

PSVIETHOA FPKG Builder is made by **Nguyễn Thanh Sơn** and **Ngô Phi Phương**. The PS4 PKG, ZSTD, FTP and save tools come from PSVIETHOA STUDIO by Ngô Phi Phương.

| Project | Author | Used for |
|---|---|---|
| LibProsperoPkg (main project) | Drakmor | PS5 FPKG engine |
| [LibOrbisPkg](https://github.com/maxton/LibOrbisPkg) | Maxton | PS4 packages (LGPL-3.0, separate assembly, source in `libs/LibOrbisPkg`) |
| PS4 Fake PKG Tools 3.87 | CyB1K | `orbis-pub-cmd` |
| garlic-savemgr | earthonion | Encrypted saves on the PS5 |
| [ps5-dump-forge](https://github.com/quer3q/ps5-dump-forge), [ampr-emu-ng](https://github.com/quer3q/ampr-emu-ng) | quer3q | ZSTD pack format and runtime (GPL-3.0-or-later) |
| [ampr_emu](https://github.com/drakmor/ampr_emu) | drakmor | Runtime (GPL-3.0-or-later) |
| [Wine](https://www.winehq.org/) | Wine project | Runs the Windows tools on macOS and Linux (LGPL-2.1) |
| [Dokan](https://github.com/dokan-dev/dokany) | Dokan project | Mounts images on Windows |
| JetBrains Mono, Inter | Their authors | Fonts (SIL OFL) |
| Material Design Icons | Pictogrammers | Icons (Apache 2.0) |

The binaries under `libs/` ship unmodified, except for the PS4 fast engine, whose patch is documented in `FAST_ENGINE_PATCH.json`. Use these tools for homebrew and development on your own consoles.

[psviethoa.com](https://psviethoa.com)
