/* Game giả cho các lệnh CHEAT* của bản chạy trên máy tính (host/test_cheats.py). Bộ nhớ của game là tệp, nên bài thử đọc và sửa được như chính game đang làm:
 *   $PSVH_ROOT/sim/<mã game>/modules   mỗi dòng "<handle> <địa chỉ hex> <cỡ hex> <đường dẫn>"; handle "-" là vùng không thuộc module nào
 *   $PSVH_ROOT/sim/<mã game>/<địa chỉ hex>.bin   nội dung từ địa chỉ đó; phần vượt quá cỡ tệp coi như chưa nạp
 *   $PSVH_ROOT/sim/<mã game>/writes    còn được ghi bấy nhiêu lần rồi hỏng (không có tệp: không giới hạn)
 *   $PSVH_ROOT/sim/processes           mỗi dòng một tên tiến trình khác trên máy
 * Biến môi trường: PSVH_FW (0x14000000…), PSVH_NO_WATCH (không nghe được lúc game mở). SPDX-License-Identifier: GPL-3.0-or-later */
#define PSVH_HOST_RAW 1
#include "host.h"
#include "../src/cheats.h"

#include <stdlib.h>
#include <string.h>

int host_running(char title[16]);

int host_game(int *pid, char title[16]) {
    *pid = host_running(title);
    return *pid != 0;
}

const char *host_other_process(int i) {
    static _Thread_local char line[64];
    FILE *f = fopen(host_path("/sim/processes"), "r");
    int found = 0;
    while (f && !found && fgets(line, sizeof line, f)) found = i-- == 0;
    if (f) fclose(f);
    line[strcspn(line, "\n")] = 0;
    return found ? line : NULL;
}

/* Vùng thứ i của game đang chạy với pid này. */
static int region(int pid, int i, module_t *m, int *owned) {
    char title[16], path[128], line[400], handle[16];
    unsigned long long base, size;
    if (host_running(title) != pid || !title[0]) return 0;
    snprintf(path, sizeof path, "/sim/%s/modules", title);
    FILE *f = fopen(host_path(path), "r");
    int found = 0;
    while (f && !found && fgets(line, sizeof line, f)) {
        char where[256] = "";
        if (sscanf(line, "%15s %llx %llx %255s", handle, &base, &size, where) < 3 || i-- != 0) continue;
        found = 1;
        *owned = handle[0] != '-';
        m->handle = *owned ? strtoull(handle, NULL, 10) : ~0ull;
        m->base = base;
        m->size = size;
        snprintf(m->path, sizeof m->path, "%s", where);
    }
    if (f) fclose(f);
    return found;
}

int host_module(int pid, int i, module_t *m) {
    int owned = 0;
    for (int k = 0; region(pid, k, m, &owned); k++)
        if (owned && i-- == 0) return 1;
    return 0;
}

static FILE *memory(int pid, uint64_t va, uint64_t *at, uint64_t *left, int *code, const char *mode) {
    module_t m;
    char title[16], path[128];
    int owned = 0;
    for (int i = 0; region(pid, i, &m, &owned); i++) {
        if (va < m.base || va >= m.base + m.size) continue;
        host_running(title);
        snprintf(path, sizeof path, "/sim/%s/%llx.bin", title, (unsigned long long)m.base);
        FILE *f = fopen(host_path(path), mode);
        if (!f) return NULL;
        fseeko(f, 0, SEEK_END);
        uint64_t size = (uint64_t)ftello(f);
        *at = va - m.base;
        *left = *at < size ? size - *at : 0;
        *code = owned;
        if (*left) return f;
        fclose(f);
        return NULL;
    }
    return NULL;
}

int host_translate(int pid, uint64_t va, uint64_t *len, int *code) {
    uint64_t at, left;
    FILE *f = memory(pid, va, &at, &left, code, "rb");
    if (!f) return 0;
    fclose(f);
    *len = 4096 - va % 4096;
    if (*len > left) *len = left;
    return 1;
}

int host_copy(int pid, uint64_t va, void *buf, size_t n, int write) {
    uint64_t at, left;
    int code;
    if (write) {
        char title[16], path[128];
        host_running(title);
        snprintf(path, sizeof path, "/sim/%s/writes", title);
        FILE *f = fopen(host_path(path), "r+");
        int budget = 1;
        if (f) {
            if (fscanf(f, "%d", &budget) != 1) budget = 0;
            rewind(f);
            fprintf(f, "%-8d", budget > 0 ? budget - 1 : 0);
            fclose(f);
        }
        if (budget <= 0) return -1;
    }
    FILE *f = memory(pid, va, &at, &left, &code, write ? "r+b" : "rb");
    if (!f) return -1;
    fseeko(f, (off_t)at, SEEK_SET);
    size_t done = n <= left ? (write ? fwrite(buf, 1, n, f) : fread(buf, 1, n, f)) : 0;
    fclose(f);
    return done == n ? 0 : -1;
}
