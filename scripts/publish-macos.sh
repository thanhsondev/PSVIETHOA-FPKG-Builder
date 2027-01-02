#!/bin/zsh
# Đóng gói ứng dụng macOS (.app) + CLI cho Apple Silicon và Intel, dùng engine trong Core.
# Cách dùng:  scripts/publish-macos.sh [osx-arm64|osx-x64 ...]
#
# Mỗi kiến trúc ra hai tệp: .dmg cho người dùng (kéo app vào Applications) và .zip (app + fpkg-cli) mà app tự tải khi cập nhật. Bản cũ cũng tìm đuôi .zip,
# nên đừng bao giờ phát hành thiếu nó.
#
# Ký: mặc định là chữ ký ad-hoc, lần đầu mở người dùng phải cho phép trong System Settings > Privacy & Security.
# PSVIETHOA_SIGN=1 ký bằng chứng chỉ "Developer ID Application" trong Keychain rồi gửi Apple chứng nhận (notarization), hết cảnh báo. Cần làm trước một lần:
#   Xcode > Settings > Accounts > Manage Certificates > + > Developer ID Application
#   xcrun notarytool store-credentials psviethoa      (tên khác thì đặt PSVIETHOA_NOTARY_PROFILE)
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
APP_NAME="PSVIETHOA FPKG Builder"
BUNDLE_ID="vn.psviethoa.fpkgbuilder"
EXECUTABLE="PsViethoa.FpkgBuilder.App"
VERSION=$(grep -oE '<Version>[^<]+' "$ROOT/Directory.Build.props" | sed 's/<Version>//')
RIDS=("$@")
if [ ${#RIDS[@]} -eq 0 ]; then RIDS=(osx-arm64 osx-x64); fi

LAYOUT="$ROOT/installer/macos"
NOTARY="${PSVIETHOA_NOTARY_PROFILE:-psviethoa}"
SIGN_ID=""
if [ "${PSVIETHOA_SIGN:-0}" = 1 ]; then
  # Hỏi trước khi đóng gói: thiếu chứng chỉ hay thông tin đăng nhập thì biết ngay, không phải chờ hết các bước.
  SIGN_ID="$(security find-identity -v -p codesigning | sed -nE 's/.*"(Developer ID Application: .*)"$/\1/p' | head -n 1)"
  [ -n "$SIGN_ID" ] || { print -u2 "LỖI: Keychain không có chứng chỉ Developer ID Application."; exit 1; }
  xcrun notarytool history --keychain-profile "$NOTARY" > /dev/null || { print -u2 "LỖI: chưa có thông tin gửi Apple; chạy: xcrun notarytool store-credentials $NOTARY"; exit 1; }
fi

# Luôn dùng runtime chính thức của Microsoft (NuGet). `dotnet` cài bằng Homebrew kèm sẵn runtime osx-arm64 tự biên dịch, liên kết với
# /opt/homebrew/opt/brotli: máy không có Homebrew thì app văng ngay lúc mở (#40). Thư mục pack thay thế chỉ giữ các gói *.Ref, nên
# SDK phải tải Host/Runtime từ NuGet như với mọi nền tảng khác.
SDK_PACKS="$(dirname "$(dotnet --list-sdks | tail -1 | sed -E 's/.*\[(.*)\]$/\1/')")/packs"
PACKS="$ROOT/.cache/dotnet-packs"
if [ -L "$ROOT/.cache" ]; then
  # Worktree dùng bộ đệm của checkout chính qua symlink; không bao giờ xoá dữ liệu bên kia.
  PACKS="$(mktemp -d "${TMPDIR:-/tmp}/psviethoa-dotnet-packs.XXXXXX")"
  trap 'rm -rf "$PACKS"' EXIT
else
  rm -rf "$PACKS"
  mkdir -p "$PACKS"
fi
for REF in "$SDK_PACKS"/*.Ref(N); do ln -s "$REF" "$PACKS/${REF:t}"; done

# In ra mọi thư viện mà Mach-O trong thư mục $1 cần nhưng không thuộc macOS và cũng không nằm trong gói.
foreign_libraries() {
  local FILE
  find "$1" -type f \( -perm -u+x -o -name '*.dylib' -o -name '*.so' \) -print0 | while IFS= read -r -d '' FILE; do
    otool -l "$FILE" 2>/dev/null | awk -v file="${FILE#$1/}" '
      $1 == "cmd" { load = ($2 ~ /^LC_(LOAD|REEXPORT|LAZY_LOAD)(_WEAK|_UPWARD)?_DYLIB$/) }
      load && $1 == "name" && $2 !~ /^(\/usr\/lib\/|\/System\/Library\/|@rpath\/|@loader_path\/|@executable_path\/)/ { print file " -> " $2 }'
  done
}

# Kiểm tra đầu tệp, không tin phần mở rộng: PE chỉ được phép là assembly .NET; Mach-O phải có kiến trúc của RID.
check_published_binaries() {
  local TREE="$1" REQUIRED="$2"
  python3 - "$TREE" <<'PY'
from pathlib import Path
import struct, sys

def managed_pe(data):
    if len(data) < 0x40 or data[:2] != b"MZ":
        return True
    pe = struct.unpack_from("<I", data, 0x3c)[0]
    if pe + 0x18 > len(data) or data[pe:pe + 4] != b"PE\0\0":
        return False
    optional = pe + 24
    if optional + 0x60 > len(data):
        return False
    magic = struct.unpack_from("<H", data, optional)[0]
    if magic not in (0x10b, 0x20b):
        return False
    # Bảng thư mục dữ liệu bắt đầu ở 96 (PE32) hoặc 112 (PE32+); mục 14 là phần mô tả .NET.
    directory = optional + (112 if magic == 0x20b else 96) + 14 * 8
    return directory + 4 <= len(data) and struct.unpack_from("<I", data, directory)[0] != 0

root = Path(sys.argv[1])
bad = []
for path in root.rglob("*"):
    if not path.is_file():
        continue
    try:
        data = path.read_bytes()
    except OSError:
        continue
    if data[:2] == b"MZ" and not managed_pe(data):
        bad.append(str(path))
if bad:
    print("native PE found:", *bad, sep="\n", file=sys.stderr)
    raise SystemExit(1)
PY

  local FILE ARCHES
  while IFS= read -r -d '' FILE; do
    if file -b "$FILE" | grep -q 'Mach-O'; then
      ARCHES="$(lipo -archs "$FILE")"
      case " $ARCHES " in
        *" $REQUIRED "*) ;;
        *) print -u2 "LỖI: $FILE không có kiến trúc $REQUIRED ($ARCHES)"; return 1 ;;
      esac
    fi
  done < <(find "$TREE" -type f -print0)
}

write_smoke_source() {
  python3 - "$1" <<'PY'
from pathlib import Path
import json, struct, zlib, sys

root = Path(sys.argv[1])
sysdir = root / "sce_sys"
sysdir.mkdir(parents=True, exist_ok=True)
(root / "eboot.bin").write_bytes(bytes([0x54, 0x14, 0xF5, 0xEE]) + bytes(64 * 1024 - 4))
(sysdir / "keystone").write_bytes(bytes(96))
(root / "data.bin").write_bytes(bytes((i * 19) & 255 for i in range(180000)))
(sysdir / "param.json").write_text(json.dumps({
    "contentId": "EP9999-PPSA99999_00-PSVIETHOATEST000",
    "contentVersion": "01.000.000",
    "sdkVersion": "0x0450000000000000",
    "applicationCategoryType": 0,
    "attribute2": 0,
    "attribute3": 0,
    "localizedParameters": {"defaultLanguage": "en-US", "en-US": {"titleName": "Publish smoke"}},
}, ensure_ascii=False), encoding="utf-8")

def chunk(kind, body):
    value = kind + body
    return struct.pack(">I", len(body)) + value + struct.pack(">I", zlib.crc32(value) & 0xffffffff)

raw = b"".join(b"\0" + b"\xff\x00\x00" * 16 for _ in range(16))
png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 16, 16, 8, 2, 0, 0, 0))
png += chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b"")
(sysdir / "icon0.png").write_bytes(png)
PY
}

run_native_smoke() {
  local CLI="$1" ROOT_SMOKE="$2"
  local SRC="$ROOT_SMOKE/smoke-source" BASE_OUT="$ROOT_SMOKE/base" UPDATE_SRC="$ROOT_SMOKE/update-source" UPDATE_OUT="$ROOT_SMOKE/update"
  mkdir -p "$BASE_OUT" "$UPDATE_OUT"
  write_smoke_source "$SRC"
  "$CLI" build --source "$SRC" --output "$BASE_OUT" --full-verify --no-sleep-guard --lang en > "$ROOT_SMOKE/base.log" || { cat "$ROOT_SMOKE/base.log" >&2; return 1; }
  local BASE
  BASE="$(find "$BASE_OUT" -maxdepth 1 -type f -name '*.pkg' | head -n 1)"
  [ -n "$BASE" ] || { print -u2 "LỖI: không tạo được gói PS5 mẫu."; return 1; }
  "$CLI" pkg-list "$BASE" --lang en > "$ROOT_SMOKE/base.list"
  "$CLI" verify "$BASE" --full --lang en > "$ROOT_SMOKE/base.verify"

  cp -R "$SRC" "$UPDATE_SRC"
  python3 - "$UPDATE_SRC/sce_sys/param.json" "$UPDATE_SRC/update.bin" <<'PY'
from pathlib import Path
import json, sys

param = Path(sys.argv[1])
data = json.loads(param.read_text(encoding="utf-8"))
data["contentVersion"] = "01.001.000"
param.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
Path(sys.argv[2]).write_bytes(bytes((i * 23 + 7) & 255 for i in range(90000)))
PY
  "$CLI" build --source "$UPDATE_SRC" --output "$UPDATE_OUT" --sdk-reference "$BASE" --version 01.001.000 --full-verify --no-sleep-guard --lang en > "$ROOT_SMOKE/update.log" || { cat "$ROOT_SMOKE/update.log" >&2; return 1; }
  local COUNT=0 PKG
  while IFS= read -r PKG; do
    [ -n "$PKG" ] || continue
    if head -c 4 "$PKG" | grep -q LIH; then "$CLI" pkg-list "$PKG" --base "$BASE" --lang en > "$ROOT_SMOKE/update-$COUNT.list"; else "$CLI" pkg-list "$PKG" --lang en > "$ROOT_SMOKE/update-$COUNT.list"; fi
    if head -c 4 "$PKG" | grep -q LIH; then "$CLI" verify "$PKG" --full --base "$BASE" --lang en > "$ROOT_SMOKE/update-$COUNT.verify"; else "$CLI" verify "$PKG" --full --lang en > "$ROOT_SMOKE/update-$COUNT.verify"; fi
    COUNT=$((COUNT + 1))
  done < <(find "$UPDATE_OUT" -maxdepth 1 -type f -name '*.pkg')
  [ "$COUNT" -gt 0 ] || { print -u2 "LỖI: không tạo được bản update PS5 mẫu."; return 1; }
  echo "   PS5: gói gốc + bản update tạo được và kiểm tra đạt"
}

run_ps4_smoke() {
  local CLI="$1" ROOT_SMOKE="$2"
  local SRC="$ROOT_SMOKE/ps4-source" BASE_OUT="$ROOT_SMOKE/ps4-base" UPDATE_SRC="$ROOT_SMOKE/ps4-update" UPDATE_OUT="$ROOT_SMOKE/ps4-update-out"
  mkdir -p "$SRC/image0/sce_sys" "$SRC/image0/data" "$UPDATE_SRC/image0/sce_sys" "$UPDATE_SRC/image0/data" "$BASE_OUT" "$UPDATE_OUT"
  python3 - "$SRC/image0/sce_sys/param.sfo" "$UPDATE_SRC/image0/sce_sys/param.sfo" <<'PY'
from pathlib import Path
import struct, sys, zlib

def sfo(path, version):
    rows = [("APP_TYPE", 0x0404, struct.pack("<I", 1)), ("APP_VER", 0x0204, version.encode() + b"\0"),
            ("CATEGORY", 0x0204, b"gd\0"), ("CONTENT_ID", 0x0204, b"UP0000-CUSA00001_00-PSVIETHOATEST000\0"),
            ("FORMAT", 0x0204, b"obs\0"), ("TITLE", 0x0204, b"Publish smoke\0"), ("TITLE_ID", 0x0204, b"CUSA00001\0"), ("VERSION", 0x0204, version.encode() + b"\0")]
    keys = bytearray(); data = bytearray(); entries = []
    for key, fmt, value in rows:
        ko = len(keys); keys.extend(key.encode() + b"\0"); do = len(data); data.extend(value); data.extend(b"\0" * ((4 - len(data) % 4) % 4)); entries.append((ko, fmt, len(value), len(value), do))
    keyoff = 20 + 16 * len(entries); dataoff = keyoff + len(keys)
    out = bytearray(struct.pack("<4sIIII", b"\0PSF", 0x101, keyoff, dataoff, len(entries)))
    out.extend(b"".join(struct.pack("<HHIII", *entry) for entry in entries)); out.extend(keys); out.extend(data); Path(path).write_bytes(out)

sfo(sys.argv[1], "01.00"); sfo(sys.argv[2], "01.01")

def chunk(kind, body):
    return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body) & 0xffffffff)

# Gói PS4 bắt buộc có icon 512 x 512.
png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 512, 512, 8, 2, 0, 0, 0))
png += chunk(b"IDAT", zlib.compress((b"\0" + b"\x20\x40\xc0" * 512) * 512)) + chunk(b"IEND", b"")
# Phần siêu dữ liệu tối thiểu mà mọi game PS4 phải có; nội dung là dữ liệu giả, đúng khuôn như bộ kiểm thử dùng (Ps4SyntheticSource).
noise = bytes((i * 37 + 11) & 255 for i in range(128))
bind = bytes([0xD2, 0x94, 0xA0, 0x18, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 2, 0x14, 0, 0, 0, 0, 0, 0, 1, 0x80, 0, 0, 0, 0, 0, 0, 0, 1]).ljust(532, b"\0")
title = b"NPTD" + bytes([0, 0, 0, 0x80]) + bytes(8) + b"CUSA00001_00".ljust(16, b"\0") + noise
keystone = b"keystone" + bytes([2, 0, 1, 0]) + bytes(20) + noise[:64]
for path in sys.argv[1:3]:
    for name, data in (("icon0.png", png), ("npbind.dat", bind), ("nptitle.dat", title), ("keystone", keystone)):
        Path(path).with_name(name).write_bytes(data)
PY
  printf 'base' > "$SRC/image0/eboot.bin"; printf 'update' > "$UPDATE_SRC/image0/eboot.bin"
  printf 'base-data' > "$SRC/image0/data/base.bin"; printf 'update-data' > "$UPDATE_SRC/image0/data/update.bin"
  "$CLI" ps4-base "$SRC" --output "$BASE_OUT" --verify --lang en > "$ROOT_SMOKE/ps4-base.log" || { cat "$ROOT_SMOKE/ps4-base.log" >&2; return 1; }
  local BASE UPDATE
  BASE="$(find "$BASE_OUT" -type f -name '*.pkg' | head -n 1)"
  [ -n "$BASE" ] || { print -u2 "LỖI: không tạo được gói PS4 mẫu."; return 1; }
  "$CLI" ps4-patch "$UPDATE_SRC" --base "$BASE" --output "$UPDATE_OUT" --version 01.01 --verify --lang en > "$ROOT_SMOKE/ps4-update.log" || { cat "$ROOT_SMOKE/ps4-update.log" >&2; return 1; }
  UPDATE="$(find "$UPDATE_OUT" -type f -name '*.pkg' | head -n 1)"
  [ -n "$UPDATE" ] || { print -u2 "LỖI: không tạo được bản update PS4 mẫu."; return 1; }
  "$CLI" ps4-extract "$BASE" --output "$ROOT_SMOKE/ps4-x" --verify --lang en > "$ROOT_SMOKE/ps4-extract.log" || { cat "$ROOT_SMOKE/ps4-extract.log" >&2; return 1; }
  cmp "$SRC/image0/data/base.bin" "$(find "$ROOT_SMOKE/ps4-x" -name base.bin | head -n 1)" || { print -u2 "LỖI: tệp trong gói PS4 mẫu khác nguồn."; return 1; }
  echo "   PS4: base + update tạo được và kiểm tra đạt"
}

# Ký thật một thư viện hay tệp chạy; $2 = tệp quyền (.NET cần quyền biên dịch lúc chạy).
sign_real() {
  if [ -n "${2:-}" ]; then codesign --force --options runtime --timestamp --entitlements "$2" --sign "$SIGN_ID" "$1"; else codesign --force --options runtime --timestamp --sign "$SIGN_ID" "$1"; fi
}

# Gửi một tệp .zip hay .dmg cho Apple và chờ kết quả (thường vài phút; tài khoản mới, lần đầu có khi một hai ngày).
notarize() {
  local REPLY ID STATE
  REPLY="$(xcrun notarytool submit "$1" --keychain-profile "$NOTARY" --wait --output-format json)" || true
  ID="$(print -r -- "$REPLY" | plutil -extract id raw -o - - 2>/dev/null || true)"
  STATE="$(print -r -- "$REPLY" | plutil -extract status raw -o - - 2>/dev/null || true)"
  if [ "$STATE" != Accepted ]; then
    print -u2 "LỖI: Apple không chứng nhận ${1:t} (${STATE:-không có trả lời})."
    [ -z "$ID" ] || xcrun notarytool log "$ID" --keychain-profile "$NOTARY" >&2 || true
    return 1
  fi
}

# Tháo ổ của tệp .dmg; Spotlight có khi còn giữ nó thêm một lúc.
unmount() {
  local TRY
  for TRY in 1 2 3 4 5 6; do hdiutil detach -quiet "$1" 2>/dev/null && return 0; sleep 1; done
  hdiutil detach -quiet -force "$1"
}

# Bộ cài: $1 = .app đã ký, $2 = tệp .dmg. Không nhờ Finder bày cửa sổ (sẽ mở cửa sổ và hỏi quyền trên máy đóng gói): cách bày nằm sẵn trong installer/macos/DS_Store, do make-layout.py tạo ra.
make_dmg() {
  local APP="$1" OUTPUT="$2" WORK MOUNT PICTURE=background.tiff
  [ -z "$SIGN_ID" ] || PICTURE=background-signed.tiff
  WORK="$(mktemp -d "${TMPDIR:-/tmp}/fpkg-dmg.XXXXXX")"
  MOUNT="$WORK/mount"
  mkdir -p "$WORK/root/.background" "$WORK/root/.fseventsd" "$MOUNT"
  ditto "$APP" "$WORK/root/$APP_NAME.app"
  ln -s /Applications "$WORK/root/Applications"
  cp "$LAYOUT/$PICTURE" "$WORK/root/.background/background.tiff"
  cp "$LAYOUT/DS_Store" "$WORK/root/.DS_Store"
  cp "$APP/Contents/Resources/AppIcon.icns" "$WORK/root/.VolumeIcon.icns"
  : > "$WORK/root/.fseventsd/no_log"

  # Icon của ổ: cờ "có icon riêng" nằm trên thư mục gốc, và chỉ đặt được khi ổ đang mở để ghi.
  hdiutil create -quiet -volname "$APP_NAME" -srcfolder "$WORK/root" -fs HFS+ -format UDRW -ov "$WORK/write.dmg"
  hdiutil attach -quiet -nobrowse -noautoopen -mountpoint "$MOUNT" "$WORK/write.dmg"
  xattr -wx com.apple.FinderInfo 0000000000000000040000000000000000000000000000000000000000000000 "$MOUNT"
  unmount "$MOUNT"
  rm -f "$OUTPUT"
  hdiutil convert -quiet "$WORK/write.dmg" -format ULMO -o "$OUTPUT"

  # Mở lại đúng tệp người dùng tải về: app bên trong phải y nguyên và còn chữ ký.
  hdiutil attach -quiet -nobrowse -noautoopen -readonly -mountpoint "$MOUNT" "$OUTPUT"
  local GOOD=1
  codesign --verify --deep --strict "$MOUNT/$APP_NAME.app" && diff -r "$APP" "$MOUNT/$APP_NAME.app" > /dev/null || GOOD=0
  [ "$(readlink "$MOUNT/Applications")" = /Applications ] && [ -s "$MOUNT/.DS_Store" ] && [ -s "$MOUNT/.background/background.tiff" ] || GOOD=0
  unmount "$MOUNT"
  rm -rf "$WORK"
  [ "$GOOD" = 1 ] || { print -u2 "LỖI: ${OUTPUT:t} không chứa đúng ứng dụng."; return 1; }
}

# Một tệp chạy (PublishSingleFile) + thư viện native cạnh nó: trong Contents/MacOS chỉ còn Mach-O, chữ ký nằm ngay trong tệp. Trước 3.4.0
# ~200 tệp .dll nằm rời ở đó: codesign phải ghi chữ ký của chúng vào thuộc tính mở rộng (xattr), `zip` bỏ mất, nên bản người dùng tải về
# luôn hỏng chữ ký ("code object is not signed at all") và macOS từ chối mở.
for RID in "${RIDS[@]}"; do
  OUT="$ROOT/dist/$RID"
  BEFORE_BYTES=$(du -sk "$OUT" 2>/dev/null | awk '{print $1}' || true)
  echo "   bản trước: ${BEFORE_BYTES:-chưa có} KiB"
  ARCH=arm64; [ "$RID" = osx-x64 ] && ARCH=x86_64
  echo "==> Publish $RID -> $OUT"
  rm -rf "$OUT"
  mkdir -p "$OUT"

  dotnet publish "$ROOT/src/PsViethoa.FpkgBuilder.App/PsViethoa.FpkgBuilder.App.csproj" \
    -c Release -r "$RID" --self-contained true \
    -p:PublishReadyToRun=true -p:DebugType=none -p:UseAppHost=true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false \
    -p:NetCoreTargetingPackRoot="$PACKS" \
    -o "$OUT/publish-app"

  dotnet publish "$ROOT/src/PsViethoa.FpkgBuilder.Cli/PsViethoa.FpkgBuilder.Cli.csproj" \
    -c Release -r "$RID" --self-contained true \
    -p:PublishReadyToRun=true -p:DebugType=none \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false \
    -p:NetCoreTargetingPackRoot="$PACKS" \
    -o "$OUT/fpkg-cli"

  APP="$OUT/$APP_NAME.app"
  mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
  cp -R "$OUT/publish-app/." "$APP/Contents/MacOS/"
  cp "$ROOT/src/PsViethoa.FpkgBuilder.App/Assets/AppIcon.icns" "$APP/Contents/Resources/AppIcon.icns"
  # GPL-3.0 yêu cầu giấy phép đi cùng mọi bản phát hành. Trong app thì nằm ở Resources: MacOS chỉ được chứa tệp Mach-O.
  cp "$ROOT/LICENSE" "$ROOT/NOTICE.md" "$APP/Contents/Resources/"
  cp "$ROOT/LICENSE" "$ROOT/NOTICE.md" "$OUT/fpkg-cli/"

  # Thư viện chặn libcrypto (MacCryptoGuard) nạp thẳng từ trong app / cạnh fpkg-cli, không ghi ra máy người dùng.
  for DIR in "$APP/Contents/MacOS" "$OUT/fpkg-cli"; do
    cp "$ROOT/src/PsViethoa.FpkgBuilder.Core/Native/macos/libcrypto-guard.dylib" "$DIR/libcrypto-guard.dylib"
    # Thư viện nén của engine tích hợp (Core/Native/fast, chạy được cả hai kiến trúc).
    cp "$ROOT/src/PsViethoa.FpkgBuilder.Core/Native/fast/prebuilt/libfpkgfast.dylib" "$DIR/libfpkgfast.dylib"
  done

  cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>$APP_NAME</string>
  <key>CFBundleDisplayName</key><string>$APP_NAME</string>
  <key>CFBundleIdentifier</key><string>$BUNDLE_ID</string>
  <key>CFBundleURLTypes</key>
  <array><dict>
    <key>CFBundleURLName</key><string>$BUNDLE_ID.install</string>
    <key>CFBundleURLSchemes</key><array><string>psviethoa</string></array>
  </dict></array>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleExecutable</key><string>$EXECUTABLE</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.developer-tools</string>
  <key>NSHighResolutionCapable</key><true/>
  <!-- macOS 15 trở lên hỏi quyền "Mạng cục bộ" trước khi app nối tới PS5; câu này hiện trong hộp hỏi đó. -->
  <key>NSLocalNetworkUsageDescription</key><string>PSVIETHOA connects to your PS5 to install packages, move files and manage saves.</string>
  <key>NSHumanReadableCopyright</key><string>© 2026 PSVIETHOA — Nguyễn Thanh Sơn &amp; Ngô Phi Phương · Main project: Drakmor (LibProsperoPkg)</string>
</dict>
</plist>
PLIST

  # Dọn tệp thừa TRƯỚC khi ký: ký xong mới xoá thì chữ ký hỏng vì thiếu tài nguyên đã niêm phong.
  find "$APP/Contents/MacOS" "$OUT/fpkg-cli" \( -name "*.pdb" -o -name "*.xml" \) -delete
  check_published_binaries "$APP" "$ARCH"
  check_published_binaries "$OUT/fpkg-cli" "$ARCH"

  if [ -z "$SIGN_ID" ]; then
    # Ký ad-hoc để macOS cho phép chạy (tải qua mạng thì lần đầu người dùng vẫn phải cho phép trong System Settings).
    for FILE in "$OUT/fpkg-cli"/*.dylib "$OUT/fpkg-cli/fpkg-cli"; do codesign --force --sign - "$FILE" 2>/dev/null; done
    codesign --force --deep --sign - "$APP" 2>/dev/null
    codesign --verify --deep --strict "$APP"
  else
    # Từ trong ra ngoài, rồi gửi Apple cả app lẫn fpkg-cli. Giấy chứng nhận đính vào app để mở được cả khi không có mạng; tệp chạy rời như fpkg-cli thì không đính được.
    for FILE in "$APP/Contents/MacOS"/*.dylib "$OUT/fpkg-cli"/*.dylib; do sign_real "$FILE"; done
    sign_real "$OUT/fpkg-cli/fpkg-cli" "$LAYOUT/entitlements.plist"
    sign_real "$APP" "$LAYOUT/entitlements.plist"
    codesign --verify --deep --strict "$APP"
    echo "   gửi Apple chứng nhận…"
    (cd "$OUT" && zip -qry notarize.zip "$APP_NAME.app" fpkg-cli)
    notarize "$OUT/notarize.zip"
    rm -f "$OUT/notarize.zip"
    xcrun stapler staple -q "$APP"
    spctl --assess --type execute "$APP"
  fi
  rm -rf "$OUT/publish-app"

  (cd "$OUT" && rm -f "$APP_NAME-$VERSION-$RID.zip" && zip -qry "$APP_NAME-$VERSION-$RID.zip" "$APP_NAME.app" fpkg-cli)

  make_dmg "$APP" "$OUT/$APP_NAME-$VERSION-$RID.dmg"
  if [ -n "$SIGN_ID" ]; then
    codesign --force --timestamp --sign "$SIGN_ID" "$OUT/$APP_NAME-$VERSION-$RID.dmg"
    notarize "$OUT/$APP_NAME-$VERSION-$RID.dmg"
    xcrun stapler staple -q "$OUT/$APP_NAME-$VERSION-$RID.dmg"
    spctl --assess --type open --context context:primary-signature "$OUT/$APP_NAME-$VERSION-$RID.dmg"
  fi

  # Kiểm tra đúng thứ người dùng nhận được: giải nén lại tệp zip, chữ ký phải còn nguyên.
  CHECK="$OUT/verify"
  rm -rf "$CHECK" && mkdir -p "$CHECK"
  unzip -q "$OUT/$APP_NAME-$VERSION-$RID.zip" -d "$CHECK"
  codesign --verify --deep --strict "$CHECK/$APP_NAME.app"
  codesign --verify --strict "$CHECK/fpkg-cli/fpkg-cli"
  # ...và không được cần thư viện chỉ có trên máy đóng gói (Homebrew, MacPorts...).
  FOREIGN="$(foreign_libraries "$CHECK")"
  if [ -n "$FOREIGN" ]; then
    print -u2 "LỖI: gói $RID cần thư viện không có trên máy người dùng:\n$FOREIGN"
    exit 1
  fi
  # Chạy thử bản vừa giải nén như trên máy người dùng: chặn Homebrew, MacPorts và mọi thư mục của máy đóng gói (thư viện nạp lúc chạy
  # thì phép kiểm tra tĩnh ở trên không thấy). Bỏ qua khi máy này không chạy được kiến trúc đó (vd osx-arm64 trên Mac Intel).
  if arch -$ARCH /usr/bin/true 2>/dev/null; then
    CLEAN="$(mktemp -d "${TMPDIR:-/tmp}/fpkg-clean.XXXXXX")"
    mv "$CHECK/$APP_NAME.app" "$CHECK/fpkg-cli" "$CLEAN/"
    (cd / && env -i HOME="$HOME" PATH=/usr/bin:/bin:/usr/sbin:/sbin TMPDIR="${TMPDIR:-/tmp}" FPKG_LANG=en sandbox-exec -p "(version 1)(allow default)
      (deny file-read* (subpath \"/opt/homebrew\") (subpath \"/usr/local\") (subpath \"/opt/local\") (subpath \"$ROOT\") (subpath \"$HOME/.nuget\") (subpath \"$HOME/.dotnet\"))" \
      "$CLEAN/fpkg-cli/fpkg-cli" info) > "$CLEAN/info.txt" 2>&1 || { cat "$CLEAN/info.txt" >&2; print -u2 "LỖI: gói $RID không chạy được trên máy không có Homebrew."; exit 1; }
    grep -iE 'wine|rosetta' "$CLEAN/info.txt" && { print -u2 "LỖI: gói $RID còn nhắc tới Wine hoặc Rosetta."; exit 1; }
    # Đóng gói thật bằng đúng tệp người dùng nhận, trong cùng môi trường bị chặn: gói gốc, bản update PS5, base và update PS4.
    cat > "$CLEAN/cli" <<SH
#!/bin/sh
cd / && exec env -i HOME="$CLEAN" PATH=/usr/bin:/bin:/usr/sbin:/sbin TMPDIR="$CLEAN/tmp" PSVIETHOA_FPKG_SETTINGS="$CLEAN/settings" sandbox-exec -p '(version 1)(allow default)
(deny file-read* (subpath "/opt/homebrew") (subpath "/usr/local") (subpath "/opt/local") (subpath "$ROOT") (subpath "$HOME/.nuget") (subpath "$HOME/.dotnet"))' "$CLEAN/fpkg-cli/fpkg-cli" "\$@"
SH
    chmod +x "$CLEAN/cli" && mkdir -p "$CLEAN/tmp" "$CLEAN/settings"
    run_native_smoke "$CLEAN/cli" "$CLEAN/smoke" || { print -u2 "LỖI: gói $RID không đóng gói được cho PS5."; exit 1; }
    run_ps4_smoke "$CLEAN/cli" "$CLEAN/smoke" || { print -u2 "LỖI: gói $RID không đóng gói được cho PS4."; exit 1; }
    # App cũng phải mở được: nạp mọi thư viện cửa sổ chính cần (không mở cửa sổ), đúng phép thử mà bản cũ dùng trước khi tự cập nhật.
    TESTED="$(cd / && env -i HOME="$CLEAN" PATH=/usr/bin:/bin:/usr/sbin:/sbin TMPDIR="${TMPDIR:-/tmp}" sandbox-exec -p "(version 1)(allow default)
      (deny file-read* (subpath \"/opt/homebrew\") (subpath \"/usr/local\") (subpath \"/opt/local\") (subpath \"$ROOT\") (subpath \"$HOME/.nuget\") (subpath \"$HOME/.dotnet\"))" \
      "$CLEAN/$APP_NAME.app/Contents/MacOS/$(defaults read "$CLEAN/$APP_NAME.app/Contents/Info" CFBundleExecutable)" --update-self-test)" || { print -u2 "LỖI: app $RID không khởi động được trên máy không có Homebrew."; exit 1; }
    [ "$TESTED" = "$VERSION" ] || { print -u2 "LỖI: app $RID báo phiên bản '$TESTED', chờ '$VERSION'."; exit 1; }
    rm -rf "$CLEAN"
  fi
  rm -rf "$CHECK"
  AFTER_BYTES=$(du -sk "$OUT" 2>/dev/null | awk '{print $1}')
  echo "   bản này: ${AFTER_BYTES:-?} KiB"
  echo "   -> $OUT/$APP_NAME-$VERSION-$RID.zip (chữ ký còn nguyên sau khi giải nén)"
  echo "   -> $OUT/$APP_NAME-$VERSION-$RID.dmg (kéo vào Applications)"
done

echo "Xong."
