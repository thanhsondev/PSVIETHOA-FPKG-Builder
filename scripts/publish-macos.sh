#!/bin/zsh
# Đóng gói ứng dụng macOS (.app) + CLI cho Apple Silicon và Intel.
# Cách dùng:  scripts/publish-macos.sh [osx-arm64|osx-x64 ...]
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
APP_NAME="PSVIETHOA FPKG Builder"
BUNDLE_ID="vn.psviethoa.fpkgbuilder"
EXECUTABLE="PsViethoa.FpkgBuilder.App"
VERSION=$(grep -oE '<Version>[^<]+' "$ROOT/Directory.Build.props" | sed 's/<Version>//')
RIDS=("$@")
if [ ${#RIDS[@]} -eq 0 ]; then RIDS=(osx-arm64 osx-x64); fi

# Một tệp chạy (PublishSingleFile) + thư viện native cạnh nó: trong Contents/MacOS chỉ còn Mach-O, chữ ký nằm ngay trong tệp. Trước 3.4.0
# ~200 tệp .dll nằm rời ở đó: codesign phải ghi chữ ký của chúng vào thuộc tính mở rộng (xattr), `zip` bỏ mất, nên bản người dùng tải về
# luôn hỏng chữ ký ("code object is not signed at all") và macOS từ chối mở.
for RID in "${RIDS[@]}"; do
  OUT="$ROOT/dist/$RID"
  echo "==> Publish $RID -> $OUT"
  rm -rf "$OUT"
  mkdir -p "$OUT"

  dotnet publish "$ROOT/src/PsViethoa.FpkgBuilder.App/PsViethoa.FpkgBuilder.App.csproj" \
    -c Release -r "$RID" --self-contained true \
    -p:PublishReadyToRun=true -p:DebugType=none -p:UseAppHost=true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false \
    -o "$OUT/publish-app"

  dotnet publish "$ROOT/src/PsViethoa.FpkgBuilder.Cli/PsViethoa.FpkgBuilder.Cli.csproj" \
    -c Release -r "$RID" --self-contained true \
    -p:PublishReadyToRun=true -p:DebugType=none \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false \
    -o "$OUT/fpkg-cli"

  APP="$OUT/$APP_NAME.app"
  mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
  cp -R "$OUT/publish-app/." "$APP/Contents/MacOS/"
  cp "$ROOT/src/PsViethoa.FpkgBuilder.App/Assets/AppIcon.icns" "$APP/Contents/Resources/AppIcon.icns"

  # Thư viện chặn libcrypto (MacCryptoGuard) nạp thẳng từ trong app / cạnh fpkg-cli, không ghi ra máy người dùng.
  for DIR in "$APP/Contents/MacOS" "$OUT/fpkg-cli"; do
    cp "$ROOT/src/PsViethoa.FpkgBuilder.Core/Native/macos/libcrypto-guard.dylib" "$DIR/libcrypto-guard.dylib"
  done

  # SDK Sony (Publishing Tools 2.79 đã vá, bộ công cụ sdk-fpkg729-fix) + Wine x86-64 đã cắt gọn để chạy nó trên macOS.
  # fpkg-cli nằm cạnh .app nên tìm thấy cả hai trong Contents/Resources, không phải chép hai lần.
  cp -R "$ROOT/libs/sony-sdk" "$APP/Contents/Resources/sony-sdk"
  # Không dùng trong app: công cụ mạng metadata-recovery.exe (chưa ký) và script Windows của bộ công cụ — bớt thứ dễ bị báo nhầm.
  rm -rf "$APP/Contents/Resources/sony-sdk/"{metadata-recovery.exe,build-gui.bat,build-gui.ps1,build.bat,build-from-folder.ps1,scripts}
  WINE_DIR="$("$ROOT/scripts/fetch-wine.sh")"
  cp -R "$WINE_DIR" "$APP/Contents/Resources/wine"
  # PS4 PKG: PS4 Fake PKG Tools 3.87 (orbis-pub-cmd, 32-bit) — chạy qua cùng Wine (giữ thư viện i386).
  cp -R "$ROOT/libs/orbis-pub" "$APP/Contents/Resources/orbis-pub"

  cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>$APP_NAME</string>
  <key>CFBundleDisplayName</key><string>$APP_NAME</string>
  <key>CFBundleIdentifier</key><string>$BUNDLE_ID</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleExecutable</key><string>$EXECUTABLE</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.developer-tools</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSHumanReadableCopyright</key><string>© 2026 PSVIETHOA — Nguyễn Thanh Sơn &amp; Ngô Phi Phương · Main project: Drakmor (LibProsperoPkg)</string>
</dict>
</plist>
PLIST

  # Dọn tệp thừa TRƯỚC khi ký: ký xong mới xoá thì chữ ký hỏng vì thiếu tài nguyên đã niêm phong.
  find "$APP/Contents/MacOS" "$OUT/fpkg-cli" \( -name "*.pdb" -o -name "*.xml" \) -delete

  # Ký ad-hoc để macOS cho phép chạy (người dùng vẫn cần chuột phải > Mở lần đầu nếu tải qua mạng).
  for FILE in "$OUT/fpkg-cli"/*.dylib "$OUT/fpkg-cli/fpkg-cli"; do codesign --force --sign - "$FILE" 2>/dev/null; done
  codesign --force --deep --sign - "$APP" 2>/dev/null
  codesign --verify --deep --strict "$APP"
  rm -rf "$OUT/publish-app"

  (cd "$OUT" && rm -f "$APP_NAME-$VERSION-$RID.zip" && zip -qry "$APP_NAME-$VERSION-$RID.zip" "$APP_NAME.app" fpkg-cli)

  # Kiểm tra đúng thứ người dùng nhận được: giải nén lại tệp zip, chữ ký phải còn nguyên.
  CHECK="$OUT/verify"
  rm -rf "$CHECK" && mkdir -p "$CHECK"
  unzip -q "$OUT/$APP_NAME-$VERSION-$RID.zip" -d "$CHECK"
  codesign --verify --deep --strict "$CHECK/$APP_NAME.app"
  codesign --verify --strict "$CHECK/fpkg-cli/fpkg-cli"
  rm -rf "$CHECK"
  echo "   -> $OUT/$APP_NAME-$VERSION-$RID.zip (chữ ký còn nguyên sau khi giải nén)"
done

echo "Xong."
