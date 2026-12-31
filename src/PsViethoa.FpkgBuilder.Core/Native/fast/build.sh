#!/bin/zsh
# Dựng thư viện tăng tốc cho macOS (arm64 + x86_64), Linux (x64, arm64) và Windows (x64) ngay trên máy Mac. Cần Xcode Command Line Tools;
# phần Linux cần thêm clang + lld của Homebrew (brew install llvm lld) và không cần sysroot. Kết quả nằm trong prebuilt/ (không dùng tên bin/: .gitignore bỏ qua) và được nhúng vào Core.dll.
set -euo pipefail
DIR="${0:A:h}"
OUT="$DIR/prebuilt"
SOURCES=("$DIR"/kraken_enc.c "$DIR"/kraken_dec.c "$DIR"/codec.c "$DIR"/sha3.c "$DIR"/sums.c "$DIR"/bc7.c)
FLAGS=(-std=c11 -O3 -ffp-contract=off -Wall -Wextra -fvisibility=hidden -fno-stack-protector)
mkdir -p "$OUT"

clang -dynamiclib -arch arm64 -arch x86_64 -mmacosx-version-min=11.0 "${FLAGS[@]}" \
  -install_name libcrypto.3.dylib -o "$OUT/libfpkgfast.dylib" "${SOURCES[@]}" "$DIR/evp.c" # tên này: xem evp.c
strip -x "$OUT/libfpkgfast.dylib"
codesign --force --sign - "$OUT/libfpkgfast.dylib"

LLVM="$(brew --prefix llvm 2>/dev/null)/bin/clang"
if [[ -x "$LLVM" ]] && command -v ld.lld >/dev/null; then
  for pair in x86_64:x64 aarch64:arm64; do
    "$LLVM" --target="${pair%%:*}-unknown-linux-gnu" -ffreestanding -DFF_NO_LIBC_HEADERS -fPIC -shared -nostdlib \
      -fuse-ld=lld -Wl,--build-id=none,-z,noexecstack,-s,-soname,libfpkgfast.so "${FLAGS[@]}" \
      -o "$OUT/libfpkgfast-linux-${pair##*:}.so" "${SOURCES[@]}"
  done
else
  echo "Bỏ qua Linux: thiếu clang của Homebrew hoặc ld.lld" >&2
fi

# Windows x64: chỉ để kiểm thử đối chiếu chạy được ở đó; ứng dụng trên Windows vẫn dùng công cụ của Sony và không mang tệp này theo.
if [[ -x "$LLVM" ]] && command -v lld-link >/dev/null; then
  WORK="$(mktemp -d)"
  for source in "${SOURCES[@]}" "$DIR/win.c"; do
    "$LLVM" --target=x86_64-pc-windows-msvc -ffreestanding -DFF_NO_LIBC_HEADERS -std=gnu11 "${FLAGS[@]:1}" -c "$source" -o "$WORK/${source:t:r}.obj"
  done
  lld-link /dll /noentry /nodefaultlib /noimplib /Brepro /out:"$OUT/fpkgfast-win-x64.dll" "$WORK"/*.obj
  rm -r "${WORK:?}"
fi
ls -l "$OUT"
