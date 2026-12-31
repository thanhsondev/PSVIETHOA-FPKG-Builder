/* Bộ giải nén Kraken cho đúng những dạng mà kraken_enc.c ghi ra. Viết độc lập với bộ nén để làm phép thử: mỗi khối vừa nén được giải lại
 * và so với bản gốc trước khi ghi vào gói. Mọi truy cập đều kiểm tra biên. */
#include "fpkgfast.h"

typedef struct
{
    uint8_t lit[FF_CHUNK + 64];
    uint8_t cmd[FF_CHUNK + 64];
    uint8_t off[FF_CHUNK + 64];
    uint8_t len[FF_CHUNK + 64];
    int32_t offsets[FF_CHUNK];
    uint32_t escapes[512];
} decode_area;

int64_t ff_decoder_work_size(void) { return (int64_t)sizeof(decode_area); }

typedef struct { const uint8_t *p, *low, *high; uint64_t acc; int count; int backward; int overrun; } bit_reader;

static inline void fill(bit_reader *r)
{
    while (r->count <= 48)
    {
        uint8_t byte = 0;
        if (r->backward) { if (r->p > r->low) byte = *--r->p; else r->overrun += 8; }
        else { if (r->p < r->high) byte = *r->p++; else r->overrun += 8; }
        r->acc |= (uint64_t)byte << (56 - r->count);
        r->count += 8;
    }
}
static inline void reader_init(bit_reader *r, const uint8_t *low, const uint8_t *high, int backward)
{
    r->low = low; r->high = high; r->p = backward ? high : low; r->acc = 0; r->count = 0; r->backward = backward; r->overrun = 0;
    fill(r);
}
static inline uint32_t take(bit_reader *r, int bits)
{
    if (!bits) return 0;
    uint32_t v = (uint32_t)(r->acc >> (64 - bits));
    r->acc <<= bits;
    r->count -= bits;
    fill(r);
    return v;
}
static inline int take_zeros(bit_reader *r, int max)
{
    int n = r->acc ? __builtin_clzll(r->acc) : 64;
    if (n > max) return -1;
    r->acc <<= n;
    r->count -= n;
    fill(r);
    return n;
}
/* số bit đọc quá phần dữ liệu thật */
static inline int overran(const bit_reader *r) { return r->overrun > r->count; }


static int read_lengths(bit_reader *r, uint8_t length[256], int *single)
{
    memset(length, 0, 256);
    *single = -1;
    if (take(r, 1)) return -1; /* bảng kiểu mới không bao giờ được ghi */
    if (!take(r, 1))
    {
        int n = (int)take(r, 8);
        if (n == 0) return -1;
        if (n == 1) { *single = (int)take(r, 8); return 1; }
        int bits = (int)take(r, 3);
        if (bits > 4) return -1;
        for (int i = 0; i < n; i++)
        {
            int s = (int)take(r, 8), l = (int)take(r, bits) + 1;
            if (l > 11 || length[s]) return -1;
            length[s] = (uint8_t)l;
        }
        return n;
    }

    int fb = (int)take(r, 2), present = (int)take(r, 1), s = 0, n = 0, average = 32;
    while (s < 256)
    {
        if (!present)
        {
            int z = take_zeros(r, 7);
            if (z < 0) return -1;
            s += (int)take(r, z + 2) - 1;
            if (s >= 256) break;
        }
        present = 0;
        int z = take_zeros(r, 7);
        if (z < 0) return -1;
        int run = (int)take(r, z + 2) - 1;
        if (run <= 0 || s + run > 256) return -1;
        for (; run > 0; run--)
        {
            int q = take_zeros(r, 20 >> fb);
            if (q < 0) return -1;
            take(r, 1);
            uint32_t v = ((uint32_t)q << fb) | take(r, fb);
            int l = (int)((v >> 1) ^ (0u - (v & 1))) + ((average + 2) >> 2);
            if (l < 1 || l > 11) return -1;
            average = l + ((3 * average + 2) >> 2);
            length[s++] = (uint8_t)l;
            n++;
        }
    }
    return s == 256 && n >= 2 ? n : -1;
}

static int huff_read(const uint8_t *src, int size, uint8_t *dst, int count)
{
    bit_reader r;
    uint8_t length[256];
    int single;
    reader_init(&r, src, src + size, 0);
    int n = read_lengths(&r, length, &single);
    if (n < 1 || overran(&r)) return -1;
    if (n == 1) { memset(dst, single, (size_t)count); return 0; }
    /* vị trí byte sau phần đầu */
    int used_bits = (int)(r.p - src) * 8 + r.overrun - r.count;
    int at = (used_bits + 7) >> 3;
    if (at + 2 > size) return -1;

    uint16_t table[2048];
    uint32_t code = 0;
    int filled = 0;
    for (int l = 1; l <= 11; l++)
    {
        for (int s = 0; s < 256; s++)
        {
            if (length[s] != l) continue;
            uint32_t c = code++, rev = 0;
            for (int i = 0; i < l; i++) { rev = (rev << 1) | (c & 1); c >>= 1; }
            for (uint32_t k = rev; k < 2048; k += 1u << l) table[k] = (uint16_t)((l << 8) | s);
            filled += 2048 >> l;
        }
        code <<= 1;
    }
    if (filled != 2048) return -1;

    const uint8_t *a = src + at + 2, *end = src + size;
    int first = src[at] | (src[at + 1] << 8);
    if (first > end - a) return -1;
    /* Ba luồng bit: a đi tới trong phần đầu; m đi tới và b đi lùi, chung phần còn lại và gặp nhau ở giữa. Mỗi luồng được nạp trước quá chỗ
     * kết thúc của nó, nên cuối cùng phải đối chiếu số byte thật sự đã dùng. */
    const uint8_t *m0 = a + first, *a0 = a, *m = m0, *b = end;
    uint64_t xa = 0, xb = 0, xm = 0;
    int na = 0, nb = 0, nm = 0, i = 0, pad_a = 0, pad_b = 0, pad_m = 0;
#define NEXT(acc, bits) { uint16_t e = table[acc & 2047]; int l = e >> 8; acc >>= l; bits -= l; dst[i++] = (uint8_t)e; }
    while (i < count)
    {
        while (na <= 56) { if (a < m0) xa |= (uint64_t)*a++ << na; else pad_a += 8; na += 8; }
        while (nm <= 56) { if (m < end) xm |= (uint64_t)*m++ << nm; else pad_m += 8; nm += 8; }
        while (nb <= 56) { if (b > m0) xb |= (uint64_t)*--b << nb; else pad_b += 8; nb += 8; }
        if (count - i >= 15)
        {
            for (int k = 0; k < 5; k++) { NEXT(xa, na) NEXT(xb, nb) NEXT(xm, nm) }
            continue;
        }
        NEXT(xa, na) if (i >= count) break;
        NEXT(xb, nb) if (i >= count) break;
        NEXT(xm, nm)
    }
#undef NEXT
    int64_t used_a = ((a - a0) * 8 + pad_a - na + 7) >> 3;
    int64_t used_m = ((m - m0) * 8 + pad_m - nm + 7) >> 3;
    int64_t used_b = ((end - b) * 8 + pad_b - nb + 7) >> 3;
    return used_a == first && used_m + used_b == end - m0 ? 0 : -1;
}

static int read_array(const uint8_t **src, const uint8_t *end, uint8_t *dst, int capacity)
{
    const uint8_t *p = *src;
    if (end - p < 3) return -1;
    int type = (p[0] >> 4) & 7;
    if (type == 0)
    {
        int n;
        if (p[0] & 0x80) { n = ((p[0] << 8) | p[1]) & 0xFFF; p += 2; }
        else { n = (p[0] << 16) | (p[1] << 8) | p[2]; p += 3; if (n > 0x3FFFF) return -1; }
        if (n > capacity || n > end - p) return -1;
        memcpy(dst, p, (size_t)n);
        *src = p + n;
        return n;
    }
    if (type != 2 || (p[0] & 0x80) || end - p < 5) return -1;
    uint32_t v = ((uint32_t)p[1] << 24) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 8) | p[4];
    int packed = (int)(v & 0x3FFFF), n = (int)(((v >> 18) | ((uint32_t)p[0] << 14)) & 0x3FFFF) + 1;
    p += 5;
    if (packed >= n || packed > end - p || n > capacity) return -1;
    if (huff_read(p, packed, dst, n)) return -1;
    *src = p + packed;
    return n;
}

static int read_escape(bit_reader *r, uint32_t *value)
{
    int z = take_zeros(r, 12);
    if (z < 0) return -1;
    *value = take(r, z + 7) - 64;
    return 0;
}

static int decode_lz(const uint8_t *src, int size, int restart, int sub, uint8_t *base, int start, int count, decode_area *w)
{
    const uint8_t *p = src, *end = src + size;
    uint8_t *dst = base + start, *dst_end = dst + count, *window = restart ? dst : base;
    if (restart)
    {
        if (size < 8 || count < 8) return -1;
        memcpy(dst, p, 8);
        p += 8;
        dst += 8;
    }
    if (p >= end || (*p & 0xC0) != 0x80) return -1;
    int excess = *p++ & 0x3F;
    if (excess > 31) { if (p >= end) return -1; excess += *p++ * 32; }
    if (excess > end - p) return -1;
    const uint8_t *excess_at = end - excess;
    end = excess_at;
    int lits = read_array(&p, end, w->lit, FF_CHUNK);
    if (lits < 0) return -1;
    int cmds = read_array(&p, end, w->cmd, FF_CHUNK);
    if (cmds < 0 || p >= end || (*p & 0x80)) return -1;
    int offs = read_array(&p, end, w->off, cmds);
    if (offs < 0) return -1;
    int lens = read_array(&p, end, w->len, FF_CHUNK >> 2);
    if (lens < 0) return -1;

    bit_reader f, b;
    reader_init(&f, p, end, 0);
    reader_init(&b, p, end, 1);
    for (int i = 0; i < offs; i++)
    {
        int v = w->off[i];
        if (v >= 0xF0) return -1;
        int bits = (v >> 4) + 4;
        uint32_t extra = take((i & 1) ? &b : &f, bits);
        w->offsets[i] = (int32_t)((((1u << bits) + extra) << 4) + (uint32_t)(v & 15)) - 248;
    }
    if (overran(&f) || overran(&b)) return -1;

    int escapes = 0;
    for (int i = 0; i < lens; i++) escapes += w->len[i] == 255;
    if (escapes > 512) return -1;
    reader_init(&f, excess_at, excess_at + excess, 0);
    reader_init(&b, excess_at, excess_at + excess, 1);
    for (int i = 0; i < escapes; i++) if (read_escape((i & 1) ? &b : &f, &w->escapes[i])) return -1;
    if (overran(&f) || overran(&b)) return -1;

    int32_t recent[3] = {8, 8, 8}, last = 8;
    const uint8_t *lit = w->lit, *lit_end = lit + lits;
    int oi = 0, li = 0, ei = 0;
#define LENGTH(out) { if (li >= lens) return -1; out = w->len[li++]; if (out == 255) out += w->escapes[ei++]; }
    for (int i = 0; i < cmds; i++)
    {
        int c = w->cmd[i];
        uint32_t run = (uint32_t)c & 3, length = ((uint32_t)c >> 2) & 15;
        int index = c >> 6;
        if (run == 3) { LENGTH(run) run += 3; }
        if (length == 15) { LENGTH(length) length += 17; }
        else length += 2;
        if (run > (uint32_t)(lit_end - lit) || run > (uint32_t)(dst_end - dst)) return -1;
        if (sub) for (uint32_t k = 0; k < run; k++) { if (dst + k - last < window) return -1; dst[k] = (uint8_t)(lit[k] + dst[(int64_t)k - last]); }
        else memcpy(dst, lit, run);
        dst += run;
        lit += run;
        int32_t d;
        if (index == 3) { if (oi >= offs) return -1; d = w->offsets[oi++]; recent[2] = recent[1]; recent[1] = recent[0]; }
        else { d = recent[index]; if (index == 2) recent[2] = recent[1]; if (index >= 1) recent[1] = recent[0]; }
        recent[0] = d;
        last = d;
        if (d < 8 || d > dst - window || length > (uint32_t)(dst_end - dst)) return -1;
        const uint8_t *from = dst - d;
        uint32_t k = 0;
        for (; k + 8 <= length; k += 8) memcpy(dst + k, from + k, 8);
        for (; k < length; k++) dst[k] = from[k];
        dst += length;
    }
#undef LENGTH
    if (oi != offs || li != lens || ei != escapes || dst_end - dst != lit_end - lit) return -1;
    int64_t rest = dst_end - dst;
    if (sub) for (int64_t k = 0; k < rest; k++) dst[k] = (uint8_t)(lit[k] + dst[k - last]);
    else memcpy(dst, lit, (size_t)rest);
    return 0;
}

int32_t ff_kraken_decode(const uint8_t *src, int32_t size, int32_t flags, int32_t first_chunk_size, uint8_t *dst, int32_t dst_size, void *work)
{
    if (!src || !dst || !work || size <= 0 || dst_size <= 0 || dst_size > FF_BLOCK_MAX) return -1;
    int chunks = dst_size <= FF_CHUNK ? 1 : 2, at = 0;
    for (int i = 0; i < chunks; i++)
    {
        int start = i * FF_CHUNK, count = dst_size - start < FF_CHUNK ? dst_size - start : FF_CHUNK;
        int packed = chunks == 1 ? size : i == 0 ? first_chunk_size : size - first_chunk_size;
        int nibble = (flags >> (4 * i)) & 15;
        if (packed <= 0 || packed > size - at) return -1;
        if (packed == count) memcpy(dst + start, src + at, (size_t)count);
        else if (nibble & 2) { if (decode_lz(src + at, packed, (nibble & 4) != 0, nibble & 1, dst, start, count, (decode_area *)work)) return -2; }
        else
        {
            const uint8_t *p = src + at;
            uint8_t *out = ((decode_area *)work)->lit;
            if (read_array(&p, src + at + packed, out, count) != count || p != src + at + packed) return -3;
            memcpy(dst + start, out, (size_t)count);
        }
        at += packed;
    }
    return at == size ? 0 : -4;
}
