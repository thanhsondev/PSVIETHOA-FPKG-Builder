<div align="center">

<img src="docs/media/icon.png" alt="PSVIETHOA" width="104" />

# PSVIETHOA FPKG Builder

Turn a game folder into a PS5 or PS4 package, send it to the console,<br />and look after the console from the same window.

<a href="https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/download/v4.3.0/PSVIETHOA-FPKG-Builder-4.3.0-macOS-AppleSilicon.dmg"><img src="docs/media/get-mac.png" alt="Download for Mac with Apple silicon" height="58" /></a>
<a href="https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/download/v4.3.0/PSVIETHOA-FPKG-Builder-4.3.0-macOS-Intel.dmg"><img src="docs/media/get-mac-intel.png" alt="Download for Mac with Intel processor" height="58" /></a>
<a href="https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/download/v4.3.0/PSVIETHOA-FPKG-Builder-4.3.0-Windows-x64-Setup.exe"><img src="docs/media/get-windows.png" alt="Download for Windows" height="58" /></a>
<a href="https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/latest"><img src="docs/media/get-linux.png" alt="Download for Linux" height="58" /></a>

[Tiếng Việt](docs/README.vi.md) | [First start](#download-and-install) | [Connect your PS5](#connect-your-ps5) | [Command line](#command-line) | [Changelog](CHANGELOG.md) | [License](#credits-and-licenses)

</div>

<p>
<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/media/hero-en-light.webp" />
  <img src="docs/media/hero-en-dark.webp" alt="The app on a computer with the running game, temperature, storage and installed games of a PS5, next to a phone with the same console" width="100%" />
</picture>
</p>

## From a folder to a package

Drop an app folder, a disk image (`.exfat`, `.ffpfsc`, `.ffpfs`, `.ffpkg`) or a `.gp5` project. The app reads the Content ID and the version, tells you how large the package will be, and builds a debug FPKG that follows the Sony SDK. Each package is checked before it is called done, and your files are only read.

<p><img src="docs/media/build-en.webp" alt="Build PKG with a game chosen: Content ID, version, number of files and an expected package size of 64.2 GB" width="100%" /></p>

It also makes small updates for games that are already installed, runs several builds in a queue, and takes packages apart again. PS4 games get a base, an update, a DLC, or base and update merged into one file. *PS5 ZSTD* packs a game folder to about half its size and patches translations into it.

## Straight onto the PS5

The PS5 downloads the package from your computer while it installs, so nothing is copied to its drive first. Add packages, game folders, archives or a web link; games, updates and DLC are put in the right order. With the browser extension, a `.pkg` download lands here by itself.

<p>
<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="docs/media/install-en-still.webp" />
  <img src="docs/media/install-en.webp" alt="Seven packages in the queue; the dial counts up while the first game is being installed" width="100%" />
</picture>
</p>

## Everything on the console in one place

Start, close, dump and remove games. Move files between the computer, the drives and the USB stick, unpack archives on the console, back up saves or give them a new owner, and switch cheats on from a library of about 2,100 games.

<p align="center">
  <img src="docs/media/games-en.webp" alt="All games on the PS5 as covers" width="49%" />
  <img src="docs/media/files-en.webp" alt="The files on the PS5 with columns for date and size" width="49%" />
</p>
<p align="center">
  <img src="docs/media/saves-en.webp" alt="Saves of every user with the time of the last backup" width="49%" />
  <img src="docs/media/cheats-en.webp" alt="Cheats of the running game, three of them switched on" width="49%" />
</p>

## Dump and remove games

*Dump game…* copies an installed game out of its package into a folder: on a USB drive or another drive of the PS5, or straight onto your computer. On firmware 1.00 to 13.60 it can decrypt the executables too, so that the folder can be packed as an FPKG. Only for games you own.

*Remove game…* first tells you what the game is: an FPKG, an original, a folder or a disk image. For a folder it also asks whether the files should go, and says how much space that frees.

<p><img src="docs/media/dump-en.webp" alt="Dump Copper Canyon: a USB drive chosen among the places to save to, with switches for the DLC and for decrypting" width="100%" /></p>

## Play on another screen

*Set up Remote Play* lets the PS5 make the PIN that pairs a phone, tablet or computer, and puts next to it what your app asks for: the address of the PS5 and the account ID, in Base64 for Chiaki, chiaki-ng and Pylux, as a number for PXPlay. It works with Chiaki, chiaki-ng, PXPlay and PS Remote Play.

<p><img src="docs/media/remote-en.webp" alt="Set up Remote Play: a PIN with the time left, the address of the PS5 and the account ID for Chiaki and for PXPlay" width="100%" /></p>

## On the TV and on your phone

The helper adds *PSVIETHOA HELPER* to *Media* on the PS5: games, cheats, packages, files, accounts, Remote Play and settings with the controller, no computer needed. Scan the QR code on its home page and the same page opens on your phone, which can also upload files and whole folders to the PS5.

<p><img src="docs/media/tv-en.webp" alt="The helper's page on a TV and on a phone" width="100%" /></p>

## Ten languages

English, Vietnamese, Simplified Chinese, Korean, Russian, French, German, Italian, Spanish and Arabic, which is laid out from right to left. The app starts in English; the flag at the top right switches at once.

<p><img src="docs/media/languages.webp" alt="The app in Arabic, mirrored, with the language menu open" width="100%" /></p>

## Download and install

Get the app only from the [Releases page](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/latest). It brings everything it needs, also the .NET runtime.

| System | File | First start |
|---|---|---|
| Mac with Apple silicon | `…-macOS-AppleSilicon.dmg` | Open the file and drag the app into **Applications**. Start it once, then choose **System Settings → Privacy & Security → Open Anyway**. |
| Mac with Intel processor | `…-macOS-Intel.dmg` | The same. |
| Windows x64 | `…-Windows-x64-Setup.exe` | Run the installer; it adds Dokan and the Visual C++ runtimes. If SmartScreen appears, choose **More info → Run anyway**. |
| Linux x64, arm64 | `…-Linux-x64.tar.gz`, `…-Linux-arm64.tar.gz` | Run `app/PsViethoa.FpkgBuilder.App`. Needs `libssl` and `libicu`, which desktop distributions normally include. |

The `.zip` files need no installation and also hold the `fpkg-cli` command-line tool. From 4.0 on the app updates itself: it asks first, checks the download, and goes back to the old version when the new one does not start.

<details>
<summary>Check your download</summary>

GitHub shows the SHA-256 of every file on the [Releases page](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases). Compare it with your download; on a Mac you can also check the signature:

```bash
shasum -a 256 PSVIETHOA-FPKG-Builder-*-macOS-*
codesign --verify --deep --strict "/Applications/PSVIETHOA FPKG Builder.app"   # prints nothing when the signature is intact
```

The app is not notarized by Apple, so macOS blocks it the first time you open it. The antivirus warnings about versions before 4.0 came from the Wine files they contained; 4.0 has none. If you find a file that does not match, please [open an issue](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/issues).

</details>

## Connect your PS5

Building packages needs no console. *Install* and *My PS5* do:

1. Run your jailbreak on the PS5. It has to offer an ELF loader on port 9021. To install and start packages it also needs kstuff or another support for fake packages.
2. Keep the PS5 and the computer on the same network and open *Install* or *My PS5*. The app finds the console by itself, or you type its IP address (on the PS5: Settings, Network, View Connection Status).
3. Press **Connect**. The app sends its helper to the console and opens the page.

After a restart of the PS5, run the jailbreak again; the app sends the helper again. If something is missing, the screen shows the step that failed and what to do.

[PSVIETHOA Helper](payload/psviethoa-helper) is the only payload the app sends by itself. While it runs, it accepts commands on port 9145 and FTP on port 9146 without a password, so use it only in a network you trust.

<details>
<summary>Updates, DLC and saves: good to know</summary>

- **Updates.** A PS5 takes an update only when it was made from exactly what is installed. On *Update*, choose the base `.pkg` that is on the console. If the console already has an update of this game, add that one too.
- **DLC.** Everything stays inside the game package, as in earlier versions. *Choose DLC* makes a package for each DLC you pick instead; the PS5 lists it as an add-on of the game.
- **Saves.** Open *Saves* and *Resign*, enter your 16-digit account ID, drop the saves and press **Resign all**. Encrypted saves need the connected PS5.
- **Web links.** A link is downloaded over one connection, like in a browser. *Connections for web links* raises that when the file host allows more.
- PS5 packages are debug FPKGs and PS4 packages are fake PKGs. They install only on consoles that run the matching homebrew.

</details>

## Same packages as Sony's tools

On Windows the app runs Sony's Publishing Tools 2.79 for PS5 and PS4 Fake PKG Tools 3.87 for PS4. These are Windows programs, so on macOS and Linux the app writes the packages itself:

| | Compared with Sony's tool |
|---|---|
| PS5 package | With compression off and the same build time: the same file, byte for byte. At the normal level the game files are identical; the compressor is our own, and the package is about 0.4 % larger. |
| PS5 update | The same, and never larger than Sony's in our tests. |
| PS4 base, update, DLC, merge | The same file, byte for byte, when the same random seed is put in. |

The references made with Sony's tools are part of the [tests](tests/PsViethoa.FpkgBuilder.Tests/Fixtures/golden) and are checked on every system.

### Tested on real games

<!-- tested:begin -->
Version 4.0.0 on a Mac with Apple M5 Pro. The games were read from an external SSD, the packages were written to the internal drive. Sizes are as the app shows them. The times for PS5 games include decompressing and checking every file. The sources were compared before and after and had not changed.

| Job | Game | Result | Time |
|---|---|---|---|
| PS5 FPKG from a folder | Overcooked! All You Can Eat (`PPSA01528`) | 20.3 GB → 7.3 GB | 2 min 19 s |
| PS5 FPKG from a folder | Grand Theft Auto IV (`PPSA94004`) | 17.9 GB → 16.3 GB | 1 min 4 s |
| PS5 update package | Grand Theft Auto IV, one added file of 200 MB | 261 MB update | 1 min 5 s |
| PS5 DLC packages | God of War Ragnarök (`PPSA08330`) | 3 packages, 15.4 GB of data → 8.2 GB | 1 min 3 s |
| PS4 Merge Base + Update | Red Dead Redemption (`CUSA36843`) | 9.0 GB package | 55 s |

Installing, file transfers, saves, cheats and the page on the console were tested on a PS5 Pro with firmware 10.20. PSVIETHOA Helper knows firmware 1.00 to 14.42.

The Linux builds were tested in clean Debian containers: PS5 package and update, PS4 base and update, ZSTD. Test builds of 4.0 ran on a Windows PC, the released Windows files have not.
<!-- tested:end -->

## Command line

`fpkg-cli` builds, inspects and installs packages without a window:

```bash
fpkg-cli build --source "/games/PPSA12345-app" --output "/out"
fpkg-cli ps4-merge "/games/CUSA12345-update.pkg" --base "/games/CUSA12345.pkg" --output "/out"
fpkg-cli ps5-install 192.168.1.20 "/out/UP9000-PPSA12345_00-XXXX-A0100-V0100.pkg"
```

<details>
<summary>More examples</summary>

```bash
fpkg-cli info                       # what works on this machine

# PS5 FPKG
fpkg-cli build --source "/games/PPSA12345-update" --sdk-reference "/out/PPSA12345-base.pkg" --output "/out"
fpkg-cli pkg-extract "/out/UP9000-PPSA12345_00-XXXX-A0100-V0100.pkg" --output "/unpacked" --include "sce_sys/**"

# On the PS5
fpkg-cli ps5-status  192.168.1.20

# PS4 PKG
fpkg-cli ps4-info    "/games/CUSA12345.pkg"
fpkg-cli ps4-extract "/games/CUSA12345.pkg" --output "/unpacked"
fpkg-cli ps4-base    "/unpacked/CUSA12345-base" --output "/out"
fpkg-cli ps4-patch   "/unpacked/CUSA12345-update" --base "/games/CUSA12345.pkg" --output "/out" --version 01.51
fpkg-cli ps4-dlc     "/unpacked/CUSA12345-dlc" --output "/out"

# ZSTD (beta)
fpkg-cli zstd-pack   "/games/PPSA12345-app" --output "/games/PPSA12345-zstd"
fpkg-cli zstd-unpack "/games/PPSA12345-zstd" --output "/games/PPSA12345-app"
```

`fpkg-cli --help` lists every option. Exit codes are `0` for success, `1` for invalid arguments, `2` for a failed job and `3` for a cancelled one. The language follows the system; `FPKG_LANG=en` (or `vi`, `zh`, `ko`, `ru`, `fr`, `de`, `it`, `es`, `ar`) sets it.

</details>

## New in 4.3

- **Dump a game** to a USB drive, another drive of the PS5, or your computer. It is new: tested thoroughly on a simulated PS5, used little on real consoles so far. Save your progress first, because in rare cases the game or the PS5 freezes while the executables are decrypted.
- **Remove a game** and see first whether it is an FPKG, an original or a folder. The original folder can be deleted with it. Apps have a shelf of their own.
- **Files:** everything on a USB drive is orange, every USB port in `/mnt` says whether a drive is in it, and the house button goes to the root of the PS5.
- **On the TV and on your phone:** *Accounts*, *Set up Remote Play*, and uploading whole folders from the phone.

### New in 4.2

- **Fake PSN sign-in** on *Accounts*: for games and PS5 settings that open only for a signed-in user. Nothing is sent to Sony, online play does not work, and *Undo* puts everything back. It is new and has only been tested on a simulated PS5 so far: back up your saves first.
- **Remote Play with PXPlay:** the account ID as a number, which is what PXPlay asks for. IDs that are too long for it can be changed on the same page.

### New in 4.1

- **Set up Remote Play:** the PIN for pairing a device, and the PSN account ID of every user in Base64, hex and as a number.
- **Windows: an update closes the app by itself,** shows its progress and opens the app again. `Setup.exe` does the same when you start it yourself. If 4.0.0 or 4.0.1 says that another window is still open, run the new `Setup.exe`.

### New in 4.0

**4.0.1** adds firmware 14.40 and 14.42. Open an update package on *Extract* and the app finds its base package by itself, and after an update build it lists which of your files are in the update.

The console pages, the new interface, the browser extension, the languages and the self-update are new in this version. Two more things matter if you come from 3.x:

- **No Wine any more on macOS and Linux.** Most packages are ready several times faster, and Rosetta 2 is not needed.
- **Fixed: files extracted from PS5 packages could be wrong** in rare cases, and three faults in *Undo* of ZSTD patches. Please read the [changelog](CHANGELOG.md) if you use files that were extracted with an earlier version.

## Build from source

You need the [.NET SDK 10](https://dotnet.microsoft.com/download).

```bash
dotnet build PsViethoa.FpkgBuilder.slnx -c Release
dotnet test                                      # on Windows also against Sony's real tools
scripts/run-dev.sh                               # start the app from source (macOS, Linux)
```

<details>
<summary>Packages and project layout</summary>

```bash
scripts/publish-macos.sh osx-arm64 osx-x64
scripts/publish-windows.sh
scripts/publish-linux.sh linux-x64 linux-arm64
```

```
src/PsViethoa.FpkgBuilder.Core/     PS5 engine and Sony SDK pipeline, PS4, saves, everything that talks to the PS5, localization
src/PsViethoa.FpkgBuilder.App/      desktop app (Avalonia)
src/PsViethoa.FpkgBuilder.Cli/      fpkg-cli
tests/PsViethoa.FpkgBuilder.Tests/  tests, synthetic fixtures only
payload/psviethoa-helper/           the PS5 payload (C, GPL-3.0-or-later)
extension/                          the browser extension
libs/                               third-party, replaced only as a whole
  LibProsperoPkg.dll                  PS5 engine (Drakmor)
  sony-sdk/                           Publishing Tools 2.79 toolkit (Windows)
  LibOrbisPkg/                        PS4 PKG, PFS and SFO (Maxton, LGPL-3.0, source included)
  orbis-pub/                          PS4 Fake PKG Tools 3.87 (CyB1K), original and fast engine (Windows)
  ampr/                               ampr-emu-ng and ampr_emu runtimes (GPL-3.0-or-later)
```

</details>

## Credits and licenses

This is free software: you may use, share and change it under the [GNU General Public License](LICENSE), version 3 or later. If you share a changed version, share its source code under the same license, and give it a name and an icon of its own. [NOTICE.md](NOTICE.md) lists the parts made by others and what the license does not cover, such as Sony's programs.

PSVIETHOA FPKG Builder is made by **Nguyễn Thanh Sơn** and **Ngô Phi Phương**. The PS4 PKG, ZSTD, FTP and save tools started in PSVIETHOA STUDIO by Ngô Phi Phương. PSVIETHOA Helper is a separate program under the same license; its [README](payload/psviethoa-helper/README.md) lists every source it is made of.

| Project | Author | Used for |
|---|---|---|
| [LibProsperoPkg](https://github.com/SvenGDK/LibProsperoPKG) (main project) | SvenGDK, [Drakmor](https://github.com/drakmor/LibProsperoPKG) | PS5 FPKG engine (GPL-3.0-or-later) |
| [LibOrbisPkg](https://github.com/maxton/LibOrbisPkg) | Maxton | PS4 packages (LGPL-3.0, separate assembly, source in `libs/LibOrbisPkg`) |
| PS4 Fake PKG Tools 3.87 | CyB1K | `orbis-pub-cmd` |
| [ps5upload](https://github.com/phantomptr/ps5upload) | phantomptr | Save, cheat, game folder, dump and console code of PSVIETHOA Helper (GPL-3.0-or-later) |
| [ps5-app-dumper](https://github.com/EchoStretch/ps5-app-dumper), [ps5-self-pager](https://github.com/idlesauce/ps5-self-pager) | EchoStretch and slopmaster33, idlesauce | Dumping games, through ps5upload (GPL-3.0-or-later, Unlicense) |
| [ftpsrv](https://github.com/ps5-payload-dev/ftpsrv), [PS5 Payload SDK](https://github.com/ps5-payload-dev/sdk) | John Törnblom | FTP server and startup code of PSVIETHOA Helper (GPL-3.0-or-later) |
| [SharpCompress](https://github.com/adamhathcock/sharpcompress) | Adam Hathcock | Reads archives (MIT) |
| [ps5-dump-forge](https://github.com/quer3q/ps5-dump-forge), [ampr-emu-ng](https://github.com/quer3q/ampr-emu-ng) | quer3q | ZSTD pack format and runtime (GPL-3.0-or-later) |
| [ampr_emu](https://github.com/drakmor/ampr_emu) | drakmor | Runtime (GPL-3.0-or-later) |
| [zlib](https://zlib.net), [libsquish](https://sourceforge.net/projects/libsquish/) | Jean-loup Gailly and Mark Adler, Simon Brown | PS4 packages on macOS and Linux: compression and icon, rewritten in C# (zlib licence, MIT) |
| [Dokan](https://github.com/dokan-dev/dokany) | Dokan project | Mounts images on Windows |
| JetBrains Mono, Inter | Their authors | Fonts (SIL OFL) |
| Material Design Icons | Pictogrammers | Icons (Apache 2.0) |

The binaries under `libs/` ship unmodified, except for the PS4 fast engine, whose patch is documented in `FAST_ENGINE_PATCH.json`. Use these tools for homebrew and development on your own consoles. PlayStation, PS5 and PS4 are trademarks of Sony Interactive Entertainment, which has nothing to do with this project.

[psviethoa.com](https://psviethoa.com)
