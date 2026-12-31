# The page on the PS5

One HTML file that the helper serves on port 9144: cheats, games, packages on the drives, files, saves, clean-up, payloads and settings, used from the sofa with the controller. Nothing in it builds packages.

| Path | |
| --- | --- |
| `index.html`, `page.css`, `js/*.js` | The sources. `core.js` talks to the helper (`Net` is the only place that touches the network), `nav.js` moves the selection and handles Back, `ui.js` has the shared pieces, one file per place |
| `text/en.json`, `text/vi.json` | The original texts; other languages are files beside them with the same keys |
| `img/` | Console photos as JPEG plus mask (the console's browser has no WebP), icons, the digits of Inter Light (OFL) |
| `build.py` | Puts everything into `build/page/index.html` and `build/page/text/`; runs `lint.py` first. `--demo` also writes `build/page/demo.html`, the same page with sample data (`demo/`) and no network |
| `lint.py` | Refuses what WebKit of about Safari 13 does not know, HTML made from strings, and missing texts |
| `dev.py` | Serves the page for a helper built with `make host`, without the C server |
| `js/upload.js` | Files from a phone or computer to the PS5: a queue, 32 MiB pieces taken from the phone's storage, continues after a lost network. Hidden on the PS5 itself |
| `tests/` | `run.sh` runs them: `flow.mjs` does every main job by pointer, by arrow keys, and the way the PS5 does it (`ps5`: arrow keys, cross as a mouse click wherever the hand pointer was left, circle as the browser's Back), through `dev.py` or against the C server; `faults.mjs` makes things go wrong on purpose (helper killed, drive pulled out, late answers, two pages at once). `soak.mjs` is an hour of use on a fast clock and watches memory, `frames.mjs` frame times, `fit.mjs` whether every text fits in all nine languages, `unit.mjs` the small functions. `files.sh` runs `files.mjs` (the table of files and L1 / R1, driven exactly as the PS5 does it: arrow keys, then a mouse press where the pointer was left) and `phone.mjs` (real touches, uploads and downloads compared byte by byte). `tree.py` makes the sample consoles. All but `unit.mjs` need Playwright |

What to keep in mind:

- The console's browser moves a pointer with the left stick, cross clicks, circle is Back and never arrives as a key. What is pointed at is selected (class `.at`), so nothing depends on the browser's own focus, and a text field gets the real focus only on cross.
- The arrow buttons arrive as arrow keys, but **cross is a mouse press at the place where the pointer was left**, usually on another row. `nav.js` gives it to the lit item until the pointer has moved more than 24 px. A test that presses Enter proves nothing about the console.
- Nobody knows yet how L1 and R1 arrive, so `Bumper` in `nav.js` takes key codes 116 / 117, Page Up / Page Down and the Gamepad API, on the PS5 only. Unknown keys are written once to `/data/psviethoa/helper/page.log`.
- A place may steer the arrows itself (`arrow`), say which part of the screen is free (`edges`) and where to stand after L1 / R1 (`start`); the files page does all three.
- Only `transform` and `opacity` may move. No blur filters: blurred covers are drawn once into a 20 × 20 canvas and enlarged.
- The page may stay open for days, on a television and a phone at once. One listener serves all long lists (`Lists`), answers that arrive late are dropped (`newest`), a job remembers which helper took it (`pid`, because job numbers start again), and nothing is asked while the page is hidden.
- One request holds at most 64 KiB and the helper serves eight connections: long selections go in parts (`parts`), a 503 means wait and ask again.
- Everything from the console goes into the page as text, never as HTML.
