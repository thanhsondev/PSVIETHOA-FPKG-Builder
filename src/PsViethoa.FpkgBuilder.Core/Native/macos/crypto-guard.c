// Thư viện rỗng mang install name "libcrypto.dylib" (issue #20, #27).
//
// LibProsperoPkg (ProsperoSha3) dò OpenSSL để tính SHA3-256 trên macOS; ứng viên cuối cùng là "libcrypto.dylib" trần, dyld
// trỏ nó tới /usr/lib/libcrypto.dylib của hệ thống — bản đó gọi abort() khi bị ứng dụng bên ngoài nạp ("is loading libcrypto in an
// unsafe way"), nên trên Mac không cài Homebrew openssl@3 app sập ngay khi đọc gói. MacCryptoGuard nạp thư viện này trước bằng đường
// dẫn đầy đủ: mọi dlopen("libcrypto.dylib") sau đó nhận lại nó, không có hàm EVP nào nên engine bỏ qua và dùng SHA3 managed.
//
// Build lại: scripts/build-crypto-guard.sh (clang, universal x86_64 + arm64).
int psviethoa_crypto_guard(void) { return 0; }
