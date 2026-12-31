/* Cheat cho game đang chạy: các công tắc, luồng theo dõi game và các lệnh CHEAT*.
 *
 * Chuyển từ ps5upload (payload/src/cheats.c), bản ấy từ elf-arsenal; trạng thái từng cheat (cheats_session) và bộ chống sập (cheats_guard) dùng nguyên của
 * ps5upload. GPL-3.0-or-later. Khác với ps5upload:
 *   - Bật / tắt chỉ có tác dụng trong lần chạy này của game; "tự bật khi mở game" là một công tắc riêng, được lưu.
 *   - Cheat được nhận ra theo tên tệp và tên cheat, không theo số thứ tự: thêm bớt tệp không làm công tắc nhảy sang cheat khác.
 *   - Tệp không bao giờ tự bật cheat của nó ("_sonic_enabled" bị bỏ qua) và không có thư mục "luôn áp dụng".
 *   - Không có gì đang bật và không có gì phải tự bật thì luồng theo dõi ngủ hẳn, không hỏi máy lần nào.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "cheats.h"
#include "cheats_apply.h"
#include "../third_party/ps5upload-cheats/include/cheats_guard.h"

#include <arpa/inet.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/event.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

#include "sqlite3.h"

#define MAX_ON       CHEATS_SESSION_MAX_ITEMS
#define LOOK_WATCHED 10000 /* nghe được lúc game mở: chỉ nhìn lại cho chắc */
#define LOOK_BLIND   1000  /* không nghe được: tự nhìn mỗi giây */
#define LOOK_FRESH   1500  /* game thấy trong chừng này sau lần nhìn không có gì: coi như thấy lúc nó mở */
#define EXE_WAIT     5000  /* đợi eboot.bin của game vừa mở tối đa chừng này */

/* Một khoá cho cả engine: lệnh từ ứng dụng và luồng theo dõi không bao giờ cùng đụng tới game. */
static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;

static struct {
    cheats_session_t s;        /* game đang theo dõi và trạng thái từng cheat */
    target_t         t;
    slot_t           on[MAX_ON]; /* ô trống: file NULL */
    int              n;        /* số cheat đang bật */
    int              ready;    /* eboot.bin đã nạp (hoặc hết thời gian đợi) */
    uint64_t         none_at;  /* lần nhìn gần nhất không thấy game nào */
    uint64_t         looked_at;
    uint64_t         fresh_since;
    cheats_guard_t   guard;
    cheats_sched_t   clock;
    /* Dấu của bộ chống sập, xem cheats_guard.h. */
    int              by_hand, hand_marker, fast, touched, marker_held, marker_synced;
} g;

static int      auto_titles;   /* số game có cheat tự bật */
static int      vietnamese;
static int      watcher_up;
static unsigned wakes;         /* số lần luồng theo dõi thức dậy, để kiểm chứng là nó ngủ thật */
static int      wake_pipe[2] = { -1, -1 };

/* ── Thông báo trên màn hình PS5 ────────────────────────────────────────── */

enum { SAY_COUNT, SAY_ON, SAY_OFF, SAY_PRESSED, SAY_FAILED, SAY_CHANGED, SAY_PAUSED, SAY_CRASHED, SAY_STILL_PAUSED, SAY_OTHER };

static void say(int what, const char *name, int count) {
    static const char *const text[][2] = {
        { "Cheats on for %s: %d", "Đã bật cheat cho %s: %d" },
        { "%s: on", "%s: đã bật" },
        { "%s: off", "%s: đã tắt" },
        { "%s: applied", "%s: đã áp dụng" },
        { "%s could not be switched on. PSVIETHOA FPKG Builder shows why.", "Không bật được %s. Xem lý do trong PSVIETHOA FPKG Builder." },
        { "%s: the game changed this itself, so the cheat no longer works.", "%s: game đã tự đổi chỗ này nên cheat không còn tác dụng." },
        { "%s closed right after its cheats came on, twice. They no longer come on by themselves.", "%s tắt ngay sau khi cheat tự bật, hai lần liền. Đã ngừng tự bật cheat cho game này." },
        { "The PS5 stopped right after cheats were applied to %s. They no longer come on by themselves.", "PS5 dừng đột ngột ngay sau khi áp dụng cheat cho %s. Đã ngừng tự bật cheat cho game này." },
        { "Cheats for %s are paused. Resume them in PSVIETHOA FPKG Builder.", "Cheat của %s đang tạm ngừng. Cho chạy lại trong PSVIETHOA FPKG Builder." },
        { "%s already controls cheats for this game, so none were switched on.", "%s đang giữ cheat của game này nên không tự bật thêm." },
    };
    toast(text[what][vietnamese], name, count);
}

static const char *game_name(const char *title) {
    static char name[256];
    title_display_name(title, name, sizeof name);
    return name[0] ? name : title;
}

/* ── Cheat tự bật: state/<mã game>.auto, mỗi dòng "khoá TAB tên" ─────────── */

static void state_file(const char *title, const char *ext, char *out, size_t cap) { snprintf(out, cap, "%s/%s.%s", CHEATS_STATE, title, ext); }

/* Nội dung tệp, "" khi chưa có, NULL khi có mà không đọc được. Người gọi giải phóng. */
static char *auto_read(const char *title) {
    char path[CHEAT_PATH], *buf = calloc(1, 65536);
    struct stat st;
    state_file(title, "auto", path, sizeof path);
    if (buf && read_small_file(path, buf, 65536) < 0) {
        buf[0] = 0;
        if (stat(path, &st) == 0) {
            free(buf);
            return NULL;
        }
    }
    return buf;
}

static int auto_has(const char *list, uint64_t key) {
    char want[20];
    snprintf(want, sizeof want, "%016llx\t", (unsigned long long)key);
    for (const char *p = list; p && *p; p = strchr(p, '\n') ? strchr(p, '\n') + 1 : NULL)
        if (strncmp(p, want, 17) == 0) return 1;
    return 0;
}

static int auto_count(const char *list) {
    int n = 0;
    for (const char *p = list; p && *p; p++) n += *p == '\n';
    return n;
}

static void count_auto_titles(void) {
    DIR *d = opendir(CHEATS_STATE);
    struct dirent *e;
    int n = 0;
    while (d && (e = readdir(d)) != NULL) {
        const char *dot = strrchr(e->d_name, '.');
        n += dot == e->d_name + 9 && strcmp(dot, ".auto") == 0;
    }
    if (d) closedir(d);
    __atomic_store_n(&auto_titles, n, __ATOMIC_RELEASE);
}

/* Thêm hoặc bỏ một khoá, giữ nguyên các dòng khác. 0 khi đã lưu. */
static int auto_set(const char *title, uint64_t key, const char *name, int on) {
    char path[CHEAT_PATH], *old = auto_read(title);
    size_t cap = old ? strlen(old) + 400 : 0, n = 0;
    char *text = old ? malloc(cap) : NULL;
    int rc = -1;
    if (text) {
        char want[20];
        snprintf(want, sizeof want, "%016llx\t", (unsigned long long)key);
        for (char *p = old; *p;) {
            char *end = strchr(p, '\n');
            size_t len = end ? (size_t)(end - p) + 1 : strlen(p);
            if (strncmp(p, want, 17) != 0) {
                memcpy(text + n, p, len);
                n += len;
            }
            p += len;
        }
        text[n] = 0;
        if (on) snprintf(text + n, cap - n, "%s%.250s\n", want, name);
        state_file(title, "auto", path, sizeof path);
        if (text[0]) rc = cheat_save_text(path, text);
        else rc = unlink(path) == 0 || errno == ENOENT ? 0 : -1;
    }
    free(text);
    free(old);
    count_auto_titles();
    return rc;
}

/* ── Công cụ cheat khác ─────────────────────────────────────────────────── */

/* ps5upload giữ cheat liên tục: đang chạy, engine bật, và có gì đó bật cho đúng game này thì hai bên sẽ ghi đè nhau mãi. Các công cụ khác chỉ ghi một lần lúc bấm. */
static int other_active(const char *id, const char *title) {
    static const char *const always[] = { "/data/ps5upload/patches/json", "/data/ps5upload/patches/shn", "/data/ps5upload/patches/mc4" };
    char path[CHEAT_PATH], *buf;
    int on = 0;
    if (!id || strcmp(id, "ps5upload") != 0 || !cheats_engine_load("/data/ps5upload/cheats")) return 0;
    snprintf(path, sizeof path, "/data/ps5upload/cheats/state/%s.json", title);
    if ((buf = malloc(65536)) != NULL && read_small_file(path, buf, 65536) > 0) on = strstr(buf, "true") != NULL;
    free(buf);
    for (size_t i = 0; i < sizeof always / sizeof always[0] && !on; i++) {
        DIR *d = opendir(always[i]);
        struct dirent *e;
        char found[16];
        while (d && !on && (e = readdir(d)) != NULL) on = cheat_name_title(e->d_name, found) && strcmp(found, title) == 0;
        if (d) closedir(d);
    }
    return on;
}

/* ── Các cheat đang bật ─────────────────────────────────────────────────── */

static cheats_entry_t *entry_of(uint64_t key) {
    for (int i = 0; i < g.s.n; i++)
        if (g.s.e[i].item.key == key) return &g.s.e[i];
    return NULL;
}

static slot_t *slot_of(uint64_t key) {
    for (int i = 0; i < MAX_ON; i++)
        if (g.on[i].file && g.on[i].key == key) return &g.on[i];
    return NULL;
}

/* Nhiều cheat đang bật có thể chung một tệp đã đọc: giải phóng khi cheat cuối cùng của nó tắt. */
static void release_file(cheat_file_t *f) {
    for (int i = 0; i < MAX_ON; i++)
        if (g.on[i].file == f) return;
    cheat_unload(f);
    free(f);
}

static void slot_drop(slot_t *s) {
    cheat_file_t *f = s->file;
    cheats_session_manual(&g.s, s->key, 0);
    slot_clear(s);
    g.n--;
    release_file(f);
}

static void drop_all(void) {
    for (int i = 0; i < MAX_ON; i++)
        if (g.on[i].file) slot_drop(&g.on[i]);
}

static slot_t *slot_add(cheat_file_t *f, cheat_t *c) {
    for (int i = 0; i < MAX_ON; i++) {
        if (g.on[i].file) continue;
        slot_init(&g.on[i], f, c);
        g.n++;
        return &g.on[i];
    }
    return NULL;
}

/* ── Nối với cheats_session và cheats_guard ─────────────────────────────── */

void cheats_before_write(void) {
    if (!g.by_hand) {
        cheats_session_before_write(&g.s);
        return;
    }
    /* Bật bằng tay không bị tính vào "game tắt hai lần liền", nhưng máy sập đúng lúc ghi thì vẫn phải biết: dấu chỉ nằm đó trong lúc ghi. */
    if (g.hand_marker || g.guard.title[0]) return;
    mkdir(CHEATS_DIR, 0777);
    cheats_marker_set(CHEATS_DIR, g.t.title);
    cheats_marker_sync(CHEATS_DIR);
    g.hand_marker = 1;
}

void mem_code_touch(void) {
    if (g.by_hand) {
        cheats_before_write();
        return;
    }
    if (!g.s.arming) return;
    cheats_session_before_touch(&g.s);
    g.touched = 1;
    if (!g.marker_synced) cheats_marker_sync(CHEATS_DIR);
    g.marker_synced = 1;
}

static int  op_engine_on(void *ctx) { (void)ctx; return 1; }
static int  op_held(void *ctx, const char *title) { (void)ctx; (void)title; return 0; } /* đang tạm ngừng thì không cheat nào được đưa vào từ đầu */

static int op_list(void *ctx, const char *title, cheats_item_t *items, int max, char *game, size_t cap) {
    int n = 0;
    (void)ctx; (void)title;
    for (int i = 0; i < MAX_ON && n < max; i++) {
        if (!g.on[i].file) continue;
        memset(&items[n], 0, sizeof items[n]);
        items[n].key = g.on[i].key;
        items[n].flat = items[n].slot = i;
        items[n].silent = g.on[i].c->silent;
        snprintf(items[n].name, sizeof items[n].name, "%.63s", g.on[i].c->name);
        n++;
    }
    snprintf(game, cap, "%.15s", g.t.title);
    return n;
}

static int op_apply(void *ctx, cheats_session_t *s, const cheats_item_t *it, int again, char *reason, size_t cap) {
    result_t r;
    slot_t *slot = slot_of(it->key);
    (void)ctx; (void)s;
    if (!slot) return CHEATS_OUT_GONE;
    int out = slot_on(&g.t, slot, again, &r);
    snprintf(reason, cap, "%s", r.reason);
    return out;
}

static int op_verify(void *ctx, const cheats_item_t *it) {
    slot_t *slot = slot_of(it->key);
    (void)ctx;
    return slot ? slot_check(&g.t, slot) : CHEATS_VERIFY_UNKNOWN;
}

static void op_marker_set(void *ctx, const char *title) {
    (void)ctx;
    if (g.marker_held) return;
    mkdir(CHEATS_DIR, 0777);
    cheats_marker_set(CHEATS_DIR, title);
    g.marker_synced = 0;
}

static void op_marker_clear(void *ctx) {
    (void)ctx;
    /* Trên firmware 14 chỉ đọc mã cũng có thể làm sập máy, và các lượt nhanh cách nhau vài mili giây: dấu nằm lại tới lượt đầy đủ kế tiếp. */
    g.marker_held = g.fast && g.touched;
    if (!g.marker_held) cheats_marker_clear(CHEATS_DIR);
}

static void op_guard_applied(void *ctx, const char *title, int pid, uint64_t now) {
    (void)ctx;
    g.marker_held = 0;
    cheats_guard_applied(&g.guard, title, pid, now);
}

static int op_guard_watching(void *ctx, const char *title, int pid) {
    (void)ctx;
    return g.guard.title[0] && g.guard.pid == pid && strcmp(g.guard.title, title) == 0;
}

static void     op_log(void *ctx, const char *text) { (void)ctx; plog("cheats: %s", text); }
static uint64_t op_now(void *ctx) { (void)ctx; return mono_ms(); }

/* notify để trống: các câu tiếng Anh của cheats_session không hiện ra, announce() bên dưới nói bằng thứ tiếng của ứng dụng. */
static const cheats_session_ops_t OPS = {
    .engine_on = op_engine_on, .held = op_held, .list = op_list, .apply = op_apply, .verify = op_verify, .marker_set = op_marker_set, .marker_clear = op_marker_clear,
    .guard_applied = op_guard_applied, .log = op_log, .guard_watching = op_guard_watching, .now_ms = op_now,
};

static void guard_step(pid_t pid) {
    int r = cheats_guard_tick(&g.guard, (int)pid, mono_ms());
    if (r == CHEATS_GUARD_NONE) return;
    cheats_marker_clear(CHEATS_DIR);
    if (r != CHEATS_GUARD_HOLD) return;
    mkdir(CHEATS_STATE, 0777);
    cheats_hold(CHEATS_STATE, g.guard.strike_title);
    plog("cheats: %s closed twice right after its cheats came on; paused", g.guard.strike_title);
    say(SAY_PAUSED, game_name(g.guard.strike_title), 0);
}

/* ── Một lần chạy của game ──────────────────────────────────────────────── */

static void run_end(void) {
    drop_all();
    cheats_session_reset(&g.s);
    memset(&g.t, 0, sizeof g.t);
    g.ready = 0;
    g.fresh_since = 0;
    if (g.marker_held) cheats_marker_clear(CHEATS_DIR);
    g.marker_held = 0;
}

/* Đưa các cheat tự bật của game vào danh sách đang bật. */
static void load_auto(void) {
    char installed[32], *list = auto_read(g.t.title);
    cheat_path_t *paths = NULL;
    const char *other = other_tool();
    if (!list || !list[0]) {
        free(list);
        return;
    }
    if (cheats_held(CHEATS_STATE, g.t.title)) {
        say(SAY_STILL_PAUSED, game_name(g.t.title), 0);
        free(list);
        return;
    }
    if (other_active(other, g.t.title)) {
        plog("cheats: %s holds %s; nothing comes on by itself", other, g.t.title);
        say(SAY_OTHER, other, 0);
        free(list);
        return;
    }
    installed_version(g.t.title, installed, sizeof installed);
    int n = cheat_paths(g.t.title, &paths, NULL);
    for (int i = 0; i < n; i++) {
        cheat_file_t *f = malloc(sizeof *f);
        int used = 0;
        if (!f || cheat_load(paths[i].path, paths[i].format, f) != 0) {
            free(f);
            continue;
        }
        for (int k = 0; k < f->n; k++) {
            cheat_t *c = &f->cheats[k];
            char reason[CHEAT_REASON];
            if (!auto_has(list, c->key) || c->button) continue;
            if (cheat_refused(f, c, installed, reason, sizeof reason)) {
                plog("cheats: %s \"%s\" left off: %s", g.t.title, c->name, reason);
                continue;
            }
            used |= slot_add(f, c) != NULL;
        }
        if (!used) {
            cheat_unload(f);
            free(f);
        }
    }
    free(paths);
    free(list);
}

static void run_begin(pid_t pid, const char *title, uint64_t at, int seen) {
    run_end();
    g.t.pid = pid;
    snprintf(g.t.title, sizeof g.t.title, "%s", title);
    cheats_session_launch(&g.s, (int)pid, title, at, seen, 1, mono_ms());
    load_auto();
    g.clock.last_full_ms = g.clock.last_fast_ms = 0;
    plog("cheats: %s running (pid %d, start %s), %d to switch on", title, (int)pid, seen ? "seen" : "not seen", g.n);
}

/* Game vừa mở thực thi nhiều lần: chưa tới lượt eboot.bin thì mã đang nạp không phải của game. */
static int exe_ready(void) {
    module_t m;
    uint64_t now = mono_ms();
    if (g.ready) return 1;
    if (g.s.launch_seen && now - g.s.launch_ms < EXE_WAIT) {
        const char *leaf;
        if (module_by_handle(g.t.pid, 0, &m) != 1 || !m.base || !m.size) return 0;
        leaf = strrchr(m.path, '/');
        leaf = leaf ? leaf + 1 : m.path;
        if (leaf[0] && strcasecmp(leaf, "eboot.bin") != 0) return 0;
    }
    g.ready = 1;
    return 1;
}

static void announce(void) {
    int waiting = 0, fresh = 0;
    uint64_t now = mono_ms();
    for (int i = 0; i < MAX_ON; i++) {
        slot_t *s = &g.on[i];
        cheats_entry_t *e = s->file ? entry_of(s->key) : NULL;
        if (!e) continue;
        waiting += e->status == CHEATS_ST_WAITING;
        fresh += e->status == CHEATS_ST_APPLIED && !s->told_on && !s->c->silent;
        if ((e->status == CHEATS_ST_FAILED || e->status == CHEATS_ST_CHANGED) && !s->told_bad) {
            s->told_bad = 1;
            say(e->status == CHEATS_ST_FAILED ? SAY_FAILED : SAY_CHANGED, s->c->name, 0);
        }
    }
    if (!fresh) return;
    if (!g.fresh_since) g.fresh_since = now;
    if (waiting && now - g.fresh_since < CHEATS_SESSION_SUMMARY_WAIT_MS) return;
    for (int i = 0; i < MAX_ON; i++) {
        cheats_entry_t *e = g.on[i].file ? entry_of(g.on[i].key) : NULL;
        if (e && e->status == CHEATS_ST_APPLIED) g.on[i].told_on = 1;
    }
    g.fresh_since = 0;
    say(SAY_COUNT, game_name(g.t.title), fresh);
}

static void pass(int fast) {
    if (!exe_ready()) return;
    g.fast = fast;
    g.touched = 0;
    if (!fast && g.marker_held) {
        g.marker_held = 0;
        cheats_marker_clear(CHEATS_DIR);
    }
    if (fast && g.s.listed) cheats_session_fast_pass(&g.s, mono_ms(), &OPS);
    else cheats_session_pass(&g.s, (int)g.t.pid, g.t.title, mono_ms(), 0, &OPS);
    announce();
}

/* Game đang chạy bây giờ; game đã đổi thì mở lần chạy mới. */
static pid_t look(void) {
    char title[16];
    uint64_t now = mono_ms();
    pid_t pid = g.t.pid;
    mem_begin();
    g.looked_at = now;
    if (pid > 0 && game_is(pid, g.t.title)) {
        guard_step(pid);
        return pid;
    }
    pid = game_find(title);
    guard_step(pid);
    if (pid <= 0) {
        if (g.t.pid) run_end();
        g.none_at = now;
        return 0;
    }
    run_begin(pid, title, g.none_at, g.none_at && now - g.none_at <= LOOK_FRESH);
    g.none_at = 0;
    return pid;
}

/* ── Nghe lúc game mở ───────────────────────────────────────────────────── */

typedef struct {
    pid_t    pid;
    char     title[16];
    uint64_t at;
    int      exited;
} launch_t;

static int      queue = -1;
static pid_t    syscore;
static uint64_t queue_tried;

static void drain_pipe(void) {
    char junk[64];
    while (read(wake_pipe[0], junk, sizeof junk) > 0) {}
}

static void watch_close(void) {
    if (queue >= 0) close(queue);
    queue = -1;
}

/* SceSysCore khởi chạy mọi ứng dụng: kqueue bám theo nó báo ngay khi một game được thực thi, nên bản vá chỉ đọc lúc mở game (60 fps…) kịp ghi trước khi game đọc. */
static void watch_open(void) {
    uint64_t now = mono_ms();
    if (queue >= 0 || (queue_tried && now - queue_tried < 30000)) return;
    queue_tried = now;
    if ((syscore = syscore_pid()) <= 0 || (queue = kqueue()) < 0) return;
    struct kevent ev[2];
    EV_SET(&ev[0], (uintptr_t)wake_pipe[0], EVFILT_READ, EV_ADD, 0, 0, NULL);
    int n = 1;
#ifndef PSVH_HOST
    EV_SET(&ev[n++], (uintptr_t)syscore, EVFILT_PROC, EV_ADD | EV_ENABLE | EV_CLEAR, NOTE_FORK | NOTE_EXEC | NOTE_TRACK, 0, NULL);
#endif
    if (kevent(queue, ev, n, NULL, 0, NULL) != 0) {
        plog("cheats: cannot watch game launches (errno %d); looking every second", errno);
        watch_close();
    }
}

/* Ngủ tối đa wait_ms (âm = tới khi có việc). */
static void sleep_until(int64_t wait_ms, pid_t watched, launch_t *ev) {
    memset(ev, 0, sizeof *ev);
    if (queue < 0) {
        struct pollfd p = { wake_pipe[0], POLLIN, 0 };
        if (poll(&p, 1, wait_ms < 0 ? -1 : (int)wait_ms) > 0) drain_pipe();
        return;
    }
#ifdef PSVH_HOST
    /* Máy tính không có SceSysCore: so tiến trình game giả mỗi 10 ms, đủ để thử phần còn lại. */
    int before = 0, now = 0;
    char title[16];
    host_game(&before, title);
    for (int64_t left = wait_ms; wait_ms < 0 || left > 0; left -= 10) {
        struct pollfd p = { wake_pipe[0], POLLIN, 0 };
        if (poll(&p, 1, 10) > 0) {
            drain_pipe();
            return;
        }
        int up = host_game(&now, title);
        if (up && now != before) {
            ev->pid = now;
            memcpy(ev->title, title, sizeof ev->title);
            ev->at = mono_ms();
            return;
        }
        if (!up && before && before == (int)watched) {
            ev->exited = 1;
            return;
        }
        if (!up) before = 0;
    }
#else
    struct timespec ts = { (time_t)(wait_ms / 1000), (long)(wait_ms % 1000) * 1000000L };
    struct kevent evs[8];
    int n = kevent(queue, NULL, 0, evs, 8, wait_ms < 0 ? NULL : &ts);
    uint64_t at = mono_ms();
    if (n < 0 && errno != EINTR) {
        plog("cheats: the launch watch failed (errno %d)", errno);
        watch_close();
        return;
    }
    for (int i = 0; i < n; i++) {
        const struct kevent *e = &evs[i];
        char title[16];
        if (e->filter == EVFILT_READ) {
            drain_pipe();
            continue;
        }
        pid_t pid = (pid_t)e->ident;
        if ((e->flags & EV_ERROR) || pid == syscore) continue;
        if ((e->fflags & NOTE_EXIT) || (e->flags & EV_EOF)) {
            if (pid == watched) {
                plog("cheats: the game exited (status 0x%llx)", (unsigned long long)e->data);
                ev->exited = 1;
            }
        } else if ((e->fflags & NOTE_EXEC) && game_title(pid, title)) {
            ev->pid = pid;
            memcpy(ev->title, title, sizeof ev->title);
            ev->at = at;
        }
    }
#endif
}

/* ── Chế độ nghỉ ────────────────────────────────────────────────────────── */

/* Máy đang vào chế độ nghỉ hoặc vừa thức: game đang bị treo hoặc nạp lại, không được đọc ghi bộ nhớ của nó. Hai dấu hiệu, theo ps5upload (power_phase.c): mọi lệnh
 * mạng đều lỗi khi máy sắp nghỉ, và đồng hồ thật chạy vượt đồng hồ máy sau khi thức. */
static int resting(void) {
    static int64_t last_gap;
    static uint64_t quiet_until;
    static int known;
    struct sockaddr_in a;
    socklen_t n = sizeof a;
    char byte = 0;
    uint64_t now = mono_ms();
    int64_t gap = (int64_t)time(NULL) - (int64_t)(now / 1000u);
    if (known && (gap - last_gap > 5 || last_gap - gap > 5)) quiet_until = now + 15000;
    last_gap = gap;
    known = 1;
    memset(&a, 0, sizeof a);
    a.sin_family = AF_INET;
    a.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    int fd = socket(AF_INET, SOCK_DGRAM, 0);
    int ok = fd >= 0 && fcntl(fd, F_SETFL, O_NONBLOCK) == 0 && bind(fd, (struct sockaddr *)&a, sizeof a) == 0 && getsockname(fd, (struct sockaddr *)&a, &n) == 0 &&
             sendto(fd, &byte, 1, 0, (struct sockaddr *)&a, sizeof a) == 1;
    if (fd >= 0) close(fd);
    if (!ok) quiet_until = now + 15000;
    return now < quiet_until;
}

/* ── Luồng theo dõi ─────────────────────────────────────────────────────── */

static void on_event(const launch_t *ev) {
    if (ev->exited) {
        look();
        return;
    }
    if (!ev->pid) return;
    /* Tiến trình phụ của chính game đang chạy không phải một lần mở mới. */
    if (g.t.pid > 0 && ev->pid != g.t.pid && g.ready && strcmp(ev->title, g.t.title) == 0 && game_is(g.t.pid, g.t.title)) return;
    mem_begin();
    guard_step(ev->pid);
    run_begin(ev->pid, ev->title, ev->at, 1);
    g.none_at = 0;
}

static void *watcher(void *arg) {
    launch_t ev;
    (void)arg;
    name_thread("psvh-cheats");
    memset(&ev, 0, sizeof ev);
    for (;;) {
        int64_t wait = -1;
        pthread_mutex_lock(&lock);
        wakes++;
        int armed = __atomic_load_n(&auto_titles, __ATOMIC_ACQUIRE) > 0;
        if (armed) watch_open();
        else watch_close();
        on_event(&ev);
        if (g.n > 0 || g.guard.title[0]) {
            uint64_t due = 0;
            g.clock.watching = queue >= 0;
            int next = cheats_sched_next(&g.clock, &g.s, 1, mono_ms(), &due);
            wait = (int64_t)due;
            if (next == CHEATS_NEXT_FULL && resting()) {
                wait = 1000;
            } else if (next == CHEATS_NEXT_FULL) {
                pid_t pid = look();
                if (pid > 0 && g.n > 0) pass(0);
                /* Chưa thấy eboot.bin thì quay lại ngay, không đợi hết một nhịp. */
                g.clock.last_full_ms = mono_ms();
                wait = 0;
            } else if (next == CHEATS_NEXT_FAST) {
                mem_begin();
                if (game_is(g.t.pid, g.t.title)) pass(1);
                else g.clock.last_full_ms = 0;
                g.clock.last_fast_ms = mono_ms();
                wait = 0;
            }
        } else if (armed) {
            uint64_t every = queue >= 0 ? LOOK_WATCHED : LOOK_BLIND, now = mono_ms();
            if (!g.looked_at || now - g.looked_at >= every) {
                look();
                wait = g.n > 0 ? 0 : (int64_t)every;
            } else {
                wait = (int64_t)(every - (now - g.looked_at));
            }
        } else if (g.t.pid) {
            run_end(); /* không còn gì để giữ: quên game và ngủ hẳn */
        }
        pid_t watched = g.t.pid;
        pthread_mutex_unlock(&lock);
        memset(&ev, 0, sizeof ev);
        if (wait != 0) sleep_until(wait, watched, &ev);
    }
    return NULL;
}

/* Có việc mới cho luồng theo dõi; mở luồng ở lần đầu cần tới. Gọi khi đang giữ khoá. */
static void wake(void) {
    pthread_t t;
    if (wake_pipe[0] < 0) {
        if (pipe(wake_pipe) != 0) return;
        fcntl(wake_pipe[0], F_SETFL, O_NONBLOCK);
        fcntl(wake_pipe[1], F_SETFL, O_NONBLOCK);
    }
    if (!watcher_up) watcher_up = start_thread(&t, watcher, NULL) == 0;
    (void)!write(wake_pipe[1], "w", 1);
}

void cheats_start(void) {
    char left[CHEATS_GUARD_TITLE_MAX], lang[8];
    pthread_mutex_lock(&lock);
    if (read_small_file(CHEATS_STATE "/lang", lang, sizeof lang) > 0) vietnamese = strncmp(lang, "vi", 2) == 0;
    mem_code_allowed = cheats_code_load(CHEATS_DIR);
    /* Dấu còn sót: helper hoặc cả máy đã chết ngay sau khi áp dụng cheat cho game này. */
    if (cheats_marker_take(CHEATS_DIR, left, sizeof left)) {
        mkdir(CHEATS_STATE, 0777);
        cheats_hold(CHEATS_STATE, left);
        plog("cheats: the console or the helper stopped right after cheats were applied to %s; paused", left);
        say(SAY_CRASHED, game_name(left), 0);
    }
    count_auto_titles();
    if (auto_titles) wake();
    pthread_mutex_unlock(&lock);
}

void cheats_stop(void) {
    pthread_mutex_lock(&lock); /* giữ luôn: không lượt nào ghi vào game lúc tiến trình đang kết thúc */
    if (g.guard.title[0] || g.marker_held) cheats_marker_clear(CHEATS_DIR);
}

/* ── Lệnh ───────────────────────────────────────────────────────────────── */

/* "mã|a|b" → ERR error=cheat_mã detail=a|b */
static int refuse(reply_t *r, const char *reason) {
    char code[64];
    const char *bar = strchr(reason, '|');
    snprintf(code, sizeof code, "cheat_%.*s", bar ? (int)(bar - reason) : 40, reason);
    return reply_fail(r, code, "%s", bar ? bar + 1 : "");
}

/* Câu tiếng Anh do cheats_session tự đặt → mã. */
static const char *reason_code(const char *text) {
    static const char *const known[][2] = {
        { "the game is not ready yet", "not_loaded" }, { "it could not be applied", "write_failed" }, { "the game keeps undoing it", "keeps_undoing" },
        { CHEATS_SESSION_SCAN_FAILED, "pattern_missing" }, { "the game changed these bytes; left alone", "" },
    };
    for (size_t i = 0; i < sizeof known / sizeof known[0]; i++)
        if (strcmp(text, known[i][0]) == 0) return known[i][1];
    return text;
}

static void put_reason(reply_t *r, const char *text) {
    char code[64];
    const char *reason = reason_code(text), *bar = strchr(reason, '|');
    if (!reason[0]) return;
    snprintf(code, sizeof code, "%.*s", bar ? (int)(bar - reason) : 60, reason);
    reply_str(r, "reason", code);
    if (bar) reply_str(r, "detail", bar + 1);
}

/* Một cheat. in_game: byte của nó đang nằm trong game dù ta không theo dõi. */
static void put_cheat(reply_t *r, const cheat_file_t *f, const cheat_t *c, const char *installed, const char *autos, int in_game) {
    const char *made;
    char id[20], detail[80];
    int fits = cheat_fits(f, c, installed, &made);
    const slot_t *s = slot_of(c->key);
    const cheats_entry_t *e = s ? entry_of(c->key) : NULL;
    const char *state = !s ? (in_game ? "applied" : c->bad[0] ? "failed" : "off") : e ? cheats_status_name(e->status) : "waiting";
    snprintf(id, sizeof id, "%016llx", (unsigned long long)c->key);
    reply_raw(r, "\nCHEAT");
    reply_str(r, "cheat", id);
    reply_str(r, "name", c->name[0] ? c->name : "Cheat");
    reply_str(r, "hint", c->hint);
    reply_str(r, "kind", c->button ? "button" : "toggle");
    reply_str(r, "file", f->path);
    reply_str(r, "made_for", made);
    reply_int(r, "fits", fits);
    reply_int(r, "on", s != NULL || in_game);
    reply_int(r, "auto", auto_has(autos, c->key));
    reply_str(r, "state", state ? state : "off");
    if (e ? e->reason[0] : s && s->reason[0]) {
        put_reason(r, e ? e->reason : s->reason);
    } else if (c->bad[0]) {
        reply_str(r, "reason", "bad_cheat");
        reply_str(r, "detail", c->bad);
    } else if (fits == 0) {
        snprintf(detail, sizeof detail, "%s|%s", made, installed);
        reply_str(r, "detail", detail);
    }
    if (e && e->timed && e->status == CHEATS_ST_APPLIED) {
        if (e->after_ms >= 0) reply_int(r, "after_ms", e->after_ms);
        reply_int(r, "late", e->late);
    }
}

/* Game này có phải game đang chạy không, và mở lần chạy cho nó. 0, hoặc -1 kèm câu trả lời. */
static int need_game(const char *title, reply_t *r) {
    char text[64];
    if (look() <= 0) return refuse(r, "not_running");
    if (strcmp(g.t.title, title) == 0) return 0;
    snprintf(text, sizeof text, "other_game|%s", g.t.title);
    return refuse(r, text);
}

/* Tệp chứa cheat có khoá này; NULL khi không còn. Người gọi giải phóng bằng release_file. */
static cheat_file_t *find_cheat(const char *title, uint64_t key, cheat_t **c) {
    cheat_path_t *paths = NULL;
    cheat_file_t *f = malloc(sizeof *f), *found = NULL;
    int n = f ? cheat_paths(title, &paths, NULL) : 0;
    for (int i = 0; i < n && !found; i++) {
        if (cheat_load(paths[i].path, paths[i].format, f) != 0) continue;
        for (int k = 0; k < f->n && !found; k++)
            if (f->cheats[k].key == key) {
                *c = &f->cheats[k];
                found = f;
            }
        if (!found) cheat_unload(f);
    }
    free(paths);
    if (!found) free(f);
    return found;
}

/* Chỗ mà các cheat khác đang bật cũng dùng: cheat ta theo dõi, và cheat có sẵn trong game (helper vừa khởi động lại, công cụ khác bật). */
static int shared_places(uint64_t except, const ranges_t *hooks, ranges_t *keep) {
    cheat_path_t *paths = NULL;
    int rc = 0;
    for (int i = 0; i < MAX_ON && rc == 0; i++) {
        const cheats_entry_t *e = g.on[i].file && g.on[i].key != except ? entry_of(g.on[i].key) : NULL;
        if (!e || slot_ranges(&g.t, &g.on[i], keep) == 0) continue;
        if (e->status == CHEATS_ST_APPLIED || e->status == CHEATS_ST_CHANGED) rc = -1; /* đã ghi mà nay không tính ra chỗ */
    }
    if (mem_firmware() >= 0x1400) return rc; /* không đọc dò mã trên firmware 14 */
    int n = rc == 0 ? cheat_paths(g.t.title, &paths, NULL) : 0;
    for (int i = 0; i < n && rc == 0; i++) {
        cheat_file_t f;
        if (cheat_load(paths[i].path, paths[i].format, &f) != 0) continue;
        for (int k = 0; k < f.n && rc == 0; k++)
            if (f.cheats[k].key != except && !slot_of(f.cheats[k].key) && cheat_is_on(&g.t, &f, &f.cheats[k], hooks, keep) < 0) rc = -1;
        cheat_unload(&f);
    }
    free(paths);
    return rc;
}

/* Tháo một cheat khỏi game. s có thể là ô đang bật hoặc ô tạm. */
static int take_off(slot_t *s, result_t *res) {
    ranges_t keep = { NULL, 0, 0 }, hooks = { NULL, 0, 0 };
    int rc;
    memset(res, 0, sizeof *res);
    if (slot_hooks(&g.t, s, &hooks) != 0 || shared_places(s->key, &hooks, &keep) != 0) {
        why(res, "shared_unknown");
        rc = -1;
    } else {
        g.by_hand = 1;
        rc = slot_off(&g.t, s, &keep, res);
        g.by_hand = 0;
    }
    free(keep.v);
    free(hooks.v);
    return rc;
}

static void clear_hand_marker(void) {
    if (g.hand_marker) cheats_marker_clear(CHEATS_DIR);
    g.hand_marker = 0;
}

static uint64_t parse_key(const char *text) { return strlen(text) == 16 && strspn(text, "0123456789abcdef") == 16 ? strtoull(text, NULL, 16) : 0; }

/* CHEAT_SET <tiếng> <game> <khoá> on|off */
static int cmd_set(int argc, char **argv, reply_t *r) {
    char installed[32], reason[CHEAT_REASON];
    const char *title = argc > 2 ? argv[2] : "", *other;
    uint64_t key = argc > 3 ? parse_key(argv[3]) : 0;
    int on = argc > 4 && strcmp(argv[4], "on") == 0;
    cheat_t *c = NULL;
    result_t res;
    if (!valid_title_id(title) || !key || argc < 5 || (!on && strcmp(argv[4], "off") != 0)) return refuse(r, "bad_request");
    if (need_game(title, r) != 0) return -1;
    installed_version(title, installed, sizeof installed);
    slot_t *s = slot_of(key);

    if (!on) {
        cheat_file_t *f = s ? s->file : find_cheat(title, key, &c);
        slot_t temp, *use = s;
        if (!f) return refuse(r, "unknown_cheat");
        if (!s) {
            slot_init(&temp, f, c);
            use = &temp;
        }
        c = use->c;
        int rc = c->button ? 0 : take_off(use, &res);
        plog("cheats: %s \"%s\" off by hand: %s", title, c->name, rc == 0 ? "done" : res.reason);
        if (rc == 0 && !c->silent && !c->button) say(SAY_OFF, c->name, 0);
        /* Tháo hỏng vì game bận thì cheat vẫn coi như đang bật; mọi lý do khác: thôi giữ nó, và nói rõ còn gì trong game. */
        int keep = rc != 0 && (res.wait || strcmp(res.reason, "shared_unknown") == 0);
        if (rc == 0) {
            reply_raw(r, "OK");
        } else {
            refuse(r, res.reason);
        }
        cheat_file_t *hold = f;
        if (s) {
            /* Giữ tệp sống tới khi viết xong câu trả lời. */
            cheats_session_manual(&g.s, key, 0);
            if (keep) {
                cheats_session_manual(&g.s, key, 1);
                hold = NULL;
            } else {
                slot_clear(s);
                g.n--;
            }
        } else {
            slot_clear(&temp);
        }
        if (rc == 0) {
            char *autos = auto_read(title);
            put_cheat(r, f, c, installed, autos, 0);
            free(autos);
        }
        if (hold) release_file(hold);
        return rc;
    }

    if (s) {
        const cheats_entry_t *e = entry_of(key);
        if (e && (e->status == CHEATS_ST_APPLIED || e->status == CHEATS_ST_WAITING)) {
            char *autos = auto_read(title);
            reply_raw(r, "OK");
            put_cheat(r, s->file, s->c, installed, autos, 0);
            free(autos);
            return 0;
        }
        slot_drop(s); /* hỏng hoặc game đã đổi: bật lại là thử lại từ đầu */
    }
    cheat_file_t *f = find_cheat(title, key, &c);
    if (!f) return refuse(r, "unknown_cheat");
    other = other_tool();
    reason[0] = 0;
    if (!cheat_refused(f, c, installed, reason, sizeof reason) && other_active(other, title)) snprintf(reason, sizeof reason, "other_engine|%s", other);
    if (reason[0] || !(s = slot_add(f, c))) {
        release_file(f);
        return refuse(r, reason[0] ? reason : "too_many");
    }
    memset(&res, 0, sizeof res);
    g.by_hand = 1;
    int out = CHEATS_OUT_WAITING;
    /* Game vừa mở, eboot.bin chưa tới lượt: đang nạp là mã khác, so byte lúc này sẽ kết luận nhầm là sai phiên bản. */
    if (exe_ready()) out = slot_on(&g.t, s, 0, &res);
    else why(&res, "not_loaded");
    g.by_hand = 0;
    clear_hand_marker();
    plog("cheats: %s \"%s\" %s by hand: %s", title, c->name, c->button ? "pressed" : "on", out == CHEATS_OUT_APPLIED ? "written" : res.reason);
    if (out == CHEATS_OUT_FAILED || (c->button && out != CHEATS_OUT_APPLIED)) {
        slot_drop(s);
        return refuse(r, res.reason);
    }
    snprintf(s->reason, sizeof s->reason, "%s", res.reason);
    if (out == CHEATS_OUT_APPLIED) {
        s->told_on = 1;
        cheats_session_manual(&g.s, key, 1);
        if (!c->silent) say(c->button ? SAY_PRESSED : SAY_ON, c->name, 0);
    }
    char *autos = auto_read(title);
    reply_raw(r, "OK");
    if (c->button) {
        /* Nút không có trạng thái bật: bấm xong là xong. */
        cheats_session_manual(&g.s, key, 0);
        slot_clear(s);
        g.n--;
    }
    put_cheat(r, f, c, installed, autos, 0);
    if (c->button) release_file(f);
    free(autos);
    g.clock.last_full_ms = 0; /* cheat còn đợi game nạp thì thử lại ngay */
    return 0;
}

/* CHEAT_AUTO <tiếng> <game> <khoá> on|off */
static int cmd_auto(int argc, char **argv, reply_t *r) {
    char installed[32], reason[CHEAT_REASON];
    const char *title = argc > 2 ? argv[2] : "";
    uint64_t key = argc > 3 ? parse_key(argv[3]) : 0;
    int on = argc > 4 && strcmp(argv[4], "on") == 0;
    cheat_t *c = NULL;
    if (!valid_title_id(title) || !key || argc < 5 || (!on && strcmp(argv[4], "off") != 0)) return refuse(r, "bad_request");
    cheat_file_t *f = find_cheat(title, key, &c);
    if (!f) return refuse(r, "unknown_cheat");
    installed_version(title, installed, sizeof installed);
    int rc = -1;
    if (on && cheat_refused(f, c, installed, reason, sizeof reason)) {
        refuse(r, reason);
    } else if (on && c->button) {
        refuse(r, "bad_cheat|button|0");
    } else if (auto_set(title, key, c->name, on) != 0) {
        refuse(r, "not_saved");
    } else {
        char *autos = auto_read(title);
        reply_raw(r, "OK");
        put_cheat(r, f, c, installed, autos, !slot_of(key) && g.t.pid > 0 && strcmp(g.t.title, title) == 0 && mem_firmware() < 0x1400 && cheat_is_on(&g.t, f, c, NULL, NULL) == 1);
        free(autos);
        rc = 0;
    }
    release_file(f);
    return rc;
}

/* CHEAT_OFF <tiếng>: mọi cheat của game đang chạy, kể cả cheat có sẵn trong game từ trước. */
static int cmd_all_off(reply_t *r) {
    result_t res;
    char last[CHEAT_REASON] = "";
    int off = 0;
    if (look() > 0) {
        for (int i = MAX_ON - 1; i >= 0; i--) {
            if (!g.on[i].file) continue;
            if (take_off(&g.on[i], &res) == 0) off++;
            else snprintf(last, sizeof last, "%s", res.reason);
            slot_drop(&g.on[i]);
        }
        cheat_path_t *paths = NULL;
        int n = mem_firmware() < 0x1400 ? cheat_paths(g.t.title, &paths, NULL) : 0;
        for (int i = 0; i < n; i++) {
            cheat_file_t *f = malloc(sizeof *f);
            if (!f || cheat_load(paths[i].path, paths[i].format, f) != 0) {
                free(f);
                continue;
            }
            for (int k = 0; k < f->n; k++) {
                slot_t temp;
                if (cheat_is_on(&g.t, f, &f->cheats[k], NULL, NULL) != 1) continue;
                slot_init(&temp, f, &f->cheats[k]);
                if (take_off(&temp, &res) == 0) off++;
                else snprintf(last, sizeof last, "%s", res.reason);
                slot_clear(&temp);
            }
            release_file(f);
        }
        free(paths);
    }
    plog("cheats: all off: %d%s%s", off, last[0] ? ", problem: " : "", last);
    if (last[0]) return refuse(r, last);
    reply_raw(r, "OK");
    reply_int(r, "off", off);
    return 0;
}

static void put_other(reply_t *r, const char *title) {
    const char *other = other_tool();
    if (!other) return;
    reply_str(r, "other", other);
    reply_int(r, "other_active", title[0] && other_active(other, title));
}

/* CHEAT_LIST <tiếng> <game> */
static int cmd_list(int argc, char **argv, reply_t *r) {
    const char *title = argc > 2 ? argv[2] : "";
    char installed[32], running[16];
    cheat_path_t *paths = NULL;
    if (!valid_title_id(title)) return refuse(r, "bad_request");
    installed_version(title, installed, sizeof installed);
    /* Chỉ đọc bộ nhớ game khi trang của chính nó đang mở; lần chạy được mở để các lượt sau so cùng một tiến trình. */
    mem_begin();
    int live = game_find(running) > 0 && strcmp(running, title) == 0 && look() > 0 && strcmp(g.t.title, title) == 0;
    int probe = live && mem_firmware() < 0x1400, cheats = 0, on = 0, best = 0, any = 0;
    int n = cheat_paths(title, &paths, NULL), stored = title_in_database(title);
    char *autos = auto_read(title), name[256] = "", versions[512] = "";
    uint64_t until = mono_ms() + 3000;
    reply_t rows;
    reply_init(&rows);
    title_display_name(title, name, sizeof name);
    for (int i = 0; i < n; i++) {
        cheat_file_t f;
        const char *made = "";
        int bad = cheat_load(paths[i].path, paths[i].format, &f) != 0;
        int fits = bad ? -1 : cheat_fits(&f, NULL, installed, &made);
        if (!bad) {
            if (!name[0]) snprintf(name, sizeof name, "%s", f.game);
            if (made[0] && !strstr(versions, made) && strlen(versions) + strlen(made) + 2 < sizeof versions) {
                strcat(versions, versions[0] ? "|" : "");
                strcat(versions, made);
            }
            best = !any || fits == 1 ? fits : best == 1 ? 1 : best < 0 || fits < 0 ? -1 : 0;
            any = 1;
        }
        reply_raw(&rows, "\nFILE");
        reply_str(&rows, "file", paths[i].path);
        reply_str(&rows, "format", cheat_format_name(paths[i].format));
        reply_str(&rows, "made_for", made);
        reply_int(&rows, "fits", fits);
        reply_int(&rows, "ours", paths[i].ours);
        reply_int(&rows, "cheats", bad ? 0 : f.n);
        reply_str(&rows, "author", bad ? "" : f.author);
        if (bad || !f.n) reply_str(&rows, "problem", bad ? "bad_file" : "empty_file");
        for (int k = 0; !bad && k < f.n; k++) {
            int there = probe && !slot_of(f.cheats[k].key) && mono_ms() < until && cheat_is_on(&g.t, &f, &f.cheats[k], NULL, NULL) == 1;
            on += there || slot_of(f.cheats[k].key) != NULL;
            put_cheat(&rows, &f, &f.cheats[k], installed, autos, there);
            cheats++;
        }
        if (!bad) cheat_unload(&f);
    }
    reply_raw(r, "OK");
    reply_str(r, "title", title);
    reply_str(r, "name", name);
    reply_str(r, "version", installed);
    reply_int(r, "installed", stored > 0 || (stored < 0 && installed[0]) || live);
    reply_int(r, "running", live);
    reply_int(r, "files", n);
    reply_int(r, "cheats", cheats);
    reply_int(r, "on", on);
    reply_int(r, "auto", auto_count(autos));
    reply_int(r, "paused", cheats_held(CHEATS_STATE, title));
    reply_int(r, "fits", any ? best : -1);
    reply_str(r, "versions", versions);
    put_other(r, title);
    if (rows.buf) reply_raw(r, "%s", rows.buf);
    r->oom |= rows.oom;
    reply_free(&rows);
    free(autos);
    free(paths);
    return 0;
}

/* Mọi mã game mà máy ghi nhận là đã cài, đã sắp. NULL khi không đọc được. */
static char (*installed_titles(int *n))[16] {
    sqlite3 *db = NULL;
    sqlite3_stmt *st = NULL;
    char (*v)[16] = NULL;
    int cap = 0, ok = 0;
    *n = 0;
    if (sqlite3_open_v2("/system_data/priv/mms/app.db", &db, SQLITE_OPEN_READONLY, NULL) == SQLITE_OK) {
        sqlite3_busy_timeout(db, 2000);
        if (sqlite3_prepare_v2(db, "SELECT DISTINCT titleId FROM tbl_contentinfo ORDER BY titleId", -1, &st, NULL) == SQLITE_OK) {
            ok = 1;
            while (sqlite3_step(st) == SQLITE_ROW) {
                const char *id = (const char *)sqlite3_column_text(st, 0);
                if (!id || !valid_title_id(id)) continue;
                if (*n == cap) {
                    void *grown = realloc(v, (size_t)(cap ? cap * 2 : 256) * sizeof *v);
                    if (!grown) break;
                    v = grown;
                    cap = cap ? cap * 2 : 256;
                }
                snprintf(v[(*n)++], sizeof *v, "%s", id);
            }
        }
        sqlite3_finalize(st);
    }
    sqlite3_close(db);
    if (!ok) *n = -1;
    return v;
}

static int by_title(const void *a, const void *b) { return strcmp(a, b); }

/* CHEATS <tiếng>. Không giữ khoá của engine trong lúc đọc tệp: lần đầu có thể mất vài giây với bộ sưu tập đầy đủ. */
static int cmd_overview(reply_t *r) {
    char running[16], live[16];
    cheat_path_t *paths = NULL;
    int cut = 0, on = 0, known = 0;
    game_find(running);
    pthread_mutex_lock(&lock);
    snprintf(live, sizeof live, "%s", g.t.title);
    on = g.n;
    unsigned woke = wakes;
    pthread_mutex_unlock(&lock);
    int n = cheat_paths(NULL, &paths, &cut);
    char (*have)[16] = installed_titles(&known);
    reply_raw(r, "OK");
    reply_str(r, "running", running);
    if (mem_firmware() >= 0x1400) reply_int(r, "code", mem_code_allowed);
    reply_int(r, "partial", cut);
    reply_int(r, "wakes", woke);
    put_other(r, running);
    for (int i = 0; i < n;) {
        const char *title = paths[i].title;
        char name[256] = "", installed[32] = "", versions[512] = "", from_file[256] = "";
        int cheats = 0, files = 0, best = -1, any = 0;
        int here = known > 0 && bsearch(title, have, (size_t)known, sizeof *have, by_title) != NULL;
        if (known < 0) here = title_version(title, installed, sizeof installed);
        if (strcmp(title, running) == 0) here = 1;
        if (here) installed_version(title, installed, sizeof installed);
        for (; i < n && strcmp(paths[i].title, title) == 0; i++) {
            char game[128], version[32];
            int count = cheat_summary(&paths[i], game, sizeof game, version, sizeof version);
            files++;
            if (count < 0) continue;
            cheats += count;
            if (!from_file[0]) snprintf(from_file, sizeof from_file, "%s", game);
            if (version[0] && !strstr(versions, version) && strlen(versions) + strlen(version) + 2 < sizeof versions) {
                strcat(versions, versions[0] ? "|" : "");
                strcat(versions, version);
            }
            int fits = !version[0] || !installed[0] ? -1 : same_version(version, installed);
            best = !any || fits == 1 ? fits : best == 1 ? 1 : best < 0 || fits < 0 ? -1 : 0;
            any = 1;
        }
        if (here) title_display_name(title, name, sizeof name);
        char *autos = auto_read(title);
        reply_raw(r, "\nTITLE");
        reply_str(r, "title", title);
        reply_str(r, "name", name[0] ? name : from_file);
        reply_str(r, "version", installed);
        reply_int(r, "installed", here);
        reply_int(r, "running", strcmp(title, running) == 0);
        reply_int(r, "files", files);
        reply_int(r, "cheats", cheats);
        reply_int(r, "on", strcmp(title, live) == 0 ? on : 0);
        reply_int(r, "auto", auto_count(autos));
        reply_int(r, "paused", cheats_held(CHEATS_STATE, title));
        reply_int(r, "fits", best);
        reply_str(r, "versions", versions);
        free(autos);
    }
    free(have);
    free(paths);
    return 0;
}

/* Tên tệp để cất: bắt đầu bằng mã game, chỉ gồm chữ, số, dấu chấm, gạch. */
static void stored_name(const char *name, const char *title, const cheat_file_t *f, char *out, size_t cap) {
    char own[16];
    const char *dot = strrchr(name, '.');
    size_t stem = dot ? (size_t)(dot - name) : strlen(name), n = 0;
    if (!cheat_name_title(name, own)) n = (size_t)snprintf(out, cap, "%s_%.31s%s", title, f->version, f->version[0] ? "_" : "");
    for (size_t i = 0; i < stem && n < cap - 8 && n < 110; i++) out[n++] = strchr("._-", name[i]) || (name[i] > 0 && (strchr("0123456789", name[i]) || ((name[i] | 32) >= 'a' && (name[i] | 32) <= 'z'))) ? name[i] : '_';
    snprintf(out + n, cap - n, ".%s", cheat_format_name(f->format));
}

/* CHEAT_IMPORT <tiếng> <tệp trong inbox> <tên gốc> [game]: đọc thử rồi mới cất. Tệp trong inbox luôn được dọn. */
static int cheat_import_source(const char *from, int external, char *copy, size_t cap, struct stat *st) {
#ifndef O_NOFOLLOW
#define O_NOFOLLOW 0
#endif
    int fd = open(from, O_RDONLY | O_NOFOLLOW | O_NONBLOCK);
    if (fd < 0 || fstat(fd, st) != 0 || !S_ISREG(st->st_mode) || st->st_size <= 0 || st->st_size > CHEAT_FILE_MAX) {
        if (fd >= 0) close(fd);
        return -1;
    }
    if (!external) {
        close(fd);
        snprintf(copy, cap, "%s", from);
        return 0;
    }
    snprintf(copy, cap, "%s/.import.%ld.%u", PSVH_DATA "/inbox", (long)getpid(), (unsigned)mono_ms());
    int out = open(copy, O_WRONLY | O_CREAT | O_EXCL, 0600);
    if (out < 0) {
        close(fd);
        return -1;
    }
    char buf[64 * 1024];
    ssize_t n;
    int ok = 1;
    while ((n = read(fd, buf, sizeof buf)) > 0) {
        size_t at = 0;
        while (at < (size_t)n) {
            ssize_t w = write(out, buf + at, (size_t)n - at);
            if (w < 0 && errno == EINTR) continue;
            if (w <= 0) { ok = 0; break; }
            at += (size_t)w;
        }
        if (!ok) break;
    }
    if (n < 0 || fsync(out) != 0) ok = 0;
    close(out);
    close(fd);
    if (!ok) {
        unlink(copy);
        return -1;
    }
    return 0;
}

static int cmd_import(int argc, char **argv, reply_t *r) {
    const char *from = argc > 2 ? argv[2] : "", *name = argc > 3 ? argv[3] : "", *asked = argc > 4 ? argv[4] : "";
    char title[16] = "", file[160], dir[CHEAT_PATH], to[CHEAT_PATH], reason[CHEAT_REASON] = "", installed[32], copy[CHEAT_PATH];
    struct stat st;
    cheat_file_t f;
    size_t inbox_prefix = sizeof PSVH_DATA "/inbox/" - 1;
    int in_inbox = strncmp(from, PSVH_DATA "/inbox/", inbox_prefix) == 0;
    int external = !in_inbox && (strncmp(from, "/mnt/usb", 8) == 0 || strncmp(from, "/mnt/ext", 8) == 0 || strncmp(from, "/data", 5) == 0);
    if ((!in_inbox && !external) || strstr(from, "..") || !name[0] || (asked[0] && !valid_title_id(asked))) return refuse(r, "bad_request");
    if (cheat_import_source(from, external, copy, sizeof copy, &st) != 0) return refuse(r, errno == ELOOP ? "bad_request" : "missing");
    int format = cheat_name_format(name), loaded = 0;
    if (st.st_size > CHEAT_FILE_MAX) snprintf(reason, sizeof reason, "too_big");
    else if (!format || cheat_load(copy, format, &f) != 0) snprintf(reason, sizeof reason, "bad_file");
    else loaded = 1;
    if (loaded && f.n == 0) snprintf(reason, sizeof reason, "empty_file");
    if (loaded && !cheat_name_title(name, title)) snprintf(title, sizeof title, "%s", f.title[0] ? f.title : asked);
    if (loaded && !reason[0] && !title[0]) snprintf(reason, sizeof reason, "no_title");
    if (loaded && !reason[0] && asked[0] && strcmp(asked, title) != 0) snprintf(reason, sizeof reason, "other_title|%s|%s", title, asked);
    if (reason[0]) {
        if (loaded) cheat_unload(&f);
        if (in_inbox) unlink(from);
        if (external) unlink(copy);
        return refuse(r, reason);
    }
    stored_name(name, title, &f, file, sizeof file);
    /* Phiên bản trong tên mới có thể đến từ nội dung tệp. */
    cheat_name_version(file, f.name_version, sizeof f.name_version);
    const char *made = "";
    installed_version(title, installed, sizeof installed);
    int fits = cheat_fits(&f, NULL, installed, &made);
    mkdir(CHEATS_DIR, 0777);
    snprintf(dir, sizeof dir, "%s/%s", CHEATS_DIR, cheat_format_name(format));
    mkdir(dir, 0777);
    snprintf(to, sizeof to, "%s/%s", dir, file);
    int replaced = stat(to, &st) == 0;
    if (safe_rename(copy, to) != 0) {
        cheat_unload(&f);
        if (in_inbox) unlink(from);
        if (external) unlink(copy);
        return refuse(r, "not_saved");
    }
    if (in_inbox) unlink(from);
    plog("cheats: stored %s (%d cheats)", to, f.n);
    reply_raw(r, "OK");
    reply_str(r, "title", title);
    reply_str(r, "name", file);
    reply_str(r, "file", to);
    reply_int(r, "cheats", f.n);
    reply_str(r, "made_for", made);
    reply_int(r, "fits", fits);
    reply_str(r, "version", installed);
    reply_int(r, "replaced", replaced);
    cheat_unload(&f);
    return 0;
}

/* CHEAT_DELETE <tiếng> <tệp>: chỉ trong thư mục của ta. */
static int cmd_delete(int argc, char **argv, reply_t *r) {
    const char *path = argc > 2 ? argv[2] : "", *file = strrchr(path, '/');
    char title[16];
    struct stat st;
    cheat_file_t f;
    if (strncmp(path, CHEATS_DIR "/", sizeof CHEATS_DIR) != 0 || strstr(path, "..") || !file || !cheat_name_format(file + 1) || !cheat_name_title(file + 1, title)) return refuse(r, "not_ours");
    if (lstat(path, &st) != 0 || !S_ISREG(st.st_mode)) return refuse(r, "missing");
    for (int i = 0; i < MAX_ON; i++)
        if (g.on[i].file && strcmp(g.on[i].file->path, path) == 0) return refuse(r, "in_use");
    /* Công tắc tự bật của tệp đi cùng tệp, để không cheat nào tự bật lại chỉ vì sau này có tệp cùng tên. */
    if (cheat_load(path, 0, &f) == 0) {
        char *autos = auto_read(title);
        for (int i = 0; i < f.n; i++)
            if (auto_has(autos, f.cheats[i].key)) auto_set(title, f.cheats[i].key, "", 0);
        free(autos);
        cheat_unload(&f);
    }
    if (unlink(path) != 0) return refuse(r, "not_saved");
    plog("cheats: deleted %s", path);
    reply_raw(r, "OK");
    return 0;
}

/* CHEAT_OPTION <tiếng> code on|off */
static int cmd_option(int argc, char **argv, reply_t *r) {
    int on = argc > 3 && strcmp(argv[3], "on") == 0;
    if (argc < 4 || strcmp(argv[2], "code") != 0) return refuse(r, "bad_request");
    if (mem_firmware() < 0x1400) return refuse(r, "unsupported");
    mkdir(CHEATS_DIR, 0777);
    int saved = cheats_code_save(CHEATS_DIR, on) == 0;
    mem_code_allowed = on && saved;
    if (mem_code_allowed) cheats_session_retry(&g.s, "code_locked");
    if (!saved) return refuse(r, "not_saved");
    reply_raw(r, "OK");
    return 0;
}

static void set_language(const char *lang) {
    int vi = strcmp(lang, "vi") == 0;
    if (vi == vietnamese) return;
    vietnamese = vi;
    cheat_save_text(CHEATS_STATE "/lang", vi ? "vi\n" : "en\n");
}

int cmd_cheats(int argc, char **argv, reply_t *r) {
    const char *c = argv[0];
    int rc;
    if (argc < 2 || (strcmp(argv[1], "vi") != 0 && strcmp(argv[1], "en") != 0)) return refuse(r, "bad_request");
    pthread_mutex_lock(&lock);
    set_language(argv[1]);
    if (strcmp(c, "CHEATS") == 0) {
        pthread_mutex_unlock(&lock);
        return cmd_overview(r);
    }
    if (!strcmp(c, "CHEAT_LIST")) rc = cmd_list(argc, argv, r);
    else if (!strcmp(c, "CHEAT_SET")) rc = cmd_set(argc, argv, r);
    else if (!strcmp(c, "CHEAT_AUTO")) rc = cmd_auto(argc, argv, r);
    else if (!strcmp(c, "CHEAT_OFF")) rc = cmd_all_off(r);
    else if (!strcmp(c, "CHEAT_IMPORT")) rc = cmd_import(argc, argv, r);
    else if (!strcmp(c, "CHEAT_DELETE")) rc = cmd_delete(argc, argv, r);
    else if (!strcmp(c, "CHEAT_OPTION")) rc = cmd_option(argc, argv, r);
    else if (!strcmp(c, "CHEAT_RESUME") && argc > 2 && valid_title_id(argv[2])) {
        cheats_unhold(CHEATS_STATE, argv[2]);
        reply_raw(r, "OK");
        rc = 0;
    } else rc = refuse(r, "bad_request");
    /* Chỉ đánh thức luồng theo dõi khi có việc: mở trang xem danh sách không khởi động gì cả. */
    if (g.n > 0 || g.guard.title[0] || auto_titles) wake();
    pthread_mutex_unlock(&lock);
    return rc;
}
