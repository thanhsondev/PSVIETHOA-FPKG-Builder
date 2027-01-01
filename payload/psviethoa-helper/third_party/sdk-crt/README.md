# sdk-crt

The startup code (`crt/`) of the [PS5 Payload SDK](https://github.com/ps5-payload-dev/sdk), commit `ca939c8` (2026-12-27), by John Törnblom and contributors; GPL-3.0-or-later (`LICENSE`).
It is newer than the last release (v0.50): it knows firmware 14.23, 14.40 and 14.42. The helper links it in place of the SDK's own `crt1.o`, so any SDK from v0.50 on builds the same helper.

Our changes, each marked `PSVIETHOA` in the code:

1. The helper also starts when the SDK's search for the direct map of the kernel finds nothing. The original stops every payload before `main()` then. Without the direct map only cheats that need it are refused.
2. The search for the IOMMU runs on first use, not at every start. Nothing in the helper uses it.

To update: copy `crt/*.{c,h,S}` of the new SDK here, make the three marked changes again, write the commit above and raise `<HelperVersion>`.
