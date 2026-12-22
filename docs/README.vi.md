<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="logo-dark.png" />
  <img src="logo-light.png" alt="PSVIETHOA" width="200" />
</picture>

# PSVIETHOA FPKG Builder

Tạo gói FPKG cho PS5 và PKG cho PS4, chép tệp sang máy qua FTP và resign save,<br />trong một ứng dụng cho macOS, Windows và Linux

[Tải về](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/latest) · [Bắt đầu nhanh](#bắt-đầu-nhanh) · [Dòng lệnh](#dòng-lệnh) · [Nhật ký thay đổi](../CHANGELOG.md) · [English](../README.md)

[![Bản mới nhất](https://img.shields.io/github/v/release/thanhsondev/PSVIETHOA-FPKG-Builder?label=release&color=334155)](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/latest)

</div>

> [!IMPORTANT]
> **Các báo cáo mã độc về bản macOS là báo nhầm.** Mọi tệp bị gắn cờ bên trong gói đều là tệp nguyên bản của [Wine](https://www.winehq.org), phần mềm mã nguồn mở dùng để chạy công cụ đóng gói Windows trên máy Mac. Từ bản 3.4.0, các tệp Wine mà ứng dụng không cần đã được bỏ và chữ ký của ứng dụng còn nguyên vẹn. [Xem nhóm đã kiểm tra những gì và cách tự kiểm tra](#cảnh-báo-virus-trên-macos).

<p align="center">
  <img src="screenshots/vi-build.png" alt="Trang Tạo gói sau khi gói PS5 đã tạo và kiểm tra xong" width="100%" />
</p>

## Ứng dụng làm được gì

| Nhóm | Trang | Chi tiết |
|---|---|---|
| **PS5 FPKG** | Tạo gói, Tạo gói Update, Giải nén gói, Hàng chờ | Tạo FPKG debug từ thư mục ứng dụng, ảnh `.exfat`, `.ffpfsc`, `.ffpfs`, `.ffpkg` hoặc dự án `.gp5`. Mặc định dùng Publishing Tools 2.79 của Sony, hoặc LibProsperoPkg của Drakmor. Gói nào cũng được kiểm tra trước khi báo hoàn tất. |
| **PS4 PKG** | Xả PKG, Đóng Base, Đóng Update, Đóng DLC, Gộp Base + Update | Tạo fake PKG bằng orbis-pub-cmd 3.87 và LibOrbisPkg. Xem trước icon, tên, Content ID, phiên bản và sửa được `param.sfo`. |
| **ZSTD (beta)** | Đóng, Giải, Vá | Nén thư mục game PS5 còn khoảng một nửa với runtime ampr-emu-ng, giải ra đúng từng byte, vá Việt hoá vào game đã đóng. |
| **Kết nối PS5** | FPKG trên PS5, FTP PS5 | Liệt kê FPKG đã cài trên máy và lấy từng tệp trong đó. Trình quản lý tệp FTP hai khung, truyền song song và tiếp tục khi bị ngắt. |
| **Save** | Resign Save | Chuyển save PS4 và PS5 sang Account ID của bạn. Save đã giải mã được resign trên máy tính, save mã hoá đi qua garlic-savemgr trên PS5. |

Gói PS5 là FPKG debug, gói PS4 là fake PKG, chỉ cài được trên máy chạy homebrew tương ứng. Thư mục, ảnh đĩa và gói bạn chọn làm nguồn chỉ được đọc, không bao giờ bị sửa.

## Tải về và cài đặt

Bản nào cũng tự chứa, không cần cài .NET, và có kèm công cụ dòng lệnh `fpkg-cli`. Chỉ tải ở trang [Releases](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/latest).

| Nền tảng | Tệp | Trước khi mở lần đầu |
|---|---|---|
| macOS, Apple Silicon | `…-macOS-AppleSilicon.zip` | Mở ứng dụng một lần, rồi chọn **Cài đặt hệ thống → Quyền riêng tư & Bảo mật → Vẫn mở**. Cần Rosetta 2, ứng dụng sẽ đề nghị cài giúp. |
| macOS, Intel | `…-macOS-Intel.zip` | Mở ứng dụng một lần, rồi chọn **Cài đặt hệ thống → Quyền riêng tư & Bảo mật → Vẫn mở**. |
| Windows x64 | `…-Windows-x64-Setup.exe` hoặc `.zip` | Bộ cài kèm Dokan và runtime Visual C++. Bản zip tự cài phần còn thiếu ở lần dùng đầu. |
| Linux x64, arm64 | `…-Linux-x64.tar.gz`, `…-Linux-arm64.tar.gz` | Chạy `app/PsViethoa.FpkgBuilder.App`. Cần `libssl` và `libicu`, bản Linux có giao diện thường đã có sẵn. Gói SDK Sony và PS4 dùng Wine của distro, riêng PS4 cần phần 32-bit (`wine32` hoặc `wine:i386`). |

Ứng dụng mở lần đầu bằng tiếng Anh, đổi sang tiếng Việt bằng một lần bấm ở thanh bên.

## Cảnh báo virus trên macOS

Có người dùng phản ánh trên Reddit rằng bản macOS bị báo là mã độc. Nhóm đã kiểm tra đúng các tệp đăng ở trang Releases và không tìm thấy mã độc. Các cảnh báo đó là báo nhầm, do Wine gây ra.

### Tệp nào bị gắn cờ

| Gói, bản 3.3.0 | Có Wine | Số phần mềm gắn cờ trên VirusTotal |
|---|---|---|
| macOS, Apple Silicon | Có | [24/58](https://www.virustotal.com/gui/file/cfd5857d567a2d99d2d8def21be2b79de476ff3e5750a5bdf53cb4fec3165a6d) |
| macOS, Intel | Có | [23/58](https://www.virustotal.com/gui/file/dbf6009cdb40122cf640d86b88289fbab2fd183e83a128bcf890cec9d265175b) |
| Windows, zip | Không | [0/53](https://www.virustotal.com/gui/file/990a762cf46dea01c53056a41280b13c9d00fd84779c67f4b1c629c0c7f74e10) |
| Windows, bộ cài | Không | [1/65](https://www.virustotal.com/gui/file/15c861dd26c5de5123df21f82de26a27e4aa63ac893827f8471b50032e4a0106) |

VirusTotal liệt kê 193 tệp bên trong gói Apple Silicon, gắn cờ 62 tệp, và cả 62 đều thuộc Wine. Không có tệp nào của ứng dụng hay của bộ công cụ Sony.

### Đã kiểm tra gì ở bản 3.3.0

- Các tệp Wine trùng khớp từng byte với [bản Wine 11.17 do Gcenx phát hành](https://github.com/Gcenx/macOS_Wine_builds/releases/tag/11.17) (SHA-256 của tệp nén: `c2b3a827…da770c`).
- Các tệp .NET và thư viện khớp với gói do chính tác giả phát hành, chỉ khác ở bước biên dịch và ký thông thường. Riêng gói Apple Silicon dùng runtime .NET do Homebrew biên dịch. Từ bản 3.4.0 fix01 là runtime của Microsoft.
- Khi chạy, ứng dụng chỉ mở một kết nối, tới GitHub, để xem có bản mới không. Nó không chạy chương trình nào khác và không cài gì khởi động cùng máy.

### Đã sửa gì ở bản 3.4.0

- Ứng dụng chỉ kèm 149 trong 1.606 tệp Windows của Wine, đúng những tệp công cụ đóng gói cần. [Danh sách đầy đủ](../scripts/wine-keep.txt) nằm trong repo.
- Chữ ký của ứng dụng còn nguyên sau khi giải nén. Ở các bản trước, bước nén zip làm hỏng chữ ký nên macOS từ chối mở ứng dụng tải về.
- Ứng dụng không còn ghi tệp `libcrypto.dylib` ra máy Mac, và xoá tệp mà bản 3.3.0 đã ghi.
- Khi mở ứng dụng có một cửa sổ giải thích các điều trên, tới khi bạn bấm **Không hiển thị lại**.

### Những gì còn lại

Ứng dụng chưa được Apple công chứng nên macOS chặn ở lần mở đầu tiên. Một vài phần mềm diệt virus vẫn có thể gắn cờ phần Wine còn lại.

### Tự kiểm tra

GitHub ghi SHA-256 của từng tệp ở trang [Releases](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases). Hãy so với tệp bạn tải về, rồi kiểm tra chữ ký:

```bash
shasum -a 256 PSVIETHOA-FPKG-Builder-*-macOS-*.zip
codesign --verify --deep --strict "PSVIETHOA FPKG Builder.app"   # không in gì là chữ ký còn nguyên
```

Toàn bộ mã nguồn nằm trong repo này. Nếu thấy tệp nào không khớp, hãy [tạo issue](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/issues).

## Bắt đầu nhanh

**Tạo gói PS5.** Mở *Tạo gói*, chọn thư mục ứng dụng hoặc ảnh đĩa, xem lại Content ID và phiên bản, rồi bấm **Tạo gói** (Ctrl+B, trên Mac là ⌘B). Với bản cập nhật, dùng *Tạo gói Update* và chọn gói `.pkg` base đang cài trên máy.

**Tạo gói PS4.** Mở trang cần dùng, thả tệp `.pkg` hoặc thư mục game vào. *Đóng Update* và *Gộp Base + Update* cần thêm gói base. Muốn đổi tên hay phiên bản thì sửa ở tab *param.sfo* trước.

**Chép tệp sang PS5.** Bật máy chủ FTP trên PS5 (ftpsrv dùng cổng 2121), nhập địa chỉ IP ở trang *FTP PS5*, bấm **Kết nối** rồi kéo tệp sang.

**Resign save.** Nhập Account ID 16 ký tự, thả save vào rồi bấm **Resign tất cả**. Save mã hoá cần thêm địa chỉ IP của PS5 và User ID.

## Dòng lệnh

```bash
fpkg-cli info                       # những gì chạy được trên máy này: SDK, Wine, công cụ PS4, khoá

# PS5 FPKG
fpkg-cli build --source "/games/PPSA12345-app" --output "/out"
fpkg-cli build --source "/games/PPSA12345-update" --sdk-reference "/out/PPSA12345-base.pkg" --output "/out"
fpkg-cli pkg-extract "/out/UP9000-PPSA12345_00-XXXX-A0100-V0100.pkg" --output "/unpacked" --include "sce_sys/**"

# PS4 PKG
fpkg-cli ps4-info    "/games/CUSA12345.pkg"
fpkg-cli ps4-extract "/games/CUSA12345.pkg" --output "/unpacked"
fpkg-cli ps4-base    "/unpacked/CUSA12345-base" --output "/out"
fpkg-cli ps4-patch   "/unpacked/CUSA12345-update" --base "/games/CUSA12345.pkg" --output "/out" --version 01.51
fpkg-cli ps4-dlc     "/unpacked/CUSA12345-dlc" --output "/out"
fpkg-cli ps4-merge   "/games/CUSA12345-patch.pkg" --base "/games/CUSA12345.pkg" --output "/out"

# ZSTD (beta)
fpkg-cli zstd-pack   "/games/PPSA12345-app" --output "/games/PPSA12345-zstd"
fpkg-cli zstd-unpack "/games/PPSA12345-zstd" --output "/games/PPSA12345-app"
```

`fpkg-cli --help` liệt kê mọi tuỳ chọn. Mã thoát: `0` thành công, `1` sai tham số, `2` thất bại, `3` bị huỷ. Đặt `FPKG_LANG=vi` hoặc `FPKG_LANG=en` để chọn ngôn ngữ.

## Có gì mới

### 3.4.0 fix01

- **Bản Apple Silicon mở lại được.** Bản 3.4.0 văng ngay khi mở trên máy Mac không có thư viện `brotli` của Homebrew (#40). Nếu bạn đã tải `3.4.0-macOS-AppleSilicon.zip`, hãy thay bằng `3.4.0-fix01-macOS-AppleSilicon.zip` trong [bản phát hành 3.4.0](https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/tag/v3.4.0). Ứng dụng vẫn hiện phiên bản 3.4.0. Các bản tải khác không bị lỗi này và không thay đổi.
- **Gói PS4 trên Apple Silicon.** Xả hoặc gộp gói PS4 không còn dừng với lỗi `The underlying compression routine could not be loaded correctly`. Các bản cũ bị lỗi này trên máy Mac không có thư viện nói trên.

### 3.4

- **Cảnh báo virus trên macOS.** Đã bỏ các tệp Wine thừa và chữ ký của ứng dụng còn nguyên. Xem [Cảnh báo virus trên macOS](#cảnh-báo-virus-trên-macos).
- **Bản macOS nhẹ hơn.** Khoảng 220 MB thay vì 290 MB. Môi trường Wine trên đĩa giảm từ khoảng 330 MB xuống 80 MB.
- **Mặc định là tiếng Anh.** Máy đã cài sẵn vẫn giữ tiếng Việt nếu máy đặt tiếng Việt hoặc vùng Việt Nam.
- **Khoá `param.json` lạ.** Khoá mà Publishing Tools 2.79 từ chối, như `flexContent` của Call of Duty: Modern Warfare (`PPSA01649`), được bỏ khỏi gói rồi tạo tiếp. Nguồn giữ nguyên. Do Ngô Phi Phương làm.
- **Lưu gói PS4 ra ổ cứng ngoài trên Mac.** Gói PS4 đóng xong vẫn bị báo thất bại khi ổ không phải định dạng của Mac, vì macOS tự thêm các tệp ẩn `._` vào đó. Nay hoàn tất bình thường.
- **Gộp PS4 khi chữ hoa/thường khác nhau.** *Gộp Base + Update* không còn dừng với lỗi `invalid attribute value targ_path` khi base và update viết tên thư mục khác nhau (#32).
- **Tạo gói PS4 song song.** Trên macOS và Linux, ứng dụng và `fpkg-cli` tạo gói PS4 cùng lúc được mà không làm hỏng việc của nhau.

Thay đổi của mọi bản trước nằm trong [nhật ký thay đổi](../CHANGELOG.md).

## Đã thử với game thật

<!-- tested:begin -->
Bản 3.4.0 trên máy Mac Apple M5 Pro, gói được ghi ra SSD ngoài. Thời gian tạo FPKG PS5 gồm cả bước giải nén kiểm tra từng tệp. Nguồn được so trước và sau mỗi lần tạo gói PS5, không có gì thay đổi.

| Việc | Game | Kết quả | Thời gian |
|---|---|---|---|
| FPKG PS5 từ ảnh `.exfat` | Red Dead Redemption (`PPSA30528`) | Gói 9,8 GB | 1 phút 26 giây |
| FPKG PS5 từ thư mục | Overcooked! All You Can Eat (`PPSA01528`) | 21 GB → 8,0 GB | 2 phút 8 giây |
| FPKG PS5 từ thư mục | Grand Theft Auto IV (`PPSA94004`) | 21 GB → 17,4 GB | 4 phút 16 giây |
| FPKG PS5 có khoá `param.json` lạ | Call of Duty: Modern Warfare (`PPSA01649`) | 119 GB → 74,3 GB, khoá `flexContent` được bỏ khỏi gói | 11 phút 40 giây |
| FPKG PS5 từ thư mục | Split Fiction (`PPSA08560`) | 161 GB → 83,4 GB | 19 phút 14 giây |
| Gói update PS5 | Grand Theft Auto IV, thêm một tệp | Update 221 MB | 6 phút 16 giây |
| Gói DLC PS5 | Overcooked, God of War Ragnarök, Baldur's Gate 3 | 13/13 gói | lâu nhất 12 phút với 16 GB dữ liệu DLC |
| Gộp Base + Update PS4 | Red Dead Redemption (`CUSA36843`, 1.00 + 1.04) | Gói 9,7 GB, cả 152 tệp game giống hệt bản gốc | 4 phút 13 giây |
| Đóng Update PS4 | Red Dead Redemption 1.04 | 561.905.664 byte, đúng bằng update gốc | 32 giây |

Bản Apple Silicon đã sửa (3.4.0 fix01) đóng gói game giống hệt. Bản này được thử trong lúc chặn Homebrew và dùng hồ sơ người dùng trống: Red Dead Redemption (PS5), cả hai việc PS4, Overcooked, Grand Theft Auto IV và gói update của nó đều đạt, dung lượng gói bằng với bảng trên.

Bản Linux (x64 và arm64) được thử trong container với engine kèm sẵn, ZSTD và gói DLC. Gói SDK Sony và PS4 trên Linux chưa được thử. Bản Windows được thử qua Wine, chưa thử trên máy Windows.
<!-- tested:end -->

## Ảnh màn hình

| Đóng update PS4 | Sửa `param.sfo` |
|---|---|
| ![Đóng update PS4 xong](screenshots/vi-ps4-patch-done-xmas.png) | ![Tab param.sfo](screenshots/vi-ps4-patch-sfo-xmas.png) |

| FPKG trên PS5 | Resign save |
|---|---|
| ![FPKG đã cài trên PS5](screenshots/vi-remote-pkg-xmas.png) | ![Hàng đợi resign save](screenshots/vi-save-xmas.png) |

| FTP PS5 | Theme Vice City |
|---|---|
| ![Trình quản lý tệp FTP hai khung](screenshots/vi-ftp-xmas.png) | ![Theme Vice City](screenshots/vi-vicecity.png) |

## Tự biên dịch

Cần [.NET SDK 10](https://dotnet.microsoft.com/download).

```bash
dotnet build PsViethoa.FpkgBuilder.slnx -c Release
dotnet test                                      # có Wine thì chạy cả gói SDK Sony và PS4 thật
scripts/run-dev.sh                               # chạy ứng dụng từ mã nguồn (macOS, Linux)
scripts/fetch-wine.sh                            # tải Wine cho công cụ đóng gói (macOS)

scripts/publish-macos.sh osx-arm64 osx-x64
scripts/publish-windows.sh
scripts/publish-linux.sh linux-x64 linux-arm64
```

<details>
<summary>Cấu trúc dự án</summary>

```
src/PsViethoa.FpkgBuilder.Core/     engine PS5 và quy trình SDK Sony, PS4, FTP, save, bản dịch
src/PsViethoa.FpkgBuilder.App/      ứng dụng desktop (Avalonia)
src/PsViethoa.FpkgBuilder.Cli/      fpkg-cli
tests/PsViethoa.FpkgBuilder.Tests/  kiểm thử, chỉ dùng dữ liệu tự tạo
libs/                               bên thứ ba, chỉ thay cả bộ
  LibProsperoPkg.dll                  engine PS5 (Drakmor)
  sony-sdk/                           bộ công cụ Publishing Tools 2.79
  LibOrbisPkg/                        PKG, PFS và SFO của PS4 (Maxton, LGPL-3.0, kèm mã nguồn)
  orbis-pub/                          PS4 Fake PKG Tools 3.87 (CyB1K), bản gốc và engine nhanh
  garlic-savemgr/                     payload save PS5 (earthonion), kèm mã nguồn
  ampr/                               runtime ampr-emu-ng và ampr_emu (GPL-3.0-or-later)
```

</details>

## Ghi công và giấy phép

PSVIETHOA FPKG Builder do **Nguyễn Thanh Sơn** và **Ngô Phi Phương** làm. Công cụ PS4 PKG, ZSTD, FTP và save chuyển từ PSVIETHOA STUDIO của Ngô Phi Phương.

| Dự án | Tác giả | Dùng cho |
|---|---|---|
| LibProsperoPkg (main project) | Drakmor | Engine FPKG PS5 |
| [LibOrbisPkg](https://github.com/maxton/LibOrbisPkg) | Maxton | Gói PS4 (LGPL-3.0, assembly riêng, mã nguồn ở `libs/LibOrbisPkg`) |
| PS4 Fake PKG Tools 3.87 | CyB1K | `orbis-pub-cmd` |
| garlic-savemgr | earthonion | Save mã hoá trên PS5 |
| [ps5-dump-forge](https://github.com/quer3q/ps5-dump-forge), [ampr-emu-ng](https://github.com/quer3q/ampr-emu-ng) | quer3q | Định dạng gói ZSTD và runtime (GPL-3.0-or-later) |
| [ampr_emu](https://github.com/drakmor/ampr_emu) | drakmor | Runtime (GPL-3.0-or-later) |
| [Wine](https://www.winehq.org/) | Dự án Wine | Chạy công cụ Windows trên macOS và Linux (LGPL-2.1) |
| [Dokan](https://github.com/dokan-dev/dokany) | Dự án Dokan | Gắn ảnh đĩa trên Windows |
| JetBrains Mono, Inter | Các tác giả | Phông chữ (SIL OFL) |
| Material Design Icons | Pictogrammers | Biểu tượng (Apache 2.0) |

Tệp nhị phân trong `libs/` được giữ nguyên bản, trừ engine nhanh của PS4 có bản vá ghi rõ trong `FAST_ENGINE_PATCH.json`. Hãy dùng các công cụ này cho homebrew và phát triển trên máy của chính bạn.

[psviethoa.com](https://psviethoa.com)
