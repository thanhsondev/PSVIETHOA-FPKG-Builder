# ps5upload's game dumper

The dump code of [phantomptr/ps5upload](https://github.com/phantomptr/ps5upload) 14.0.26 (commit `f7dafce`, 1 Jan 2027), licensed under the GNU GPL 3.0 or later (`../../LICENSE`). It is a port of [ps5-app-dumper](https://github.com/EchoStretch/ps5-app-dumper) by EchoStretch and slopmaster33; the decryption goes through the PS5's own SELF pager, after [ps5-self-pager](https://github.com/idlesauce/ps5-self-pager) by idlesauce (Unlicense).

    Copyright (C) 2025 EchoStretch, slopmaster33
    Copyright (C) 2026 PhantomPtr (the port)

| File | What it does |
|---|---|
| `src/app_dump_core.c` | Copies the mounted game, its metadata, trophies and add-ons; goes on after an interruption |
| `src/app_dump_pkg.c` | Reads the metadata out of the installed package, and the image inside a PS4 package |
| `src/app_dump_self.c` | Decrypts executables with the console's SELF pager; firmware 1.00 to 13.60 |
| `src/app_dump_fself.c` | Fake-signs the decrypted executables, so that they can be packed again |
| `src/app_dump_journal.c` | Remembers which files are complete |

`shim/` stands in for the parts of ps5upload that are not here (its JSON reader, its kernel lock, its GPU helper for firmware 14.xx). `../../src/dump.c` connects the code to the helper's own commands.

Changed from the original, each place marked with `PSVIETHOA:`

1. `app_dump_core.c`: a large file is written out every 32 MB, so that a slow drive cannot fill the console's memory.
2. `app_dump_core.c`: the folder of a decrypted file is made first. With `lite` nothing was copied there before.
3. `app_dump_core.c`: *no space* carries the two numbers, for the message.
4. `app_dump_fself.c`: the executables of a PS4 game keep the PS4's magic number.
5. `app_dump_self.c`: the function that maps one segment can be called from outside, for the FTP server.
