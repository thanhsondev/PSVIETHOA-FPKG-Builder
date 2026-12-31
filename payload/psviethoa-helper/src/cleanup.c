/* Dọn dẹp: tìm những thứ thường còn sót trên máy và chỉ xoá đúng thứ đã tìm ra. Mỗi lần xoá kiểm tra lại đường dẫn bằng cùng bộ quy tắc, nên một lệnh sai
 * không thể xoá thứ khác. Quy tắc rút gọn từ ps5upload (payload/src/cleanup_rules.c, storage_cleanup.c), GPL-3.0-or-later.
 *
 *   pkg       gói .pkg / .pkg.part còn nằm trên /data, ổ mở rộng và USB (đã cài xong thì không cần giữ)
 *   system    tệp ẩn macOS và Windows để lại trên các ổ đó, gộp theo từng ổ
 *   temp      tệp tải lên dở của chính helper
 *   unsaved   bản sửa save chưa ghi lại được vào save thật: chỉ xoá khi người dùng chọn đúng nó
 *   download  dữ liệu tải tạm (download0.dat) của game không còn cài
 *   patch     bản update của game không còn cài: gỡ qua trình cài của Sony (UNINSTALL patch), không xoá tay
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"

#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

typedef struct {
    const char *root;
    int depth; /* số cấp thư mục đi vào */
    int drive; /* 1: chỉ khi đang gắn một ổ ở đó */
} place_t;

static const place_t places[] = {
    { "/data", 3, 0 },
    { "/mnt/ext0", 2, 1 }, { "/mnt/ext1", 2, 1 },
    { "/mnt/usb0", 2, 1 }, { "/mnt/usb1", 2, 1 }, { "/mnt/usb2", 2, 1 }, { "/mnt/usb3", 2, 1 },
    { "/mnt/usb4", 2, 1 }, { "/mnt/usb5", 2, 1 }, { "/mnt/usb6", 2, 1 }, { "/mnt/usb7", 2, 1 },
};
#define PLACES (sizeof places / sizeof places[0])

/* Thư mục không bao giờ đi vào: nơi các homebrew giữ tệp của chúng, và dữ liệu của máy trên ổ mở rộng. */
static const char *const private_dirs[] = {
    "homebrew", "psviethoa", "ps5upload", "shadowmount", "shadowmountplus", "pldmgr", "etaHEN", "GoldHEN", "nanodns", "byepervisor", "kstuff",
    "ps5_autoloader", "user", "system_data",
};

static int is_private(const char *name) {
    if (name[0] == '.') return 1;
    for (size_t i = 0; i < sizeof private_dirs / sizeof private_dirs[0]; i++)
        if (strcasecmp(name, private_dirs[i]) == 0) return 1;
    return 0;
}

static int ends_with(const char *name, const char *tail) {
    size_t n = strlen(name), t = strlen(tail);
    return n > t && strcasecmp(name + n - t, tail) == 0;
}

static int is_package(const char *name) { return name[0] != '.' && (ends_with(name, ".pkg") || ends_with(name, ".pkg.part") || ends_with(name, ".fpkg")); }

/* Thư mục hệ thống của macOS và tệp lẻ: một thư mục người dùng tự đặt tên "._x" hay "Thumbs.db" thì không phải rác. */
static int is_system_junk(const char *path, const char *name) {
    static const char *const folders[] = { ".Spotlight-V100", ".fseventsd", ".Trashes", ".TemporaryItems" };
    static const char *const files[] = { ".DS_Store", ".apdisk", "Thumbs.db", "desktop.ini" };
    struct stat st;
    int folder = 0, file = strncmp(name, "._", 2) == 0 && name[2];
    for (size_t i = 0; i < sizeof folders / sizeof folders[0]; i++) folder |= strcmp(name, folders[i]) == 0;
    for (size_t i = 0; i < sizeof files / sizeof files[0]; i++) file |= strcmp(name, files[i]) == 0;
    if ((!folder && !file) || lstat(path, &st) != 0) return 0;
    return folder ? S_ISDIR(st.st_mode) : S_ISREG(st.st_mode);
}

/* Tệp vừa ghi trong 10 phút gần đây có thể đang được tải lên. */
static int upload_going(const struct stat *st) { return time(NULL) - st->st_mtime < 600; }

static int place_ready(const place_t *p) {
    struct stat st;
    return stat(p->root, &st) == 0 && S_ISDIR(st.st_mode) && (!p->drive || mounted_on(p->root));
}

/* ── Quét ───────────────────────────────────────────────────────────────── */

typedef struct {
    reply_t  *r;
    int       remove;    /* xoá tệp hệ thống thay vì chỉ đếm */
    long long junk_bytes;
    long      junk_files;
    long      failed;
    uint64_t  until;
} scan_t;

static void remove_tree(const char *path, int depth, scan_t *s) {
    struct stat st;
    if (depth > 12 || lstat(path, &st) != 0) return;
    if (S_ISDIR(st.st_mode)) {
        DIR *d = opendir(path);
        struct dirent *e;
        char *child = malloc(1200);
        while (d && child && (e = readdir(d)) != NULL) {
            if (!strcmp(e->d_name, ".") || !strcmp(e->d_name, "..")) continue;
            if (snprintf(child, 1200, "%s/%s", path, e->d_name) < 1200) remove_tree(child, depth + 1, s);
        }
        free(child);
        if (d) closedir(d);
        if (s->remove && rmdir(path) != 0) s->failed++;
        return;
    }
    s->junk_files++;
    s->junk_bytes += st.st_size;
    if (s->remove && unlink(path) != 0) s->failed++;
}

static void walk(const char *dir, int depth, int junk, scan_t *s) {
    DIR *d = opendir(dir);
    struct dirent *e;
    char *path = malloc(1200);
    while (d && path && (e = readdir(d)) != NULL && mono_ms() < s->until) {
        struct stat st;
        if (!strcmp(e->d_name, ".") || !strcmp(e->d_name, "..")) continue;
        if (snprintf(path, 1200, "%s/%s", dir, e->d_name) >= 1200) continue;
        if (junk && is_system_junk(path, e->d_name)) {
            remove_tree(path, 0, s);
            continue;
        }
        if (lstat(path, &st) != 0) continue;
        if (S_ISDIR(st.st_mode)) {
            if (depth > 1 && !is_private(e->d_name)) walk(path, depth - 1, junk, s);
        } else if (!junk && S_ISREG(st.st_mode) && is_package(e->d_name) && !upload_going(&st)) {
            reply_raw(s->r, "\nJUNK");
            reply_str(s->r, "kind", "pkg");
            reply_str(s->r, "path", path);
            reply_int(s->r, "size", (long long)st.st_size);
            reply_int(s->r, "mtime", (long long)st.st_mtime);
        }
    }
    free(path);
    if (d) closedir(d);
}

/* Còn thư mục game, hoặc máy còn ghi nhận game: ổ rời đang rút ra thì thư mục không thấy nhưng game vẫn là của người dùng. Không đọc được danh sách của máy
 * thì coi là còn. */
static int title_installed(const char *id) {
    static const char *const roots[] = { "", "/mnt/ext0", "/mnt/ext1" };
    for (int i = 0; i < 3; i++) {
        char path[128];
        struct stat st;
        snprintf(path, sizeof path, "%s/user/app/%s", roots[i], id);
        if (stat(path, &st) == 0) return 1;
    }
    return title_in_database(id) != 0;
}

static void scan_titles(const char *kind, const char *root, const char *file, reply_t *r) {
    DIR *d = opendir(root);
    struct dirent *e;
    while (d && (e = readdir(d)) != NULL) {
        char path[256], name[256];
        struct stat st;
        if (!valid_title_id(e->d_name) || strncmp(e->d_name, "NPXS", 4) == 0 || title_installed(e->d_name)) continue;
        snprintf(path, sizeof path, "%s/%s/%s", root, e->d_name, file);
        if (lstat(path, &st) != 0 || !S_ISREG(st.st_mode)) continue;
        title_display_name(e->d_name, name, sizeof name);
        reply_raw(r, "\nJUNK");
        reply_str(r, "kind", kind);
        reply_str(r, "path", path);
        reply_str(r, "title", e->d_name);
        reply_str(r, "name", name);
        reply_int(r, "size", (long long)st.st_size);
        reply_int(r, "mtime", (long long)st.st_mtime);
    }
    if (d) closedir(d);
}

static void scan_own(const char *dir, int unsaved, reply_t *r) {
    DIR *d = opendir(dir);
    struct dirent *e;
    while (d && (e = readdir(d)) != NULL) {
        char path[1100];
        struct stat st;
        if (e->d_name[0] == '.' || ends_with(e->d_name, ".unsaved") != unsaved) continue;
        snprintf(path, sizeof path, "%s/%s", dir, e->d_name);
        if (lstat(path, &st) != 0 || !S_ISREG(st.st_mode) || (!unsaved && upload_going(&st))) continue;
        reply_raw(r, "\nJUNK");
        reply_str(r, "kind", unsaved ? "unsaved" : "temp");
        reply_str(r, "path", path);
        reply_int(r, "size", (long long)st.st_size);
        reply_int(r, "mtime", (long long)st.st_mtime);
    }
    if (d) closedir(d);
}

/* JUNK: chỉ tìm, không xoá. */
int cmd_junk(reply_t *r) {
    scan_t s;
    memset(&s, 0, sizeof s);
    s.r = r;
    s.until = mono_ms() + 60000;
    reply_raw(r, "OK");
    for (size_t i = 0; i < PLACES; i++) {
        if (!place_ready(&places[i])) continue;
        walk(places[i].root, places[i].depth, 0, &s);
        s.junk_bytes = s.junk_files = 0;
        walk(places[i].root, 8, 1, &s);
        if (s.junk_files) {
            reply_raw(r, "\nJUNK");
            reply_str(r, "kind", "system");
            reply_str(r, "path", places[i].root);
            reply_int(r, "size", s.junk_bytes);
            reply_int(r, "count", s.junk_files);
        }
    }
    scan_own(PSVH_DATA "/inbox", 0, r);
    scan_own(PSVH_DATA "/save_open", 1, r);
    scan_titles("download", "/user/download", "download0.dat", r);
    scan_titles("patch", "/user/patch", "patch.pkg", r);
    return 0;
}

/* ── Xoá ────────────────────────────────────────────────────────────────── */

/* Tệp có đang là nguồn của một tác vụ tải / cài trong hàng đợi của máy không. Mỗi tác vụ là một thư mục có d0.pdb / d1.pdb ghi địa chỉ nguồn dạng chữ;
 * tác vụ cũ bị dừng có thể nằm lại nhiều ngày, nên "hàng đợi không trống" không có nghĩa là máy đang cài tệp này. */
static int holds(const char *data, size_t n, const char *text) {
    size_t len = strlen(text);
    for (size_t at = 0; at + len <= n; at++)
        if (memcmp(data + at, text, len) == 0) return 1;
    return 0;
}

static int file_holds(const char *path, const char *name, const char *encoded) {
    enum { BLOCK = 64 * 1024 };
    size_t keep = strlen(encoded) > strlen(name) ? strlen(encoded) : strlen(name), have = 0;
    int fd = open(path, O_RDONLY | O_NONBLOCK), found = 0;
    char *buf = fd >= 0 ? malloc(BLOCK + keep) : NULL;
    ssize_t n;
    while (buf && !found && (n = read(fd, buf + have, BLOCK)) > 0) {
        have += (size_t)n;
        found = holds(buf, have, name) || holds(buf, have, encoded);
        /* Giữ lại đoạn đuôi: tên có thể nằm vắt qua hai lần đọc. */
        size_t tail = have < keep ? have : keep;
        memmove(buf, buf + have - tail, tail);
        have = tail;
    }
    free(buf);
    if (fd >= 0) close(fd);
    return found;
}

static int file_in_queue(const char *path) {
    static const char *const queues[] = { "/user/bgft/task", "/user/bgft/ext0/task", "/user/bgft/ext1/task" };
    static const char hex[] = "0123456789ABCDEF";
    const char *name = strrchr(path, '/') + 1;
    char encoded[3 * 256 + 4], *out = encoded;
    int found = 0;
    for (const unsigned char *p = (const unsigned char *)name; *p && out < encoded + sizeof encoded - 4; p++) {
        if (strchr("-_.~", *p) || (*p >= '0' && *p <= '9') || (*p >= 'a' && *p <= 'z') || (*p >= 'A' && *p <= 'Z')) {
            *out++ = (char)*p;
        } else {
            *out++ = '%';
            *out++ = hex[*p >> 4];
            *out++ = hex[*p & 15];
        }
    }
    *out = 0;
    for (int i = 0; i < 3 && !found; i++) {
        DIR *d = opendir(queues[i]);
        struct dirent *e;
        while (d && !found && (e = readdir(d)) != NULL) {
            if (e->d_name[0] == '.') continue;
            for (int half = 0; half < 2 && !found; half++) {
                char pdb[400];
                snprintf(pdb, sizeof pdb, "%s/%s/d%d.pdb", queues[i], e->d_name, half);
                found = file_holds(pdb, name, encoded);
            }
        }
        if (d) closedir(d);
    }
    return found;
}

static int no_dots(const char *path) { return !strstr(path, "/../") && !strstr(path, "/./") && !strstr(path, "//"); }

/* Đường dẫn có đúng là một gói mà lượt quét sẽ tìm ra không. */
static int package_allowed(const char *path) {
    if (!no_dots(path)) return 0;
    for (size_t i = 0; i < PLACES; i++) {
        size_t n = strlen(places[i].root);
        if (strncmp(path, places[i].root, n) != 0 || path[n] != '/' || !place_ready(&places[i])) continue;
        const char *p = path + n + 1;
        for (int depth = places[i].depth; depth > 0; depth--) {
            const char *slash = strchr(p, '/');
            if (!slash) return is_package(p);
            char part[256];
            if ((size_t)(slash - p) >= sizeof part) return 0;
            memcpy(part, p, (size_t)(slash - p));
            part[slash - p] = 0;
            if (is_private(part)) return 0;
            /* Lượt quét không đi vào liên kết, nên lượt xoá cũng không được đi qua liên kết: nó có thể dẫn tới game đang cài. */
            char folder[1200];
            struct stat st;
            snprintf(folder, sizeof folder, "%.*s", (int)(slash - path), path);
            if (lstat(folder, &st) != 0 || !S_ISDIR(st.st_mode)) return 0;
            p = slash + 1;
        }
    }
    return 0;
}

static int directly_in(const char *dir, const char *path) {
    size_t n = strlen(dir);
    return strncmp(path, dir, n) == 0 && path[n] == '/' && path[n + 1] && path[n + 1] != '.' && !strchr(path + n + 1, '/');
}

/* JUNK_DELETE <kind> <đường dẫn> */
int cmd_junk_delete(int argc, char **argv, reply_t *r) {
    const char *kind = argc > 1 ? argv[1] : "", *path = argc > 2 ? argv[2] : "";
    struct stat st;
    if (strcmp(kind, "system") == 0) {
        scan_t s;
        memset(&s, 0, sizeof s);
        s.remove = 1;
        s.until = mono_ms() + 120000;
        for (size_t i = 0; i < PLACES; i++) {
            if (strcmp(path, places[i].root) != 0 || !place_ready(&places[i])) continue;
            walk(path, 8, 1, &s);
            reply_raw(r, "OK");
            reply_int(r, "files", s.junk_files);
            reply_int(r, "bytes", s.junk_bytes);
            reply_int(r, "failed", s.failed);
            return 0;
        }
        return reply_fail(r, "not_allowed", "%s", path);
    }
    if (strcmp(kind, "patch") == 0) {
        char id[10] = "";
        if (strncmp(path, "/user/patch/", 12) == 0) snprintf(id, sizeof id, "%.9s", path + 12);
        if (!valid_title_id(id) || strcmp(path + 21, "/patch.pkg") != 0 || title_installed(id)) return reply_fail(r, "not_allowed", "%s", path);
        char *args[] = { "UNINSTALL", "patch", id };
        return cmd_uninstall(3, args, r);
    }
    int allowed = 0;
    if (strcmp(kind, "pkg") == 0) {
        allowed = package_allowed(path);
        if (allowed && lstat(path, &st) == 0 && upload_going(&st)) return reply_fail(r, "uploading", "the file was written in the last 10 minutes");
        if (allowed && (install_inflight(NULL) || file_in_queue(path))) return reply_fail(r, "busy", "the console is installing from this file");
    } else if (strcmp(kind, "temp") == 0) {
        allowed = directly_in(PSVH_DATA "/inbox", path) && lstat(path, &st) == 0 && !upload_going(&st);
    } else if (strcmp(kind, "unsaved") == 0) {
        allowed = directly_in(PSVH_DATA "/save_open", path) && ends_with(path, ".unsaved");
    } else if (strcmp(kind, "download") == 0) {
        char id[10] = "";
        if (strncmp(path, "/user/download/", 15) == 0) snprintf(id, sizeof id, "%.9s", path + 15);
        allowed = valid_title_id(id) && strcmp(path + 24, "/download0.dat") == 0 && !title_installed(id);
    }
    if (!allowed) return reply_fail(r, "not_allowed", "%s", path);
    if (lstat(path, &st) != 0 || !S_ISREG(st.st_mode)) return reply_fail(r, "missing", "%s", path);
    if (unlink(path) != 0) return reply_fail(r, "refused", "%s: %s", path, strerror(errno));
    plog("cleanup: %s %s (%lld bytes)", kind, path, (long long)st.st_size);
    reply_raw(r, "OK");
    reply_int(r, "files", 1);
    reply_int(r, "bytes", (long long)st.st_size);
    reply_int(r, "failed", 0);
    return 0;
}
