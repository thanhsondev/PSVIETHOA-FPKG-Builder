# Notice

PSVIETHOA FPKG Builder<br />
Copyright © 2026–2027 Nguyễn Thanh Sơn and Ngô Phi Phương

This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version.

This program is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the [GNU General Public License](LICENSE) for more details.

The license covers the app, `fpkg-cli`, PSVIETHOA Helper, the DLC probe, the browser extension, the tests, the scripts and the documents in this repository, except for what the last two sections say.

## Additional terms

These apply under section 7 of the license:

- A version you have changed must be marked as changed and must not be passed off as the original (section 7c). Give it a name and an icon of its own.
- The license grants no right to use the name PSVIETHOA or its logo (section 7e).

## Parts made by others

| Part | Made by | License | Where |
|---|---|---|---|
| [LibProsperoPkg](https://github.com/SvenGDK/LibProsperoPKG) 1.2.0 | SvenGDK; the build used here comes from [Drakmor's fork](https://github.com/drakmor/LibProsperoPKG). It contains code from LibOrbisPkg by Maxton and ooz by Powzix | GPL-3.0-or-later | `libs/LibProsperoPkg.dll` |
| [LibOrbisPkg](https://github.com/maxton/LibOrbisPkg) | Maxton | LGPL-3.0 | `libs/LibOrbisPkg`, with its source |
| [ampr-emu-ng](https://github.com/quer3q/ampr-emu-ng) 0.5.1 | quer3q | GPL-3.0-or-later | `libs/ampr` |
| [ampr_emu](https://github.com/drakmor/ampr_emu) 0.4.2.1 | Drakmor | GPL-3.0-or-later | `libs/ampr` |
| ZSTD pack format | Written in C# after `docs/zstd.md` of [ps5-dump-forge](https://github.com/quer3q/ps5-dump-forge) by quer3q | GPL-3.0-or-later | `src/PsViethoa.FpkgBuilder.Core/Zstd` |
| [Garlic SaveMgr](https://github.com/earthonion/garlic-savemgr) | earthonion | GPL-3.0 | `libs/garlic-savemgr`, with its source; no longer used |
| ps5upload, ps5-app-dumper, ftpsrv, PS5 Payload SDK and others | Listed in the [README of the helper](payload/psviethoa-helper/README.md) | GPL-3.0-or-later | `payload/psviethoa-helper` |
| [zlib](https://zlib.net) | Jean-loup Gailly, Mark Adler | zlib | `Ps4Deflate.cs`, rewritten in C# |
| [libsquish](https://sourceforge.net/projects/libsquish/) | Simon Brown | MIT | `Ps4Dxt1.cs`, rewritten in C# |
| [Dokan](https://github.com/dokan-dev/dokany) | Dokan project | LGPL-3.0, MIT | Windows version only |
| .NET, Avalonia, CommunityToolkit, SkiaSharp, SharpCompress, ZstdSharp, DokanNet | Their authors | MIT | NuGet packages |
| BCnEncoder.Net | Nominom | MIT or Unlicense | NuGet package |
| Magick.NET | Dirk Lemstra | Apache-2.0 | NuGet package |
| Inter, JetBrains Mono | Their authors | SIL OFL 1.1 | Fonts |
| Material Design Icons | Pictogrammers | Apache-2.0 | Icons |

The full texts are next to the parts in `libs/`, in `src/PsViethoa.FpkgBuilder.Core/Ps4/Native/LICENSES.txt`, in `src/PsViethoa.FpkgBuilder.App/Assets/Fonts/OFL.txt` and in the NuGet packages.

## Not covered by the license

- **Sony's programs**: the Publishing Tools in `libs/sony-sdk/toolchain` and `libs/orbis-pub`, and `libs/libScePubTools.dll`. They belong to Sony Interactive Entertainment. Only the Windows version contains them, and it starts the Publishing Tools as separate programs. The versions for macOS and Linux neither contain nor need them.
- **The rest of `libs/sony-sdk`**: scripts and helper programs by Drakmor, included with Drakmor's permission. They name no license of their own.
- **The files by CyB1K** in `libs/orbis-pub`, which name no license.
- **Pictures of PlayStation consoles** in `src/PsViethoa.FpkgBuilder.App/Assets/Ps5`, the PlayStation symbols and the PS4 and PS5 lettering. They belong to Sony Interactive Entertainment.
- **The session file for the fake PSN sign-in.** It is in neither this repository nor any package: the app downloads it from [np-fake-signin](https://github.com/earthonion/np-fake-signin) by earthonion, which names no license, when the user asks for it.
- **The name PSVIETHOA and its logo**, and the pictures for donations.

PlayStation, PS4 and PS5 are trademarks of Sony Interactive Entertainment, which has nothing to do with this project.
