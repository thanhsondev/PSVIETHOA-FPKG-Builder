/* Chỉ macOS: sáu hàm EVP mà ProsperoSha3 của LibProsperoPkg tìm trong OpenSSL để băm SHA3-256. .NET trên macOS không có SHA3, nên máy không cài
 * openssl@3 của Homebrew (gần như mọi người dùng) phải băm bằng mã .NET, chậm hơn nhiều lần. Thư viện này có install name
 * "libcrypto.3.dylib": đã nạp sẵn thì dlopen cùng tên của engine trả về chính nó. Không phải OpenSSL và không thay OpenSSL cho việc nào khác. */
#include "fpkgfast.h"

#if defined(__APPLE__)
#include <stdlib.h>

#define RATE 136

typedef struct { uint64_t state[25]; uint8_t buffer[RATE]; size_t used; } sha3_context;

static const int sha3_marker = 256;

FF_API void *EVP_MD_CTX_new(void) { return calloc(1, sizeof(sha3_context)); }
FF_API void EVP_MD_CTX_free(void *context) { free(context); }
FF_API const void *EVP_sha3_256(void) { return &sha3_marker; }

FF_API int EVP_DigestInit_ex(void *context, const void *type, void *engine)
{
    (void)engine;
    if (!context || (type && type != &sha3_marker)) return 0;
    memset(context, 0, sizeof(sha3_context));
    return 1;
}

FF_API int EVP_DigestUpdate(void *context, const void *data, size_t size)
{
    sha3_context *c = (sha3_context *)context;
    const uint8_t *p = (const uint8_t *)data;
    if (!c || (!p && size)) return 0;
    if (c->used)
    {
        size_t part = RATE - c->used < size ? RATE - c->used : size;
        memcpy(c->buffer + c->used, p, part);
        c->used += part; p += part; size -= part;
        if (c->used < RATE) return 1;
        ff_sha3_absorb(c->state, c->buffer, 1);
        c->used = 0;
    }
    if (size >= RATE) { ff_sha3_absorb(c->state, p, size / RATE); p += size / RATE * RATE; size %= RATE; }
    if (size) memcpy(c->buffer, p, size);
    c->used = size;
    return 1;
}

FF_API int EVP_DigestFinal_ex(void *context, unsigned char *digest, unsigned int *length)
{
    sha3_context *c = (sha3_context *)context;
    if (!c || !digest) return 0;
    memset(c->buffer + c->used, 0, RATE - c->used);
    c->buffer[c->used] = 0x06;
    c->buffer[RATE - 1] |= 0x80;
    ff_sha3_absorb(c->state, c->buffer, 1);
    memcpy(digest, c->state, 32);
    if (length) *length = 32;
    return 1;
}
#endif
