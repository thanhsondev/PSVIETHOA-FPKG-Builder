/* Tổng kiểm tra nhỏ của khối nội dung và CRC-32C của sector. */
#include "fpkgfast.h"

/* sum += tổng byte, weighted += tổng của tổng chạy sau mỗi byte; chỉ cần đúng theo modulo 2^64. */
static void accumulate(const uint8_t *p, int64_t size, uint64_t *sum, uint64_t *weighted)
{
    enum { WIDTH = 16, ROWS = 128 }; /* đoạn 2 KiB: các tổng 32 bit không bao giờ tràn */
    while (size >= WIDTH)
    {
        int rows = size >= WIDTH * ROWS ? ROWS : (int)(size / WIDTH);
        uint32_t total = 0, prefix = 0, inner = 0;
        for (int r = 0; r < rows; r++, p += WIDTH)
        {
            uint32_t s = 0, w = 0;
            for (int i = 0; i < WIDTH; i++) { s += p[i]; w += (uint32_t)p[i] * (uint32_t)(WIDTH - i); }
            prefix += total;
            total += s;
            inner += w;
        }
        *weighted += (uint64_t)(rows * WIDTH) * *sum + (uint64_t)WIDTH * prefix + inner;
        *sum += total;
        size -= rows * WIDTH;
    }
    for (; size > 0; size--) { *sum += *p++; *weighted += *sum; }
}

/* Kiểu Adler: 64 KiB đầu tính bằng 64 bit, phần còn lại nối tiếp bằng 32 bit. */
void ff_block_sums(const uint8_t *data, int64_t size, uint64_t out[2])
{
    int64_t head = size < 65536 ? size : 65536;
    uint64_t sum = 0, weighted = 0;
    accumulate(data, head, &sum, &weighted);
    out[1] = sum ^ (weighted + (uint64_t)(65536 - head) * sum) << 25;
    accumulate(data + head, size - head, &sum, &weighted);
    out[0] = (uint32_t)sum | (uint64_t)((uint32_t)size + (uint32_t)weighted) << 32;
}

#if defined(__aarch64__)
#include <arm_acle.h>
#define CRC_TARGET __attribute__((target("crc")))
#define CRC8(c, v) __crc32cd(c, v)
#define CRC1(c, v) __crc32cb(c, v)
#elif defined(__x86_64__)
#include <nmmintrin.h>
#define CRC_TARGET __attribute__((target("sse4.2")))
#define CRC8(c, v) (uint32_t)_mm_crc32_u64(c, v)
#define CRC1(c, v) _mm_crc32_u8(c, v)
#endif

/* Mọi máy ARM64 và x64 mà .NET 10 chạy được đều có lệnh này. */
CRC_TARGET uint32_t ff_crc32c(const uint8_t *data, int64_t size)
{
    uint32_t crc = 0xFFFFFFFFu;
    for (; size >= 8; size -= 8, data += 8) { uint64_t v; memcpy(&v, data, 8); crc = CRC8(crc, v); }
    for (; size > 0; size--) crc = CRC1(crc, *data++);
    return ~crc;
}
