# Browser handoff verification

## Live checks

Tested on macOS arm64 with Chrome for Testing 148.0.7778.96 and Firefox 150.0.2 (Playwright builds 1223 and 1522). Both browsers used disposable profiles, temporary downloads and the extension from `BrowserExtension.Extract()`. Chrome loaded the directory. Firefox loaded a temporary XPI made from the extracted Firefox directory.

The .NET harness hosted the actual `BrowserBridge`, approved the scratch browser's pairing request and called `PkgProbe.ReadLinkAsync(CaughtLink)` in the event handler. The harness did not invoke the installer. A local HTTP site served the project's 2 MiB synthetic PS5 `TestPackage`, a cookie-protected copy, an unsigned macOS installer built with `pkgbuild`, a copy named only by Content-Disposition and a ZIP. Both archives contained random test bytes. The site supported byte ranges. The runs used ports 19700–19703 for the receiver and 19730, 19731 and 19733 for the test drivers and site.

Each cell describes the **browser / app** outcome. “Saved” means a byte-for-byte comparison against the served file passed. “Removed” means no completed file or partial file remained, and Chrome's download record was gone. “Added” means one verified PS5 package reached the receiver event. “None” means no event.

### Chrome for Testing

| File | Paired | Unpaired | Receiver closed | Receiver stopped on first Range |
| --- | --- | --- | --- | --- |
| `game.pkg` | Removed / added | Saved / none | Saved / none | Saved / none |
| `private.fpkg` | Removed / added | Saved / none | Saved / none | Saved / none |
| `mac.pkg` | Saved / none | Saved / none | Saved / none | Saved / none |
| `/disposition` → `suggested.pkg` | Removed / added | Saved / none | Saved / none | Saved / none |
| `normal.zip` | Saved / none | Saved / none | Saved / none | Saved / none |

- The private route required an HttpOnly fixture cookie. With optional access enabled, the site saw the expected cookie, referrer and browser user agent on the probe requests. Without the permission the browser kept the file.
- Each accepted package needed five Range requests. The macOS installer was rejected after one. The ZIP never paused or issued a probe. Without a pairing, no file paused.
- A six-second delay on the first Range response left `game.pkg` intact. Disabling automatic catching globally or for the site also preserved it without a pause.
- Closing the listener and exiting the host process were tested separately. All five files were saved intact in both cases.
- Chrome's normal download behavior was enabled during automation to preserve suggested filenames. The popup page scanned the local test tab, paired, enabled optional access and sent a package. The English and Vietnamese layouts were checked in a scratch profile.

### Firefox

| File | Paired, no optional site access | Pairing revoked | Receiver closed | Receiver stopped on first Range |
| --- | --- | --- | --- | --- |
| `game.pkg` | Removed / added | Saved / none | Saved / none | Saved / none |
| `private.fpkg` | Saved / none | Saved / none | Saved / none | Saved / none |
| `mac.pkg` | Saved / none | Saved / none | Saved / none | Saved / none |
| `/disposition` → `suggested.pkg` | Removed / added | Saved / none | Saved / none | Saved / none |
| `normal.zip` | Saved / none | Saved / none | Saved / none | Saved / none |

Firefox can turn a pause into a cancellation before it has resumable data. The extension leaves such downloads running until acceptance. In both tables the mid-probe stop applies only to requests that reach a probe. Firefox's private route rejected the unauthenticated request and neither browser probed the ZIP.

## Automated checks

Run the receiver, resolver and localization tests from the repository root with a scratch settings directory.

```sh
dotnet test tests/PsViethoa.FpkgBuilder.Tests --filter 'FullyQualifiedName~Tests.Browser.|FullyQualifiedName~PkgResolverTests|FullyQualifiedName~CrossPlatformTests.Localization'
```

All 50 tests in that selection passed. A wider run passed 70 tests including existing package-link probes, using a scratch copy of their server fixture with its port range moved to 19780–19799. The tests cover Host, Origin, authentication, replay, consent and revocation, concurrent browsers, timeouts, size limits, malformed requests, shutdown, private pairing files, deep-link queuing, same-user pipe forwarding, extension extraction, download verification and header scoping during subsequent reads.

## Scope

The live check exercised Core through a scratch host. The app snapshot has unrelated missing save types in `SaveViewModel` and `TransferSaveWindow`. The changed `Program.cs` compiled separately against Avalonia 11.3.22 and Core. The macOS plist, Linux desktop entry and NSIS script were checked with scratch files. OS-level protocol dispatch, the final Install UI, the other Chromium variants and Firefox with optional cookie access were not exercised. No console was involved.
