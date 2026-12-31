/* Thư viện tăng tốc của PSVIETHOA FPKG Builder: bộ nén Kraken (tập con "Reduced" mà PS5 giải được), bộ giải nén để tự kiểm tra
 * từng khối và SHA3-256. Mã viết riêng cho dự án này; không dùng libc ngoài memcpy/memset/memcmp để dựng chéo được cho Linux.
 * Mọi hàm đều chạy được đồng thời trên nhiều luồng, mỗi luồng một vùng nhớ làm việc. */
#ifndef FPKGFAST_H
#define FPKGFAST_H
#include <stddef.h>
#include <stdint.h>

/* Dựng chéo cho Linux không cần sysroot: chỉ khai báo ba hàm của libc mà tiến trình .NET luôn có sẵn. */
#if defined(FF_NO_LIBC_HEADERS)
void *memcpy(void *, const void *, size_t);
void *memset(void *, int, size_t);
int memcmp(const void *, const void *, size_t);
#else
#include <string.h>
#endif

#if defined(_WIN32)
#define FF_API __declspec(dllexport)
#else
#define FF_API __attribute__((visibility("default")))
#endif

#define FF_VERSION 6
#define FF_CHUNK 131072
#define FF_BLOCK_MAX 262144

/* Khối đã nén: một hoặc hai chunk 128 KiB nối nhau. flags giống boundary flags của NAPS (nibble thấp = chunk 0, nibble cao = chunk 1). */
typedef struct
{
    int32_t payload_size;
    int32_t first_chunk_size;
    int32_t flags;
    int32_t chunks;
} ff_block_info;

FF_API int32_t ff_version(void);

/* Vùng nhớ làm việc của một luồng: phần đầu cho bộ nén, phần sau cho bộ giải nén. */
FF_API int64_t ff_work_size(void);
int64_t ff_encoder_work_size(void);
int64_t ff_decoder_work_size(void);

/* Trả về số byte đã ghi vào dst, 0 = khối nên lưu nguyên (không đạt mức giảm 1/16 mà định dạng yêu cầu), < 0 = tham số sai. */
FF_API int32_t ff_kraken_encode(const uint8_t *src, int32_t size, uint8_t *dst, int32_t capacity, int32_t level, void *work, ff_block_info *info);

/* Giải nén một khối; 0 = đúng, < 0 = dữ liệu hỏng. work cần ff_work_size() byte. */
FF_API int32_t ff_kraken_decode(const uint8_t *src, int32_t size, int32_t flags, int32_t first_chunk_size, uint8_t *dst, int32_t dst_size, void *work);

/* Nén rồi giải lại ngay và so từng byte; sai thì trả về 0 (lưu nguyên, luôn hợp lệ) và tăng bộ đếm ff_mismatches. */
FF_API int32_t ff_kraken_encode_checked(const uint8_t *src, int32_t size, uint8_t *dst, int32_t capacity, int32_t level, void *work, ff_block_info *info);
FF_API int64_t ff_mismatches(void);

/* Hai tổng của một khối nội dung (≤ 256 KiB) mà naps_meta_18 ghi: out[0] = cột đầu của ihsh, out[1] = rhsh. */
FF_API void ff_block_sums(const uint8_t *data, int64_t size, uint64_t out[2]);

/* CRC-32C (Castagnoli). */
FF_API uint32_t ff_crc32c(const uint8_t *data, int64_t size);

/* Đọc/ghi tệp này không qua bộ đệm của hệ điều hành (chỉ macOS; nơi khác không làm gì). fcntl có tham số tuỳ biến nên C# không gọi thẳng được. */
FF_API void ff_uncached(int32_t descriptor);

/* Ảnh RGBA → các khối BC7 (chế độ 6) cho một đoạn hàng khối; nhiều luồng mã hoá các đoạn khác nhau cùng lúc. */
FF_API void ff_bc7_encode(const uint8_t *rgba, int32_t width, int32_t height, int32_t first_row, int32_t rows, uint8_t *dst);

void ff_sha3_absorb(uint64_t state[25], const uint8_t *data, size_t blocks);
FF_API void ff_sha3_256(const uint8_t *data, size_t size, uint8_t digest[32]);
/* Hai vùng nhớ cùng cỡ một lúc: trên ARM có lệnh SHA3 thì nhanh gấp đôi băm lần lượt. */
FF_API void ff_sha3_256_pair(const uint8_t *a, const uint8_t *b, size_t size, uint8_t digest_a[32], uint8_t digest_b[32]);
#endif
