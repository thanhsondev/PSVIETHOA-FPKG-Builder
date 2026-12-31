/* Ô PSVIETHOA trên màn hình chính. Cách đơn giản dùng thư mục app và AppInstUtil.
 * Bản port này dựa trên ý tưởng webui_tile của ps5upload (GPL-3.0-or-later), xem README.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"

#include <dlfcn.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

extern const unsigned char psvh_page_icon0[];
extern const unsigned int psvh_page_icon0_len;

#define TILE_ID "PSVH00001"
#define TILE_APP "/user/app/" TILE_ID
#define TILE_META "/user/appmeta/" TILE_ID /* dọn bản cũ nếu helper đã từng tạo thư mục này */
#define TILE_MARK PSVH_DATA "/tile.marker"
#define TILE_PENDING PSVH_DATA "/tile.pending"
#define TILE_WAIT_MS (10u * 60u * 1000u)

typedef struct {
    pthread_mutex_t lock;
    pthread_cond_t cv;
    pthread_t thread;
    int started, stop, wanted, busy, failed;
    unsigned generation;
    uint16_t port;
    char state[16];
    char error[64];
} tile_state_t;
static tile_state_t g_tile = { .lock = PTHREAD_MUTEX_INITIALIZER, .cv = PTHREAD_COND_INITIALIZER, .wanted = 1, .state = "off" };

static int mkdir_parents(const char *path) {
    char p[1024]; size_t n = strlen(path); if (!n || n >= sizeof p) return -1; memcpy(p, path, n + 1);
    for (size_t i = 1; i <= n; i++) if (p[i] == '/' || p[i] == 0) {
        char save = p[i];
        p[i] = 0;
        if (mkdir(p, 0777) != 0 && errno != EEXIST) return -1;
        struct stat st;
        if (lstat(p, &st) != 0 || !S_ISDIR(st.st_mode)) return -1;
        p[i] = save;
    }
    return 0;
}
static int atomic_bytes(const char *path, const void *data, size_t len) {
    char tmp[1100]; int n = snprintf(tmp, sizeof tmp, "%s.tmp", path); if (n <= 0 || (size_t)n >= sizeof tmp) return -1;
#ifndef O_NOFOLLOW
#define O_NOFOLLOW 0
#endif
    int f = open(tmp, O_WRONLY | O_CREAT | O_TRUNC | O_NOFOLLOW, 0666); if (f < 0) return -1; size_t at = 0; while (at < len) { ssize_t w = write(f, (const unsigned char *)data + at, len - at); if (w < 0 && errno == EINTR) continue; if (w <= 0) { close(f); unlink(tmp); return -1; } at += (size_t)w; } if (fsync(f) != 0 || close(f) != 0 || rename(tmp, path) != 0) { unlink(tmp); return -1; } return 0;
}
static int same_file(const char *path, const void *data, size_t len) {
    struct stat st; if (stat(path, &st) != 0 || !S_ISREG(st.st_mode) || (size_t)st.st_size != len) return 0; int f = open(path, O_RDONLY); if (f < 0) return 0; unsigned char b[4096]; size_t at = 0; while (at < len) { ssize_t n = read(f, b, len - at < sizeof b ? len - at : sizeof b); if (n <= 0 || memcmp(b, (const unsigned char *)data + at, (size_t)n)) { close(f); return 0; } at += (size_t)n; } close(f); return 1;
}
static int tile_write_files(uint16_t port, int *changed) {
    char sys[512], param[1024], path[768];
    int altered = 0;
    int n = snprintf(sys, sizeof sys, "%s/sce_sys", TILE_APP);
    if (n <= 0 || (size_t)n >= sizeof sys) return -1;
    if (mkdir_parents(sys) != 0) return -1;
    n = snprintf(param, sizeof param, "{\"applicationCategoryType\":66048,\"titleId\":\"%s\",\"deeplinkUri\":\"http://127.0.0.1:%u/\",\"localizedParameters\":{\"defaultLanguage\":\"en-US\",\"en-US\":{\"titleName\":\"PSVIETHOA HELPER\"}}}\n", TILE_ID, (unsigned)port); if (n <= 0 || (size_t)n >= sizeof param) return -1;
    snprintf(path, sizeof path, "%s/param.json", sys);
    if (!same_file(path, param, (size_t)n)) {
        altered = 1;
        if (atomic_bytes(path, param, (size_t)n) != 0) return -1;
    }
    snprintf(path, sizeof path, "%s/icon0.png", sys);
    if (!same_file(path, psvh_page_icon0, psvh_page_icon0_len)) {
        altered = 1;
        if (atomic_bytes(path, psvh_page_icon0, psvh_page_icon0_len) != 0) return -1;
    }
    if (changed) *changed = altered;
    return 0;
}
static int remove_tree(const char *path) {
    struct stat st; if (lstat(path, &st) != 0) return errno == ENOENT ? 0 : -1; if (!S_ISDIR(st.st_mode)) return unlink(path) == 0 || errno == ENOENT ? 0 : -1; DIR *d = opendir(path); if (!d) return -1; struct dirent *e; int rc = 0; while ((e = readdir(d))) { if (!strcmp(e->d_name, ".") || !strcmp(e->d_name, "..")) continue; char child[1024]; if (snprintf(child, sizeof child, "%s/%s", path, e->d_name) >= (int)sizeof child || remove_tree(child) != 0) rc = -1; } closedir(d); if (rmdir(path) != 0 && errno != ENOENT) rc = -1; return rc;
}
static int tile_db_row(void) { return title_in_database(TILE_ID); }

static int tile_files_exist(void) {
    struct stat st;
    return stat(TILE_MARK, &st) == 0 || stat(TILE_APP, &st) == 0 || stat(TILE_META, &st) == 0;
}

static int tile_owned_files_exist(void) {
    struct stat st;
    return stat(TILE_MARK, &st) == 0 || stat(TILE_PENDING, &st) == 0;
}

static int tile_marker_write(const char *path) {
    int flags = O_WRONLY | O_CREAT | O_EXCL;
#ifdef O_NOFOLLOW
    flags |= O_NOFOLLOW;
#endif
    int fd = open(path, flags, 0644);
    if (fd < 0 && errno == EEXIST) {
        return 0;
    }
    if (fd < 0) {
        return -1;
    }
    return close(fd) == 0 ? 0 : -1;
}

static void tile_pending_clear(void) {
    unlink(TILE_PENDING);
}

static void tile_host_die(const char *stage) {
#ifdef PSVH_HOST
    const char *value = getenv("PSVH_TILE_DIE");
    if (value && !strcmp(value, stage)) {
        _exit(9);
    }
#else
    (void)stage;
#endif
}

static int tile_wait_row(int wanted) {
    uint64_t until = mono_ms() + 10000;
    int row = tile_db_row();
    while (row >= 0 && row != wanted && mono_ms() < until) {
        nap_ms(250);
        row = tile_db_row();
    }
    return row;
}
static int tile_registered_call(void) {
    return games_register_title(TILE_ID) == 0 ? 0 : -1;
}

static int tile_uninstall_call(void) {
    return games_unregister_title(TILE_ID) == 0 ? 0 : -1;
}
static void tile_mark(void) {
    (void)tile_marker_write(TILE_MARK);
}
static void tile_unmark(void) { unlink(TILE_MARK); }
static void tile_set_state(const char *state, int failed, const char *error) { pthread_mutex_lock(&g_tile.lock); snprintf(g_tile.state, sizeof g_tile.state, "%s", state); g_tile.failed = failed; snprintf(g_tile.error, sizeof g_tile.error, "%s", error ? error : ""); pthread_mutex_unlock(&g_tile.lock); }
static int tile_do_on(uint16_t port) {
    int row = tile_db_row();
    struct stat marker;
    int marked = stat(TILE_MARK, &marker) == 0;
    int pending = tile_owned_files_exist() && stat(TILE_PENDING, &marker) == 0;
    if (row < 0) return 1;
    if (marked && row == 0) {
        remove_tree(TILE_APP);
        remove_tree(TILE_META);
        tile_unmark();
        tile_pending_clear();
        page_auto_disable_tile();
        tile_user_deleted();
        return 0;
    }
    if (pending && row == 0) {
        remove_tree(TILE_APP);
        remove_tree(TILE_META);
        tile_unmark();
        tile_pending_clear();
        pending = 0;
    }
    if (!marked && !pending && tile_files_exist()) {
        tile_set_state("failed", 1, "foreign_files");
        return -1;
    }
    if (!marked && !pending && tile_marker_write(TILE_PENDING) != 0) {
        tile_set_state("failed", 1, "marker_failed");
        return -1;
    }
    int changed = 0;
    if (tile_write_files(port, &changed) != 0) {
        tile_set_state("failed", 1, "write_failed");
        return -1;
    }
    /* Sau khi helper chết đúng lúc ghi sổ, ô có thể còn trong database nhưng marker chưa kịp tạo. Khi tệp không đổi, chỉ nhận lại ô đó,
     * không gọi trình cài lần nữa. */
    if (row == 1 && !changed) {
        if (!marked) tile_mark();
        tile_pending_clear();
        tile_set_state("shown", 0, "");
        return 0;
    }
    if (row == 1 && changed) {
        if (tile_uninstall_call() != 0) {
            tile_set_state("failed", 1, "remove_failed");
            return -1;
        }
        row = tile_wait_row(0);
        if (row < 0) return 1;
        if (row != 0) {
            (void)tile_uninstall_call();
            row = tile_wait_row(0);
            if (row < 0) return 1;
            if (row != 0) {
                tile_set_state("failed", 1, "not_removed");
                return -1;
            }
        }
            if (tile_write_files(port, NULL) != 0) {
                tile_set_state("failed", 1, "write_failed");
                return -1;
            }
    }
    int registered = tile_registered_call();
    tile_host_die("after-call");
    if (registered != 0) {
        tile_set_state("failed", 1, "register_failed");
        return -1;
    }
    row = tile_wait_row(1);
    if (row < 0) return 1;
    if (row != 1) {
        tile_set_state("failed", 1, "not_listed");
        return -1;
    }
    tile_host_die("before-marker");
    tile_mark();
    tile_pending_clear();
    tile_set_state("shown", 0, "");
    return 0;
}
static int tile_do_off(void) {
    int row = tile_db_row();
    if (row < 0) return 1;
    if (row == 0) {
        if (tile_owned_files_exist()) {
            remove_tree(TILE_APP);
            remove_tree(TILE_META);
            tile_unmark();
            tile_pending_clear();
        }
        tile_set_state("off", 0, "");
        return 0;
    }
    tile_set_state("removing", 0, "");
    if (tile_uninstall_call() != 0) {
        tile_set_state("failed", 1, "remove_failed");
        return -1;
    }
    row = tile_wait_row(0);
    if (row < 0) return 1;
    if (row != 0) {
        (void)tile_uninstall_call();
        row = tile_wait_row(0);
        if (row < 0) return 1;
        if (row != 0) {
            (void)tile_write_files((uint16_t)psvh_page_port(), NULL);
            tile_mark();
            tile_set_state("failed", 1, "not_removed");
            return -1;
        }
    }
    remove_tree(TILE_APP);
    remove_tree(TILE_META);
    tile_unmark();
    tile_set_state("off", 0, "");
    return 0;
}
static void *tile_worker(void *arg) {
    (void)arg;
    name_thread("psvh-tile");
    unsigned done = 0;
    for (;;) {
        pthread_mutex_lock(&g_tile.lock);
        while (!g_tile.stop && done == g_tile.generation) pthread_cond_wait(&g_tile.cv, &g_tile.lock);
        if (g_tile.stop) {
            pthread_mutex_unlock(&g_tile.lock);
            break;
        }
        done = g_tile.generation;
        int wanted = g_tile.wanted;
        uint16_t port = g_tile.port;
        g_tile.busy = 1;
        pthread_mutex_unlock(&g_tile.lock);
        int deferred = 0;
        if (wanted) {
            tile_set_state("adding", 0, "");
            uint64_t until = mono_ms() + TILE_WAIT_MS;
            while (install_state(NULL) == 0 && mono_ms() < until) nap_ms(250);
            if (install_state(NULL) != 1) tile_set_state("failed", 1, "installer_not_ready");
            else deferred = tile_do_on(port) == 1;
        } else {
            deferred = tile_do_off() == 1;
        }
        if (deferred) {
            nap_ms(1000);
            pthread_mutex_lock(&g_tile.lock);
            if (!g_tile.stop && g_tile.generation == done) {
                g_tile.generation++;
                pthread_cond_signal(&g_tile.cv);
            }
            pthread_mutex_unlock(&g_tile.lock);
        }
        pthread_mutex_lock(&g_tile.lock); g_tile.busy = 0; pthread_cond_broadcast(&g_tile.cv); pthread_mutex_unlock(&g_tile.lock);
    }
    return NULL;
}
void tile_start(void) { pthread_mutex_lock(&g_tile.lock); if (!g_tile.started) { g_tile.started = 1; g_tile.wanted = page_tile_setting(); g_tile.port = (uint16_t)psvh_page_port(); if (start_thread(&g_tile.thread, tile_worker, NULL) != 0) g_tile.started = 0; else { g_tile.generation++; pthread_cond_signal(&g_tile.cv); } } pthread_mutex_unlock(&g_tile.lock); }
unsigned tile_request(int enabled, uint16_t page_port) { pthread_mutex_lock(&g_tile.lock); g_tile.wanted = enabled ? 1 : 0; g_tile.port = page_port; g_tile.generation++; unsigned g = g_tile.generation; if (enabled) snprintf(g_tile.state, sizeof g_tile.state, "adding"); else snprintf(g_tile.state, sizeof g_tile.state, "removing"); pthread_cond_signal(&g_tile.cv); pthread_mutex_unlock(&g_tile.lock); return g; }
void tile_state(int *busy, int *failed, char *state, size_t state_cap, char *error, size_t error_cap) { pthread_mutex_lock(&g_tile.lock); if (busy) *busy = g_tile.busy; if (failed) *failed = g_tile.failed; if (state && state_cap) snprintf(state, state_cap, "%s", g_tile.state); if (error && error_cap) snprintf(error, error_cap, "%s", g_tile.error); pthread_mutex_unlock(&g_tile.lock); }
int tile_wanted(void) { pthread_mutex_lock(&g_tile.lock); int v = g_tile.wanted; pthread_mutex_unlock(&g_tile.lock); return v; }
void tile_user_deleted(void) { pthread_mutex_lock(&g_tile.lock); g_tile.wanted = 0; g_tile.generation++; snprintf(g_tile.state, sizeof g_tile.state, "hidden"); g_tile.failed = 0; g_tile.error[0] = 0; pthread_cond_signal(&g_tile.cv); pthread_mutex_unlock(&g_tile.lock); }
