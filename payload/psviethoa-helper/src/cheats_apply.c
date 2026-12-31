/* Áp dụng và tháo một cheat trong game đang chạy: tính địa chỉ, kiểm tra byte gốc, ghi cả cheat hoặc không ghi gì, giữ lại những gì cần để trả về như cũ.
 *
 * Chuyển từ ps5upload (payload/src/cheats.c), bản ấy từ elf-arsenal. GPL-3.0-or-later. Game vẫn chạy trong lúc ghi (dừng game bằng ptrace hay SIGSTOP làm treo game);
 * thứ an toàn là thứ tự ghi của cheats_plan: phần mã thêm vào trước, lệnh nhảy tới nó sau, lúc tháo thì ngược lại.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "cheats_apply.h"

#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

void why(result_t *r, const char *fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(r->reason, sizeof r->reason, fmt, ap);
    va_end(ap);
    cheat_tidy(r->reason, sizeof r->reason); /* tên module, tên tệp chạy đến từ tệp cheat */
}

static int wait_for(result_t *r) {
    r->wait = 1;
    return -1;
}

/* ── Địa chỉ gốc ────────────────────────────────────────────────────────── */

/* Nơi nạp tệp chạy của game, mốc của mọi offset. Game PS5: module 0. Game PS4: module 0 khi nó đúng là eboot.bin, không thì module tên eboot.bin, không nữa thì
 * 0x400000 (cheat_exe_base_pick ghi lại vì sao). 0 khi chưa nạp. */
static uint64_t exe_base(const target_t *t) {
    cheat_exe_seen_t zero, named;
    module_t m;
    int ps4 = strncmp(t->title, "CUSA", 4) == 0;
    memset(&zero, 0, sizeof zero);
    memset(&named, 0, sizeof named);
    if (module_by_handle(t->pid, 0, &m) == 1) {
        zero.found = 1;
        zero.base = m.base;
        zero.size = m.size;
        memcpy(zero.path, m.path, sizeof zero.path);
    }
    if (ps4 && !(zero.found && cheat_module_is_game(0, zero.path)) && module_by_name(t->pid, "eboot.bin", &m) == 1) {
        named.found = 1;
        named.base = m.base;
        named.size = m.size;
        memcpy(named.path, m.path, sizeof named.path);
    }
    return cheat_exe_base_pick(ps4, &zero, &named, NULL);
}

/* Mọi vị trí của cheat với địa chỉ thật (chưa đọc bộ nhớ). NULL kèm lý do khi không tính được. */
static cheat_loc_t *resolve(const target_t *t, const cheat_file_t *f, const cheat_t *c, int *n, result_t *r) {
    int count = 0, k = 0, section = 0;
    module_t m;
    uint64_t base = 0, section_base = 0;
    if (c->bad[0] || !c->n) {
        why(r, "bad_cheat|%s", c->bad[0] ? c->bad : "empty|0");
        return NULL;
    }
    if (c->module[0]) {
        if (module_by_name(t->pid, c->module, &m) == 1) base = m.base;
    } else {
        base = exe_base(t);
    }
    if (!base) {
        if (c->module[0]) why(r, "module_missing|%.60s", c->module);
        else why(r, "not_loaded");
        wait_for(r);
        return NULL;
    }
    for (int i = 0; i < c->n; i++) count += (c->places[i].len + CHEAT_PLAN_MAX_BYTES - 1) / CHEAT_PLAN_MAX_BYTES;
    cheat_loc_t *l = count <= CHEAT_PLAN_MAX_APPLY ? calloc((size_t)count, sizeof *l) : NULL;
    if (!l) {
        why(r, count > CHEAT_PLAN_MAX_APPLY ? "bad_cheat|many|0" : "no_memory");
        return NULL;
    }
    for (int i = 0; i < c->n; i++) {
        const place_t *p = &c->places[i];
        uint64_t at = p->offset;
        if (!p->absolute && p->section > 0) {
            if (section != p->section) {
                section_base = module_by_handle(t->pid, (uint64_t)p->section, &m) == 1 ? m.base : 0;
                section = p->section;
            }
            if (!section_base) {
                why(r, "module_missing|#%d", p->section);
                wait_for(r);
                free(l);
                return NULL;
            }
            at += section_base;
        } else if (!p->absolute) {
            at += base;
        }
        for (int done = 0; done < p->len; done += CHEAT_PLAN_MAX_BYTES, k++) {
            int len = p->len - done < CHEAT_PLAN_MAX_BYTES ? p->len - done : CHEAT_PLAN_MAX_BYTES;
            l[k].addr = (intptr_t)(at + (uint64_t)done);
            l[k].len = len;
            memcpy(l[k].on, f->data + p->at + done, (size_t)len);
            memcpy(l[k].off, f->data + p->at + p->len + done, (size_t)len);
            if (!cheat_addr_ok(l[k].addr, len)) {
                why(r, "bad_cheat|address|%d", i + 1);
                free(l);
                return NULL;
            }
        }
    }
    *n = count;
    return l;
}

/* ── Đọc, so, ghi ───────────────────────────────────────────────────────── */

static int all_zero(const uint8_t *b, int len) {
    for (int i = 0; i < len; i++)
        if (b[i]) return 0;
    return 1;
}

/* Trang mã đọc ra toàn số 0: game chưa nạp tới. */
static int not_loaded_yet(const cheat_loc_t *l) { return all_zero(l->cur, l->len) && !all_zero(l->off, l->len); }

static int read_all(const target_t *t, cheat_loc_t *l, int n, result_t *r) {
    for (int i = 0; i < n; i++) {
        if (mem_read(t->pid, (uint64_t)l[i].addr, l[i].cur, (size_t)l[i].len) == 0) continue;
        why(r, "unreadable|%d", i + 1);
        return wait_for(r);
    }
    return 0;
}

static int all_ours(const target_t *t, const cheat_loc_t *l, int n, result_t *r) {
    char module[80];
    for (int i = 0; i < n; i++) {
        int ok = mem_ours(t->pid, (uint64_t)l[i].addr, (size_t)l[i].len, module, sizeof module);
        if (ok == 1) continue;
        if (ok < 0) {
            why(r, "busy");
            return wait_for(r);
        }
        why(r, "not_game_memory|%d|%s", i + 1, module);
        return -1;
    }
    return 0;
}

typedef struct {
    const target_t *t;
    int             failed;
} writer_t;

static int op_write(void *ctx, intptr_t addr, const uint8_t *data, size_t len) {
    writer_t *w = ctx;
    /* Hỏi lại danh tính ngay trước mỗi lần ghi, kể cả lúc hoàn tác: pid của game vừa đóng có thể đã thuộc về tiến trình khác. */
    int rc = game_is(w->t->pid, w->t->title) ? mem_write(w->t->pid, (uint64_t)addr, data, len) : -4;
    if (rc != 0) {
        w->failed++;
        plog("cheats: write %d bytes at 0x%llx -> %d", (int)len, (unsigned long long)addr, rc);
    }
    return rc;
}

static int op_alive(void *ctx) {
    const writer_t *w = ctx;
    return game_is(w->t->pid, w->t->title);
}

static int write_all(const target_t *t, cheat_loc_t *l, int n, int on, const ranges_t *keep, result_t *r) {
    writer_t w = { t, 0 };
    cheat_mem_ops_t ops = { &w, op_write, op_alive };
    char text[200];
    if (cheat_plan_apply(l, n, on, keep ? keep->v : NULL, keep ? keep->n : 0, &ops, text, sizeof text) == 0) return 0;
    plog("cheats: %s %s: %s", t->title, on ? "on" : "off", text);
    if (!game_is(t->pid, t->title)) why(r, "game_closed");
    else if (w.failed > 1) why(r, "write_broken");
    else if (w.failed) why(r, "write_failed");
    else why(r, on ? "mismatch|?" : "undo_failed");
    return -1;
}

/* ── JSON, SHN, MC4 ─────────────────────────────────────────────────────── */

static int plain_on(const target_t *t, slot_t *s, result_t *r) {
    int n = 0;
    cheat_loc_t *l = resolve(t, s->file, s->c, &n, r);
    if (!l) return -1;
    int rc = read_all(t, l, n, r);
    for (int i = 0; i < n && rc == 0; i++) {
        if (cheat_loc_state(&l[i]) != CHEAT_LOC_MISMATCH) continue;
        rc = -1;
        if (not_loaded_yet(&l[i])) {
            why(r, "not_loaded");
            wait_for(r);
        } else {
            why(r, "mismatch|%d", i + 1);
        }
    }
    if (rc == 0) rc = all_ours(t, l, n, r);
    if (rc == 0) {
        cheats_before_write();
        rc = write_all(t, l, n, 1, NULL, r);
    }
    free(l);
    return rc;
}

static int plain_off(const target_t *t, slot_t *s, const ranges_t *keep, result_t *r) {
    int n = 0;
    cheat_loc_t *l = resolve(t, s->file, s->c, &n, r);
    /* Tính không ra địa chỉ thì lúc bật cũng không ghi được gì: không có gì để trả lại. */
    if (!l) return 0;
    int rc = read_all(t, l, n, r);
    if (rc == 0 && !cheat_absent(l, n)) {
        char module[80];
        for (int i = 0; i < n && rc == 0; i++)
            if (mem_ours(t->pid, (uint64_t)l[i].addr, (size_t)l[i].len, module, sizeof module) == 0) rc = 1; /* chưa từng ghi ở đó */
        rc = rc == 1 ? 0 : write_all(t, l, n, 0, keep, r);
    }
    free(l);
    return rc;
}

/* ── Bản vá XML ─────────────────────────────────────────────────────────── */

/* Đọc các dòng của bản vá ngay khi bật, một lần: tệp trên ổ có đổi sau đó cũng không ảnh hưởng. */
static void xml_prepare(slot_t *s) {
    char *text = cheat_xml_text(s->file->path);
    if (!text || gp_meta(text, s->c->entry, &s->meta) != 0) snprintf(s->lines_error, sizeof s->lines_error, "entry not found");
    else s->line_count = gp_lines(text, s->c->entry, &s->lines, s->lines_error, sizeof s->lines_error);
    free(text);
}

void slot_init(slot_t *s, cheat_file_t *file, cheat_t *c) {
    memset(s, 0, sizeof *s);
    s->file = file;
    s->c = c;
    s->key = c->key;
    if (c->xml) xml_prepare(s);
}

void slot_clear(slot_t *s) {
    free(s->lines);
    free(s->rec);
    memset(s, 0, sizeof *s);
}

static void xml_forget(slot_t *s) {
    free(s->rec);
    s->rec = NULL;
    s->rec_count = s->blind = 0;
}

/* Module chứa bản vá: thư viện nêu trong AppElf, hoặc tệp chạy của game. 1 khi có và đúng là của game. */
static int xml_home(const target_t *t, const slot_t *s, module_t *m, result_t *r) {
    const char *elf = s->meta.app_elf;
    int library = gp_elf_is_module(elf), found;
    if (library) {
        found = module_by_name(t->pid, elf, m);
        if (found != 1) {
            why(r, "module_missing|%s", elf);
            wait_for(r);
            return 0;
        }
    } else {
        found = module_by_handle(t->pid, 0, m);
        if (found == 1 && !cheat_module_is_game(0, m->path)) found = module_by_name(t->pid, "eboot.bin", m);
    }
    if (found != 1 || !m->base || !m->size) {
        why(r, "not_loaded");
        wait_for(r);
        return 0;
    }
    const char *leaf = strrchr(m->path, '/');
    leaf = leaf ? leaf + 1 : m->path;
    if (!cheat_module_is_game(m->handle, m->path)) {
        why(r, "not_game_memory|1|%.60s", leaf);
        return 0;
    }
    if (!library && !gp_elf_ok(elf, m->path)) {
        why(r, "wrong_executable|%.40s|%.40s", elf, leaf);
        return 0;
    }
    return 1;
}

#define SCAN_CHUNK (1024u * 1024u)
#define SCAN_PAGE  0x4000u

/* Một lượt qua cả module: chỗ khớp đầu tiên của mọi mẫu (site: chính dòng đó, cave: chỗ trống của dòng jump32), -1 khi không thấy. Đoạn không đọc được thì đọc từng
 * trang và chỉ tìm trong các trang đọc được; *partial = 1 khi có trang như vậy (game có thể chưa nạp xong). */
static int xml_scan(const target_t *t, const module_t *m, const slot_t *s, int64_t *site, int64_t *cave, int *partial) {
    int pending = 0, longest = 1;
    *partial = 0;
    for (int i = 0; i < s->line_count; i++) {
        const gp_line_t *l = &s->lines[i];
        site[i] = cave[i] = -1;
        if (l->by_pattern) pending++;
        if (l->kind == GP_JUMP32) pending++;
        if (l->by_pattern && l->pat_len > longest) longest = l->pat_len;
        if (l->kind == GP_JUMP32 && l->tpat_len > longest) longest = l->tpat_len;
    }
    if (!pending) return 0;
    uint8_t *buf = malloc(SCAN_CHUNK + (size_t)longest);
    if (!buf) return -1;
    for (uint64_t pos = 0; pos < m->size && pending > 0; pos += SCAN_CHUNK) {
        size_t want = SCAN_CHUNK + (size_t)longest - 1;
        if (pos + want > m->size) want = (size_t)(m->size - pos);
        int whole = mem_read(t->pid, m->base + pos, buf, want) == 0;
        if (mem_code_refused) break;
        for (size_t from = 0; from < want;) {
            size_t to = want;
            if (!whole) {
                /* Đoạn liền nhau dài nhất đọc được, bắt đầu từ from. */
                for (to = from; to < want; to += SCAN_PAGE) {
                    size_t len = want - to < SCAN_PAGE ? want - to : SCAN_PAGE;
                    if (mem_read(t->pid, m->base + pos + to, buf + to, len) != 0) {
                        *partial = 1;
                        break;
                    }
                }
                if (to > want) to = want;
            }
            for (int i = 0; i < s->line_count && to > from; i++) {
                const gp_line_t *l = &s->lines[i];
                long at = l->by_pattern && site[i] < 0 ? gp_find(buf + from, to - from, l->pat, l->wild, l->pat_len) : -1;
                if (at >= 0) {
                    site[i] = (int64_t)(m->base + pos + from + (uint64_t)at);
                    pending--;
                }
                at = l->kind == GP_JUMP32 && cave[i] < 0 ? gp_find(buf + from, to - from, l->tpat, l->twild, l->tpat_len) : -1;
                if (at >= 0) {
                    cave[i] = (int64_t)(m->base + pos + from + (uint64_t)at);
                    pending--;
                }
            }
            from = to < want ? to + SCAN_PAGE : want;
        }
    }
    free(buf);
    return 0;
}

typedef struct {
    cheat_loc_t *v;
    int          n, cap;
} locs_t;

static int push(locs_t *l, uint64_t addr, const uint8_t *bytes, int len) {
    for (int done = 0; done < len; done += CHEAT_PLAN_MAX_BYTES) {
        int part = len - done < CHEAT_PLAN_MAX_BYTES ? len - done : CHEAT_PLAN_MAX_BYTES;
        if (l->n >= CHEAT_PLAN_MAX_APPLY) return -1;
        if (l->n == l->cap) {
            int cap = l->cap ? l->cap * 2 : 32;
            cheat_loc_t *grown = realloc(l->v, (size_t)cap * sizeof *grown);
            if (!grown) return -1;
            l->v = grown;
            l->cap = cap;
        }
        cheat_loc_t *x = &l->v[l->n++];
        memset(x, 0, sizeof *x);
        x->addr = (intptr_t)(addr + (uint64_t)done);
        x->len = part;
        memcpy(x->on, bytes + done, (size_t)part);
    }
    return 0;
}

/* Vị trí và byte mới của từng dòng. */
static int xml_lines(const target_t *t, const module_t *m, const slot_t *s, locs_t *out, result_t *r) {
    int64_t *site = malloc((size_t)s->line_count * sizeof *site), *cave = malloc((size_t)s->line_count * sizeof *cave);
    uint8_t *hook = malloc(GP_PATTERN_MAX), *body = malloc(GP_VALUE_MAX + 8);
    int partial = 0, rc = -1;
    if (!site || !cave || !hook || !body || xml_scan(t, m, s, site, cave, &partial) != 0) {
        why(r, "no_memory");
        goto done;
    }
    for (int i = 0; i < s->line_count; i++) {
        const gp_line_t *l = &s->lines[i];
        if ((l->by_pattern && site[i] < 0) || (l->kind == GP_JUMP32 && cave[i] < 0)) {
            if (partial) {
                why(r, "not_loaded");
                wait_for(r);
                r->scan = 1;
            } else {
                why(r, "pattern_missing|%d", i + 1);
            }
            goto done;
        }
        uint64_t at = l->by_pattern ? (uint64_t)(site[i] + l->match_offset) : m->base + l->offset;
        int bad = 0;
        if (l->kind == GP_CALL) {
            uint8_t call[5];
            int32_t rel;
            if (at < m->base || at + 5 > m->base + m->size) {
                why(r, "not_game_memory|%d|—", i + 1);
                goto done;
            }
            if (mem_read(t->pid, at, call, sizeof call) != 0) {
                why(r, "unreadable|%d", i + 1);
                wait_for(r);
                goto done;
            }
            if (call[0] != 0xE8 && call[0] != 0xE9) {
                why(r, "mismatch|%d", i + 1);
                goto done;
            }
            memcpy(&rel, call + 1, sizeof rel);
            bad = push(out, at + 5 + (uint64_t)(int64_t)rel, l->value, l->value_len);
        } else if (l->kind == GP_JUMP32) {
            /* Phần mã thêm vào đứng trước lệnh nhảy tới nó. */
            bad = gp_jump32(at, (uint64_t)cave[i], l->jump_size, l->value, l->value_len, hook, body) != 0 ||
                  push(out, (uint64_t)cave[i], body, l->value_len + 5) != 0 || push(out, at, hook, l->jump_size) != 0;
        } else {
            bad = push(out, at, l->value, l->value_len);
        }
        if (bad) {
            why(r, "bad_cheat|line|%d", i + 1);
            goto done;
        }
    }
    rc = 0;
done:
    free(site);
    free(cave);
    free(hook);
    free(body);
    return rc;
}

static int xml_on(const target_t *t, slot_t *s, result_t *r) {
    module_t m;
    locs_t l = { NULL, 0, 0 };
    if (s->rec) return 0;
    if (s->line_count <= 0) {
        int line = 0;
        plog("cheats: %s #%d: %s", s->file->path, s->c->entry, s->lines_error);
        if (sscanf(s->lines_error, "line %d:", &line) == 1) why(r, "bad_cheat|line|%d", line);
        else why(r, "bad_cheat|empty|0");
        return -1;
    }
    if (!xml_home(t, s, &m, r) || xml_lines(t, &m, s, &l, r) != 0) {
        free(l.v);
        return -1;
    }
    int rc = 0, zero = 1, already = 1;
    for (int i = 0; i < l.n && rc == 0; i++) {
        uint64_t at = (uint64_t)l.v[i].addr;
        if (at >= m.base && at + (uint64_t)l.v[i].len <= m.base + m.size) continue;
        why(r, "not_game_memory|%d|—", i + 1);
        rc = -1;
    }
    if (rc == 0) rc = read_all(t, l.v, l.n, r);
    for (int i = 0; i < l.n && rc == 0; i++) {
        cheat_loc_t *x = &l.v[i];
        /* Bản vá XML không ghi byte gốc: byte đang có trong game chính là byte gốc. */
        memcpy(x->off, x->cur, (size_t)x->len);
        zero &= all_zero(x->cur, x->len);
        already &= memcmp(x->cur, x->on, (size_t)x->len) == 0;
    }
    if (rc == 0 && zero && !already) {
        why(r, "not_loaded");
        rc = wait_for(r);
    }
    if (rc == 0 && !already) {
        cheats_before_write();
        rc = write_all(t, l.v, l.n, 1, NULL, r);
    }
    if (rc != 0) {
        free(l.v);
        return -1;
    }
    s->rec = l.v;
    s->rec_count = l.n;
    s->home = m;
    s->blind = already; /* đã có sẵn trước khi ta bật: không biết byte gốc là gì */
    return 0;
}

/* Các chỗ đã ghi còn thuộc đúng module lúc ghi không: module dời hay gỡ thì địa chỉ cũ có thể là thứ khác. */
static int xml_still_there(const target_t *t, const slot_t *s) {
    module_t m;
    if (module_by_handle(t->pid, s->home.handle, &m) != 1) return 0;
    cheats_module_t was = { s->home.base, s->home.size }, now = { m.base, m.size };
    for (int i = 0; i < s->rec_count; i++)
        if (!cheats_loc_still_ours(&was, &now, (uint64_t)s->rec[i].addr, s->rec[i].len)) return 0;
    return 1;
}

static int xml_off(const target_t *t, slot_t *s, const ranges_t *keep, result_t *r) {
    if (!s->rec) return 0;
    if (!xml_still_there(t, s)) {
        xml_forget(s);
        return 0;
    }
    if (s->blind) {
        why(r, "stays_until_closed");
        return -1;
    }
    int rc = read_all(t, s->rec, s->rec_count, r);
    if (rc == 0) rc = write_all(t, s->rec, s->rec_count, 0, keep, r);
    if (rc == 0) xml_forget(s);
    return rc;
}

/* Game vừa trả lại byte cũ: ghi lại đúng chỗ đã ghi (mẫu không tìm lại được khi byte đã đổi). */
static int xml_again(const target_t *t, slot_t *s, result_t *r) {
    if (!s->rec) return xml_on(t, s, r);
    if (!xml_still_there(t, s)) {
        xml_forget(s);
        why(r, "not_loaded");
        return wait_for(r);
    }
    int rc = read_all(t, s->rec, s->rec_count, r);
    if (rc == 0) {
        cheats_before_write();
        rc = write_all(t, s->rec, s->rec_count, 1, NULL, r);
    }
    return rc;
}

/* ── Cửa chung ──────────────────────────────────────────────────────────── */

int slot_on(const target_t *t, slot_t *s, int again, result_t *r) {
    memset(r, 0, sizeof *r);
    mem_code_refused = 0;
    int rc = !s->c->xml ? plain_on(t, s, r) : again ? xml_again(t, s, r) : xml_on(t, s, r);
    if (rc == 0) return CHEATS_OUT_APPLIED;
    if (mem_code_refused) {
        why(r, "code_locked");
        return CHEATS_OUT_FAILED;
    }
    if (!game_is(t->pid, t->title)) {
        why(r, "game_closed");
        return CHEATS_OUT_WAITING;
    }
    return r->scan ? CHEATS_OUT_WAITING_SCAN : r->wait ? CHEATS_OUT_WAITING : CHEATS_OUT_FAILED;
}

int slot_off(const target_t *t, slot_t *s, const ranges_t *keep, result_t *r) {
    memset(r, 0, sizeof *r);
    mem_code_refused = 0;
    int rc = s->c->xml ? xml_off(t, s, keep, r) : plain_off(t, s, keep, r);
    if (rc != 0 && mem_code_refused) why(r, "stays_until_closed");
    return rc;
}

static int classify(const cheat_loc_t *l, int n) {
    int off = 0;
    for (int i = 0; i < n; i++) {
        int state = cheat_loc_state(&l[i]);
        if (state == CHEAT_LOC_MISMATCH) return not_loaded_yet(&l[i]) ? CHEATS_VERIFY_UNKNOWN : CHEATS_VERIFY_CHANGED;
        off += state == CHEAT_LOC_OFF;
    }
    return off ? CHEATS_VERIFY_REVERTED : CHEATS_VERIFY_ON;
}

int slot_check(const target_t *t, slot_t *s) {
    result_t r;
    int n = 0, seen = CHEATS_VERIFY_UNKNOWN;
    memset(&r, 0, sizeof r);
    if (s->c->xml) {
        if (s->rec && !xml_still_there(t, s)) return CHEATS_VERIFY_REVERTED;
        return s->rec && read_all(t, s->rec, s->rec_count, &r) == 0 ? classify(s->rec, s->rec_count) : CHEATS_VERIFY_UNKNOWN;
    }
    cheat_loc_t *l = resolve(t, s->file, s->c, &n, &r);
    if (l && read_all(t, l, n, &r) == 0) seen = classify(l, n);
    free(l);
    return seen;
}

static int touches(const ranges_t *k, const cheat_loc_t *l) {
    for (int i = 0; k && i < k->n; i++)
        if (l->addr < k->v[i].addr + k->v[i].len && k->v[i].addr < l->addr + l->len) return 1;
    return 0;
}

int slot_hooks(const target_t *t, const slot_t *s, ranges_t *hooks) {
    result_t r;
    int n = 0, rc = 0;
    memset(&r, 0, sizeof r);
    cheat_loc_t *own = s->c->xml ? NULL : resolve(t, s->file, s->c, &n, &r), *l = own ? own : s->rec;
    if (!own) n = s->rec_count;
    for (int i = 0; i < n && rc == 0; i++)
        if (!cheat_loc_is_cave(&l[i])) rc = range_add(hooks, l[i].addr, l[i].len);
    free(own);
    return rc;
}

int cheat_is_on(const target_t *t, const cheat_file_t *f, const cheat_t *c, const ranges_t *hooks, ranges_t *add) {
    result_t r;
    int n = 0, differs = 0, on = 0;
    if (c->xml || c->button) return 0;
    memset(&r, 0, sizeof r);
    cheat_loc_t *l = resolve(t, f, c, &n, &r);
    for (int i = 0; i < n && l; i++) differs |= memcmp(l[i].on, l[i].off, (size_t)l[i].len) != 0;
    if (l && differs && read_all(t, l, n, &r) == 0) {
        on = 1;
        for (int i = 0; i < n && on; i++) on = cheat_loc_state(&l[i]) == CHEAT_LOC_ON;
        int twin = 0;
        for (int i = 0; i < n && on && !twin; i++) twin = !cheat_loc_is_cave(&l[i]) && touches(hooks, &l[i]);
        for (int i = 0; i < n && on > 0 && add && !twin; i++)
            if (range_add(add, l[i].addr, l[i].len) != 0) on = -1;
    }
    free(l);
    return on;
}

int range_add(ranges_t *k, intptr_t addr, int len) {
    if (k->n == k->cap) {
        int cap = k->cap ? k->cap * 2 : 64;
        cheat_range_t *grown = realloc(k->v, (size_t)cap * sizeof *grown);
        if (!grown) return -1;
        k->v = grown;
        k->cap = cap;
    }
    k->v[k->n].addr = addr;
    k->v[k->n++].len = len;
    return 0;
}

int slot_ranges(const target_t *t, const slot_t *s, ranges_t *k) {
    result_t r;
    int n = 0, rc = 0;
    memset(&r, 0, sizeof r);
    for (int i = 0; i < s->rec_count && rc == 0; i++) rc = range_add(k, s->rec[i].addr, s->rec[i].len);
    if (s->c->xml) return rc;
    cheat_loc_t *l = resolve(t, s->file, s->c, &n, &r);
    if (!l) return -1;
    for (int i = 0; i < n && rc == 0; i++) rc = range_add(k, l[i].addr, l[i].len);
    free(l);
    return rc;
}
