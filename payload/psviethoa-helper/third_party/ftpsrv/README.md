# ftpsrv

Unmodified copy of the FTP server from [ps5-payload-dev/ftpsrv](https://github.com/ps5-payload-dev/ftpsrv) by John Törnblom, commit `0bda5c6` (20 Dec 2026), licensed under the GNU GPL 3.0 or later (`../../LICENSE`).

The helper calls `ftp_serve()` on a thread of its own instead of using ftpsrv's `main()`, so the `main-*.c` files are left out. `cmd-linux.c` and `self-linux.c` are only used by the test build that runs on a computer.

Replace this folder as a whole when upgrading; do not edit the files.
