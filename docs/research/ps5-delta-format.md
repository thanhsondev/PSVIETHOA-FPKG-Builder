# PS5 delta update packages: format, and how we write them without Sony's tool

2026-12-30. Measured on packages made by the bundled toolkit (`sdk279-plaintext-direct-v6`, Publishing Tools 2.79) through Wine.
Code: `src/PsViethoa.FpkgBuilder.Core/Services/Delta/`, used by the Update page and the CLI (`BuildEngine.NativeUpdate.cs`).

**Confidence:** *proven* = our code rebuilds Sony's bytes exactly, or the value was recomputed and is equal in every sample. *measured* = the same
in every sample, meaning inferred. *open* = not explained.

## Result

- A true delta can be written from a base package and a new version, without Sony's tool and without any key. The base may come from Sony's tool, from
  our native engine, or from the older built-in engine (3.x).
- **A PS5 installs and runs them.** Firmware 10.20, 2026-12-30: Hades II 01.007.000 over 01.006.000, then 01.008.000 over 01.007.000. Files and,
  since 01.008.000, trophies on the console equal the source (01.007.000 still had the fault described under *Encrypted CNT entries*).
- **A PS5 takes an update only when it was made from exactly what is installed.** Shown with Sony's own packages: with 01.001 installed, an 01.002 made
  from the base is refused with `0x80B21605`; an 01.002 made from 01.001 is accepted.
- **Our update is byte for byte what Sony's tool writes** (same SHA-256, update and full package) for the same base, build time and choice of blocks,
  with new data stored uncompressed. Seven cases are kept as golden references: `Fixtures/golden/ps5-delta`, `DeltaGoldenTests`.
- `img_verify` refuses every delta, Sony's own included (`Parsing patch package with passcode is not supported`). It can only judge the full
  companion package.

## How a delta works

A package is a row of 64 KiB blocks. The delta carries only the blocks the base does not have, plus a table that says where each block of the new
package comes from. It knows nothing about files. For this to save anything, the new image has to be arranged around the base's blocks; the layout
table inside the package (`naps_pkg_layout.dat`) allows any arrangement.

## The delta file

| Part | Content | Confidence |
|---|---|---|
| block 0 | container header, magic `7F 'LIH'` | proven |
| block 1 | the complete FIH header of the new full package | proven |
| next blocks | the new 64 KiB blocks of the outer image, in target order | proven |
| CNT | the complete CNT of the new package (pictures, trophies: always whole) | proven |
| SI | the ZIP at the end, same bytes as in the full companion | proven |

`LIH` header, little-endian: `+06` u16 1 · `+10` u32 block size · `+14` u32 blocks before the CNT · `+18` u64 file size · `+20` u64 FIH offset ·
`+28` u64 FIH size · `+30`/`+38` CNT offset/size · `+40`/`+48` SI offset/size. Proven.

## What refers to the base

| Where | What | Confidence |
|---|---|---|
| FIH `+D0` | digest of the first base: SHA3-256 of its outer superblock block, the base's own FIH `+30` | proven |
| SI `common/update-relocinfo.dat` | the block table (below) | proven |
| SI `common/origin-`, `target-`, `gathered-relocinfo.dat` | the same table: only base blocks (twice), only new blocks | proven |
| SI `common/etc/relocinfoset.dat` | one table per earlier state, with SHA3-256, and bitmaps | proven |
| CNT `0x40B`, `0x40C` | first 4 KiB of the **target** table (`0x40B`) and the **origin** table (`0x40C`), without the entries. Equal in a first update, so only a second one shows the order | proven |
| CNT `0x2100`, `0x2101` | `param.json` of the first base and of the state before (`origin-param.json`, `target-param.json`) | proven |
| CNT `0x2000` | the new `param.json` has `originContentVersion` and `targetContentVersion`; `img_verify` demands the second | measured |
| CNT header | `+78` flags `|= 0x40400000`; `+88`, `+90` blocks reused from the state before; `+94` blocks still from the first base; `+8C` generation (1 = made from a first base) | proven |
| CNT `0x80` | `+1C` flags `|= 0x2C00`, and `0x100` when the package has `.ucp` files: `+100` = SHA3-256 over the SHA3-256 of each (`0x1480`…`0x14BF`), also in full packages; content and image digest of the first base (`+140`, `+180`) and of the state before (`+160`, `+1A0`) | proven |
| `naps_pkg_layout.dat` | run records point into reused blocks; the tweak field is the storage number (below) | proven |
| SI `naps_meta_18.dat` | layer, storage number and source offset of each compressed block (below) | measured |
| SI `naps_meta_301`, `302`, `304.dat` | extents of new blocks, and of base blocks no longer used | measured |
| SI `origin-`, `target-playgo-chunk.dat`, `-scenario.json` | copies from the base | proven |

### Relocation table (`7F 'RLC'`)

`+04` u16 kind (0 origin/target, 1 gathered, 2 update) · `+06` u16 1 · `+10` u32 block size · `+14` u32 entries · `+18` u32 file size ·
`+1C` u32 `0x20221019` · `+20`/`+24` table offset/size · `+A0` digest of the first base · `+100` new version, `+104` its blocks, `+120` its digest ·
`+140` base version, `+144` its blocks, `+160` its digest (not in *gathered*).
Origin/target: `+30` generation, `+34` steps back (target 1, origin = generation), `+38` reused blocks, `+3C` inner blocks. Gathered: `+28` blocks before the CNT.
Update: `+2C` 2, `+C0` reused, `+C4` new.

Entries from `+1000`: one u32 per 64 KiB block, counted from the start of the full package (block 0 = FIH). Top 4 bits: 0 = base, 1 = delta. Low 28
bits: block number in that file. In the other three tables, `FFFFFFFF` = not in this view.

*Open:* `+3C` was 1,024 in one of seven packages whose image has 1,032 blocks. In the others it equals the inner block count, which we write.

### Relocation set (`7F 'RIS'`)

`+20` file size · `+28`/`+2C` set offset/size · `+30`/`+38` table offset/size (size rounded up to 16) · `+40`/`+48` bitmap offset/size · `+80` new version
and blocks · `+A0` new digest · `+C0` first base's digest · `+E0` SHA3 of the set · `+100` SHA3 of the bitmaps · `+3E0` SHA3 of the first 0x3E0 bytes.
There is one set entry and one table for every earlier state: the first base, each state in between, the state before. The table of a state in between is the
update table followed through the tables of the state before; its "steps back" counts down to 1.
Set entry: new version, base version, table offset and size, SHA3 of the table. Bitmaps: `bmp`, then three `bit` maps; the first marks reused blocks.

### Storage number

A reused block keeps the number it has; new blocks count on from the total so far (`twek` word 1), also over several updates. A run record must end where this number
jumps. (It is the block's encryption tweak in a retail package.)

### `naps_meta_18.dat`

Plain in this toolkit, although LibProsperoPkg encrypts its own version. Records: tag (4 bytes, reversed), u32 version, u64 length, data.

| Record | In an update |
|---|---|
| `phdr` | word 0 = generation + 1 |
| `i2ob` | u64 offset in the new image, stored size, plain size, two part sizes, storage number, 0, layer (1 = first base, 2 = first update, …), flags |
| `i2op` | u64 offset inside its layer, u64 storage number |
| `ibcl` | 0 for a reused block that is not executable, 1 executable, 15 new |
| `twek` | word 1 = storage numbers used so far |
| `ihsh` | SHA3-256 of the uncompressed data at `+8` |
| `file`, `ftyp` | blocks per file: the real number in `file`, always size / 256 KiB in `ftyp` |
| `obdg`, `obcc` | SHA3-256 and CRC32C of each 64 KiB block (372 of 372 CRCs equal) |
| `pgpl`, `pgil`, `pgpi`, `pgpu` | the same bytes as files 301, 300, 302, 308 |

Packages of LibProsperoPkg have a row here for every empty slot of the file table; those of Sony's tool and of our native engine do not. A reader has to
handle both (`DeltaMeta18.SpanOfRows`).

### Encrypted CNT entries

`license.dat` (`0x400`), `license.info` (`0x401`), `nptitle.dat` (`0x402`), `uds/npbind.dat` (`0x2020`) and `trophy2/npbind.dat` (`0x2021`) have the
encrypted flag. They are stored padded to 16 bytes while the table holds the logical size, and their digest covers the encrypted, padded data.

**The key depends on the entry's own table row, so an entry that moves has to be encrypted again.** Copying the bytes gives a package whose digests are all
right and whose trophies do not work; our first test package had this fault. Every build now decrypts these entries as a check. The key comes from the
content ID and the passcode (LibProsperoPkg computes it).

### Extent files

`300` = `308`: all extents of the new image. `301`: new blocks per chunk, offset within the new data. `302`: the same with the offset in the image. 24
bytes each: u64 PlayGo chunk (1001 = metadata), u64 offset, u64 size. `304`: base blocks no longer used, 12 bytes: chunk, first block, count.

## How Sony's tool chooses

Measured on about 60 made-up files (`DeltaGoldenTests`, case `moved-data`, keeps the important ones).

- It matches by content: a renamed file costs nothing. Compression levels 4, 7 and 9 gave the same delta size in the one case tested.
- Order inside a PlayGo chunk: reused blocks in their old order, then new blocks. Metadata comes last.
- **Moved data.** Files are normally cut every 256 KiB. If a file of the same name is in the base, Sony also looks for every base block of at least
  128 KiB at any byte position (the rolling sum over its first 64 KiB is in `naps_meta_18`, record `rhsh`). Data inserted into a large file therefore costs
  only the part around it.
  - The new part before a reused block has at least 128 KiB, or nothing. If it would be shorter, the next block is written again too.
  - It is cut into pieces of 256 KiB as long as 128 KiB remain after them, otherwise 128 KiB. The new part at the end of a file is cut every 256 KiB.
  - The end of a base file may be shorter than 128 KiB; it is reused only at the end of the new file. The last block of a base file is used only there or
    at its old position, even when it is a full 256 KiB.
  - In a new file (a name the base does not have) only whole blocks at multiples of 256 KiB are compared.
- A base block is kept even when 10 bytes of it are still in use. There is no lower limit.
- A file stored uncompressed from the start of a 64 KiB block (modules, and incompressible files in Sony's own packages) is always written again.
- A file moved to another chunk is written again in its new chunk.
- Unchanged blocks of the file table are reused as well.

We do the same (`DeltaCutter`, `DeltaSelection`), and more in three points, so an update is never larger than Sony's: uncompressed files are reused, moved data is
looked for in new files too, and the last block of a file is used anywhere. The file table is always written whole; this is why one of our updates can be
listed without its base.

## An update on top of an update

Sony's tool accepts two kinds of reference:

- **The first base.** The result refers only to that base. It does not mention versions in between.
- **The last state** (the full companion of the previous update). "Origin" is then the first base and "target" the last state, the block table takes
  its blocks from the last state, and the generation counts up. FIH `+D0` still names the first base.

A console takes the first kind only when nothing but the base is installed. So for a game that already has an update, the new one has to be made from
the last state. The app does not need the companion package for that: it reads the base and the installed updates, in any order, as one package
(`DeltaPackageStack`). Nothing is written to disk. Only Sony's tool, which takes one file, gets a joined temporary copy.

## How a build runs

1. Read the sources once and hash every 256 KiB block. Compare with the hashes in the base (`naps_meta_18`, 48 of them checked by unpacking).
2. Compress and write only the blocks the base does not have, then the file tables and the outer tail. No full package is written unless it is wanted;
   then it is copied together from the base and the update.
3. Check the update with its base in memory (`DeltaVerifier`): digests, protected entries, relocation tables, unpacked data.

Hades II, 9.2 GB of sources: 4.5 s from start to the end of the check on an M-series Mac with a load average of 25.

## Checks made

| Check | Result |
|---|---|
| Our CNT writer on Sony's own packages, updates included | byte-identical, 8 packages |
| LIH and the five relocation files from Sony's figures, first, second and third update | byte-identical, except `+3C` above and the hashes over it |
| One-change pairs, native base: same, one byte (3), new, removed, renamed, grown | all pass |
| Pairs with a Sony base: one byte, moved chunk | all pass |
| A game with trophies, UDS and voice files; native and Sony base | all pass |
| – base + delta by table = full companion | byte-identical |
| – LibProsperoPkg quick and full verification | 0 issues |
| – files extracted from the companion = source (Hades II: whole inner image, 9.19 GB, against the native package) | identical |
| `img_verify --integrity_check on`, companion | same messages as for Sony's package |
| Hades II, 8.58 GB, native base, menu text changed in 15 languages | 81.0 MB; 11 new data blocks of 129,739; all of the above pass. `img_verify` format check only: same messages as for the plain native package |
| 8 kinds of change, each on a base of the native engine, of Sony's tool and of the 3.x engine | 24 of 24 pass |
| Hades II, three updates in a row on a native base | all 129,835 blocks of each valid; every file of the third equals the source except `pfs-version.dat`, which holds the version |
| Sony's tool with our base and our update as its reference | accepted, result valid |
| Same input as Sony, incompressible files not reused | 8,278,294 bytes; Sony's 8,278,486 |

Of the 81 MB of a Hades II update, 60 MB are the CNT, 13 MB the SI and 7.5 MB image blocks.

## A reading fault in LibProsperoPkg

Half a block (128 KiB) that holds one single byte value is stored as a Huffman table with one symbol, by Sony's tool and by our encoder alike. The library
unpacks it as zeros. Extracting such a file gave wrong data, also from Sony's packages. `NapsConstantBlocks` repairs it after the library; in 400 made-up
files, the 121 wrong pieces were all of this kind, and all are right now.

## Open

1. RLC `+3C` in one of seven packages (above).
