# PSVIETHOA STUDIO (Rust)

Bản viết lại bằng Rust của PSVIETHOA STUDIO, chạy trên Windows x64.

- **PS5:** tạo gói FPKG từ thư mục game, ảnh `.exfat` / `.ffpfsc` / `.ffpkg` hoặc dự án `.gp5`; giải nén, xem và kiểm tra gói; hàng chờ nhiều game.
- **PS4:** đóng base, update, DLC, gộp base với update; xả và kiểm tra gói.
- **ZSTD:** đóng và giải game PS5 kiểu AMPR.
- **Kết nối PS5:** FTP hai khung, cài gói qua mạng, xem gói đã cài, đổi chủ save.

## Dựng

Cần Rust bản ổn định và Visual Studio Build Tools (C++ và Windows SDK).

```powershell
cd rust
cargo build --release -p studio-app -p studio-cli
```

Kết quả: `target\release\studio-app.exe` (giao diện) và `target\release\studio-cli.exe` (dòng lệnh).

## Bộ công cụ ngoài

Lúc dựng, `dist\tools` được nén và nhúng thẳng vào exe, nên bản phát hành chỉ có một tệp. Lần đầu cần tới, chương trình bung ra `%LOCALAPPDATA%\PSVIETHOA\Studio3\tools-<mã>` (tên user có dấu thì dùng `%ProgramData%\PSVIETHOA`); mỗi lần chạy đều đối chiếu nội dung và tự ghi lại tệp thiếu hay hỏng. Muốn dùng bộ khác thì đặt biến môi trường:

| Dùng cho | Thư mục | Biến môi trường |
|---|---|---|
| Tạo gói PS5 (Publishing Tools của Sony, kèm DLL Visual C++ x64) | `dist\tools\sony-sdk` | `PSVIETHOA_SONY_SDK` |
| Đóng gói PS4 bằng tool gốc của Sony, chỉ khi bật `--sony`; mặc định lõi tự viết không cần gì thêm (tool gốc cần .NET Framework và Visual C++ 2008 x86 có trong Windows) | `dist\tools\ps4` | `PSVIETHOA_PS4_ENGINE` |
| Đổi chủ save trên PS5 | `dist\tools\garlic-savemgr.elf` | `PSVIETHOA_GARLIC_ELF` |

Dựng mà không có `dist\tools` thì exe tìm thư mục `tools` nằm cạnh nó.

Bộ công cụ của Sony thuộc về Sony Interactive Entertainment và không nằm trong giấy phép GPL của dự án, như ghi ở [NOTICE.md](../NOTICE.md).

## Kiểm tra

```powershell
cargo test --workspace
cargo clippy --workspace --all-targets -- -D warnings
```

Bài thử cần PS5 thật hoặc game thật được đánh dấu `ignored`.

## Cấu trúc

- `crates/studio-core`: lõi, không dính giao diện.
- `crates/studio-tools`: bộ công cụ ngoài nhúng trong exe.
- `crates/studio-app`: giao diện (egui).
- `crates/studio-cli`: dòng lệnh.

Trong `crates/studio-core/assets` có tệp của dự án khác, giữ giấy phép gốc: `ampr-emu-ng`, `ampr_emu` và `ps5upload` (GPL-3.0). Lõi đóng gói PS4 trong `crates/studio-core/src/ps4/native` chép từ PSVIETHOA-FPKG-Builder 4.2.0 (GPL-3.0), có phần của zlib, libsquish (MIT) và LibOrbisPkg (LGPL-3.0); ghi chú ở đầu từng tệp.

NGÔ PHI PHƯƠNG x PSVIETHOA.COM
