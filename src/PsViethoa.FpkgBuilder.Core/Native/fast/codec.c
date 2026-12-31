/* Nén có tự kiểm tra: khối nào giải lại không khớp thì lưu nguyên. */
#include "fpkgfast.h"
#if defined(__APPLE__)
#include <fcntl.h>
#endif

static int64_t mismatches;

static int64_t align64(int64_t v) { return (v + 63) & ~(int64_t)63; }

int32_t ff_version(void) { return FF_VERSION; }
int64_t ff_work_size(void) { return align64(ff_encoder_work_size()) + align64(ff_decoder_work_size()) + FF_BLOCK_MAX + 64; }
int64_t ff_mismatches(void) { return __atomic_load_n(&mismatches, __ATOMIC_RELAXED); }

int32_t ff_kraken_encode_checked(const uint8_t *src, int32_t size, uint8_t *dst, int32_t capacity, int32_t level, void *work, ff_block_info *info)
{
    int32_t packed = ff_kraken_encode(src, size, dst, capacity, level, work, info);
    if (packed <= 0) return packed;
    uint8_t *decoder = (uint8_t *)work + align64(ff_encoder_work_size());
    uint8_t *output = decoder + align64(ff_decoder_work_size());
    if (ff_kraken_decode(dst, packed, info->flags, info->first_chunk_size, output, size, decoder) == 0 && memcmp(output, src, (size_t)size) == 0) return packed;
    __atomic_fetch_add(&mismatches, 1, __ATOMIC_RELAXED);
    return 0;
}

void ff_uncached(int32_t descriptor)
{
#if defined(__APPLE__)
    fcntl(descriptor, F_NOCACHE, 1);
#else
    (void)descriptor;
#endif
}
