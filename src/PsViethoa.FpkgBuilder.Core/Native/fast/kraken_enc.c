/* Bộ nén Kraken. Chỉ dùng những dạng mà bộ giải nén rút gọn của PS5 nhận: mảng thô, mảng Huffman 3 luồng (loại 2, mã dài tối đa 11 bit),
 * offset kiểu cổ điển (< 0xF0), độ dài dư ở vùng riêng cuối chunk. */
#include "fpkgfast.h"

#define ROW_BITS 14
#define ROWS (1 << ROW_BITS) /* mỗi hàng giữ ROW vị trí mới nhất cùng mã băm, kèm nhãn 8 bit để lọc bằng một phép so vectơ */
#define ROW 16
#define PROBE_BITS 14
#define PROBE_SIZE (1 << PROBE_BITS)
#define LONG_BITS 15
#define LONG_SIZE (1 << LONG_BITS)
#define SHORT_BITS 14
#define SHORT_SIZE (1 << SHORT_BITS)
#define SHORT_REACH 8192 /* khớp 3 byte xa hơn thế này tốn hơn chính 3 ký tự đó */
#define MIN_DISTANCE 8
#define SEED 8
#define TAIL_MATCH 8
#define TAIL_START 16
#define MAX_CODE 11
#define MAX_CMDS (FF_CHUNK / 2)
#define MAX_ESCAPES 600
#define HOPELESS_SHIFT 5 /* phân tích tối ưu bớt được nhiều nhất chừng 1/32 so với phân tích lười */
#define PRELUDE_DEPTH 4 /* lượt lười đứng trước phân tích tối ưu chỉ để lấy giá: tìm nông, nhìn trước một bước là đủ */
#define PRUNE (14 * 256)
#define DELTA_SAMPLES 12 /* đoạn 1 KiB */

typedef struct
{
    int32_t lit_start;
    int32_t lit_len;
    int32_t match_len;
    int32_t distance;
    int32_t index;
} command;

/* Cách rẻ nhất tới một vị trí ngay sau một khớp (phân tích tối ưu); giá nằm riêng ở work_area.costs. */
typedef struct
{
    int32_t recent[3];
    int32_t literals; /* số ký tự giữa trạng thái trước và khớp */
    int32_t length;
    int32_t index;    /* < 0: điểm xuất phát */
} arrival;

typedef struct
{
    uint8_t tags[ROWS][ROW];
    int32_t places[ROWS][ROW];
    uint8_t newest[ROWS];
    int32_t head_long[LONG_SIZE];
    int32_t probe[PROBE_SIZE];
    command commands[MAX_CMDS];
    uint8_t lit_raw[FF_CHUNK + 64];
    uint8_t lit_sub[FF_CHUNK + 64];
    uint8_t tokens[MAX_CMDS + 64];
    uint8_t offs[MAX_CMDS + 64];
    uint8_t lens[MAX_CMDS * 2 + 64];
    uint32_t escapes[MAX_ESCAPES];
    uint8_t bits_a[FF_CHUNK * 2];
    uint8_t bits_b[FF_CHUNK * 2];
    uint8_t chunk[FF_CHUNK * 2 + 4096];
    uint8_t whole[FF_CHUNK * 2 + 4096];
    uint8_t better[FF_CHUNK * 2 + 4096];
    uint8_t store[2][FF_CHUNK + 4096];
    int32_t costs[FF_CHUNK + 1];
    arrival arrivals[FF_CHUNK + 1];
    int32_t head_short[SHORT_SIZE];
} work_area;

int64_t ff_encoder_work_size(void) { return (int64_t)sizeof(work_area); }

static inline uint32_t rd32(const uint8_t *p) { uint32_t v; memcpy(&v, p, 4); return v; }
static inline uint64_t rd64(const uint8_t *p) { uint64_t v; memcpy(&v, p, 8); return v; }
static inline void wr64(uint8_t *p, uint64_t v) { memcpy(p, &v, 8); }
static inline int ilog2(uint32_t v) { return 31 - __builtin_clz(v); }

/* ---------- ghi bit MSB trước (offset, độ dài, bảng độ dài mã) ---------- */

typedef struct
{
    uint8_t *start;
    uint8_t *p;
    uint64_t acc;
    int count;
} msb_writer;

static inline void msb_init(msb_writer *w, uint8_t *p) { w->start = w->p = p; w->acc = 0; w->count = 0; }

static inline void msb_put(msb_writer *w, uint32_t value, int bits)
{
    w->acc = (w->acc << bits) | value;
    w->count += bits;
    while (w->count >= 8)
    {
        w->count -= 8;
        *w->p++ = (uint8_t)(w->acc >> w->count);
    }
}

static inline int msb_finish(msb_writer *w)
{
    if (w->count > 0)
    {
        *w->p++ = (uint8_t)(w->acc << (8 - w->count));
        w->count = 0;
    }
    return (int)(w->p - w->start);
}

/* ---------- Huffman ---------- */

typedef struct
{
    uint32_t freq[256];
    uint8_t length[256];
    uint16_t code[256];
    uint8_t header[400];
    int header_size;
    int symbols;
    int single;
} huff_table;

static void histogram(const uint8_t *data, int size, uint32_t freq[256])
{
    uint32_t t[4][256];
    memset(t, 0, sizeof(t));
    int i = 0;
    for (; i + 8 <= size; i += 8)
    {
        uint64_t v = rd64(data + i);
        t[0][v & 255]++; t[1][(v >> 8) & 255]++; t[2][(v >> 16) & 255]++; t[3][(v >> 24) & 255]++;
        t[0][(v >> 32) & 255]++; t[1][(v >> 40) & 255]++; t[2][(v >> 48) & 255]++; t[3][v >> 56]++;
    }
    for (; i < size; i++) t[0][data[i]]++;
    for (int s = 0; s < 256; s++) freq[s] = t[0][s] + t[1][s] + t[2][s] + t[3][s];
}

/* log2 xấp xỉ, 8 bit phần lẻ. */
static inline uint32_t log2_fixed(uint32_t v)
{
    int e = ilog2(v);
    uint32_t m = e >= 8 ? (v >> (e - 8)) & 255 : (v << (8 - e)) & 255;
    /* bù cong: log2(1+x) ~ x + 0.344 x (1-x) */
    return (uint32_t)(e << 8) + m + ((m * (256 - m) * 88) >> 16);
}

/* Entropy bậc 0 tính bằng bit. */
static uint32_t entropy_bits(const uint32_t freq[256], int total)
{
    if (total <= 0) return 0;
    uint64_t sum = 0;
    for (int s = 0; s < 256; s++) if (freq[s]) sum += (uint64_t)freq[s] * log2_fixed(freq[s]);
    uint64_t all = (uint64_t)total * log2_fixed((uint32_t)total);
    return all > sum ? (uint32_t)((all - sum) >> 8) : 0;
}

static void sort_by_freq(uint32_t *key, int n)
{
    /* key = freq << 8 | symbol; sắp xếp cơ số 2 lượt 9 bit trên phần freq (freq < 2^18). */
    uint32_t tmp[256];
    uint16_t count[513];
    for (int shift = 8; shift < 26; shift += 9)
    {
        memset(count, 0, sizeof(count));
        for (int i = 0; i < n; i++) count[((key[i] >> shift) & 511) + 1]++;
        for (int i = 0; i < 512; i++) count[i + 1] = (uint16_t)(count[i + 1] + count[i]);
        for (int i = 0; i < n; i++) tmp[count[(key[i] >> shift) & 511]++] = key[i];
        memcpy(key, tmp, (size_t)n * 4);
    }
}

/* Độ dài mã Huffman giới hạn 11 bit: cây tối ưu tại chỗ, rồi dồn các mã quá dài và trả phần dư cho ký hiệu dày nhất. */
static int build_lengths(huff_table *h)
{
    uint32_t key[256];
    int n = 0;
    for (int s = 0; s < 256; s++) if (h->freq[s]) key[n++] = (h->freq[s] << 8) | (uint32_t)s;
    h->symbols = n;
    if (n < 2) return n;
    sort_by_freq(key, n);

    uint32_t a[256];
    for (int i = 0; i < n; i++) a[i] = key[i] >> 8;
    /* Moffat–Katajainen */
    a[0] += a[1];
    int root = 0, leaf = 2;
    for (int next = 1; next < n - 1; next++)
    {
        if (leaf >= n || a[root] < a[leaf]) { a[next] = a[root]; a[root++] = (uint32_t)next; }
        else a[next] = a[leaf++];
        if (leaf >= n || (root < next && a[root] < a[leaf])) { a[next] += a[root]; a[root++] = (uint32_t)next; }
        else a[next] += a[leaf++];
    }
    a[n - 2] = 0;
    for (int next = n - 3; next >= 0; next--) a[next] = a[a[next]] + 1;
    int avail = 1, used = 0, depth = 0;
    root = n - 2;
    int next = n - 1;
    while (avail > 0)
    {
        while (root >= 0 && (int)a[root] == depth) { used++; root--; }
        while (avail > used) { a[next--] = (uint32_t)depth; avail--; }
        avail = 2 * used;
        depth++;
        used = 0;
    }

    if (a[0] > MAX_CODE)
    {
        /* a[] giảm dần theo tần suất tăng dần: a[0] dài nhất. */
        int32_t kraft = 0;
        for (int i = 0; i < n; i++)
        {
            if (a[i] > MAX_CODE) a[i] = MAX_CODE;
            kraft += 1 << (MAX_CODE - a[i]);
        }
        int32_t over = kraft - (1 << MAX_CODE);
        while (over > 0)
        {
            /* kéo dài mã của ký hiệu hiếm nhất còn < 11 bit */
            int i = 0;
            while (i < n && a[i] >= MAX_CODE) i++;
            if (i >= n) return -1;
            /* chọn trong nhóm cùng độ dài: phần tử đầu là hiếm nhất */
            over -= 1 << (MAX_CODE - a[i] - 1);
            a[i]++;
        }
        /* trả lại phần thừa cho ký hiệu dày nhất vừa đủ */
        for (int i = n - 1; i >= 0 && over < 0; i--)
        {
            while (a[i] > 1 && (1 << (MAX_CODE - a[i])) <= -over)
            {
                over += 1 << (MAX_CODE - a[i]);
                a[i]--;
            }
        }
        if (over != 0) return -1;
    }

    memset(h->length, 0, sizeof(h->length));
    for (int i = 0; i < n; i++) h->length[key[i] & 255] = (uint8_t)a[i];
    return n;
}

static void gamma_put(msb_writer *w, int value) { msb_put(w, (uint32_t)value, 2 * (ilog2((uint32_t)value) + 1) - 2); }

/* Bảng độ dài mã dạng "cũ": < 5 ký hiệu thì liệt kê, còn lại mã Golomb–Rice của sai số dự đoán, thử 4 giá trị số bit cố định. */
static int build_header(huff_table *h)
{
    const uint8_t *len = h->length;
    msb_writer w;
    if (h->symbols < 5)
    {
        int max = 0;
        for (int s = 0; s < 256; s++) if (len[s] > max) max = len[s];
        int bits = max <= 1 ? 0 : ilog2((uint32_t)(max - 1)) + 1;
        msb_init(&w, h->header);
        msb_put(&w, 0, 2);
        msb_put(&w, (uint32_t)h->symbols, 8);
        msb_put(&w, (uint32_t)bits, 3);
        for (int s = 0; s < 256; s++)
        {
            if (!len[s]) continue;
            msb_put(&w, (uint32_t)s, 8);
            if (bits) msb_put(&w, (uint32_t)(len[s] - 1), bits);
        }
        h->header_size = msb_finish(&w);
        return 1;
    }

    /* Tính sẵn sai số một lần, chọn số bit cố định rẻ nhất rồi mới ghi. */
    uint32_t residual[256];
    int average = 32, cost[4] = {0, 0, 0, 0}, bad[4] = {0, 0, 0, 0};
    for (int s = 0; s < 256; s++)
    {
        if (!len[s]) continue;
        int delta = len[s] - ((average + 2) >> 2);
        uint32_t z = ((uint32_t)delta << 1) ^ (uint32_t)(delta >> 31);
        residual[s] = z;
        for (int fb = 0; fb < 4; fb++)
        {
            int zeros = (int)(z >> fb);
            if (zeros > (20 >> fb)) bad[fb] = 1;
            cost[fb] += zeros + 1 + fb;
        }
        average = len[s] + ((3 * average + 2) >> 2);
    }
    int best = -1;
    for (int fb = 0; fb < 4; fb++) if (!bad[fb] && (best < 0 || cost[fb] < cost[best])) best = fb;
    if (best < 0) return 0;

    int skip = len[0] != 0;
    msb_init(&w, h->header);
    msb_put(&w, 1, 2);
    msb_put(&w, (uint32_t)best, 2);
    msb_put(&w, (uint32_t)skip, 1);
    int previous = 0, first = 1, s = 0;
    while (s < 256)
    {
        if (!len[s]) { s++; continue; }
        int end = s;
        while (end < 256 && len[end]) end++;
        if (!(first && skip)) gamma_put(&w, s - previous + 1);
        first = 0;
        gamma_put(&w, end - s + 1);
        for (; s < end; s++)
        {
            int zeros = (int)(residual[s] >> best);
            msb_put(&w, 1, zeros + 1);
            if (best) msb_put(&w, residual[s] & ((1u << best) - 1), best);
        }
        previous = end;
    }
    if (previous < 256) gamma_put(&w, 256 - previous + 1);
    h->header_size = msb_finish(&w);
    return 1;
}

static void build_codes(huff_table *h)
{
    uint32_t count[MAX_CODE + 2] = {0}, next[MAX_CODE + 2];
    for (int s = 0; s < 256; s++) count[h->length[s]]++;
    count[0] = 0;
    uint32_t code = 0;
    for (int l = 1; l <= MAX_CODE; l++) { code = (code + count[l - 1]) << 1; next[l] = code; }
    for (int s = 0; s < 256; s++)
    {
        int l = h->length[s];
        if (!l) { h->code[s] = 0; continue; }
        uint32_t c = next[l]++, r = 0;
        for (int i = 0; i < l; i++) { r = (r << 1) | (c & 1); c >>= 1; }
        h->code[s] = (uint16_t)r;
    }
}

/* Chuẩn bị bảng; trả về cỡ ước tính của mảng nén (cả đầu 5 byte), hoặc INT32_MAX khi không biểu diễn được. */
static int huff_prepare(huff_table *h)
{
    h->single = 0;
    int n = build_lengths(h);
    if (n == 1) { h->single = 1; return 8; }
    if (n < 2 || !build_header(h)) return INT32_MAX;
    uint64_t bits = 0;
    for (int s = 0; s < 256; s++) bits += (uint64_t)h->freq[s] * h->length[s];
    build_codes(h);
    return (int)((bits + 7) >> 3) + 10 + h->header_size;
}

typedef struct { uint8_t *p; uint64_t acc; int count; } lsb_writer;

static inline void lsb_put(lsb_writer *w, uint32_t code, int bits) { w->acc |= (uint64_t)code << w->count; w->count += bits; }
static inline void lsb_flush(lsb_writer *w)
{
    wr64(w->p, w->acc);
    int bytes = w->count >> 3;
    w->p += bytes;
    w->acc >>= bytes * 8;
    w->count &= 7;
}
static inline uint8_t *lsb_finish(lsb_writer *w) { lsb_flush(w); if (w->count) *w->p++ = (uint8_t)w->acc; return w->p; }

static int huff_write(const huff_table *h, const uint8_t *data, int size, uint8_t *dst, uint8_t *scratch)
{
    if (h->single)
    {
        uint8_t symbol = data[0];
        uint32_t v = 3u | ((uint32_t)((size - 1) & 0x3FFF) << 18);
        dst[0] = (uint8_t)(0x20 | ((size - 1) >> 14));
        dst[1] = (uint8_t)(v >> 24); dst[2] = (uint8_t)(v >> 16); dst[3] = (uint8_t)(v >> 8); dst[4] = (uint8_t)v;
        dst[5] = 0; dst[6] = (uint8_t)((symbol >> 2) | 0x40); dst[7] = (uint8_t)(symbol << 6);
        return 8;
    }

    uint32_t table[256];
    for (int s = 0; s < 256; s++) table[s] = (uint32_t)h->code[s] | ((uint32_t)h->length[s] << 16);
    uint8_t *body = dst + 5;
    memcpy(body, h->header, (size_t)h->header_size);
    uint8_t *q = body + h->header_size;
    uint8_t *size_at = q;
    q += 2;
    /* luồng 0 ghi thẳng, luồng 1 và 2 ghi vào vùng tạm */
    uint8_t *s1 = scratch, *s2 = scratch + FF_CHUNK;
    lsb_writer a = {q, 0, 0}, b = {s1, 0, 0}, c = {s2, 0, 0};
    int i = 0;
    for (; i + 12 <= size; i += 12)
    {
#define EMIT3(k) { uint32_t x = table[data[i + k]], y = table[data[i + k + 1]], z = table[data[i + k + 2]]; \
        lsb_put(&a, x & 0xFFFF, (int)(x >> 16)); lsb_put(&b, y & 0xFFFF, (int)(y >> 16)); lsb_put(&c, z & 0xFFFF, (int)(z >> 16)); }
        EMIT3(0) EMIT3(3) EMIT3(6) EMIT3(9)
#undef EMIT3
        lsb_flush(&a); lsb_flush(&b); lsb_flush(&c);
    }
    for (; i < size; i++)
    {
        uint32_t x = table[data[i]];
        lsb_writer *w = i % 3 == 0 ? &a : i % 3 == 1 ? &b : &c;
        lsb_put(w, x & 0xFFFF, (int)(x >> 16));
        lsb_flush(w);
    }
    int na = (int)(lsb_finish(&a) - q);
    int nb = (int)(lsb_finish(&b) - s1);
    int nc = (int)(lsb_finish(&c) - s2);
    if (na > 65535) return 0;
    size_at[0] = (uint8_t)na; size_at[1] = (uint8_t)(na >> 8);
    q += na;
    memcpy(q, s2, (size_t)nc);
    q += nc;
    for (int k = 0; k < nb; k++) q[k] = s1[nb - 1 - k];
    q += nb;
    int packed = (int)(q - body);
    uint32_t v = (uint32_t)packed | ((uint32_t)((size - 1) & 0x3FFF) << 18);
    dst[0] = (uint8_t)(0x20 | ((size - 1) >> 14));
    dst[1] = (uint8_t)(v >> 24); dst[2] = (uint8_t)(v >> 16); dst[3] = (uint8_t)(v >> 8); dst[4] = (uint8_t)v;
    return 5 + packed;
}

static int raw_write(const uint8_t *data, int size, uint8_t *dst)
{
    dst[0] = (uint8_t)(size >> 16); dst[1] = (uint8_t)(size >> 8); dst[2] = (uint8_t)size;
    memcpy(dst + 3, data, (size_t)size);
    return size + 3;
}

/* Ghi một mảng ở dạng nhỏ hơn. Mảng ngắn hoặc lợi quá ít thì để thô: PS5 giải mảng thô nhanh hơn. */
static int array_write(const uint8_t *data, int size, uint8_t *dst, huff_table *h, int counted, uint8_t *scratch)
{
    if (size > 32)
    {
        if (!counted) histogram(data, size, h->freq);
        int estimate = huff_prepare(h);
        if (estimate != INT32_MAX && estimate + 6 + (size >> 6) < size)
        {
            int written = huff_write(h, data, size, dst, scratch);
            if (written > 0 && written < size) return written;
        }
    }
    return raw_write(data, size, dst);
}

/* ---------- tìm khớp ---------- */

static inline uint32_t hash4(const uint8_t *p, int bits) { return (rd32(p) * 2654435761u) >> (32 - bits); }
static inline uint32_t hash3(const uint8_t *p) { return ((rd32(p) << 8) * 2654435761u) >> (32 - SHORT_BITS); }
static inline uint32_t hash8(const uint8_t *p) { return (uint32_t)((rd64(p) * 0x9E3779B97F4A7C15ull) >> (64 - LONG_BITS)); }

static inline int match_length(const uint8_t *a, const uint8_t *b, const uint8_t *limit)
{
    const uint8_t *start = a;
    while (a + 8 <= limit)
    {
        uint64_t x = rd64(a) ^ rd64(b);
        if (x) return (int)(a - start) + (__builtin_ctzll(x) >> 3);
        a += 8; b += 8;
    }
    while (a < limit && *a == *b) { a++; b++; }
    return (int)(a - start);
}

/* ---------- bảng băm theo hàng ---------- */

/* Vị trí trong hàng có nhãn trùng: mỗi chỗ 4 bit, bit cao nhất bật khi trùng. */
#if defined(__aarch64__)
#include <arm_neon.h>
static inline uint64_t row_matches(const uint8_t *tags, uint8_t tag)
{
    uint8x16_t equal = vceqq_u8(vld1q_u8(tags), vdupq_n_u8(tag));
    return vget_lane_u64(vreinterpret_u64_u8(vshrn_n_u16(vreinterpretq_u16_u8(equal), 4)), 0) & 0x8888888888888888ull;
}
#elif defined(__SSE2__)
#include <emmintrin.h>
static inline uint64_t row_matches(const uint8_t *tags, uint8_t tag)
{
    uint64_t m = (uint32_t)_mm_movemask_epi8(_mm_cmpeq_epi8(_mm_loadu_si128((const __m128i *)(const void *)tags), _mm_set1_epi8((char)tag)));
    m = (m | m << 24) & 0x000000FF000000FFull;
    m = (m | m << 12) & 0x000F000F000F000Full;
    m = (m | m << 6) & 0x0303030303030303ull;
    m = (m | m << 3) & 0x1111111111111111ull;
    return m << 3;
}
#else
static inline uint64_t row_matches(const uint8_t *tags, uint8_t tag)
{
    uint64_t m = 0;
    for (int i = 0; i < ROW; i++) m |= (uint64_t)(tags[i] == tag) << (4 * i + 3);
    return m;
}
#endif

/* Nhãn 0 dành cho chỗ trống. */
static inline uint8_t tag_of(uint32_t hash) { return (uint8_t)hash ? (uint8_t)hash : 1; }

static inline void row_insert(work_area *w, uint32_t hash, int pos)
{
    uint32_t row = hash >> 8;
    int at = (w->newest[row] - 1) & (ROW - 1);
    w->newest[row] = (uint8_t)at;
    w->tags[row][at] = tag_of(hash);
    w->places[row][at] = pos;
}

/* Tập ứng viên, mới nhất trước; lấy lần lượt bằng row_next. */
typedef struct { const int32_t *places; uint64_t left; int first; } row_walk;

static inline row_walk row_find(const work_area *w, uint32_t hash)
{
    uint32_t row = hash >> 8;
    int first = w->newest[row];
    uint64_t m = row_matches(w->tags[row], tag_of(hash));
    return (row_walk){w->places[row], m >> (4 * first) | m << (-4 * first & 63), first};
}

static inline int row_next(row_walk *r)
{
    int i = __builtin_ctzll(r->left) >> 2;
    r->left &= r->left - 1;
    return r->places[(r->first + i) & (ROW - 1)];
}

static void rows_clear(work_area *w)
{
    memset(w->tags, 0, sizeof(w->tags));
    memset(w->newest, 0, sizeof(w->newest));
}

typedef struct { int length, distance, index, value; } candidate;

/* Giá trị của một khớp tính theo 1/4 byte: byte bỏ được trừ số bit của offset. */
static inline int value_new(int length, int distance) { return length * 4 - (ilog2((uint32_t)distance + 248) - 8) - 6; }
static inline int value_rep(int length) { return length * 4 - 1; }

typedef struct
{
    const uint8_t *data;
    work_area *work;
    int depth;
    int optimal; /* số lượt phân tích tối ưu */
    int nice;    /* khớp dài từ đây trở lên thì nhận ngay */
    int effort;  /* số phép thử trung bình tối đa cho mỗi byte; vượt thì tìm nông đi (dữ liệu chỉ có vài ký hiệu) */
    int inserted;
    int insert_end;
} finder;

static inline void insert_until(finder *f, int target)
{
    int32_t *head_long = f->work->head_long;
    const uint8_t *data = f->data;
    if (target > f->insert_end) target = f->insert_end;
    for (int p = f->inserted; p < target; p++)
    {
        row_insert(f->work, hash4(data + p, ROW_BITS + 8), p);
        head_long[hash8(data + p)] = p;
    }
    if (target > f->inserted) f->inserted = target;
}

static inline candidate find(finder *f, int pos, int limit, const int recent[3], int literals)
{
    const uint8_t *data = f->data, *p = data + pos, *end = data + limit;
    candidate best = {0, 0, -1, 0};
    uint32_t head4 = rd32(p);
    for (int i = literals ? 0 : 1; i < 3; i++)
    {
        int d = recent[i];
        if (pos - d < 0) continue;
        uint32_t x = rd32(p - d) ^ head4;
        if (x & 0xFFFF) continue;
        int length = x ? (__builtin_ctz(x) >> 3) : 4 + match_length(p + 4, p + 4 - d, end);
        if (p + length > end) length = (int)(end - p);
        if (length < 3) continue;
        int value = value_rep(length);
        if (value > best.value) { best.length = length; best.distance = d; best.index = i; best.value = value; }
    }
    if (best.length >= 64) return best;

    int far = f->work->head_long[hash8(p)];
    if (far >= 0 && pos - far >= MIN_DISTANCE && rd64(data + far) == rd64(p))
    {
        int length = 8 + match_length(p + 8, data + far + 8, end);
        if (p + length > end) length = (int)(end - p);
        int value = value_new(length, pos - far);
        if (value > best.value) { best.length = length; best.distance = pos - far; best.index = 3; best.value = value; }
    }

    row_walk walk = row_find(f->work, hash4(p, ROW_BITS + 8));
    for (int depth = f->depth; walk.left && depth > 0; depth--)
    {
        int at = row_next(&walk), d = pos - at;
        if (d < MIN_DISTANCE || rd32(data + at) != head4) continue;
        if (best.index == 3 && pos + best.length < limit && data[at + best.length] != p[best.length]) continue;
        int length = 4 + match_length(p + 4, data + at + 4, end);
        if (p + length > end) length = (int)(end - p);
        int value = value_new(length, d);
        if (length >= 4 && value > best.value)
        {
            best.length = length; best.distance = d; best.index = 3; best.value = value;
            if (length >= 128) break;
        }
    }
    if (best.index == 3 && best.length < 6 && best.distance > (best.length < 5 ? 1 << 14 : 1 << 17)) { best.index = -1; best.value = 0; }
    return best;
}

/* Phân tích lười hai bước. Trả về số lệnh; dữ liệu càng khó nén thì bước nhảy càng dài. */
static int parse(finder *f, int start, int chunk_end, int lazy, int *literal_count)
{
    int limit = chunk_end - TAIL_MATCH, last_start = chunk_end - TAIL_START;
    int recent[3] = {8, 8, 8};
    int pos = start, anchor = start, count = 0, literals = 0;
    command *out = f->work->commands;
    while (pos <= last_start)
    {
        insert_until(f, pos);
        candidate best = find(f, pos, limit, recent, pos - anchor);
        if (best.index < 0)
        {
            int run = pos - anchor;
            pos += 1 + (run >> 7);
            continue;
        }
        while (lazy && pos + 1 <= last_start && best.length < 256)
        {
            insert_until(f, pos + 1);
            candidate next = find(f, pos + 1, limit, recent, pos + 1 - anchor);
            if (next.index >= 0 && next.value >= best.value + 5) { pos++; best = next; continue; }
            if (lazy < 2 || pos + 2 > last_start) break;
            insert_until(f, pos + 2);
            next = find(f, pos + 2, limit, recent, pos + 2 - anchor);
            if (next.index >= 0 && next.value >= best.value + 8) { pos += 2; best = next; continue; }
            break;
        }
        /* kéo khớp mới lùi về trước trong đoạn ký tự chưa phát */
        if (best.index == 3)
        {
            while (pos > anchor && pos - best.distance > 0 && f->data[pos - 1] == f->data[pos - 1 - best.distance]) { pos--; best.length++; }
        }
        if (count >= MAX_CMDS - 1) return -1;
        command *c = &out[count++];
        c->lit_start = anchor; c->lit_len = pos - anchor; c->match_len = best.length; c->distance = best.distance; c->index = best.index;
        literals += c->lit_len;
        if (best.index == 3) { recent[2] = recent[1]; recent[1] = recent[0]; recent[0] = best.distance; }
        else if (best.index == 2) { recent[2] = recent[1]; recent[1] = recent[0]; recent[0] = best.distance; }
        else if (best.index == 1) { recent[1] = recent[0]; recent[0] = best.distance; }
        pos += best.length;
        anchor = pos;
        insert_until(f, pos < last_start + 1 ? pos : last_start + 1);
    }
    *literal_count = literals + (chunk_end - anchor);
    return count;
}

static inline int put_length(work_area *w, int lens, int value, int *escapes)
{
    if (value < 255) w->lens[lens] = (uint8_t)value;
    else { w->lens[lens] = 255; w->escapes[(*escapes)++] = (uint32_t)(value - 255); }
    return lens + 1;
}

static inline void put_escape(msb_writer *w, uint32_t value)
{
    uint32_t v = value + 64;
    int bits = ilog2(v) + 1;
    msb_put(w, 0, bits - 7);
    msb_put(w, v, bits);
}

static inline uint8_t put_distance(msb_writer *w, int distance)
{
    uint32_t v = (uint32_t)distance + 248;
    int group = ilog2(v) - 8;
    uint32_t rest = v - (1u << (group + 8));
    msb_put(w, rest >> 4, group + 4);
    return (uint8_t)((group << 4) | (rest & 15));
}

static int reverse_copy(uint8_t *dst, const uint8_t *src, int size)
{
    for (int i = 0; i < size; i++) dst[i] = src[size - 1 - i];
    return size;
}

/* Dựng các mảng của một chunk LZ từ danh sách lệnh; trả về cỡ hoặc 0. */
static int emit(work_area *w, const uint8_t *data, int count, int chunk_start, int chunk_end, int seed, int *sub_mode, uint8_t *dst)
{
    int literals = 0, tokens = 0, offsets = 0, lens = 0, escapes = 0, last = 8;
    msb_writer fwd, bwd;
    msb_init(&fwd, w->bits_a);
    msb_init(&bwd, w->bits_b);
    int tail = chunk_start + (seed ? SEED : 0);
    for (int i = 0; i <= count; i++)
    {
        const command *c = &w->commands[i];
        int from = i < count ? c->lit_start : tail, run = i < count ? c->lit_len : chunk_end - tail;
        const uint8_t *p = data + from, *q = p - last;
        uint8_t *raw = w->lit_raw + literals, *sub = w->lit_sub + literals;
        for (int k = 0; k < run; k++) { raw[k] = p[k]; sub[k] = (uint8_t)(p[k] - q[k]); }
        literals += run;
        if (i == count) break;
        int lit_field = run >= 3 ? 3 : run;
        int match_field = c->match_len <= 16 ? c->match_len - 2 : 15;
        w->tokens[tokens++] = (uint8_t)((c->index << 6) | (match_field << 2) | lit_field);
        if (lit_field == 3) lens = put_length(w, lens, run - 3, &escapes);
        if (match_field == 15) lens = put_length(w, lens, c->match_len - 17, &escapes);
        if (escapes > 512) return 0;
        if (c->index == 3)
        {
            w->offs[offsets] = put_distance((offsets & 1) ? &bwd : &fwd, c->distance);
            offsets++;
        }
        last = c->distance;
        tail = c->lit_start + run + c->match_len;
    }
    int fwd_size = msb_finish(&fwd), bwd_size = msb_finish(&bwd);

    uint8_t *q = dst;
    if (seed) { memcpy(q, data + chunk_start, SEED); q += SEED; }
    uint8_t escape_a[MAX_ESCAPES * 4], escape_b[MAX_ESCAPES * 4];
    msb_writer ea, eb;
    msb_init(&ea, escape_a);
    msb_init(&eb, escape_b);
    for (int i = 0; i < escapes; i++) put_escape((i & 1) ? &eb : &ea, w->escapes[i]);
    int ea_size = msb_finish(&ea), eb_size = msb_finish(&eb), excess = ea_size + eb_size;
    if (excess > 8191) return 0;
    if (excess <= 31) *q++ = (uint8_t)(0x80 | excess);
    else { *q++ = (uint8_t)(0xA0 | (excess & 31)); *q++ = (uint8_t)((excess >> 5) - 1); }

    huff_table raw_table, sub_table, other;
    uint8_t *scratch = w->whole; /* vùng tạm của bộ ghi Huffman: 2 luồng */
    *sub_mode = 0;
    if (literals > 32)
    {
        histogram(w->lit_raw, literals, raw_table.freq);
        histogram(w->lit_sub, literals, sub_table.freq);
        uint32_t raw_bits = entropy_bits(raw_table.freq, literals), sub_bits = entropy_bits(sub_table.freq, literals);
        *sub_mode = sub_bits + (uint32_t)(literals >> 5) < raw_bits && sub_bits < (uint32_t)literals * 8 - (uint32_t)(literals >> 3);
        q += *sub_mode ? array_write(w->lit_sub, literals, q, &sub_table, 1, scratch) : array_write(w->lit_raw, literals, q, &raw_table, 1, scratch);
    }
    else q += raw_write(w->lit_raw, literals, q);
    q += array_write(w->tokens, tokens, q, &other, 0, scratch);
    q += array_write(w->offs, offsets, q, &other, 0, scratch);
    q += array_write(w->lens, lens, q, &other, 0, scratch);
    memcpy(q, w->bits_a, (size_t)fwd_size);
    q += fwd_size;
    q += reverse_copy(q, w->bits_b, bwd_size);
    memcpy(q, escape_a, (size_t)ea_size);
    q += ea_size;
    q += reverse_copy(q, escape_b, eb_size);
    return (int)(q - dst);
}

/* ---------- phân tích tối ưu (mức 7 trở lên) ---------- */

#define FULL_LENGTHS 24 /* số độ dài ngắn hơn được thử cho mỗi khớp mới */
#define REPEAT_LENGTHS 6 /* … và cho mỗi khớp lặp offset */
#define UNREACHED 0x3FFFFFFF

/* Giá của từng ký hiệu, 1/256 bit, đo trên kết quả của lượt phân tích trước. */
#define SHORT_LENGTHS 272 /* từ độ dài 17 + 255 trở lên phải ghi thêm phần dư */
typedef struct
{
    int32_t literal[256], token[256], offset[256], length[256];
    int32_t match[16][SHORT_LENGTHS]; /* [loại offset << 2 | số ký tự (tối đa 3)][độ dài]: giá của lệnh cùng phần độ dài */
    int sub;
} price_table;

static void prices_from(const uint8_t *data, int count, int32_t out[256])
{
    uint32_t freq[256];
    histogram(data, count, freq);
    uint32_t bits = entropy_bits(freq, count);
    if (count <= 32 || bits + (uint32_t)count / 4 >= (uint32_t)count * 8) { for (int s = 0; s < 256; s++) out[s] = 8 * 256; return; }
    int32_t total = (int32_t)log2_fixed((uint32_t)count + 64);
    for (int s = 0; s < 256; s++)
    {
        int32_t price = freq[s] ? total - (int32_t)log2_fixed(freq[s]) : 11 * 256;
        out[s] = price < 200 ? 200 : price > 11 * 256 ? 11 * 256 : price;
    }
}

static inline int32_t length_price(const price_table *t, int value) { return value < 255 ? t->length[value] : t->length[255] + (2 * ilog2((uint32_t)value - 255 + 64) - 5) * 256; }

static inline int32_t offset_price(const price_table *t, int distance)
{
    uint32_t v = (uint32_t)distance + 248;
    int group = ilog2(v) - 8;
    return t->offset[(group << 4) | ((v - (1u << (group + 8))) & 15)] + (group + 4) * 256;
}

static inline int32_t literal_price(const price_table *t, const uint8_t *data, int pos, int last, int sub) { return t->literal[sub ? (uint8_t)(data[pos] - data[pos - last]) : data[pos]]; }

static void price_matches(price_table *t)
{
    for (int k = 0; k < 16; k++)
        for (int length = 2; length < SHORT_LENGTHS; length++)
            t->match[k][length] = t->token[(k >> 2) << 6 | (length <= 16 ? length - 2 : 15) << 2 | (k & 3)] + (length > 16 ? t->length[length - 17] : 0);
}

typedef struct { int from, literals, cost; } base_state; /* from tính từ đầu đoạn phân tích */

static inline void relax(work_area *w, int at, const base_state *b, const price_table *t, int length, int index, int distance, int32_t cost)
{
    const int32_t *price = t->match[index << 2 | (b->literals >= 3 ? 3 : b->literals)];
    cost += length < SHORT_LENGTHS ? price[length] : price[SHORT_LENGTHS - 1] - t->length[254] + length_price(t, length - 17);
    if (cost >= w->costs[at + length]) return;
    const arrival *from = &w->arrivals[b->from];
    int r0 = from->recent[0], r1 = from->recent[1], r2 = from->recent[2];
    w->costs[at + length] = cost;
    w->arrivals[at + length] = (arrival){{distance, index == 0 ? r1 : r0, index <= 1 ? r2 : r1}, b->literals, length, index};
}

/* Chèn vị trí vào bảng 4 byte và 3 byte (phân tích tối ưu không dùng bảng 8 byte). */
static inline void insert_optimal(finder *f, int target)
{
    int32_t *head_short = f->work->head_short;
    const uint8_t *data = f->data;
    if (target > f->insert_end) target = f->insert_end;
    for (int p = f->inserted; p < target; p++)
    {
        row_insert(f->work, hash4(data + p, ROW_BITS + 8), p);
        head_short[hash3(data + p)] = p;
    }
    if (target > f->inserted) f->inserted = target;
}

/* data trỏ tới đầu khối, đoạn phân tích là [start, chunk_end). sub: ký tự được mã hoá theo hiệu số (hằng số để trình dịch tách hai bản). */
__attribute__((always_inline)) static inline int parse_optimal_as(finder *f, int start, int chunk_end, const price_table *t, int sub)
{
    work_area *w = f->work;
    const uint8_t *data = f->data;
    int limit = chunk_end - TAIL_MATCH, last_start = chunk_end - TAIL_START;
    int span = chunk_end - start;
    int32_t *costs = w->costs;
    for (int i = 0; i <= span; i++) costs[i] = UNREACHED;
    costs[0] = 0;
    w->arrivals[0] = (arrival){{8, 8, 8}, 0, 0, -1};
    base_state far = {-1, 0, UNREACHED};
    int pos = start;
    int64_t work_done = 0;
    while (pos <= last_start)
    {
        insert_optimal(f, pos);
        int at = pos - start;
        /* bốn cách tới đây: ngay sau khớp, qua 1 hoặc 2 ký tự, hoặc một đoạn ký tự dài */
        base_state bases[4];
        int count = 0, cheapest = UNREACHED, cheapest_base = 0;
        for (int run = 0; run < 3 && run <= at; run++)
        {
            int cost = costs[at - run];
            if (cost >= UNREACHED) continue;
            for (int k = run; k > 0; k--) cost += literal_price(t, data, pos - k, w->arrivals[at - run].recent[0], sub);
            if (cost < cheapest) { cheapest = cost; cheapest_base = count; }
            bases[count++] = (base_state){at - run, run, cost};
        }
        if (far.from >= 0) { if (far.cost < cheapest) { cheapest = far.cost; cheapest_base = count; } bases[count++] = far; }

        /* khớp mới: danh sách tăng dần theo độ dài và khoảng cách */
        int lengths[16], distances[16], found = 0, best = 3;
        const uint8_t *p = data + pos, *end = data + limit;
        uint32_t head4 = rd32(p);
        uint32_t key4 = hash4(p, ROW_BITS + 8), key3 = hash3(p);
        int near = w->head_short[key3];
        /* một phép rẽ nhánh cho cả ba điều kiện: từng điều kiện riêng thì không đoán trước được */
        if (((uint32_t)(pos - near - MIN_DISTANCE) < SHORT_REACH - MIN_DISTANCE) & !((rd32(data + (near < 0 ? 0 : near)) ^ head4) & 0xFFFFFF))
        {
            lengths[found] = 3;
            distances[found++] = pos - near;
        }
        int tired = work_done > (int64_t)(at + 2048) * f->effort;
        int shorter = tired ? 2 : FULL_LENGTHS;
        work_done += 8;
        row_walk walk = row_find(w, key4);
        for (int depth = tired ? 3 : f->depth; walk.left && depth > 0; depth--)
        {
            int place = row_next(&walk), d = pos - place;
            work_done++;
            if (d < MIN_DISTANCE || rd32(data + place) != head4 || (pos + best < limit && data[place + best] != p[best])) continue;
            int length = 4 + match_length(p + 4, data + place + 4, end);
            work_done += 2;
            if (p + length > end) length = (int)(end - p);
            if (length > best && length >= 4)
            {
                best = length;
                if (found == 16) found = 15;
                lengths[found] = length;
                distances[found++] = d;
                if (length >= f->nice) break;
            }
        }

        int jump = 0;
        uint16_t head2 = (uint16_t)head4;
        for (int b = 0; b < count; b++)
        {
            /* đường đắt hơn hẳn đường rẻ nhất chỉ đáng xét khi offset gần đây của nó khớp dài; quá ngưỡng này thì không bao giờ thắng */
            if (bases[b].cost > cheapest + PRUNE) continue;
            const int32_t *recent = w->arrivals[bases[b].from].recent;
            /* offset gần đây luôn nhỏ hơn vị trí đang xét */
            uint16_t there[3];
            for (int i = 0; i < 3; i++) memcpy(&there[i], p - recent[i], 2);
            unsigned hits = (unsigned)((there[0] == head2) & (bases[b].literals != 0)) | (unsigned)((there[1] == head2) & (recent[1] != recent[0])) << 1 | (unsigned)((there[2] == head2) & (recent[2] != recent[0])) << 2;
            for (; hits; hits &= hits - 1)
            {
                int i = __builtin_ctz(hits), d = recent[i];
                int length = 2 + match_length(p + 2, p + 2 - d, end);
                if (p + length > end) length = (int)(end - p);
                if (length < 2) continue;
                if (length >= f->nice && length > jump) jump = length;
                relax(w, at, &bases[b], t, length, i, d, bases[b].cost);
                for (int l = length - 1; l >= 2 && l >= length - REPEAT_LENGTHS; l--) relax(w, at, &bases[b], t, l, i, d, bases[b].cost);
            }
        }
        /* khớp mới không phụ thuộc offset gần đây: chỉ cần đi từ đường rẻ nhất */
        if (found && count)
        {
            const base_state *b = &bases[cheapest_base];
            int shortest = 3;
            for (int m = 0; m < found; m++)
            {
                int32_t cost = b->cost + offset_price(t, distances[m]);
                int length = lengths[m];
                relax(w, at, b, t, length, 3, distances[m], cost);
                int from = length - shorter > shortest ? length - shorter : shortest;
                work_done += length - from + 1;
                for (int l = from; l < length; l++) relax(w, at, b, t, l, 3, distances[m], cost);
                shortest = length + 1;
            }
            if (lengths[found - 1] >= f->nice && lengths[found - 1] > jump) jump = lengths[found - 1];
        }

        if (jump)
        {
            /* khớp rất dài: chấp nhận ngay, bỏ qua mọi vị trí bên trong */
            pos += jump;
            far.from = -1;
            far.cost = UNREACHED;
            continue;
        }

        /* đoạn ký tự dài tới vị trí kế tiếp */
        if (far.from >= 0)
        {
            far.cost += literal_price(t, data, pos, w->arrivals[far.from].recent[0], sub) + length_price(t, far.literals - 2) - length_price(t, far.literals - 3);
            far.literals++;
        }
        if (at >= 2 && costs[at - 2] < UNREACHED)
        {
            int cost = costs[at - 2] + t->length[0];
            for (int k = -2; k <= 0; k++) cost += literal_price(t, data, pos + k, w->arrivals[at - 2].recent[0], sub);
            if (cost < far.cost) far = (base_state){at - 2, 3, cost};
        }
        if (pos < f->insert_end)
        {
            row_insert(w, key4, pos);
            w->head_short[key3] = pos;
            f->inserted = pos + 1;
        }
        pos++;
    }

    /* Kết thúc: đoạn ký tự dài đang theo dõi, hoặc một khớp dừng sát cuối chunk, cộng phần ký tự còn lại. */
    int best_at = -1, best_cost = UNREACHED;
    if (far.from >= 0)
    {
        best_cost = far.cost;
        for (int k = far.from + far.literals; k < span; k++) best_cost += literal_price(t, data, start + k, w->arrivals[far.from].recent[0], sub);
        best_at = far.from;
    }
    for (int i = span; i >= 0 && start + i >= last_start - 2; i--)
    {
        int cost = costs[i];
        if (cost >= UNREACHED) continue;
        for (int k = i; k < span; k++) cost += literal_price(t, data, start + k, w->arrivals[i].recent[0], sub);
        if (cost < best_cost) { best_cost = cost; best_at = i; }
    }
    if (best_at < 0) return -1;
    int count = 0;
    for (int i = best_at; w->arrivals[i].index >= 0; i -= w->arrivals[i].length + w->arrivals[i].literals) count++;
    if (count >= MAX_CMDS - 1) return -1;
    int slot = count;
    for (int i = best_at; w->arrivals[i].index >= 0;)
    {
        const arrival *a = &w->arrivals[i];
        i -= a->length + a->literals;
        w->commands[--slot] = (command){start + i, a->literals, a->length, a->recent[0], a->index};
    }
    return count;
}

static int parse_optimal(finder *f, int start, int chunk_end, const price_table *t)
{
    return t->sub ? parse_optimal_as(f, start, chunk_end, t, 1) : parse_optimal_as(f, start, chunk_end, t, 0);
}

/* Lấy giá từ các mảng mà emit vừa dựng. */
static void learn_prices(work_area *w, int commands, int chunk_start, int chunk_end, int seed, int sub, price_table *t)
{
    int literals = 0, tokens = 0, offsets = 0, lens = 0, escapes = 0, tail = chunk_start + (seed ? SEED : 0);
    msb_writer sink;
    msb_init(&sink, w->bits_a);
    for (int i = 0; i < commands; i++)
    {
        const command *c = &w->commands[i];
        literals += c->lit_len;
        w->tokens[tokens++] = (uint8_t)((c->index << 6) | ((c->match_len <= 16 ? c->match_len - 2 : 15) << 2) | (c->lit_len >= 3 ? 3 : c->lit_len));
        if (c->lit_len >= 3) lens = put_length(w, lens, c->lit_len - 3, &escapes);
        if (c->match_len > 16) lens = put_length(w, lens, c->match_len - 17, &escapes);
        if (escapes > 512) escapes = 512;
        if (c->index == 3) w->offs[offsets++] = put_distance(&sink, c->distance);
        tail = c->lit_start + c->lit_len + c->match_len;
    }
    literals += chunk_end - tail;
    t->sub = sub;
    prices_from(sub ? w->lit_sub : w->lit_raw, literals, t->literal);
    prices_from(w->tokens, tokens, t->token);
    prices_from(w->offs, offsets, t->offset);
    prices_from(w->lens, lens, t->length);
    price_matches(t);
}

static int is_run(const uint8_t *data, int size) { return size > 1 && memcmp(data, data + 1, (size_t)size - 1) == 0; }

/* Entropy bậc 0 từ 7,625 bit/byte trở lên: mã hoá Huffman không giảm nổi 1/16. */
static int nearly_random(const uint32_t freq[256], int size) { return entropy_bits(freq, size) >= (uint32_t)size * 8 - (uint32_t)(size >> 2) - (uint32_t)(size >> 3); }

/* Âm thanh PCM, đỉnh 3D…: từng byte trông ngẫu nhiên nhưng gần bằng byte đứng trước nó 8 chỗ, mà ký tự ghi theo hiệu số với offset (ban đầu là 8) thì
 * nén được. Xem trên vài đoạn mẫu. */
static int smooth_by_eight(const uint8_t *data, int size)
{
    uint8_t sample[DELTA_SAMPLES * 1024];
    int count = 0, step = (size - 1032) / DELTA_SAMPLES;
    if (step <= 0) return 0;
    for (int i = 0; i < DELTA_SAMPLES; i++)
    {
        const uint8_t *p = data + 8 + i * step;
        for (int k = 0; k < 1024; k++) sample[count++] = (uint8_t)(p[k] - p[k - 8]);
    }
    uint32_t freq[256];
    histogram(sample, count, freq);
    return !nearly_random(freq, count);
}

/* Hầu như không có đoạn 4 byte nào lặp lại (video, âm thanh, dữ liệu đã nén): không đáng tìm khớp. */
static int has_no_matches(work_area *w, const uint8_t *data, int size)
{
    int32_t *table = w->probe;
    memset(table, 0xFF, sizeof(w->probe));
    int hits = 0, tests = 0;
    for (int p = 0; p + 16 <= size; p += 3)
    {
        uint32_t h = hash4(data + p, PROBE_BITS);
        int at = table[h];
        table[h] = p;
        tests++;
        hits += at >= 0 && p - at >= MIN_DISTANCE && rd32(data + (at < 0 ? 0 : at)) == rd32(data + p);
    }
    return hits * 48 < tests;
}

/* Kết quả của một chunk 128 KiB. packed = nội dung đã nén (null = lưu nguyên). */
typedef struct
{
    int size;
    int nibble;
    const uint8_t *packed;
    int open; /* còn đáng phân tích tối ưu */
    price_table prices;
} chunk_result;

/* Lượt nhanh: chọn dạng rẻ nhất bằng phân tích lười. store: chỗ cất nội dung đã nén, cỡ chunk + 4096. */
static void encode_fast(finder *f, const uint8_t *data, int start, int end, int first, int lazy, uint8_t *store, chunk_result *r)
{
    work_area *w = f->work;
    int size = end - start;
    r->size = size; r->nibble = 12; r->packed = 0; r->open = 0;
    if (size > 8 && is_run(data + start, size))
    {
        huff_table h;
        h.single = 1;
        r->size = huff_write(&h, data + start, size, store, w->whole);
        r->nibble = 4; r->packed = store;
        return;
    }
    if (size < 128) return;

    huff_table order0;
    histogram(data + start, size, order0.freq);
    if (nearly_random(order0.freq, size) && !smooth_by_eight(data + start, size))
    {
        if (has_no_matches(w, data + start, size)) return;
    }

    f->insert_end = end - TAIL_START + 1;
    int literals = 0, sub = 0, packed = 0;
    int count = parse(f, start + (first ? SEED : 0), end, lazy, &literals);
    if (count > 0) packed = emit(w, data, count, start, end, first, &sub, w->chunk);
    if (packed > 0 && f->optimal)
    {
        r->open = packed;
        learn_prices(w, count, start, end, first, sub, &r->prices);
    }
    if (packed > 0 && packed < size)
    {
        r->size = packed; r->nibble = (first ? 6 : 2) | sub; r->packed = store;
    }
    int estimate = huff_prepare(&order0);
    if (estimate != INT32_MAX && estimate + (size >> 6) < r->size)
    {
        int written = huff_write(&order0, data + start, size, w->better, w->whole);
        if (written > 0 && written < r->size)
        {
            r->size = written; r->nibble = 4; r->packed = store;
            memcpy(store, w->better, (size_t)written);
            return;
        }
    }
    if (r->packed) memcpy(store, w->chunk, (size_t)packed);
}

/* Phân tích tối ưu, mỗi lượt dùng giá đo từ lượt trước; giữ kết quả khi nhỏ hơn. */
static void encode_optimal(finder *f, const uint8_t *data, int start, int end, int first, uint8_t *store, chunk_result *r)
{
    work_area *w = f->work;
    int packed = r->open;
    f->insert_end = end - TAIL_START + 1;
    for (int round = 0; round < f->optimal; round++)
    {
        /* tìm lại từ đầu khối: bảng băm đang chứa cả những vị trí phía sau */
        rows_clear(w);
        memset(w->head_short, 0x80, sizeof(w->head_short)); /* rất âm: khoảng cách tới chỗ trống luôn vượt SHORT_REACH */
        f->inserted = 0;
        int sub = 0;
        int count = parse_optimal(f, start + (first ? SEED : 0), end, &r->prices);
        int size = count > 0 ? emit(w, data, count, start, end, first, &sub, w->better) : 0;
        if (size <= 0 || size >= packed) break;
        packed = size;
        if (size < r->size)
        {
            memcpy(store, w->better, (size_t)size);
            r->size = size; r->nibble = (first ? 6 : 2) | sub; r->packed = store;
        }
        if (round + 1 < f->optimal) learn_prices(w, count, start, end, first, sub, &r->prices);
    }
}

int32_t ff_kraken_encode(const uint8_t *src, int32_t size, uint8_t *dst, int32_t capacity, int32_t level, void *work, ff_block_info *info)
{
    if (!src || !dst || !work || !info || size <= 0 || size > FF_BLOCK_MAX || capacity < size + 1024) return -1;
    memset(info, 0, sizeof(*info));
    if (size <= 256) return 0;
    work_area *w = (work_area *)work;
    /* số ứng viên thử ở mỗi vị trí, số bước nhìn trước của phân tích lười, số lượt phân tích tối ưu, độ dài nhận ngay, ngân sách mỗi byte */
    static const struct { uint8_t depth, lazy, optimal; uint16_t nice, effort; } plans[11] = {
        {1, 0, 0, 0, 0}, {2, 0, 0, 0, 0}, {3, 0, 0, 0, 0}, {4, 1, 0, 0, 0}, {8, 1, 0, 0, 0}, {16, 2, 0, 0, 0},
        {1, 2, 1, 12, 6}, {6, 2, 1, 32, 60}, {16, 2, 1, 64, 90}, {16, 2, 2, 128, 140}, {16, 2, 3, 256, 220},
    };
    const int plan = level < 0 ? 0 : level > 9 ? 10 : level + 1, depth = plans[plan].depth, lazy = plans[plan].lazy;
    rows_clear(w);
    memset(w->head_long, 0xFF, sizeof(w->head_long));
    finder f = {src, w, depth, plans[plan].optimal, plans[plan].nice, plans[plan].effort, 0, 0};
    int chunks = size <= FF_CHUNK ? 1 : 2, split = chunks == 1 ? size : FF_CHUNK;
    int64_t limit = ((int64_t)size * 15 >> 4) - 5 - 3 * chunks; /* khối phải nhỏ đi ít nhất 1/16 */
    chunk_result part[2];
    part[1].size = 0; part[1].nibble = 0; part[1].open = 0; part[1].packed = 0;
    const int ahead = f.optimal ? 1 : lazy;
    if (f.optimal) f.depth = PRELUDE_DEPTH;
    encode_fast(&f, src, 0, split, 1, ahead, w->store[0], &part[0]);
    if (chunks == 2) encode_fast(&f, src, FF_CHUNK, size, 0, ahead, w->store[1], &part[1]);
    f.depth = depth;
    /* phân tích tối ưu chỉ bớt thêm vài phần trăm: khối còn xa mức phải đạt thì đằng nào cũng lưu nguyên */
    int64_t fast = (int64_t)part[0].size + part[1].size;
    if (f.optimal && fast - (fast >> HOPELESS_SHIFT) <= limit)
    {
        if (part[0].open) encode_optimal(&f, src, 0, split, 1, w->store[0], &part[0]);
        if (part[1].open) encode_optimal(&f, src, FF_CHUNK, size, 0, w->store[1], &part[1]);
    }
    int64_t total = (int64_t)part[0].size + part[1].size;
    if (total > limit || (!part[0].packed && !part[1].packed)) return 0;
    memcpy(dst, part[0].packed ? part[0].packed : src, (size_t)part[0].size);
    if (chunks == 2) memcpy(dst + part[0].size, part[1].packed ? part[1].packed : src + FF_CHUNK, (size_t)part[1].size);
    info->payload_size = (int32_t)total;
    info->first_chunk_size = part[0].size;
    info->flags = part[0].nibble | (part[1].nibble << 4);
    info->chunks = chunks;
    return (int32_t)total;
}
