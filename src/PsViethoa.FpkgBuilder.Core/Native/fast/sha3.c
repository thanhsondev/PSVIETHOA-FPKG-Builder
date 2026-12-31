/* SHA3-256. ARM64 có lệnh SHA3 (mọi máy Apple Silicon, ARMv8.2+ trên Linux) dùng EOR3/RAX1/XAR/BCAX; nơi khác dùng bản C thường. */
#include "fpkgfast.h"

#define RATE 136

static const uint64_t round_constants[24] = {
    0x0000000000000001ull, 0x0000000000008082ull, 0x800000000000808aull, 0x8000000080008000ull, 0x000000000000808bull, 0x0000000080000001ull,
    0x8000000080008081ull, 0x8000000000008009ull, 0x000000000000008aull, 0x0000000000000088ull, 0x0000000080008009ull, 0x000000008000000aull,
    0x000000008000808bull, 0x800000000000008bull, 0x8000000000008089ull, 0x8000000000008003ull, 0x8000000000008002ull, 0x8000000000000080ull,
    0x000000000000800aull, 0x800000008000000aull, 0x8000000080008081ull, 0x8000000000008080ull, 0x0000000080000001ull, 0x8000000080008008ull,
};

static inline uint64_t rol(uint64_t v, int n) { return (v << n) | (v >> (64 - n)); }

static void permute_scalar(uint64_t s[25])
{
    static const int rho[24] = {1, 3, 6, 10, 15, 21, 28, 36, 45, 55, 2, 14, 27, 41, 56, 8, 25, 43, 62, 18, 39, 61, 20, 44};
    static const int pi[24] = {10, 7, 11, 17, 18, 3, 5, 16, 8, 21, 24, 4, 15, 23, 19, 13, 12, 2, 20, 14, 22, 9, 6, 1};
    for (int r = 0; r < 24; r++)
    {
        uint64_t c[5], t;
        for (int i = 0; i < 5; i++) c[i] = s[i] ^ s[i + 5] ^ s[i + 10] ^ s[i + 15] ^ s[i + 20];
        for (int i = 0; i < 5; i++)
        {
            t = c[(i + 4) % 5] ^ rol(c[(i + 1) % 5], 1);
            for (int j = 0; j < 25; j += 5) s[j + i] ^= t;
        }
        t = s[1];
        for (int i = 0; i < 24; i++) { uint64_t keep = s[pi[i]]; s[pi[i]] = rol(t, rho[i]); t = keep; }
        for (int j = 0; j < 25; j += 5)
        {
            uint64_t a = s[j], b = s[j + 1], d = s[j + 2], e = s[j + 3], f = s[j + 4];
            s[j] = a ^ (~b & d); s[j + 1] = b ^ (~d & e); s[j + 2] = d ^ (~e & f); s[j + 3] = e ^ (~f & a); s[j + 4] = f ^ (~a & b);
        }
        s[0] ^= round_constants[r];
    }
}

static void absorb_scalar(uint64_t s[25], const uint8_t *p, size_t blocks)
{
    for (; blocks; blocks--, p += RATE)
    {
        for (int i = 0; i < RATE / 8; i++) { uint64_t v; memcpy(&v, p + i * 8, 8); s[i] ^= v; }
        permute_scalar(s);
    }
}

#if defined(__aarch64__)
#include <arm_neon.h>
#if defined(__APPLE__)
static int has_sha3(void) { return 1; }
#elif defined(__linux__)
/* Đọc AT_HWCAP bằng getauxval (yếu: thư viện không liên kết cứng với libc). HWCAP_SHA3 = bit 17. */
extern unsigned long getauxval(unsigned long) __attribute__((weak));
static int has_sha3(void)
{
    static int cached = -1;
    if (cached < 0) cached = getauxval && (getauxval(16) >> 17 & 1);
    return cached;
}
#else
static int has_sha3(void) { return 0; }
#endif

__attribute__((target("sha3"), always_inline)) static inline void permute_neon(uint64x2_t s[25])
{
    for (int r = 0; r < 24; r++)
    {
        uint64x2_t c0 = veor3q_u64(veor3q_u64(s[0], s[5], s[10]), s[15], s[20]);
        uint64x2_t c1 = veor3q_u64(veor3q_u64(s[1], s[6], s[11]), s[16], s[21]);
        uint64x2_t c2 = veor3q_u64(veor3q_u64(s[2], s[7], s[12]), s[17], s[22]);
        uint64x2_t c3 = veor3q_u64(veor3q_u64(s[3], s[8], s[13]), s[18], s[23]);
        uint64x2_t c4 = veor3q_u64(veor3q_u64(s[4], s[9], s[14]), s[19], s[24]);
        uint64x2_t d0 = vrax1q_u64(c4, c1), d1 = vrax1q_u64(c0, c2), d2 = vrax1q_u64(c1, c3), d3 = vrax1q_u64(c2, c4), d4 = vrax1q_u64(c3, c0);
        uint64x2_t b0 = veorq_u64(s[0], d0);
        uint64x2_t b1 = vxarq_u64(s[6], d1, 20), b2 = vxarq_u64(s[12], d2, 21), b3 = vxarq_u64(s[18], d3, 43), b4 = vxarq_u64(s[24], d4, 50);
        uint64x2_t b5 = vxarq_u64(s[3], d3, 36), b6 = vxarq_u64(s[9], d4, 44), b7 = vxarq_u64(s[10], d0, 61), b8 = vxarq_u64(s[16], d1, 19), b9 = vxarq_u64(s[22], d2, 3);
        uint64x2_t b10 = vxarq_u64(s[1], d1, 63), b11 = vxarq_u64(s[7], d2, 58), b12 = vxarq_u64(s[13], d3, 39), b13 = vxarq_u64(s[19], d4, 56), b14 = vxarq_u64(s[20], d0, 46);
        uint64x2_t b15 = vxarq_u64(s[4], d4, 37), b16 = vxarq_u64(s[5], d0, 28), b17 = vxarq_u64(s[11], d1, 54), b18 = vxarq_u64(s[17], d2, 49), b19 = vxarq_u64(s[23], d3, 8);
        uint64x2_t b20 = vxarq_u64(s[2], d2, 2), b21 = vxarq_u64(s[8], d3, 9), b22 = vxarq_u64(s[14], d4, 25), b23 = vxarq_u64(s[15], d0, 23), b24 = vxarq_u64(s[21], d1, 62);
        s[0] = veorq_u64(vbcaxq_u64(b0, b2, b1), vdupq_n_u64(round_constants[r]));
        s[1] = vbcaxq_u64(b1, b3, b2); s[2] = vbcaxq_u64(b2, b4, b3); s[3] = vbcaxq_u64(b3, b0, b4); s[4] = vbcaxq_u64(b4, b1, b0);
        s[5] = vbcaxq_u64(b5, b7, b6); s[6] = vbcaxq_u64(b6, b8, b7); s[7] = vbcaxq_u64(b7, b9, b8); s[8] = vbcaxq_u64(b8, b5, b9); s[9] = vbcaxq_u64(b9, b6, b5);
        s[10] = vbcaxq_u64(b10, b12, b11); s[11] = vbcaxq_u64(b11, b13, b12); s[12] = vbcaxq_u64(b12, b14, b13); s[13] = vbcaxq_u64(b13, b10, b14); s[14] = vbcaxq_u64(b14, b11, b10);
        s[15] = vbcaxq_u64(b15, b17, b16); s[16] = vbcaxq_u64(b16, b18, b17); s[17] = vbcaxq_u64(b17, b19, b18); s[18] = vbcaxq_u64(b18, b15, b19); s[19] = vbcaxq_u64(b19, b16, b15);
        s[20] = vbcaxq_u64(b20, b22, b21); s[21] = vbcaxq_u64(b21, b23, b22); s[22] = vbcaxq_u64(b22, b24, b23); s[23] = vbcaxq_u64(b23, b20, b24); s[24] = vbcaxq_u64(b24, b21, b20);
    }
}

__attribute__((target("sha3"))) static void absorb_neon(uint64_t state[25], const uint8_t *p, size_t blocks)
{
    uint64x2_t s[25];
    for (int i = 0; i < 25; i++) s[i] = vdupq_n_u64(state[i]);
    for (; blocks; blocks--, p += RATE)
    {
        for (int i = 0; i < RATE / 8; i++) { uint64_t v; memcpy(&v, p + i * 8, 8); s[i] = veorq_u64(s[i], vdupq_n_u64(v)); }
        permute_neon(s);
    }
    for (int i = 0; i < 25; i++) state[i] = vgetq_lane_u64(s[i], 0);
}

/* Hai thông điệp cùng độ dài một lúc: mỗi thanh ghi 128 bit chở một làn của từng thông điệp, thời gian như băm một. */
__attribute__((target("sha3"))) static void sha3_pair(const uint8_t *a, const uint8_t *b, size_t size, uint8_t digest_a[32], uint8_t digest_b[32])
{
    uint64x2_t s[25];
    for (int i = 0; i < 25; i++) s[i] = vdupq_n_u64(0);
    size_t blocks = size / RATE, rest = size - blocks * RATE;
    for (size_t k = 0; k < blocks; k++, a += RATE, b += RATE)
    {
        for (int i = 0; i + 1 < RATE / 8; i += 2)
        {
            uint64x2_t x = vreinterpretq_u64_u8(vld1q_u8(a + i * 8)), y = vreinterpretq_u64_u8(vld1q_u8(b + i * 8));
            s[i] = veorq_u64(s[i], vzip1q_u64(x, y));
            s[i + 1] = veorq_u64(s[i + 1], vzip2q_u64(x, y));
        }
        s[16] = veorq_u64(s[16], vcombine_u64(vreinterpret_u64_u8(vld1_u8(a + 128)), vreinterpret_u64_u8(vld1_u8(b + 128))));
        permute_neon(s);
    }
    uint8_t last[2][RATE] = {{0}};
    if (rest) { memcpy(last[0], a, rest); memcpy(last[1], b, rest); }
    for (int i = 0; i < 2; i++) { last[i][rest] = 0x06; last[i][RATE - 1] |= 0x80; }
    for (int i = 0; i < RATE / 8; i++) s[i] = veorq_u64(s[i], vcombine_u64(vreinterpret_u64_u8(vld1_u8(last[0] + i * 8)), vreinterpret_u64_u8(vld1_u8(last[1] + i * 8))));
    permute_neon(s);
    for (int i = 0; i < 4; i++) { vst1q_lane_u64((uint64_t *)(void *)(digest_a + i * 8), s[i], 0); vst1q_lane_u64((uint64_t *)(void *)(digest_b + i * 8), s[i], 1); }
}
#else
static int has_sha3(void) { return 0; }
static void absorb_neon(uint64_t s[25], const uint8_t *p, size_t blocks) { absorb_scalar(s, p, blocks); }
static void sha3_pair(const uint8_t *a, const uint8_t *b, size_t size, uint8_t digest_a[32], uint8_t digest_b[32]) { ff_sha3_256(a, size, digest_a); ff_sha3_256(b, size, digest_b); }
#endif

void ff_sha3_absorb(uint64_t s[25], const uint8_t *p, size_t blocks) { if (has_sha3()) absorb_neon(s, p, blocks); else absorb_scalar(s, p, blocks); }

void ff_sha3_256(const uint8_t *data, size_t size, uint8_t digest[32])
{
    uint64_t s[25] = {0};
    size_t blocks = size / RATE;
    ff_sha3_absorb(s, data, blocks);
    uint8_t last[RATE] = {0};
    size_t rest = size - blocks * RATE;
    if (rest) memcpy(last, data + blocks * RATE, rest);
    last[rest] = 0x06;
    last[RATE - 1] |= 0x80;
    ff_sha3_absorb(s, last, 1);
    memcpy(digest, s, 32);
}

void ff_sha3_256_pair(const uint8_t *a, const uint8_t *b, size_t size, uint8_t digest_a[32], uint8_t digest_b[32])
{
    if (has_sha3()) { sha3_pair(a, b, size, digest_a, digest_b); return; }
    ff_sha3_256(a, size, digest_a);
    ff_sha3_256(b, size, digest_b);
}
