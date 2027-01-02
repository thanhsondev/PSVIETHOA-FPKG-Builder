# Runtime AMPR đi kèm Studio 2.1.0 (trang zstd PS5)

Hai file runtime được nhúng nguyên byte vào PkgStudio.Core.dll. Chúng chỉ được ghi vào thư mục game PS5 ở đường dẫn
`fakelib/libSceAmpr.sprx` và chạy trên PS5, không chạy trên PC.

| File | Bản | Byte | SHA-256 | Nguồn |
|---|---|---:|---|---|
| `ampr-emu-ng-0.5.3/libSceAmpr.sprx` | ampr-emu-ng v0.5.3 (release, 2026-12-10) | 708144 | `742f22b7c9993d7ab2462c45aeccb12a8b511ed29d169793cf6b0414e31cd428` | github.com/quer3q/ampr-emu-ng, release v0.5.3 (khớp `SHA256SUMS` của release và digest GitHub; bản ps5-dump-forge 0.6.4 dùng) |
| `ampr_emu-0.4.2.1/libSceAmpr.sprx` | ampr_emu 0.4.2.1 (upstream release, test-pack build) | 423350 | `69e6c4d5e4f5fb83c9e01815db5861c4c75734acbf4595cafa50d4c218116d1a` | github.com/drakmor/ampr_emu; bản copy trong ps5-dump-forge `vendor/ampr_emu/` |

- ampr-emu-ng đọc gói zstd (`ampr_zstd.index` + `ampr_zstd-NNN.pak`) và gói LZ4 (AMPRPAK4): được cài khi **Đóng zstd**.
- ampr_emu 0.4.2.1 gốc thay lại runtime khi **Giải zstd**, như ps5-dump-forge làm.
- Giấy phép: cả hai là GPL-3.0-or-later (`GPL-3.0.txt`). Mã nguồn tương ứng: tag `v0.5.3` của quer3q/ampr-emu-ng
  (commit 1a5ea0feb5cf2c26e6bf62e8b9aa76757a01855e; `ampr-emu-ng-0.5.3/LICENSE` chép từ tag trước, cùng GPL-3.0) và bản 0.4.2.1 của drakmor/ampr_emu; ps5-dump-forge giữ sẵn
  `ampr-emu-ng-0.3.2-src.tar.gz` và `ampr_emu-0.4.2.1-src.tar.gz` trong `vendor/`.
- Định dạng gói zstd được viết lại bằng C# trong `PkgStudio.Core/Ps5/AmprZstd.cs` theo `docs/zstd.md` của ps5-dump-forge
  (GPL-3.0-or-later).

## Đổi runtime 0.5.1 → 0.5.3 (2026-12-16)

- v0.5.2: Marvel's Wolverine (cài không pack) lỗi User Preferences / không lưu được save — runtime giữ tối đa 12 file mở thay 45,
  gặp "too many open files" thì đóng file không dùng rồi mở lại.
- v0.5.3: Demon Slayer Hinokami và Scarlet Nexus văng mỗi lần mở thứ hai khi chạy dạng thư mục — runtime giữ các file trong
  `ampr_emu.index` ở chế độ chỉ đọc như bản retail. Định dạng gói không đổi.
- Theo ps5-dump-forge 0.6.4 (issue #103): file `.bin` ở gốc game có magic ELF/SELF (vd `tllr-boot.bin` của Uncharted) luôn để rời khi đóng ZSTD
  (`AmprZstd.IsRootLauncher`). `ampr-emu-ng-0.5.1/` giữ lại để đối chiếu; 0.5.1 và 0.5.2 vẫn được nhận (`OlderNgNames`).

## Đổi runtime 0.5.0 → 0.5.1 (2026-11-28)

- v0.5.1: đợt đọc sau bắt đầu khi đợt trước chưa xong (8 luồng đọc đĩa thay 6); sửa chế độ pkg: save Marvel's Wolverine (cả M.2),
  Hades treo khi thoát, DIRT 5 crash, MARVEL Cosmic Invasion / Scott Pilgrim EX không vào game. Định dạng gói không đổi.
- ps5-dump-forge 0.6.0 (2026-11-26) dùng đúng bản này. `ampr-emu-ng-0.5.0/` và `-0.4.1/` giữ lại để đối chiếu; cả hai vẫn được nhận (`OlderNgNames`).

## Đổi runtime 0.4.1 → 0.5.0 (2026-11-23)

- v0.5.0: đọc nhanh hơn tới 20%, module 150,89 MiB thay vì 184,44 MiB, nạp index nhanh hơn 30-40%; sửa FF XVI,
  Marvel's Avengers, Demon Slayer Hinokami, GTA V, save ở game backport FW 4.xx.
- Định dạng trên đĩa không đổi: magic `AMPRIDX3` / `AMPRZPK1` / `AMPRPAK4`, khoá đường dẫn (`index_key.rs`) cho ra
  khoá như cũ; hash mới `view_hash` chỉ dùng trong RAM. `docs/zstd-format.md` chỉ đổi phần cache/mmap.
- Khác hành vi: 0.5.0 **không phục vụ `mmap` file trong gói nữa** (0.4.1 giải ra cache đĩa `/data/ampr_cache`);
  upstream đo chưa game nào mmap file trong gói. Thư mục `/data/ampr_cache` bản cũ để lại được tự xoá khi khởi động.
- ps5-dump-forge v0.5.7 (2026-11-22) vẫn ghim ampr-emu-ng 0.4.1; `docs/zstd.md` giống hệt từ v0.5.3 tới v0.5.7.
- `ampr-emu-ng-0.4.1/` giữ lại để đối chiếu; Studio vẫn nhận 0.4.1 là runtime đọc gói zstd (bảng `OlderNgNames`).
