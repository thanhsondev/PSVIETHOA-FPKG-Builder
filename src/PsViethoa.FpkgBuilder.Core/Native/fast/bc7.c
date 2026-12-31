/* Bộ mã hoá BC7 cho ảnh sce_sys (icon0, pic0…2): thử cả tám chế độ của định dạng. Với mỗi khối 4x4: chế độ 6 trước (một đoạn màu); chưa đủ khít thì
 * xếp hạng các cách chia vùng theo phần dư quanh trục chính, thử những cách tốt nhất ở chế độ 1, 3, 0, 2 (7 khi có alpha), kênh tách rời ở chế độ 4, 5,
 * rồi tinh chỉnh bản thắng cuộc. Sai số là tổng bình phương trên RGBA. Viết theo đặc tả công khai của định dạng BC7. */
#include "fpkgfast.h"

/* Bảng chia vùng (bit k: điểm ảnh k thuộc vùng nào) và điểm neo của vùng 1, 2 theo đặc tả. */
static const uint16_t part2[64] = {0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80, 0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 
0xFFF0, 0xF000, 0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE, 0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C, 
0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A, 0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660, 0x0272, 0x04E4, 
0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C, 0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22};
static const uint8_t anchor2[64] = {15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2, 
15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6, 6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15};
static const uint32_t part3[64] = {0xAA685050u, 0x6A5A5040u, 0x5A5A4200u, 0x5450A0A8u, 0xA5A50000u, 0xA0A05050u, 0x5555A0A0u, 0x5A5A5050u, 
0xAA550000u, 0xAA555500u, 0xAAAA5500u, 0x90909090u, 0x94949494u, 0xA4A4A4A4u, 0xA9A59450u, 0x2A0A4250u, 0xA5945040u, 0x0A425054u, 0xA5A5A500u, 
0x55A0A0A0u, 0xA8A85454u, 0x6A6A4040u, 0xA4A45000u, 0x1A1A0500u, 0x0050A4A4u, 0xAAA59090u, 0x14696914u, 0x69691400u, 0xA08585A0u, 0xAA821414u, 
0x50A4A450u, 0x6A5A0200u, 0xA9A58000u, 0x5090A0A8u, 0xA8A09050u, 0x24242424u, 0x00AA5500u, 0x24924924u, 0x24499224u, 0x50A50A50u, 0x500AA550u, 
0xAAAA4444u, 0x66660000u, 0xA5A0A5A0u, 0x50A050A0u, 0x69286928u, 0x44AAAA44u, 0x66666600u, 0xAA444444u, 0x54A854A8u, 0x95809580u, 0x96969600u, 
0xA85454A8u, 0x80959580u, 0xAA141414u, 0x96960000u, 0xAAAA1414u, 0xA05050A0u, 0xA0A5A5A0u, 0x96000000u, 0x40804080u, 0xA9A8A9A8u, 0xAAAAAA44u, 
0x2A4A5254u};
static const uint8_t anchor3[64][2] = {{3, 15}, {3, 8}, {15, 8}, {15, 3}, {8, 15}, {3, 15}, {15, 3}, {15, 8}, {8, 15}, {8, 15}, {6, 15}, {6, 15}, {6, 
15}, {5, 15}, {3, 15}, {3, 8}, {3, 15}, {3, 8}, {8, 15}, {15, 3}, {3, 15}, {3, 8}, {6, 15}, {10, 8}, {5, 3}, {8, 15}, {8, 6}, {6, 10}, {8, 15}, {5, 
15}, {15, 10}, {15, 8}, {8, 15}, {15, 3}, {3, 15}, {5, 10}, {6, 10}, {10, 8}, {8, 9}, {15, 10}, {15, 6}, {3, 15}, {15, 8}, {5, 15}, {15, 3}, {15, 6}, 
{15, 6}, {15, 8}, {3, 15}, {15, 3}, {5, 15}, {5, 15}, {5, 15}, {8, 15}, {5, 15}, {10, 15}, {5, 15}, {10, 15}, {8, 15}, {13, 15}, {15, 3}, {12, 15}, 
{3, 15}, {3, 8}};

static const uint8_t weights2[4] = {0, 21, 43, 64}, weights3[8] = {0, 9, 18, 27, 37, 46, 55, 64};
static const uint8_t weights4[16] = {0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64};

/* regions, bit chia vùng, bit màu, bit alpha, bit phụ: 0 không có, 1 mỗi đầu mút một bit, 2 mỗi vùng một bit; bit chỉ số */
typedef struct { uint8_t regions, partition_bits, color, alpha, parity, index; } mode_info;
static const mode_info modes[8] = {
    {3, 4, 4, 0, 1, 3}, {2, 6, 6, 0, 2, 3}, {3, 6, 5, 0, 0, 2}, {2, 6, 7, 0, 1, 2}, {1, 0, 5, 6, 0, 2}, {1, 0, 7, 8, 0, 2}, {1, 0, 7, 7, 1, 4}, {2, 6, 5, 5, 1, 2},
};

typedef struct { uint64_t lo, hi; int at; } bits128;

static inline void put(bits128 *b, uint64_t v, int n)
{
    if (b->at < 64)
    {
        b->lo |= v << b->at;
        if (b->at + n > 64) b->hi |= v >> (64 - b->at);
    }
    else b->hi |= v << (b->at - 64);
    b->at += n;
}

static inline float clamp255(float v) { return v < 0 ? 0 : v > 255 ? 255 : v; }
static inline int expand(int v, int bits) { v <<= 8 - bits; return v | v >> bits; }
static const uint8_t *weights_of(int bits) { return bits == 2 ? weights2 : bits == 3 ? weights3 : weights4; }

/* Một vùng: các điểm ảnh, tối đa bốn kênh. */
typedef struct { float px[16][4]; int count, channels; } region;

typedef struct { int q[2][4]; int parity[2]; uint8_t index[16]; float error; } fit;

/* Số nguyên gần nhất với v sau khi ghép bit phụ (parity < 0 = không có bit phụ). */
static inline int quantize(float v, int bits, int parity)
{
    int total = bits + (parity >= 0), top = (1 << bits) - 1;
    float scaled = v * (float)((1 << total) - 1) * (1.0f / 255);
    int q = parity >= 0 ? (int)((scaled - (float)parity) * 0.5f + 0.5f) : (int)(scaled + 0.5f);
    if (scaled < (float)(parity > 0)) q = 0;
    return q > top ? top : q;
}

static inline int restore(int q, int bits, int parity) { return parity >= 0 ? expand(q << 1 | parity, bits + 1) : expand(q, bits); }

/* Chọn chỉ số tốt nhất cho từng điểm; trả về tổng sai số. */
static float assign(const region *r, const int a[4], const int b[4], int index_bits, uint8_t index[16])
{
    const uint8_t *w = weights_of(index_bits);
    int levels = 1 << index_bits;
    float palette[4][16];
    for (int c = 0; c < 4; c++)
        for (int i = 0; i < 16; i++) palette[c][i] = c < r->channels && i < levels ? (float)((a[c] * (64 - w[i]) + b[c] * w[i] + 32) >> 6) : 0;
    float total = 0;
    for (int k = 0; k < r->count; k++)
    {
        float error[16];
        const float *p = r->px[k];
        for (int i = 0; i < 16; i++)
        {
            float d0 = palette[0][i] - p[0], d1 = palette[1][i] - p[1], d2 = palette[2][i] - p[2], d3 = palette[3][i] - p[3];
            error[i] = d0 * d0 + d1 * d1 + d2 * d2 + d3 * d3;
        }
        int best = 0;
        for (int i = 1; i < levels; i++) if (error[i] < error[best]) best = i;
        index[k] = (uint8_t)best;
        total += error[best];
    }
    return total;
}

/* Lượng tử hai đầu mút thực với mọi cách đặt bit phụ được phép, giữ cách gần nhất. bits[c] = số bit của kênh c. */
static void round_ends(const float e[2][4], const int *bits, int channels, int parity_kind, int q[2][4], int parity[2], int out[2][4])
{
    if (parity_kind == 0)
    {
        for (int s = 0; s < 2; s++)
            for (int c = 0; c < channels; c++) { q[s][c] = quantize(e[s][c], bits[c], -1); out[s][c] = restore(q[s][c], bits[c], -1); }
        parity[0] = parity[1] = -1;
        return;
    }
    float error[2][2];
    int t[2][2][4];
    for (int s = 0; s < 2; s++)
        for (int p = 0; p < 2; p++)
        {
            error[s][p] = 0;
            for (int c = 0; c < channels; c++)
            {
                t[s][p][c] = quantize(e[s][c], bits[c], p);
                float d = (float)restore(t[s][p][c], bits[c], p) - e[s][c];
                error[s][p] += d * d;
            }
        }
    if (parity_kind == 1) for (int s = 0; s < 2; s++) parity[s] = error[s][1] < error[s][0];
    else parity[0] = parity[1] = error[0][1] + error[1][1] < error[0][0] + error[1][0];
    for (int s = 0; s < 2; s++)
        for (int c = 0; c < channels; c++) { q[s][c] = t[s][parity[s]][c]; out[s][c] = restore(q[s][c], bits[c], parity[s]); }
}

/* Đoạn màu khít nhất của một vùng: trục chính, rồi giải lại hai đầu mút theo chỉ số đã chọn cho tới khi không khá hơn. */
static void fit_region(const region *r, const int *bits, int parity_kind, int index_bits, int rounds, int force_parity, fit *best)
{
    int n = r->channels;
    float mean[4] = {0}, cov[4][4] = {{0}};
    for (int k = 0; k < r->count; k++) for (int c = 0; c < n; c++) mean[c] += r->px[k][c];
    for (int c = 0; c < n; c++) mean[c] /= (float)r->count;
    for (int k = 0; k < r->count; k++)
    {
        float v[4] = {0};
        for (int c = 0; c < n; c++) v[c] = r->px[k][c] - mean[c];
        for (int i = 0; i < n; i++) for (int j = i; j < n; j++) cov[i][j] += v[i] * v[j];
    }
    for (int i = 0; i < n; i++) for (int j = 0; j < i; j++) cov[i][j] = cov[j][i];
    int widest = 0;
    for (int c = 1; c < n; c++) if (cov[c][c] > cov[widest][widest]) widest = c;
    float axis[4] = {0};
    for (int c = 0; c < n; c++) axis[c] = cov[widest][c];
    if (cov[widest][widest] <= 0) axis[widest] = 1;
    for (int round = 0; round < 5; round++)
    {
        float next[4] = {0}, top = 0;
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++) next[i] += cov[i][j] * axis[j];
            float size = next[i] < 0 ? -next[i] : next[i];
            if (size > top) top = size;
        }
        if (top < 1e-9f) break;
        for (int i = 0; i < n; i++) axis[i] = next[i] / top;
    }
    float norm = 0, low = 1e30f, high = -1e30f;
    for (int c = 0; c < n; c++) norm += axis[c] * axis[c];
    for (int k = 0; k < r->count; k++)
    {
        float t = 0;
        for (int c = 0; c < n; c++) t += (r->px[k][c] - mean[c]) * axis[c];
        t /= norm;
        if (t < low) low = t;
        if (t > high) high = t;
    }
    float e[2][4] = {{0}};
    for (int c = 0; c < n; c++) { e[0][c] = clamp255(mean[c] + axis[c] * low); e[1][c] = clamp255(mean[c] + axis[c] * high); }

    const uint8_t *w = weights_of(index_bits);
    best->error = 1e30f;
    for (int round = 0; round < rounds; round++)
    {
        fit now;
        int ends[2][4] = {{0}};
        round_ends((const float (*)[4])e, bits, n, parity_kind, now.q, now.parity, ends);
        if (force_parity)
            for (int s = 0; s < 2; s++)
            {
                now.parity[s] = 1;
                for (int c = 0; c < n; c++) { now.q[s][c] = quantize(e[s][c], bits[c], 1); ends[s][c] = restore(now.q[s][c], bits[c], 1); }
            }
        now.error = assign(r, ends[0], ends[1], index_bits, now.index);
        if (now.error >= best->error) break;
        *best = now;
        if (now.error == 0) break;
        float aa = 0, ab = 0, bb = 0, ax[4] = {0}, bx[4] = {0};
        for (int k = 0; k < r->count; k++)
        {
            float b = (float)w[now.index[k]] * (1.0f / 64), a = 1 - b;
            aa += a * a; ab += a * b; bb += b * b;
            for (int c = 0; c < n; c++) { ax[c] += a * r->px[k][c]; bx[c] += b * r->px[k][c]; }
        }
        float det = aa * bb - ab * ab;
        if (det < 1e-4f) break;
        for (int c = 0; c < n; c++) { e[0][c] = clamp255((ax[c] * bb - bx[c] * ab) / det); e[1][c] = clamp255((bx[c] * aa - ax[c] * ab) / det); }
    }
}

/* Dịch từng đầu mút lượng tử một nấc khi còn giảm sai số. */
static void polish(const region *r, const int *bits, int parity_kind, int index_bits, int force_parity, int passes, fit *best)
{
    for (int pass = 0; pass < passes && best->error > 0; pass++)
    {
        int moved = 0;
        for (int s = 0; s < 2; s++)
            for (int c = 0; c < r->channels; c++)
                for (int d = -1; d <= 1; d += 2)
                {
                    fit now = *best;
                    now.q[s][c] += d;
                    if (now.q[s][c] < 0 || now.q[s][c] >= 1 << bits[c]) continue;
                    int ends[2][4] = {{0}};
                    for (int i = 0; i < 2; i++) for (int j = 0; j < r->channels; j++) ends[i][j] = restore(now.q[i][j], bits[j], now.parity[i]);
                    now.error = assign(r, ends[0], ends[1], index_bits, now.index);
                    if (now.error < best->error) { *best = now; moved = 1; }
                }
        if (parity_kind && !force_parity)
            for (int mask = 1; mask < 4; mask++)
            {
                if (parity_kind == 2 && mask != 3) continue;
                fit now = *best;
                int ends[2][4] = {{0}};
                for (int i = 0; i < 2; i++)
                {
                    now.parity[i] ^= mask >> i & 1;
                    for (int j = 0; j < r->channels; j++) ends[i][j] = restore(now.q[i][j], bits[j], now.parity[i]);
                }
                now.error = assign(r, ends[0], ends[1], index_bits, now.index);
                if (now.error < best->error) { *best = now; moved = 1; }
            }
        if (!moved) break;
    }
}

typedef struct { int mode, partition, rotation, selector; fit part[3]; float error; } choice;

static inline int region_of(int regions, int partition, int k) { return regions == 1 ? 0 : regions == 2 ? part2[partition] >> k & 1 : (int)(part3[partition] >> (2 * k) & 3); }

static void gather(const float px[16][4], int regions, int partition, int which, int channels, region *r)
{
    r->count = 0; r->channels = channels;
    for (int k = 0; k < 16; k++)
        if (region_of(regions, partition, k) == which)
        {
            for (int c = 0; c < 4; c++) r->px[r->count][c] = c < channels ? px[k][c] : 0;
            r->count++;
        }
}

/* Chế độ 0–3, 6, 7 với một cách chia vùng. rounds = số lượt giải, passes = số lượt tinh chỉnh. */
static void try_partition(const float px[16][4], int mode, int partition, int opaque, int rounds, int passes, choice *best)
{
    const mode_info *m = &modes[mode];
    choice now = {mode, partition, 0, 0, {{{{0}}, {0}, {0}, 0}}, 0};
    int channels = m->alpha ? 4 : 3, bits[4] = {m->color, m->color, m->color, m->alpha};
    for (int s = 0; s < m->regions; s++)
    {
        region r;
        gather(px, m->regions, partition, s, channels, &r);
        int force = channels == 4 && opaque; /* alpha 255 đúng tuyệt đối cần bit phụ 1 */
        fit_region(&r, bits, m->parity, m->index, rounds, force, &now.part[s]);
        if (passes) polish(&r, bits, m->parity, m->index, force, passes, &now.part[s]);
        now.error += now.part[s].error;
        if (now.error >= best->error) return;
    }
    *best = now;
}

/* Chế độ 4, 5: một kênh (theo phép xoay) đi riêng với chỉ số của nó. */
static void try_split(const float px[16][4], int mode, int rotation, int selector, int rounds, int passes, choice *best)
{
    const mode_info *m = &modes[mode];
    choice now = {mode, 0, rotation, selector, {{{{0}}, {0}, {0}, 0}}, 0};
    region color, scalar;
    color.count = scalar.count = 16; color.channels = 3; scalar.channels = 1;
    int lone = rotation ? rotation - 1 : 3;
    for (int k = 0; k < 16; k++)
    {
        for (int c = 0; c < 3; c++) color.px[k][c] = c == lone ? px[k][3] : px[k][c];
        color.px[k][3] = scalar.px[k][1] = scalar.px[k][2] = scalar.px[k][3] = 0;
        scalar.px[k][0] = px[k][lone];
    }
    int bits[4] = {m->color, m->color, m->color, 0}, lone_bits[4] = {m->alpha, 0, 0, 0};
    int color_index = mode == 4 && selector ? 3 : 2, lone_index = mode == 4 && !selector ? 3 : 2;
    fit_region(&color, bits, 0, color_index, rounds, 0, &now.part[0]);
    if (now.part[0].error >= best->error) return;
    fit_region(&scalar, lone_bits, 0, lone_index, rounds, 0, &now.part[1]);
    if (passes)
    {
        polish(&color, bits, 0, color_index, 0, passes, &now.part[0]);
        polish(&scalar, lone_bits, 0, lone_index, 0, passes, &now.part[1]);
    }
    now.error = now.part[0].error + now.part[1].error;
    if (now.error < best->error) *best = now;
}

/* Phần dư quanh trục chính của một vùng, từ các tổng bậc nhất và bậc hai (n, r, g, b, rr, gg, bb, rg, rb, gb). */
static float residual(const float m[10])
{
    if (m[0] < 1.5f) return 0;
    float inv = 1 / m[0];
    float xx = m[4] - m[1] * m[1] * inv, yy = m[5] - m[2] * m[2] * inv, zz = m[6] - m[3] * m[3] * inv;
    float xy = m[7] - m[1] * m[2] * inv, xz = m[8] - m[1] * m[3] * inv, yz = m[9] - m[2] * m[3] * inv;
    float x = xx + xy + xz, y = xy + yy + yz, z = xz + yz + zz;
    if (xx >= yy && xx >= zz) { x = xx; y = xy; z = xz; } else if (yy >= zz) { x = xy; y = yy; z = yz; } else { x = xz; y = yz; z = zz; }
    float top = 0;
    for (int round = 0; round < 3; round++)
    {
        float a = xx * x + xy * y + xz * z, b = xy * x + yy * y + yz * z, c = xz * x + yz * y + zz * z;
        float size = x * x + y * y + z * z;
        if (size < 1e-12f) return xx + yy + zz;
        top = (a * x + b * y + c * z) / size;
        float scale = 1 / (1e-12f + (a < 0 ? -a : a) + (b < 0 ? -b : b) + (c < 0 ? -c : c));
        x = a * scale; y = b * scale; z = c * scale;
    }
    float rest = xx + yy + zz - top;
    return rest > 0 ? rest : 0;
}

/* Xếp hạng mọi cách chia vùng, trả về số cách (≤ want) tốt nhất. */
static int rank_partitions(const float moments[16][10], int regions, int count, int want, int out[8])
{
    float score[8];
    int found = 0;
    for (int p = 0; p < count; p++)
    {
        float sums[3][10] = {{0}};
        for (int k = 0; k < 16; k++)
        {
            float *s = sums[region_of(regions, p, k)];
            for (int i = 0; i < 10; i++) s[i] += moments[k][i];
        }
        float total = 0;
        for (int s = 0; s < regions; s++) total += residual(sums[s]);
        int at = found < want ? found++ : want;
        if (at == want) { if (total >= score[want - 1]) continue; at = want - 1; }
        while (at > 0 && score[at - 1] > total) { score[at] = score[at - 1]; out[at] = out[at - 1]; at--; }
        score[at] = total; out[at] = p;
    }
    return found;
}

static void write_block(const choice *c, uint8_t *dst)
{
    const mode_info *m = &modes[c->mode];
    bits128 out = {0, 0, 0};
    put(&out, 1u << c->mode, c->mode + 1);
    if (m->partition_bits) put(&out, (uint64_t)c->partition, m->partition_bits);
    if (c->mode == 4 || c->mode == 5)
    {
        put(&out, (uint64_t)c->rotation, 2);
        if (c->mode == 4) put(&out, (uint64_t)c->selector, 1);
        int bits[2] = {c->mode == 4 && c->selector ? 3 : 2, c->mode == 4 && !c->selector ? 3 : 2};
        int swap[2];
        for (int s = 0; s < 2; s++) swap[s] = c->part[s].index[0] >> (bits[s] - 1) & 1;
        for (int i = 0; i < 3; i++) for (int e = 0; e < 2; e++) put(&out, (uint64_t)c->part[0].q[e ^ swap[0]][i], m->color);
        for (int e = 0; e < 2; e++) put(&out, (uint64_t)c->part[1].q[e ^ swap[1]][0], m->alpha);
        int first = c->mode == 4 && c->selector; /* bảng 2 bit luôn đứng trước */
        for (int t = 0; t < 2; t++)
        {
            int s = t ^ first, top = (1 << bits[s]) - 1;
            for (int k = 0; k < 16; k++) put(&out, (uint64_t)(swap[s] ? top - c->part[s].index[k] : c->part[s].index[k]), bits[s] - (k == 0));
        }
    }
    else
    {
        int channels = m->alpha ? 4 : 3, top = (1 << m->index) - 1, anchor[3] = {0, 0, 0}, swap[3], seen[3] = {0};
        if (m->regions == 2) anchor[1] = anchor2[c->partition];
        if (m->regions == 3) { anchor[1] = anchor3[c->partition][0]; anchor[2] = anchor3[c->partition][1]; }
        uint8_t index[16];
        for (int k = 0; k < 16; k++) { int s = region_of(m->regions, c->partition, k); index[k] = c->part[s].index[seen[s]++]; }
        for (int s = 0; s < m->regions; s++) swap[s] = index[anchor[s]] >> (m->index - 1) & 1;
        for (int i = 0; i < channels; i++)
            for (int s = 0; s < m->regions; s++)
                for (int e = 0; e < 2; e++) put(&out, (uint64_t)c->part[s].q[e ^ swap[s]][i], i == 3 ? m->alpha : m->color);
        if (m->parity)
            for (int s = 0; s < m->regions; s++)
                for (int e = 0; e < (m->parity == 1 ? 2 : 1); e++) put(&out, (uint64_t)c->part[s].parity[e ^ swap[s]], 1);
        for (int k = 0; k < 16; k++)
        {
            int s = region_of(m->regions, c->partition, k);
            put(&out, (uint64_t)(swap[s] ? top - index[k] : index[k]), m->index - (k == anchor[s]));
        }
    }
    memcpy(dst, &out.lo, 8);
    memcpy(dst + 8, &out.hi, 8);
}

/* Khối đục một màu: chế độ đầu tiên trong 0–3 chứa đúng màu đó ở cả hai đầu mút, mọi chỉ số bằng 1. Publishing Tools chọn y như vậy. */
static int solid_block(const uint8_t color[4], uint8_t *dst)
{
    for (int mode = 0; mode < 4; mode++)
    {
        const mode_info *m = &modes[mode];
        for (int p = 0; p < (m->parity ? 2 : 1); p++)
        {
            choice c = {mode, 0, 0, 0, {{{{0}}, {0}, {0}, 0}}, 0};
            int exact = 1;
            for (int i = 0; i < 3; i++)
            {
                int q = quantize(color[i], m->color, m->parity ? p : -1);
                exact &= restore(q, m->color, m->parity ? p : -1) == color[i];
                for (int s = 0; s < 3; s++) c.part[s].q[0][i] = c.part[s].q[1][i] = q;
            }
            if (!exact) continue;
            for (int s = 0; s < 3; s++)
            {
                c.part[s].parity[0] = c.part[s].parity[1] = p;
                memset(c.part[s].index, 1, sizeof c.part[s].index);
            }
            write_block(&c, dst);
            return 1;
        }
    }
    return 0;
}

static void encode_block(const uint8_t source[16][4], uint8_t *dst)
{
    int plain = 1;
    for (int k = 1; k < 16; k++) plain &= !memcmp(source[k], source[0], 4);
    if (plain && source[0][3] == 255 && solid_block(source[0], dst)) return;
    float px[16][4];
    int opaque = 1;
    for (int k = 0; k < 16; k++) { for (int c = 0; c < 4; c++) px[k][c] = source[k][c]; opaque &= source[k][3] == 255; }
    choice best;
    best.error = 1e30f;
    try_partition(px, 6, 0, opaque, 4, 1, &best);
    const float enough = 1.5f; /* tổng bình phương của cả khối: dưới nửa nấc mỗi kênh thì không chế độ nào khá hơn nhìn thấy được */
    if (best.error > enough)
    {
        float moments[16][10];
        for (int k = 0; k < 16; k++)
        {
            float r = px[k][0], g = px[k][1], b = px[k][2];
            const float row[10] = {1, r, g, b, r * r, g * g, b * b, r * g, r * b, g * b};
            memcpy(moments[k], row, sizeof row);
        }
        int two[8], three[8], small[8];
        if (opaque)
        {
            int n = rank_partitions((const float (*)[10])moments, 2, 64, 8, two);
            for (int i = 0; i < n; i++) try_partition(px, 1, two[i], 1, 3, 0, &best);
            for (int i = 0; i < n; i++) try_partition(px, 3, two[i], 1, 3, 0, &best);
            int m = rank_partitions((const float (*)[10])moments, 3, 64, 5, three);
            for (int i = 0; i < m; i++) try_partition(px, 2, three[i], 1, 3, 0, &best);
            int s = rank_partitions((const float (*)[10])moments, 3, 16, 8, small);
            for (int i = 0; i < s; i++) try_partition(px, 0, small[i], 1, 3, 0, &best);
        }
        else
        {
            int n = rank_partitions((const float (*)[10])moments, 2, 64, 8, two);
            for (int i = 0; i < n; i++) try_partition(px, 7, two[i], 0, 3, 0, &best);
        }
        for (int rotation = 0; rotation < 4; rotation++)
        {
            try_split(px, 5, rotation, 0, 3, 0, &best);
            try_split(px, 4, rotation, 0, 3, 0, &best);
            try_split(px, 4, rotation, 1, 3, 0, &best);
        }
        /* làm lại bản thắng cuộc kỹ hơn */
        choice fine = best;
        fine.error = best.error + 1e-3f;
        if (best.mode == 4 || best.mode == 5) try_split(px, best.mode, best.rotation, best.selector, 5, 3, &fine);
        else try_partition(px, best.mode, best.partition, opaque, 5, 3, &fine);
        if (fine.error < best.error) best = fine;
    }
    write_block(&best, dst);
}
/* Mã hoá các hàng khối [first_row, first_row + rows) của ảnh RGBA; mép ảnh lặp lại điểm cuối. dst trỏ tới hàng khối đầu tiên của đoạn này. */
void ff_bc7_encode(const uint8_t *rgba, int32_t width, int32_t height, int32_t first_row, int32_t rows, uint8_t *dst)
{
    int columns = (width + 3) / 4;
    for (int by = first_row; by < first_row + rows; by++)
    {
        for (int bx = 0; bx < columns; bx++, dst += 16)
        {
            uint8_t px[16][4];
            for (int y = 0; y < 4; y++)
            {
                int py = by * 4 + y < height ? by * 4 + y : height - 1;
                for (int x = 0; x < 4; x++)
                {
                    int at = bx * 4 + x < width ? bx * 4 + x : width - 1;
                    memcpy(px[y * 4 + x], rgba + ((int64_t)py * width + at) * 4, 4);
                }
            }
            encode_block((const uint8_t (*)[4])px, dst);
        }
    }
}
