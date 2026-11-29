#!/bin/zsh
# Build lại thư viện chặn libcrypto của macOS (xem src/PsViethoa.FpkgBuilder.Core/Native/macos/crypto-guard.c).
# Cần Xcode Command Line Tools. Kết quả được nhúng vào Core.dll (MacCryptoGuard giải ra khi chạy).
set -euo pipefail
ROOT="${0:A:h:h}"
DIR="$ROOT/src/PsViethoa.FpkgBuilder.Core/Native/macos"
clang -dynamiclib -arch x86_64 -arch arm64 -mmacosx-version-min=11.0 -Os \
  -install_name libcrypto.dylib -o "$DIR/libcrypto-guard.dylib" "$DIR/crypto-guard.c"
codesign --force --sign - "$DIR/libcrypto-guard.dylib"
file "$DIR/libcrypto-guard.dylib"
