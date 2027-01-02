#!/bin/zsh
# Đóng gói bản Windows x64 (tệp .exe đơn, tự chứa .NET) — chạy được từ macOS/Linux/Windows có dotnet SDK.
# Cách dùng:  scripts/publish-windows.sh
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
APP_NAME="PSVIETHOA FPKG Builder"
VERSION=$(grep -oE '<Version>[^<]+' "$ROOT/Directory.Build.props" | sed 's/<Version>//')
RID="win-x64"
OUT="$ROOT/dist/$RID"
R2R="${R2R:-true}"   # đặt R2R=false nếu máy build không tải được crossgen2 cho win-x64

echo "==> Publish $RID -> $OUT"
rm -rf "$OUT"
mkdir -p "$OUT/app" "$OUT/fpkg-cli"

dotnet publish "$ROOT/src/PsViethoa.FpkgBuilder.App/PsViethoa.FpkgBuilder.App.csproj" \
  -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:PublishReadyToRun=$R2R -p:DebugType=none -p:EmbedPubTools=true \
  -o "$OUT/app"

dotnet publish "$ROOT/src/PsViethoa.FpkgBuilder.Cli/PsViethoa.FpkgBuilder.Cli.csproj" \
  -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:PublishReadyToRun=$R2R -p:DebugType=none -p:EmbedPubTools=true \
  -o "$OUT/fpkg-cli"

# Oodle gốc (chỉ Windows) cho chế độ "Tự động": libScePubTools.dll được nhúng trong exe (-p:EmbedPubTools=true ở trên — thuộc tính này
# truyền xuống PsViethoa.FpkgBuilder.Core, còn RuntimeIdentifier thì không khi build từ macOS / Linux), không cần chép tệp rời.
for exe in "$OUT/app/PsViethoa.FpkgBuilder.App.exe" "$OUT/fpkg-cli/fpkg-cli.exe"; do
  if ! LC_ALL=C grep -q -a 'PsViethoa.FpkgBuilder.Core.LibScePubTools.dll' "$exe"; then
    echo "LỖI: $exe không có libScePubTools.dll nhúng" >&2
    exit 1
  fi
done

# Driver Dokan (LGPL/MIT, bộ cài MSI nguyên bản của dự án Dokany) kèm theo để ứng dụng tự cài khi người dùng bấm
# "Bật gắn ảnh trực tiếp": ảnh .exfat/.ffpfsc được gắn thành ổ ảo thay vì giải nén. Tải một lần vào .cache/, kiểm SHA-256.
DOKAN_VERSION="${DOKAN_VERSION:-2.3.1.1000}"
DOKAN_SHA256="${DOKAN_SHA256:-69ff8cb37bfec3a75921c85ffd1c6370b50a9ec4ecef2cf3a009d488dcbf5465}"
DOKAN_CACHE="$ROOT/.cache/dokan-$DOKAN_VERSION"
mkdir -p "$DOKAN_CACHE"
if [[ ! -f "$DOKAN_CACHE/Dokan_x64.msi" ]] || ! echo "$DOKAN_SHA256  $DOKAN_CACHE/Dokan_x64.msi" | shasum -a 256 -c --status; then
  echo "==> Tải Dokan_x64.msi v$DOKAN_VERSION"
  curl -fsSL -o "$DOKAN_CACHE/Dokan_x64.msi" "https://github.com/dokan-dev/dokany/releases/download/v$DOKAN_VERSION/Dokan_x64.msi"
  echo "$DOKAN_SHA256  $DOKAN_CACHE/Dokan_x64.msi" | shasum -a 256 -c --status || { echo "SHA-256 của Dokan_x64.msi không khớp"; exit 1; }
fi
for f in license.lgpl.txt license.mit.txt; do
  [[ -f "$DOKAN_CACHE/$f" ]] || curl -fsSL -o "$DOKAN_CACHE/$f" "https://raw.githubusercontent.com/dokan-dev/dokany/v$DOKAN_VERSION/$f" || rm -f "$DOKAN_CACHE/$f"
done
mkdir -p "$OUT/app/redist"
cp "$DOKAN_CACHE/Dokan_x64.msi" "$OUT/app/redist/"
cp "$DOKAN_CACHE"/license.*.txt "$OUT/app/redist/" 2>/dev/null || true
cat > "$OUT/app/redist/README.txt" <<TXT
Dokan_x64.msi — Dokan Library $DOKAN_VERSION (x64), unmodified installer from https://github.com/dokan-dev/dokany
(LGPL-3.0 / MIT — see license.lgpl.txt and license.mit.txt). SHA-256: $DOKAN_SHA256
PSVIETHOA FPKG Builder installs it only when you click "Enable direct image mounting" (one admin prompt), so that
.exfat / .ffpfsc images can be mounted as a read-only virtual drive instead of being extracted to the temp folder.
TXT

# SDK Sony (Publishing Tools 2.79 đã vá, bộ công cụ sdk-fpkg729-fix): chạy trực tiếp trên Windows. fpkg-cli tìm nó ở ../app hoặc
# thư mục cha (bộ cài đặt fpkg-cli vào thư mục con của ứng dụng).
cp -R "$ROOT/libs/sony-sdk" "$OUT/app/sony-sdk"
# PS4 PKG: PS4 Fake PKG Tools 3.87 (orbis-pub-cmd.exe, 32-bit) chạy trực tiếp.
cp -R "$ROOT/libs/orbis-pub" "$OUT/app/orbis-pub"

# prospero-pub-cmd.exe cần Visual C++ 2015-2022 x64 (MSVCP140/VCRUNTIME140). Bộ cài chính thức của Microsoft đi kèm: Setup.exe cài im
# lặng khi máy chưa có, bản zip để ứng dụng tự cài (một hộp UAC) ở lần tạo gói đầu tiên. Tải một lần vào .cache/.
VCREDIST_CACHE="$ROOT/.cache/vcredist"
mkdir -p "$VCREDIST_CACHE"
if [[ ! -s "$VCREDIST_CACHE/vc_redist.x64.exe" ]]; then
  echo "==> Tải vc_redist.x64.exe (Microsoft Visual C++ 2015-2022 x64)"
  curl -fsSL -o "$VCREDIST_CACHE/vc_redist.x64.exe" "https://aka.ms/vs/17/release/vc_redist.x64.exe"
fi
cp "$VCREDIST_CACHE/vc_redist.x64.exe" "$OUT/app/redist/"
VCREDIST_SHA256=$(shasum -a 256 "$VCREDIST_CACHE/vc_redist.x64.exe" | cut -d' ' -f1)
cat >> "$OUT/app/redist/README.txt" <<TXT

vc_redist.x64.exe — Microsoft Visual C++ 2015-2022 Redistributable (x64), unmodified, from https://aka.ms/vs/17/release/vc_redist.x64.exe
(SHA-256: $VCREDIST_SHA256). Needed by the bundled Sony Publishing Tools (sony-sdk\prospero-pub-cmd.exe); installed silently by
Setup.exe, or by the app on the first "Sony SDK" build when the libraries are missing.
TXT

# orbis-pub-cmd.exe (PS4) là chương trình 32-bit cần Visual C++ 2008 SP1 x86 (Microsoft.VC90.CRT) và zlib1.dll cần Visual C++
# 2015-2022 x86. Bộ cài chính thức của Microsoft đi kèm; ứng dụng tự cài (hộp UAC) ở lượt đóng gói PS4 đầu tiên khi máy chưa có.
if [[ ! -s "$VCREDIST_CACHE/vc_redist.x86.exe" ]]; then
  echo "==> Tải vc_redist.x86.exe (Microsoft Visual C++ 2015-2022 x86)"
  curl -fsSL -o "$VCREDIST_CACHE/vc_redist.x86.exe" "https://aka.ms/vs/17/release/vc_redist.x86.exe"
fi
if [[ ! -s "$VCREDIST_CACHE/vcredist_x86_2008.exe" ]]; then
  echo "==> Tải vcredist_x86.exe (Microsoft Visual C++ 2008 SP1 x86, bản cập nhật bảo mật MFC 9.0.30729.6161)"
  curl -fsSL -o "$VCREDIST_CACHE/vcredist_x86_2008.exe" "https://download.microsoft.com/download/5/D/8/5D8C65CB-C849-4025-8E95-C3966CAFD8AE/vcredist_x86.exe"
fi
cp "$VCREDIST_CACHE/vc_redist.x86.exe" "$VCREDIST_CACHE/vcredist_x86_2008.exe" "$OUT/app/redist/"
cat >> "$OUT/app/redist/README.txt" <<TXT

vc_redist.x86.exe — Microsoft Visual C++ 2015-2022 Redistributable (x86), unmodified, from https://aka.ms/vs/17/release/vc_redist.x86.exe
(SHA-256: $(shasum -a 256 "$VCREDIST_CACHE/vc_redist.x86.exe" | cut -d' ' -f1)).
vcredist_x86_2008.exe — Microsoft Visual C++ 2008 SP1 Redistributable (x86, MFC security update 9.0.30729.6161), unmodified
(SHA-256: $(shasum -a 256 "$VCREDIST_CACHE/vcredist_x86_2008.exe" | cut -d' ' -f1)).
Both are needed by the bundled PS4 Fake PKG Tools (orbis-pub\orbis-pub-cmd.exe, 32-bit); the app installs them on the first PS4
build when they are missing.
TXT

# GPL-3.0 yêu cầu giấy phép đi cùng mọi bản phát hành; đuôi .txt để bấm đúp là đọc được. Bộ cài lấy trọn hai thư mục này.
for dir in app fpkg-cli; do
  cp "$ROOT/LICENSE" "$OUT/$dir/LICENSE.txt"
  cp "$ROOT/NOTICE.md" "$OUT/$dir/NOTICE.txt"
done

find "$OUT" \( -name "*.pdb" -o -name "LibProsperoPkg.xml" \) -delete
mv "$OUT/app/PsViethoa.FpkgBuilder.App.exe" "$OUT/app/$APP_NAME.exe"

(cd "$OUT" && rm -f "$APP_NAME-$VERSION-$RID.zip" && zip -qry "$APP_NAME-$VERSION-$RID.zip" app fpkg-cli)
echo "   -> $OUT/$APP_NAME-$VERSION-$RID.zip"

# Bộ cài Setup.exe (NSIS — `brew install makensis`): cài ứng dụng + driver Dokan trong một lần, người dùng không cài gì thêm.
if command -v makensis >/dev/null 2>&1; then
  echo "==> Tạo bộ cài Setup.exe (NSIS)"
  makensis -V2 -DVERSION="$VERSION" -DVERSION_NUMERIC="${VERSION%%-*}" -DDIST="$OUT" -DOUTFILE="$OUT/$APP_NAME-$VERSION-$RID-Setup.exe" \
    -DICON="$ROOT/src/PsViethoa.FpkgBuilder.App/Assets/app.ico" "$ROOT/installer/windows/PSVIETHOA.nsi"
  echo "   -> $OUT/$APP_NAME-$VERSION-$RID-Setup.exe"
else
  echo "   (bỏ qua Setup.exe: chưa có makensis — brew install makensis)"
fi
echo "Xong."
