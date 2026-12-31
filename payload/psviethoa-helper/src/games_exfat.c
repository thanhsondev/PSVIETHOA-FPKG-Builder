/* Đọc vài tệp nhỏ trong ảnh đĩa exFAT mà không gắn nó: đủ để biết đây là game nào và ảnh có bị cụt không, trước khi nhờ nhân hệ điều hành gắn. Mọi con số
 * trong ảnh đều bị nghi ngờ: ảnh hỏng chỉ được phép trả về lỗi.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "games.h"

#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/stat.h>
#include <unistd.h>

#define FOLDER_MAX (4u << 20) /* 131.072 mục: thư mục gốc của một game không bao giờ tới */

static uint32_t le32(const uint8_t *p) { return (uint32_t)p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24; }
static uint64_t le64(const uint8_t *p) { return (uint64_t)le32(p) | (uint64_t)le32(p + 4) << 32; }

static int read_at(int fd, uint64_t at, void *buf, size_t n) {
    size_t got = 0;
    while (got < n) {
        ssize_t r = pread(fd, (uint8_t *)buf + got, n - got, (off_t)(at + got));
        if (r < 0 && errno == EINTR) continue;
        if (r <= 0) return -1;
        got += (size_t)r;
    }
    return 0;
}

int exfat_open(exfat_t *x, const char *path, char *why, size_t cap) {
    uint8_t boot[512];
    struct stat st;
    memset(x, 0, sizeof *x);
    x->fd = open(path, O_RDONLY | O_NONBLOCK);
    if (x->fd < 0 || fstat(x->fd, &st) != 0 || !S_ISREG(st.st_mode) || read_at(x->fd, 0, boot, sizeof boot) != 0) {
        snprintf(why, cap, "%s", "unreadable");
        exfat_close(x);
        return -1;
    }
    if (memcmp(boot + 3, "EXFAT   ", 8) != 0) {
        /* Ảnh cả ổ đĩa (có bảng phân vùng) hoặc không phải exFAT: nhân chỉ gắn được một phân vùng trần. */
        snprintf(why, cap, "%s", "not a plain exFAT volume");
        exfat_close(x);
        return -2;
    }
    unsigned sector = boot[108], spc = boot[109];
    if (sector != 9) {
        snprintf(why, cap, "%u-byte sectors", sector < 16 ? 1u << sector : 0u);
        exfat_close(x);
        return -2;
    }
    uint64_t volume = le64(boot + 72), fat = le32(boot + 80), fat_len = le32(boot + 84), heap = le32(boot + 88), clusters = le32(boot + 92);
    x->root = le32(boot + 96);
    int sane = boot[510] == 0x55 && boot[511] == 0xAA && spc <= 16 && volume <= (uint64_t)1 << 40 && fat >= 24 && clusters > 0 && clusters < 0xFFFFFFF6u &&
               fat_len * 512 >= (clusters + 2) * 4 && fat + fat_len <= heap && heap + (clusters << spc) <= volume && x->root >= 2 && x->root < clusters + 2;
    if (!sane) {
        snprintf(why, cap, "%s", "the exFAT header is damaged");
        exfat_close(x);
        return -1;
    }
    if (volume * 512 > (uint64_t)st.st_size) {
        snprintf(why, cap, "%lld of %llu bytes", (long long)st.st_size, (unsigned long long)(volume * 512));
        exfat_close(x);
        return -1;
    }
    x->fat_at = fat * 512;
    x->heap_at = heap * 512;
    x->clusters = (uint32_t)clusters;
    x->cluster_size = 512u << spc;
    return 0;
}

void exfat_close(exfat_t *x) {
    if (x->fd >= 0) close(x->fd);
    x->fd = -1;
}

/* Cụm kế tiếp: 0 khi hết chuỗi hoặc chuỗi hỏng. */
static uint32_t next_cluster(exfat_t *x, uint32_t c, int contiguous) {
    uint8_t raw[4];
    if (contiguous) c++;
    else if (read_at(x->fd, x->fat_at + (uint64_t)c * 4, raw, 4) != 0) return 0;
    else c = le32(raw);
    return c >= 2 && c < x->clusters + 2 ? c : 0;
}

static uint8_t *read_chain(exfat_t *x, const exfat_entry_t *e, size_t want) {
    uint8_t *buf = malloc(want ? want : 1);
    uint32_t c = e->first;
    size_t got = 0;
    if (buf && want && (c < 2 || c >= x->clusters + 2)) c = 0;
    while (buf && got < want) {
        size_t n = want - got < x->cluster_size ? want - got : x->cluster_size;
        if (!c || read_at(x->fd, x->heap_at + (uint64_t)(c - 2) * x->cluster_size, buf + got, n) != 0) {
            free(buf);
            return NULL;
        }
        got += n;
        c = next_cluster(x, c, e->contiguous);
    }
    return buf;
}

/* Thư mục gốc không ghi cỡ: đi theo chuỗi cụm. Giới hạn cũng chặn chuỗi quay vòng. */
static uint64_t chain_bytes(exfat_t *x, uint32_t c) {
    uint64_t n = 0;
    for (; c && n < FOLDER_MAX; c = next_cluster(x, c, 0)) n += x->cluster_size;
    return n;
}

static int find_in(exfat_t *x, const exfat_entry_t *folder, const char *name, exfat_entry_t *out) {
    size_t size = folder->size > FOLDER_MAX ? FOLDER_MAX : (size_t)folder->size, want = strlen(name);
    uint8_t *d = read_chain(x, folder, size);
    int found = 0;
    if (!d) return -1;
    for (size_t at = 0; at + 32 <= size && d[at] != 0 && !found;) {
        size_t span = d[at] == 0x85 ? 32u * (1u + d[at + 1]) : 32u;
        if (d[at] == 0x85 && at + span <= size && d[at + 1] >= 2 && d[at + 32] == 0xC0 && d[at + 35] == want) {
            size_t n = 0;
            int same = 1;
            for (size_t j = at + 64; j < at + span && d[j] == 0xC1 && n < want; j += 32)
                for (size_t k = 2; k < 32 && n < want; k += 2, n++) {
                    char one[2] = { (char)d[j + k], 0 }, other[2] = { name[n], 0 };
                    same &= d[j + k + 1] == 0 && strcasecmp(one, other) == 0;
                }
            if (same && n == want) {
                out->folder = (d[at + 4] & 0x10) != 0;
                out->contiguous = (d[at + 33] & 2) != 0;
                out->first = le32(d + at + 32 + 20);
                out->size = le64(d + at + 32 + 24);
                found = 1;
            }
        }
        at += span;
    }
    free(d);
    return found;
}

int exfat_find(exfat_t *x, const char *path, exfat_entry_t *out) {
    exfat_entry_t at = { x->root, chain_bytes(x, x->root), 1, 0 };
    while (*path) {
        char name[64];
        size_t n = strcspn(path, "/");
        if (n == 0 || n >= sizeof name || !at.folder) return 0;
        snprintf(name, sizeof name, "%.*s", (int)n, path);
        int rc = find_in(x, &at, name, out);
        if (rc != 1) return rc;
        at = *out;
        path += n + (path[n] == '/');
    }
    return 1;
}

int exfat_read(exfat_t *x, const exfat_entry_t *e, char *buf, size_t cap) {
    size_t want = e->size < cap - 1 ? (size_t)e->size : cap - 1;
    uint8_t *d = read_chain(x, e, want);
    if (!d) return -1;
    memcpy(buf, d, want);
    buf[want] = 0;
    free(d);
    return (int)want;
}
