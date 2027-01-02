# Helper control protocol (version 1)

The helper listens on TCP **9145**. One connection carries one command. The app side is `Core/Ps5/HelperClient.cs`.

**Request:** one line ending in `\n`. Fields are separated by TAB. In every field, `%` and bytes below 0x20 are percent-encoded; everything else is plain UTF-8.

**Reply:** the first line starts with `OK` or `ERR`, followed by TAB-separated `key=value` pairs (values encoded the same way). Lists add one line per record; its first field is the record type. The helper closes the connection after the reply.

`ERR` carries `error=<short code>` and `detail=<text for the log>`, plus `code=<8 hex>` when Sony's own error code is known.

| Command | Reply |
|---|---|
| `HELLO` | `version`, `build` (8 hex digits), `protocol`, `pid`, `fw`, `ftp` (port), `page` (9144), `install` = `starting` / `ready` / `failed`, `installing` |
| `INFO` | `fw`, `model`, `uptime` (s), `cpu_temp`, `soc_temp`, `fan` (%), `fan_target` and `fan_default` (°C), `running` (title id), `running_name`, `running_for` (s when known), `installing`, `dumping` (1 = a dump runs). A sensor the firmware does not offer is left out. |
| `VOLUMES` | `VOLUME`: `path`, `kind` = `internal` / `m2` / `extended` / `usb`, `device`, `fs`, `total`, `free` |
| `PROCESSES` | `PROCESS`: `pid`, `name`, `title`, `memory`, `self` |
| `DU <path>` | `bytes`, `files`, `dirs`, `partial` (stopped after 20 s) |
| `REACH <port>` | `OK` when the console can connect back to the computer that asks, on that port. Errors: `timeout`, `unreachable` |
| `INSTALL <url> <name> <icon url> <wait s>` | `OK` once Sony's installer accepted the package; the console then downloads it by itself with HTTP Range requests. The URL's host must be the address of the computer that sends the command, and its file name the content id. The command waits (at most 30 s) while the console has not finished the last install of this title, or is just writing one of another title: an update that comes too early makes the console give up the install of the base game, which then neither starts nor takes an update (`80B21141`) until it is removed. URL and name: at most 127 bytes. |
| `LOCAL_INSTALL <package on the console> <name> keep\|delete` | `id`, `resumed` = 1 when this package is already being installed (the running one's id). The helper serves that one file to Sony's installer on a port of 127.0.0.1 and follows the installation itself, so the computer may leave. `delete` removes the package after the console shows it installed. Up to 4 at once. Errors: `pkg_invalid`, `pkg_kept` (a file Sony keeps for an installed title), `pkg_busy`, `game_folder` (the title runs from a folder), `missing` |
| `LOCAL_STATUS [id]` | `INSTALL`, newest first: `id`, `path`, `name`, `content_id`, `state` = `handing` / `copying` / `finishing` / `done` / `failed`, `bytes` (different bytes read so far), `total`, `idle_ms` (since the installer last asked), `verified`, `deleted`; when failed `error`, `detail`, `code`. `pkg_gone`: the drive was unplugged, or the file was deleted or changed. `pkg_dropped`: someone removed the download on the console. `sony` with `code`: the console gave up, also in the middle of the copy or after it. The last 8 are kept until the helper stops. |
| `LOCAL_CANCEL <id>` | Stops serving; the installation fails with `pkg_cancelled`. `no_install` when it is not running. |
| `TITLES` | `TITLE`: `id`, `name`, `version`, `origin` = `package` / `folder` / `image` (added by `GAME_ADD`) / `tool` (by ShadowMount+ or another tool) / `web` (a tile of a homebrew tool that opens a web page, no game) / `none` (on the console's list, but its files are not there, for example on an unplugged drive), `path`, `size` (package and update), `game` (0 = an app: homebrew, a media player, a web page tile), and for a PS5 package `made` = `fake` / `retail` (an original from the PlayStation Store or a disc; a PS4 package does not tell) |
| `GAME_CHECK <folder or image>` | Changes nothing. `path` (links resolved), `source` = `folder` / `image`, `id`, `name`, `version`, `required` (firmware), `fw`; when another mount tool is on the console `tool`, `tool_running`, `tool_watches` (this path is in a folder it watches), `tool_folders` (separated by `\|`). Then `PROBLEM`: `code`, `blocks` (0 = only good to know, such as `game_firmware`, `game_drm`, `game_mode`, `game_usb`), `detail`. An `.exfat` image is read without mounting it. |
| `GAME_PLACE <path>` | Changes nothing; the path need not exist yet. Which other mount tool would put a game at this path on the home screen: `tool`, `tool_running`, `tool_watches`, `tool_folders` as in `GAME_CHECK`. No `tool` = there is none, `GAME_ADD` can do it. Ask before copying a game: while such a tool runs `GAME_ADD` is refused (`game_tool`), and a game in a folder it watches is put on the home screen by the tool. |
| `GAME_ADD <folder or image>` | Puts the game on the home screen and connects the folder: `id`, `name`, `version`, `path`, `source`, `state`, `running`. On any error the console is as it was; the first blocking `code` of `GAME_CHECK` is the error. Others: `game_stage`, `game_connect`, `game_register`, `image_refused`, `game_busy`. |
| `GAME_CONNECT <title id>` | Connects it again and repairs what is missing; reply as `GAME_ADD`. Errors: `not_installed` (not added here), `game_missing`, `game_tool`, `game_installed` |
| `GAME_REMOVE <title id>` | `gone`. The game's folder is never touched. Errors: `running`, `game_in_use` (nothing is ever unmounted by force), `game_unregister`, `game_listed` |
| `GAME_SOURCE <title id>` | Changes nothing. Where a game comes from, and what deleting its source would take with it: `origin` and `made` as in `TITLES`, `path`; for a game that runs from a folder or image also `source` = `folder` / `image`, `bytes`, `files`, `partial` (stopped after 20 s), `blocked` = empty when the source may be deleted, else `missing` / `protected` / `shared` (`other`: a title that uses it too) / `inside` (`other`: another game in a folder inside it). `running` = 1 when the game runs (it cannot be removed then). When a mount tool (ShadowMount+, Kraken Mount…) has to do with the game also `tool`, `tool_running`, `connected` (1 = a folder is connected now) and `held` (1 = the tool runs and the files are still there, so it could connect them again at any moment: `UNINSTALL` answers `game_tool` until they are gone). That can also be a game added by `GAME_ADD`, when the tool watches its folder, or an installed package with a folder still connected. To delete the source: `UNINSTALL app` first, then `JOB_START delete <path>`; with `held=1` the other way round |
| `GAMES` | `GAME`: fields of `GAME_ADD`, for what this helper added. `state` = `ready` / `disconnected` / `missing` (the folder is not there) / `tool` (left to `tool`) |
| `TITLE <title id> [add-on label]` | `name`, `version`, and for each of `base`, `patch`, `addon` that is installed: `<kind>` (bytes), `<kind>_id` (content id), `<kind>_path`. For a title that runs from a folder or image: `folder` (its path) and `folder_held` (1 = added here or connected now; a base package or update must not be installed over it). `task`, `task_closed`, `task_error`: the newest entry for it in the console's own download list; `task_closed` = 1 once the console has finished with that install, about a second after the package file is complete; `task_error` is Sony's code. They are missing when the console has no such list. A PS5 update leaves no `patch`: the console merges it into the base package, only `version` changes |
| `LAUNCH <title id>` / `CLOSE` | `app_id` / `was_running`, `title` |
| `UNINSTALL app\|patch\|addon <title id> [label]` | `gone` = 1 when the folder disappeared within 20 s. `app` on a title added by `GAME_ADD` does what `GAME_REMOVE` does. A folder that another tool has connected is disconnected first, with every layer on top of it and never by force (`game_in_use`), because the installer would delete the user's files through that connection; all layers are connected again when the console refuses to remove the title. `game_tool` (`detail`: the tool) while that tool runs and the files are still there. |
| `DUMP_CHECK <title id> [folder]` | Changes nothing. `fw`, `decrypt` (1 = this firmware can decrypt executables), `open` (1 = the game runs and its files can be read), `running` (title that runs now), `app`, `patch`, `addcont` (bytes of the installed packages; the dump is at least that big, often twice); with a folder also `path` (where the dump would be), `free`, `found` = `none` / `unfinished` / `done`. Errors as `DUMP_START`. |
| `DUMP_START <title id> <folder> <options>` | `id`, `path`. See [Dumping a game](#dumping-a-game). Options, separated by commas (`-` for none): `launch` (open the game when it does not run), `dlc` (also every add-on), `decrypt`, `fself` (decrypt and fake-sign, what a package needs), `lite` (only what the computer cannot copy itself; `<folder>` is ignored). Errors: `bad_title`, `bad_path`, `protected`, `no_drive`, `bad_option`, `dump_busy`, `not_running`, `other_running` (`detail`: that title), `no_package` (the game runs from a folder, there is nothing to unpack), `ps5_only` (`lite` with a PS4 game) |
| `DUMP_STATUS` | `state` = `none` / `starting` / `counting` / `running` / `done` / `failed` / `cancelled`, `id`, `title`, `phase` = `starting` / `counting` / `clearing` / `resuming` / `package` / `copying` / `extras` / `decrypting` / `dlc`, `current`, `files`, `total_files`, `bytes`, `total_bytes`, `kept_bytes` (from an earlier try), `elapsed` (s), `lite`, `folder` (what `DUMP_START` was given), `plain` and `locked` (executables met so far that are fake-signed / encrypted). When it is over also `path`, `decrypted`, `decrypt_failed`, `decrypt_skipped` (1 = encrypted executables on a firmware that cannot decrypt), `missing` and `missing_bytes` (files the game names but this console does not have), `source_bytes` (`lite`: what the computer copies itself), `error`, `detail`, and a row `DLC` (`name`) for each add-on |
| `DUMP_CANCEL` | The dump stops; what arrived stays, and the same `DUMP_START` goes on from there. `no_dump` when none runs |
| `DUMP_DROP` | Forgets the finished dump and deletes the `lite` files |
| `USERS` | `USER`: `uid` (8 hex), `name`, `account` (16 hex, zero = none; `account_error` instead when it could not be read), `front` |
| `ACCOUNT <uid> <16 hex\|auto>` | `account`. `auto` derives it from the name as offact does, without the highest bit: PXPlay asks for the ID as a number and takes no more than 19 digits |
| `REMOTEPLAY` | `supported` (0 = this firmware has no Remote Play library), `on` = the console's own switch (-1 = not known), `allowed` = the user may use it (-1 = firmware before 10.00, which has no such setting), `uid` and `account` of the user a device would be paired with (zero = nobody signed in has an account id), `devices` in the console's own table (not a fact to show: firmware 10.20 said 0 while a paired device was streaming), `session` = someone is playing over Remote Play now (-1 = not known: it is asked only after this helper has made a PIN, because the library must not be started just to look), `state` = `idle` / `waiting` / `paired` / `failed` / `expired`. While waiting `pin` (8 digits) and `left` (seconds of 300); when failed `why` = `pin` / `account` / `network` / `stopped` / Sony's code. An unknown code does not have to mean that the device was turned away: after `0x80fc1012` on firmware 10.20 it could connect |
| `REMOTEPLAY pin` | as above. Makes a new PIN and gives up an older one. Errors: `remote_off` (also when only this user may not use it), `remote_no_account`, `remote_in_use` (a Remote Play session is running or ended less than half a minute ago), `remote_pin`, `unsupported`. The helper itself waits for the device, and it makes the PIN useless after 300 seconds and when it stops, because the console never does. |
| `REMOTEPLAY cancel` | as above; the PIN stops working at once |
| `REMOTEPLAY on\|off` | as above. `on` also allows the user of `uid` on firmware 10.00 and newer |
| `SIGNIN <uid>` | `state`: `none`, `restart` (written or put back, used after the next restart; `undone=1` when it was put back), `on` (fake sign-in), `real` (signed in to PSN for real), `lost` (restarted, but the console did not keep it), `partly` (the console still refuses to put something back: restart it, then `undo`). `uid`; `backup=1` = `undo` can put everything back; `linked=1` = the user has a real PSN account that is signed out. Asking also finishes what a power cut has interrupted. Errors: `same_name` (the account slot cannot be told) |
| `SIGNIN <uid> on [path]` | as above. Makes the console believe that this user is signed in to PSN: 22 registry items of the user's own account slot, the same fields in the user's own `config.dat`, and `np/auth.dat`, which is the file at `<path>` in the inbox (always deleted, so give every call a file of its own). Only the one file whose SHA-256 the helper knows is taken; it is kept, and later calls may leave the path out (`signin_no_session` when none is kept yet). Everything it changes is kept first, read back afterwards, and put back at once when something was refused. Nothing is sent to Sony. Errors: `signin_no_account`, `signin_already` (also for a user who is signed in for real), `signin_file`, `signin_backup` (nothing was changed), `signin_failed` (put back), `signin_partly` (not everything could be put back; the copy is kept) |
| `SIGNIN <uid> undo` | as above. Of `config.dat` only the fields that were written go back, so settings changed since then stay. Errors: `signin_no_backup`, `signin_already` (the user has got a real PSN account since then), `signin_partly` |
| `SAVES [uid]` | `SAVE`: `uid`, `kind` = `ps5` / `ps4`, `title`, `name`, `path` (folder), `size`, `mtime`, `count`, `parts` (names without `sdimg_`, separated by `\|`), `label` (the title the saves carry, for a game that is no longer installed), `icon` (path of a picture of one of its saves) |
| `SAVE_OPEN <image> ro\|rw` | `open`, `image`, `mount`, `kind`, `read_only`. One save at a time. The helper mounts a copy; the real save is replaced on close, and only when something changed. `rw` is refused with `running` while the game runs. |
| `SAVE_CLOSE [discard]` | `was_open`, `written`. Refused with `running` while the save's game runs; `discard` drops the edits instead. |
| `SAVE_STATUS` | same as `SAVE_OPEN`; `open=0` with `pending=1` when edits could not be written back yet: `SAVE_CLOSE` tries again. `save_busy` while a save is being opened or written. |
| `SAVE_OWNER info <image>` | `source`, `title`, `dir`, `main_title`, `sub_title`, `account`, `user` |
| `SAVE_OWNER set <image> [account] [uid]` | as `info`, plus `mark`, `database` = `added` / `updated` / `none`. Gives the save (PS5 or PS4) to the user in whose folder it lies and adds it to the console's list; an image in the inbox needs both arguments, and a PS4 image its `<name>.bin` beside it. All or nothing: on any error the save is as it was (`put_back_failed` names the copy when that was impossible). Errors: `wrong_user`, `name_mismatch`, `running`, `block_failed`. |
| `SAVE_OWNER forget <image>` | `rows` |
| `SAVE_PUT <inbox image> <save image> <bytes> [<inbox key> <save key> <bytes>]` | Puts an uploaded save image into a user's folder in one step. A PS4 image comes with its `.bin` key and both are replaced together. Refused: `cut_upload` (the upload is shorter than `bytes`), `not_a_save`, `key_missing`, `running`, `save_open`. |
| `JUNK` | `JUNK`: `kind` = `pkg` / `system` / `temp` / `download` / `patch` / `unsaved` (save edits that could not be written back), `path`, `size`, `mtime`, `count`, `title`, `name` |
| `JUNK_DELETE <kind> <path>` | `files`, `bytes`, `failed`. The path is checked again by the same rules. |
| `LIST <folder>` | `ENTRY`: `name`, `type` = `dir` / `file` / `link` / `other`, `size`, `mtime`, `mode` (decimal 0..07777), and for links `target`, `link_dir` (0/1). Uses `lstat`; streamed so 20,000+ entries work with constant memory. |
| `STAT <path>` | `path`, `name`, `type`, `size`, `mtime`, `mode`, `dev`, and for links `target`, `link_dir`. Error `missing` when absent. |
| `MKDIR <path> [parents]` | Creates a folder (`parents` creates missing ancestors and succeeds if the folder already exists). |
| `RENAME <from> <to>` | Same drive only (`cross_device` across mounts). Never overwrites (`exists`), except case-only rename of the same inode on exFAT. |
| `CHMOD <path> <octal>` | Changes Unix permissions (0000..7777). Skips symlinks; exFAT unsupported errors are ignored. |
| `FS_STAT <path>` | `total`, `free`, `dev`, `fs`, `exfat` (0/1) for the filesystem holding `<path>` (or its nearest existing ancestor). |
| `EXISTING <folder> <count>` | Client sends `<count>` lines of percent-encoded names after the command line; replies `NAME` lines (`name`) for entries that exist in `<folder>`. |
| `JOB_NEW <kind> [args...]` | Allocates a staged background job (`copy <dest> <skip\|replace\|keep>`, `move <dest> <skip\|replace\|keep>`, `delete`, `chmod <octal> <0\|1>`). Reply: `id`. |
| `JOB_ADD <id> <path>...` | Appends 1..6 paths to a staged job. Reply: `count`. |
| `JOB_PATHS <id> <count>` | Streaming path feed: client sends `<count>` percent-encoded path lines after the command line (supports 2,000+ items in one connection). Reply: `count`. |
| `JOB_GO <id>` | Starts a staged job in its own 512 KiB worker thread (at most 4 active jobs at once; `too_many_jobs` otherwise). |
| `JOB_START <kind> ...` | One-shot start for `find <root\|*> <pattern>`, `hash <path>`, `delete <path>...`, `chmod <path> <octal> <0\|1>`, `copy\|move <src> <dest> <skip\|replace\|keep>`. Reply: `id`. |
| `JOB_STATUS <id> [fail_offset]` | `id`, `kind`, `state` = `staged` / `scanning` / `running` / `done` / `cancelled` / `failed`, `bytes`, `total_bytes`, `files`, `total_files`, `skipped`, `failed`, `failed_stored`, `current`, optional `error`/`detail`, `need`/`free`/`missing` (`no_space`), `crc32`/`sha256` (`hash`), `results`/`truncated` (`find`), plus up to 200 `FAIL` lines (`path`, `error`, `detail`). |
| `JOB_CANCEL <id>` | Signals cancellation (`state`). Cancelled copies unlink their temporary file immediately. |
| `JOB_RESULTS <id> <offset> [limit]` | Paged results for a `find` job (usable while still running): `state`, `total`, `next`, `more`, `truncated`, plus `ENTRY` lines (with `path`). |
| `JOB_DROP <id>` | Cancels (if running) and releases a job slot early. |
| `PUT <path> <size> <mtime> <octal> <replace\|skip\|keep>` | Raw control-port upload with 4 MiB `SO_RCVBUF`, dual-thread 8×1 MiB ring buffer, and 32 MiB `fsync`. Partial file `.name.psvh-part.<size>.<mtime>` resumes when `(size, mtime)` matches. Reply line 1: `OK\toffset=<n>\tpath=<resolved>` (or `OK\tskipped=1`); client then sends `size - offset` raw bytes; helper replies `OK\tbytes=<size>\tpath=<resolved>` after atomic rename. |
| `PUT_CLEAN <path> <size> <mtime>` | Removes a partial upload file on explicit cancellation. |
| `PUT_BATCH <dest_dir> <replace\|skip\|keep>` | Pipelined multi-file upload in one connection. After `OK\n`, client streams `D\t<rel>\t<octal>\n`, `F\t<rel>\t<size>\t<mtime>\t<octal>\n` + `<size>` raw bytes, ending with `END\n`. Helper replies `OK\tfiles=…\tbytes=…\tskipped=…\tfailed=…` plus `FAIL` lines. |
| `GET <path> [offset] [max_bytes]` | Raw control-port download with 4 MiB `SO_SNDBUF` and dual-thread 8×1 MiB ring buffer. Reply line 1: `OK\tsize=<n>\tmtime=<t>\tsend=<n>`, followed immediately by `<send>` raw bytes. |
| `GET_BATCH <count>` | Pipelined multi-file download in one connection. Client sends `<count>` percent-encoded path lines; after `OK\n`, helper streams `F\t<path>\t<size>\t<mtime>\n` + `<size>` raw bytes or `E\t<path>\t<error>\t<detail>\n` per file, ending with `END\n`. |
| `POWER restart\|rest\|off`, `FAN <45-80\|default>`, `TOAST <text>` | |
| `CHEATS <lang>` and the `CHEAT_…` commands | See [Cheats](#cheats) |
| `STOP [force]` | The helper exits, after work in progress has finished. Refused while a package is being handed over, a save is open or a game is being dumped, unless forced. Port 9145 closes at once; the FTP port closes when the process has really ended. |

Files go through the helper's FTP server on **9146** (ftpsrv, no password). Uploads that belong to a command go to `/data/psviethoa/helper/inbox/` first.

Only one Sony call runs at a time. While a large package is being handed over (it can take minutes), commands that need Sony's libraries answer `ERR error=busy`.

## Cheats

Every command takes the app's language first (`vi` or `en`): the notices on the TV use it. `ERR` codes start with `cheat_`; `detail` then holds the values for the app's sentence, separated by `|`. A cheat is named by its 16 hex digit id, made from its file name and its own name, so adding or removing files never moves a switch to another cheat.

| Command | Reply |
|---|---|
| `CHEATS <lang>` | `running` (title), `other` and `other_active` (another cheat tool, below), `code` (firmware 14 and later: 1 = cheats may change program code), `partial`, `wakes` (how often the watcher woke up; it stands still while nothing is on). Rows `TITLE`: `title`, `name`, `version` (installed), `installed`, `running`, `files`, `cheats`, `on`, `auto`, `paused`, `fits`, `versions` (separated by `\|`) |
| `CHEAT_LIST <lang> <title>` | The fields of `TITLE` and `other`. Rows `FILE`: `file`, `format`, `made_for`, `fits`, `ours`, `cheats`, `author`, `problem`. Rows `CHEAT`: `cheat` (id), `name`, `hint`, `kind` = `toggle` / `button`, `file`, `made_for`, `fits`, `on`, `auto`, `state` = `off` / `waiting` / `applied` / `failed` / `changed`, `reason`, `detail`, `after_ms`, `late` |
| `CHEAT_SET <lang> <title> <id> on\|off` | One `CHEAT` row. Acts on the running game, for this run only. A button is pressed. |
| `CHEAT_AUTO <lang> <title> <id> on\|off` | One `CHEAT` row. The cheat comes on each time the game starts. |
| `CHEAT_OFF <lang>` | `off`: how many cheats were taken out of the running game |
| `CHEAT_RESUME <lang> <title>` | Lifts the pause of the crash guard |
| `CHEAT_OPTION <lang> code on\|off` | Firmware 14 and later only |
| `CHEAT_IMPORT <lang> <inbox file> <original name> [title]` | `title`, `name`, `file`, `cheats`, `made_for`, `fits`, `version`, `replaced`. The file is read first; an inbox copy is always removed. A read-only source on `/mnt/usb*`, `/mnt/ext*` or `/data` is copied and left untouched. |
| `CHEAT_DELETE <lang> <file>` | Only files in `/data/psviethoa/helper/cheats` |

`fits`: 1 = made for the installed version, 0 = for another version (refused), -1 = unknown (the original bytes in the file decide; a file with `_version_lock` and an XML patch are refused).

**Files.** `.json`, `.shn`, `.mc4` and `.xml` (PS-Game-Patch), named `<title id>_<version>.<ext>`. Read from `/data/psviethoa/helper/cheats`, `/data/etaHEN/cheats`, `/data/GoldHEN/cheats` and `/data/ps5upload/cheats` (the folder itself and its `json`, `shn`, `mc4`, `xml` folders), and XML patches from `/data/GoldHEN/patches/xml`, `/data/cheatrunner/patches/xml_prospero`, `/data/cheatrunner/patches/xml` and `/data/elf-arsenal/patches/xml`. A name found twice counts once, in this order. Other tools' folders are never changed.

**Writing.** Only to the process that runs the title the file is for, checked again before every write, and only inside the game's own modules or memory that belongs to no module. All places of a cheat must hold the original bytes (or the cheat's); then all are written and read back, or none. Switching off puts the original bytes back; code that another active cheat also uses stays.

**While the game runs.** A cheat waits until the game has loaded the code it changes. Applied cheats are read again about every 6 seconds and put right when the game reloaded its code; after 5 times in 2 minutes the helper stops (`keeps_undoing`). With nothing on and nothing set to come on by itself, the watcher sleeps without a timer.

**Crash guard.** A game that closes within 30 seconds of its cheats coming on by themselves, twice in a row, is `paused`; so is a game whose cheats were being applied when the console or the helper died. Nothing comes on by itself for it until `CHEAT_RESUME`.

**Other tools.** `other` is `ps5upload`, `cheatrunner`, `elf-arsenal` or `etahen` when one runs. `other_active` = 1 when ps5upload's engine is on and has cheats on for this title: `CHEAT_SET … on` then answers `cheat_other_engine`.

## Game folders

A game folder needs three things: `sce_sys` staged in `/user/app/<id>` and `/user/appmeta/<id>`, the folder connected (nullfs) to `/system_ex/app/<id>`, and a tile registered by Sony's installer. The connection is lost when the console restarts; the tile stays.

- Before anything is changed, the helper writes a record to `/data/psviethoa/helper/games/<id>`. After a crash or a power cut the next start reads it and undoes what was half done. Titles without a record are never touched.
- On start, and once a minute, the helper connects its own titles again. It leaves them alone while ShadowMount+, Kraken Mount or HyperHEN runs, when the title is now installed from a package, and when the previous attempt never finished (`/data/psviethoa/helper/games_restoring` exists): then only `GAME_CONNECT` tries again.
- `.exfat` images are attached read-only through `/dev/lvdctl` at `/mnt/psviethoa/<id>`, from internal storage or an extended drive only.

## Dumping a game

Copies an installed game out of its package into a folder, for the owner of the game: to keep it, to run it from another drive, or to pack it again. The copying is ps5upload's (`third_party/ps5upload-dump`), `src/dump.c` connects it to this protocol. One dump at a time.

- The console opens a package at `/mnt/sandbox/pfsmnt` only while its game runs, so the game stays open until the dump is done. `game_closed` when it did not.
- A PS5 game goes to `<folder>/<title id>-app` with its update merged in, a PS4 game to `<folder>/<title id>`, each add-on to `<folder>/<its content id>-ac`. What the game names but this console does not have (other languages, the PS5 Pro files) is listed in `<title id>-app-missing.txt` beside it.
- `dump-incomplete.txt` lies in the folder from before the first byte until everything is on the drive. A dump that was cut off (stopped, power cut, game closed) goes on with the same options: a journal in the folder says which files arrived whole. A finished dump is never touched (`exists`).
- Executables from the PlayStation Store are encrypted. The kernel decrypts them when it loads them, and is asked to do the same here: for one `mmap` its pager table points ordinary files at the pager for executables. That is done only for files that really are encrypted, under a lock, with the table checked before and after, and only on the firmware versions listed in `app_dump_self.c` (1.00 to 13.60). From 14.00 on reading a code page crashes the console, so nothing is decrypted there. Games installed from fake-signed packages are not encrypted; their dump is complete on every firmware.
- With `fself` the folder holds fake-signed executables and `decrypted/` the plain ELF files; the packing tools leave `decrypted/` out.
- Errors while it runs: `no_space` (`detail`: bytes needed and bytes free), `exists`, `not_running`, `game_closed`, `io`, and the codes of `LAUNCH`.

**To the computer** (`lite`, PS5 games only): the helper makes only what the computer cannot read itself, in `/data/psviethoa/helper/dump-stage/<title id>-app`: the metadata from the package, trophies, and the decrypted executables. The computer copies that folder and then `/mnt/sandbox/pfsmnt/<title id>-app0` with `GET_BATCH` and `GET` while the game still runs, without the files named in `dump-missing.txt`, and never over a file that came from the stage. `DUMP_DROP` at the end.

## HTTP page (9144)

The page listens on port 9144 of every address, so a phone in the same network can open it. `PAGE lan off` rebinds it to `127.0.0.1` only. `GET /` and `GET /text/<code>.json` return gzip content from the built page, `GET /icon/<title id>` returns a saved title icon, and `GET /mark.png` returns the tile mark. POST requests require `X-PSVH: 1`, a matching Host and, when present, a matching `Origin`; `/api` carries one normal command body and `/inbox/<name>` stores at most 4 MiB in the inbox. The page has no CORS headers.

**Uploads** (`POST /upload?op=…`): a file of any size goes up in pieces that are written straight to disk, one request per piece, at most 64 MiB each. Every request names the whole file: `path` (target), `size`, `mtime` (seconds), `id` (the sender, up to 39 characters), all percent-encoded. The reply is one line as on 9145.

| `op` | More | Reply |
| --- | --- | --- |
| `where` | | `got` (bytes already on disk, the next piece starts there), `exists` (a file with this name is there). Checks everything that can be refused before a byte is sent |
| `put` | `at`, `how` = `keep` (default) / `replace`, body = the piece | `got`; with the last byte also `done=1` and `path`. With `keep` a taken name gets a number, a file is never overwritten unasked |
| `drop` | | Deletes what has arrived so far |

- The unfinished file lies beside the target as `.<name>.psvh-part.<size>.<mtime>` (the same as `PUT` on 9145), so only the same source continues it. It is synced every 32 MiB, then dated and renamed. After a restart of the helper the last 64 MiB are asked for again, because a power cut may have lost them.
- A piece whose connection breaks keeps what arrived. A newer request of the same `id` ends an older one that hangs. Another `id` gets `upload_busy` until 30 seconds after the last byte.
- Only below `/data`, `/user/data`, `/mnt/usb<n>` and `/mnt/ext<n>`, also after following links, and never in the helper's own folder. Errors: `bad_path`, `bad_request`, `protected`, `missing` (folder), `is_dir`, `no_space` (`need`, `free`, `missing`), `fat32_limit` (4 GiB or more on FAT32), `wrong_offset` (`got`), `upload_busy`.

**Downloads**: `POST /ticket?path=<file>` gives `ticket` and `size`; `GET /file/<ticket>/<any name>` then sends the file as an attachment, with `Range`. A browser downloads with GET, which cannot carry `X-PSVH`, so the ticket (128 random bits, 30 minutes after its last use) stands for the checked request.

| `PAGE` | `port`, `lan`, `address` (empty with `lan=0`), `ip` (of the console, also with `lan=0`), `tile`, `tile_state`, `tile_error` |
| `PAGE tile on\|off` / `PAGE lan on\|off` | Saves the setting and schedules the tile or listener change. Ask `PAGE` again for the result. |
| `PKG_INFO <path>` | Bounded package-header read: `kind`, `platform`, `title`, `label`, `content_id`, `name`, `version`, `size`, `icon`; errors `missing` and `bad_package`. |
| `PAYLOAD_RUN <path>` | Sends a local `.elf` or `.bin` to the loader on 127.0.0.1:9021; reply `bytes`; errors `missing`, `not_elf`, `too_big`, `no_loader`, `loader_refused`. |
| `PAGE_LOG <text>` | Appends one line to `/data/psviethoa/helper/page.log`, retained below 64 KiB. |
