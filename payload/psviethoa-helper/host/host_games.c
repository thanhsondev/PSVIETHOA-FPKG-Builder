/* Phần giả lập cho game từ thư mục: bảng gắn của nhân, /dev/lvdctl, đăng ký và gỡ ô game, công cụ gắn khác. Bảng gắn nằm ở $PSVH_ROOT/.mounts nên còn nguyên
 * khi helper chạy lại, như nhân thật; xoá tệp đó là "khởi động lại máy".
 *
 * PSVH_GAME (các từ cách nhau bằng dấu phẩy) chọn bước hỏng: erofs (/system_ex chỉ đọc), nmount, silent (báo gắn được mà không gắn), empty (gắn được mà không
 * thấy tệp), lvd, image, busy (không gỡ được), register, unlisted (Sony nhận mà không có ô game), unregister, slowgone (gỡ xong mà danh sách còn),
 * die-stage / die-nmount / die-register / die-registered / die-unregister (helper chết đúng lúc đó). PSVH_TILE_DIE chọn
 * after-stage khi đã tạo sce_sys, after-call sau lời gọi Sony, hoặc before-marker trước khi helper ghi dấu hoàn tất.
 * PSVH_MISSING: các hàm Sony firmware này không có. $PSVH_ROOT/.processes: tên các tiến trình khác đang chạy.
 *
 * Hai điều trên máy thật là thảm hoạ thì ở đây kết thúc tiến trình bằng mã 13: MNT_FORCE, và gỡ game khi thư mục của người dùng còn đang nối.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#define PSVH_HOST_RAW 1
#include "host.h"
#include "ps5/kernel.h"
#include "../src/psvh.h"

#include <dlfcn.h>
#include <errno.h>
#include <pthread.h>
#include <string.h>
#include <sys/uio.h>

/* host.h đã được nạp sẵn (-include) kèm các tên thay thế: tệp này cần hàm thật. */
#undef dlsym
#undef mkdir
#undef nmount
#undef opendir
#undef sqlite3_open_v2
#undef stat
#undef statfs
#undef unlink
#undef unmount

#define EXPORT __attribute__((visibility("default")))
#define MOUNTS_MAX 64

typedef struct {
    char on[256], from[1100], type[16], content[1200];
} fake_t;

static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
static fake_t mounts[MOUNTS_MAX];
static int count = -1;

static const char *root(void) { return getenv("PSVH_ROOT") ? getenv("PSVH_ROOT") : "/tmp/psvh-root"; }

static int asked(const char *list, const char *word) {
    const char *v = getenv(list);
    size_t n = strlen(word);
    for (const char *p = v; p && (p = strstr(p, word)) != NULL; p++)
        if ((p == v || p[-1] == ',') && (p[n] == 0 || p[n] == ',')) return 1;
    return 0;
}

static void die_at(const char *step) {
    if (asked("PSVH_GAME", step)) _exit(9);
}

static void disaster(const char *what) {
    fprintf(stderr, "[kernel] PANIC: %s\n", what);
    _exit(13);
}

static void real(const char *path, char *out, size_t cap) { snprintf(out, cap, "%s%s", root(), path); }

void host_tile_call(const char *operation, const char *id) {
    char path[1200];
    real("/data/psviethoa/helper/tile_calls", path, sizeof path);
    char parent[1200];
    snprintf(parent, sizeof parent, "%s", path);
    char *slash = strrchr(parent, '/');
    if (slash) {
        *slash = 0;
        mkdir(parent, 0777);
    }
    FILE *f = fopen(path, "a");
    if (f) {
        fprintf(f, "%s\t%s\n", operation ? operation : "", id ? id : "");
        fclose(f);
    }
}

static void load(void) {
    char path[1200], line[2700];
    if (count >= 0) return;
    count = 0;
    real("/.mounts", path, sizeof path);
    FILE *f = fopen(path, "r");
    while (f && count < MOUNTS_MAX && fgets(line, sizeof line, f)) {
        fake_t *m = &mounts[count];
        if (sscanf(line, "%255[^\t]\t%1099[^\t]\t%15[^\t]\t%1199[^\n]", m->on, m->from, m->type, m->content) == 4) count++;
    }
    if (f) fclose(f);
}

static void save(void) {
    char path[1200];
    real("/.mounts", path, sizeof path);
    FILE *f = fopen(path, "w");
    for (int i = 0; f && i < count; i++) fprintf(f, "%s\t%s\t%s\t%s\n", mounts[i].on, mounts[i].from, mounts[i].type, mounts[i].content);
    if (f) fclose(f);
}

/* Lớp trên cùng chứa path. */
static fake_t *over(const char *path) {
    fake_t *best = NULL;
    load();
    for (int i = 0; i < count; i++) {
        size_t n = strlen(mounts[i].on);
        if (strncmp(path, mounts[i].on, n) == 0 && (path[n] == 0 || path[n] == '/') && (!best || n >= strlen(best->on))) best = &mounts[i];
    }
    return best;
}

const char *host_through_mounts(const char *path, char *buf, size_t cap) {
    pthread_mutex_lock(&lock);
    for (int hop = 0; hop < 4; hop++) {
        fake_t *m = over(path);
        if (!m) break;
        char next[2048];
        snprintf(next, sizeof next, "%s%s", m->content, path + strlen(m->on));
        snprintf(buf, cap, "%s", next);
        path = buf;
    }
    pthread_mutex_unlock(&lock);
    return path;
}

void host_name_mount(const char *path, struct statfs *sf) {
    pthread_mutex_lock(&lock);
    fake_t *m = over(path);
    if (m) {
        snprintf(sf->f_mntonname, 88, "%s", m->on);
        snprintf(sf->f_mntfromname, 88, "%s", m->from); /* PS5 cắt ở 87 ký tự */
        snprintf(sf->f_fstypename, sizeof sf->f_fstypename, "%s", m->type);
    } else {
        snprintf(sf->f_mntonname, 88, "%s", strncmp(path, "/system_ex", 10) == 0 ? "/system_ex" : "/");
        snprintf(sf->f_mntfromname, 88, "/dev/ssd0.%s", strncmp(path, "/system_ex", 10) == 0 ? "system_ex" : "root");
    }
    pthread_mutex_unlock(&lock);
}

/* Các mối nối giả, cho bảng gắn của cả máy. */
int host_game_mounts(struct statfs *out, int cap) {
    int n = 0;
    pthread_mutex_lock(&lock);
    load();
    for (; n < count && n < cap; n++) {
        snprintf(out[n].f_mntonname, 88, "%s", mounts[n].on);
        snprintf(out[n].f_mntfromname, 88, "%s", mounts[n].from);
        snprintf(out[n].f_fstypename, sizeof out[n].f_fstypename, "%s", mounts[n].type);
    }
    pthread_mutex_unlock(&lock);
    return n;
}

static int writable = 0;

int host_mkdir(const char *path, mode_t mode) {
    if (asked("PSVH_GAME", "erofs") && !__atomic_load_n(&writable, __ATOMIC_ACQUIRE) && strncmp(path, "/system_ex/", 11) == 0) {
        struct stat st;
        errno = stat(host_path(path), &st) == 0 ? EEXIST : EROFS;
        return -1;
    }
    if (strncmp(path, "/user/app/", 10) == 0 && strstr(path, "/sce_sys")) {
        die_at("die-stage");
        if (!strcmp(getenv("PSVH_TILE_DIE") ? getenv("PSVH_TILE_DIE") : "", "after-stage") && strstr(path, "/PSVH00001/sce_sys")) {
            _exit(9);
        }
    }
    return mkdir(host_path(path), mode);
}

int host_nmount(struct iovec *v, unsigned n, int flags) {
    const char *type = "", *from = "", *on = "";
    for (unsigned i = 0; i + 1 < n; i += 2) {
        const char *k = v[i].iov_base;
        if (!strcmp(k, "fstype")) type = v[i + 1].iov_base;
        if (!strcmp(k, "from")) from = v[i + 1].iov_base;
        if (!strcmp(k, "fspath")) on = v[i + 1].iov_base;
    }
    if (kernel_get_ucred_authid(getpid()) != 0x4800000000000006ULL) disaster("mounting under another identity than the one that was measured");
    if (flags & MNT_UPDATE) {
        __atomic_store_n(&writable, 1, __ATOMIC_RELEASE);
        return 0;
    }
    int folder = strcmp(type, "nullfs") == 0, above = strcmp(type, "unionfs") == 0;
    if (folder) die_at("die-nmount");
    if (!above && asked("PSVH_GAME", folder ? "nmount" : "image")) {
        errno = EPERM;
        return -1;
    }
    if (folder && asked("PSVH_GAME", "silent")) return 0;
    struct stat st;
    if (stat(host_path(on), &st) != 0 || !S_ISDIR(st.st_mode)) {
        errno = ENOENT;
        return -1;
    }
    char content[1200];
    if (folder) snprintf(content, sizeof content, "%s", asked("PSVH_GAME", "empty") ? "/data/etaHEN" : from);
    else if (above) {
        /* Lớp chồng lên một mối nối: nội dung vẫn là của lớp dưới. */
        pthread_mutex_lock(&lock);
        fake_t *below = over(on);
        if (below && strcmp(below->on, on) == 0) snprintf(content, sizeof content, "%s", below->content);
        pthread_mutex_unlock(&lock);
        if (!below || strcmp(below->on, on) != 0) {
            errno = EINVAL;
            return -1;
        }
    } else {
        /* Nội dung của ảnh giả nằm ở thư mục "<ảnh>.d" cạnh nó; nút thiết bị ghi tên ảnh. */
        char node[1200], image[1100] = "";
        if (!(flags & MNT_RDONLY)) disaster("an image was mounted for writing");
        real(from, node, sizeof node);
        FILE *f = fopen(node, "r");
        if (!f || !fgets(image, sizeof image, f)) {
            if (f) fclose(f);
            errno = ENXIO;
            return -1;
        }
        fclose(f);
        snprintf(content, sizeof content, "%s.d", image);
    }
    pthread_mutex_lock(&lock);
    load();
    if (count == MOUNTS_MAX) disaster("too many mounts");
    fake_t *m = &mounts[count++];
    snprintf(m->on, sizeof m->on, "%s", on);
    snprintf(m->from, sizeof m->from, "%s", from);
    snprintf(m->type, sizeof m->type, "%s", type);
    snprintf(m->content, sizeof m->content, "%s", content);
    save();
    pthread_mutex_unlock(&lock);
    return 0;
}

const char *host_running_title(void);

int host_unmount(const char *on, int flags) {
    if (flags) disaster("a mount was forced off");
    int at = -1, inner = 0;
    pthread_mutex_lock(&lock);
    load();
    for (int i = 0; i < count; i++) {
        if (strcmp(mounts[i].on, on) == 0) at = i;
        /* Ảnh đang được một mối nối khác dùng. */
        inner |= strncmp(mounts[i].content, on, strlen(on)) == 0 && mounts[i].content[strlen(on)] == 0;
    }
    const char *title = host_running_title();
    if (at < 0) errno = EINVAL;
    else if (asked("PSVH_GAME", "busy") || inner || (title[0] && strstr(on, title))) errno = EBUSY, at = -1;
    else {
        memmove(&mounts[at], &mounts[at + 1], (size_t)(count - at - 1) * sizeof mounts[0]);
        count--;
        save();
    }
    pthread_mutex_unlock(&lock);
    return at < 0 ? -1 : 0;
}

/* ── /dev/lvdctl ────────────────────────────────────────────────────────── */

int host_lvd_attach(const char *image) {
    if (asked("PSVH_GAME", "lvd")) {
        errno = EINVAL;
        return -1;
    }
    char node[1200];
    struct stat st;
    real("/dev", node, sizeof node);
    mkdir(node, 0755);
    for (int unit = 0; unit < 32; unit++) {
        snprintf(node, sizeof node, "%s/dev/lvd%d", root(), unit);
        if (stat(node, &st) == 0) continue;
        FILE *f = fopen(node, "w");
        if (!f) return -1;
        fputs(image, f);
        fclose(f);
        return unit;
    }
    errno = ENOSPC;
    return -1;
}

int host_lvd_detach(int unit) {
    char node[1200], name[32];
    snprintf(name, sizeof name, "/dev/lvd%d", unit);
    pthread_mutex_lock(&lock);
    for (int i = 0; i < count; i++)
        if (strcmp(mounts[i].from, name) == 0) disaster("an image was released while mounted");
    pthread_mutex_unlock(&lock);
    real(name, node, sizeof node);
    return unlink(node);
}

/* ── Danh sách game của máy ─────────────────────────────────────────────── */

void host_app_row(const char *id, int there) {
    char path[1200];
    sqlite3 *db = NULL;
    sqlite3_stmt *st = NULL;
    real("/system_data/priv/mms/app.db", path, sizeof path);
    if (sqlite3_open_v2(path, &db, SQLITE_OPEN_READWRITE, NULL) == SQLITE_OK) {
        sqlite3_busy_timeout(db, 3000);
        if (sqlite3_prepare_v2(db, there ? "INSERT OR IGNORE INTO tbl_contentinfo (titleId, titleName) VALUES (?1, ?1)" : "DELETE FROM tbl_contentinfo WHERE titleId = ?1", -1, &st, NULL) == SQLITE_OK) {
            sqlite3_bind_text(st, 1, id, -1, SQLITE_STATIC);
            sqlite3_step(st);
        }
        sqlite3_finalize(st);
    }
    sqlite3_close(db);
}

/* ── Danh sách tải xuống của máy (bgft.db) ──────────────────────────────── */

/* Như máy thật (firmware 10.20): mỗi lượt cài một dòng, status 1007 đang tải, 1009 đủ dữ liệu và đang đóng lại, 1036 xong; installed_time khác 0 khi đã đóng.
 * PSVH_NO_TASKS=1: máy không có tệp này. */
static long task_sql(const char *sql, long long a, long long b, long long c, const char *text, const char *text2) {
    char path[1200], dir[1200];
    sqlite3 *db = NULL;
    sqlite3_stmt *st = NULL;
    long out = 0;
    if (getenv("PSVH_NO_TASKS")) return 0;
    real("/system_data", dir, sizeof dir), mkdir(dir, 0777);
    real("/system_data/priv", dir, sizeof dir), mkdir(dir, 0777);
    real("/system_data/priv/mms", dir, sizeof dir), mkdir(dir, 0777);
    real("/system_data/priv/mms/bgft.db", path, sizeof path);
    /* Trên máy thật Sony ghi từ một tiến trình khác. Ở đây người ghi và người đọc (helper) chung một tiến trình, và SQLite của macOS khi ấy đôi lúc báo lỗi khoá
     * (SQLITE_IOERR_LOCK, EBADF) dù không ai làm gì sai: mở lại rồi ghi lại, không thì lượt cài giả không bao giờ khép. */
    for (int i = 0, rc = SQLITE_BUSY; i < 100 && rc != SQLITE_ROW && rc != SQLITE_DONE; i++) {
        if (i) usleep(20000);
        db = NULL, st = NULL;
        if ((rc = sqlite3_open_v2(path, &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, NULL)) == SQLITE_OK) {
            sqlite3_busy_timeout(db, 3000);
            sqlite3_exec(db, "CREATE TABLE IF NOT EXISTS tbl_downloads (item_id INTEGER PRIMARY KEY AUTOINCREMENT, task_id INTEGER, content_id TEXT, title_id TEXT, status INTEGER, "
                             "length_total INTEGER, transferred_total INTEGER, error_code TEXT DEFAULT '0x00000000', installed_time INTEGER DEFAULT 0)", NULL, NULL, NULL);
            if ((rc = sqlite3_prepare_v2(db, sql, -1, &st, NULL)) == SQLITE_OK) {
                sqlite3_bind_int64(st, 1, a);
                sqlite3_bind_int64(st, 2, b);
                sqlite3_bind_int64(st, 3, c);
                if (text) sqlite3_bind_text(st, 4, text, -1, SQLITE_STATIC);
                if (text2) sqlite3_bind_text(st, 5, text2, -1, SQLITE_STATIC);
                rc = sqlite3_step(st);
                out = rc == SQLITE_ROW ? (long)sqlite3_column_int64(st, 0) : (long)sqlite3_last_insert_rowid(db);
            }
            if (rc != SQLITE_ROW && rc != SQLITE_DONE && i == 99) fprintf(stderr, "[sony] the download list could not be written: %s (%d)\n", sqlite3_errmsg(db), sqlite3_extended_errcode(db));
            sqlite3_finalize(st);
        }
        sqlite3_close(db);
    }
    return out;
}

long host_task_add(const char *content, unsigned long long total) {
    char title[10];
    snprintf(title, sizeof title, "%.9s", content + 7);
    return task_sql("INSERT INTO tbl_downloads (task_id, status, length_total, content_id, title_id, transferred_total) "
                    "VALUES ((SELECT coalesce(max(task_id), 100) + 1 FROM tbl_downloads) + 0 * ?1, ?2, ?3, ?4, ?5, 0)", 0, 1007, (long long)total, content, title);
}

void host_task_loaded(long item) { task_sql("UPDATE tbl_downloads SET status = ?2, transferred_total = length_total * 9 / 10 WHERE item_id = ?1 AND ?3 = 0", item, 1009, 0, NULL, NULL); }
void host_task_closed(long item) { task_sql("UPDATE tbl_downloads SET status = ?2, installed_time = ?3, transferred_total = length_total WHERE item_id = ?1", item, 1036, (long long)time(NULL), NULL, NULL); }

void host_task_dropped(long item) { task_sql("DELETE FROM tbl_downloads WHERE item_id = ?1 AND ?2 = 0 AND ?3 = 0", item, 0, 0, NULL, NULL); }

void host_task_failed(long item, unsigned code) {
    char text[16];
    snprintf(text, sizeof text, "0x%08x", code);
    task_sql("UPDATE tbl_downloads SET status = ?2, error_code = ?4 WHERE item_id = ?1 AND ?3 = 0", item, 1010, 0, text, NULL);
}

/* Lượt của game này mà máy chưa đóng, 0 khi không có. */
long host_task_open(const char *title) {
    return task_sql("SELECT coalesce(max(item_id), 0) FROM tbl_downloads WHERE title_id = ?4 AND installed_time = 0 AND error_code = '0x00000000' AND ?1 = 0 AND ?2 = 0 AND ?3 = 0", 0, 0, 0, title, NULL);
}

static void *late_tile_row(void *arg) {
    char *id = arg;
    unsigned ms = getenv("PSVH_TILE_ROW_LATE_MS") ? (unsigned)strtoul(getenv("PSVH_TILE_ROW_LATE_MS"), NULL, 10) : 0;
    usleep((useconds_t)ms * 1000u);
    host_app_row(id, 1);
    free(id);
    return NULL;
}

/* 1 khi lệnh gỡ phải dừng ở đây với mã *rc. */
int host_before_uninstall(const char *id, int *rc) {
    char on[64];
    snprintf(on, sizeof on, "/system_ex/app/%s", id);
    pthread_mutex_lock(&lock);
    load();
    for (int i = 0; i < count; i++)
        if (strcmp(mounts[i].on, on) == 0) disaster("a title was removed while the user's folder was connected");
    pthread_mutex_unlock(&lock);
    die_at("die-unregister");
    if (asked("PSVH_GAME", "unregister")) return *rc = (int)0x80B21106, 1;
    if (asked("PSVH_GAME", "slowgone")) return *rc = 0, 1;
    return 0;
}

static int add_tile(const char *id) {
    char path[1200];
    struct stat st;
    host_tile_call("register", id);
    if (kernel_get_ucred_authid(getpid()) != 0x4800000000000006ULL) return (int)0x80B21106;
    die_at("die-register");
    if (asked("PSVH_GAME", "register")) return (int)0x80990005;
    snprintf(path, sizeof path, "%s/user/app/%s/sce_sys/param.json", root(), id);
    if (stat(path, &st) != 0) return (int)0x80990001;
    if (!getenv("PSVH_TILE_ROW_NEVER") && !asked("PSVH_GAME", "unlisted")) {
        unsigned late = getenv("PSVH_TILE_ROW_LATE_MS") ? (unsigned)strtoul(getenv("PSVH_TILE_ROW_LATE_MS"), NULL, 10) : 0;
        if (late) {
            pthread_t t;
            char *copy = strdup(id);
            if (copy && pthread_create(&t, NULL, late_tile_row, copy) == 0) pthread_detach(t);
            else free(copy);
        } else {
            host_app_row(id, 1);
        }
    }
    if (!strcmp(getenv("PSVH_TILE_DIE") ? getenv("PSVH_TILE_DIE") : "", "after-call") && !strcmp(id, "PSVH00001")) {
        _exit(9);
    }
    die_at("die-registered");
    fprintf(stderr, "[sony] tile %s\n", id);
    return 0;
}

EXPORT int sceAppInstUtilAppInstallTitleDir(const char *id, const char *base, void *x);
int sceAppInstUtilAppInstallTitleDir(const char *id, const char *base, void *x) { return strcmp(base, "/user/app/") || x ? -1 : add_tile(id); }

EXPORT int sceAppInstUtilAppInstallAll(void *x);
int sceAppInstUtilAppInstallAll(void *x) {
    char path[1200];
    int rc = 0;
    (void)x;
    real("/user/app", path, sizeof path);
    DIR *d = opendir(path);
    struct dirent *e;
    while (d && (e = readdir(d)) != NULL) {
        struct stat st;
        snprintf(path, sizeof path, "%s/user/app/%s/app.pkg", root(), e->d_name);
        if (valid_title_id(e->d_name) && stat(path, &st) != 0) rc |= add_tile(e->d_name);
    }
    if (d) closedir(d);
    return rc;
}

void *host_dlsym(void *handle, const char *name) { return asked("PSVH_MISSING", name) ? NULL : dlsym(handle, name); }

int host_other_processes(char (*names)[24], int cap) {
    char path[1200];
    int n = 0;
    real("/.processes", path, sizeof path);
    FILE *f = fopen(path, "r");
    while (f && n < cap && fgets(names[n], 24, f)) {
        names[n][strcspn(names[n], "\n")] = 0;
        n += names[n][0] != 0;
    }
    if (f) fclose(f);
    return n;
}
