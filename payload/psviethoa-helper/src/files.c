/* Quản lý tệp trên PS5: chuẩn hoá đường dẫn, bảo vệ hệ thống, đổi tên an toàn và các lệnh trực tiếp
 * (LIST, STAT, MKDIR, RENAME, CHMOD, FS_STAT, EXISTING).
 *
 * Quy tắc bảo vệ đường dẫn và chống đổi tên khác ổ tham khảo ps5upload
 * (payload/src/mgmt_fs.c, path_policy.c, fs_jobs.c, include/cross_device.h), GPL-3.0-or-later.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif
#include "files.h"

#include <ctype.h>
#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <poll.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <unistd.h>

#ifndef MSG_NOSIGNAL
#define MSG_NOSIGNAL 0
#endif

#ifndef PATH_MAX
#define PATH_MAX 1024
#endif

/* ── Chuẩn hoá và kiểm tra đường dẫn ────────────────────────────────────── */

int files_normalize_path(const char *in, char *out, size_t cap) {
    if (!in || !out || cap < 2 || in[0] != '/') return -1;
    size_t o = 0;
    const char *p = in;
    while (*p) {
        while (*p == '/') p++;
        if (!*p) break;
        const char *start = p;
        while (*p && *p != '/') p++;
        size_t len = (size_t)(p - start);
        if (len == 1 && start[0] == '.') continue;
        if (len == 2 && start[0] == '.' && start[1] == '.') return -1;
        if (o + 1 + len + 1 > cap) return -1;
        out[o++] = '/';
        memcpy(out + o, start, len);
        o += len;
    }
    if (o == 0) out[o++] = '/';
    out[o] = '\0';
    return 0;
}

int files_is_root(const char *norm) {
    if (!norm || norm[0] != '/') return 1;
    int comps = 0;
    int mnt = strncasecmp(norm, "/mnt", 4) == 0 && (norm[4] == '/' || norm[4] == '\0');
    const char *p = norm;
    while (*p) {
        while (*p == '/') p++;
        if (!*p) break;
        comps++;
        while (*p && *p != '/') p++;
    }
    return mnt ? comps < 3 : comps < 2;
}

/* p trùng dir hoặc nằm dưới dir (không phân biệt hoa thường để an toàn với exFAT). */
static int path_under_ci(const char *p, const char *dir) {
    size_t n = strlen(dir);
    while (n > 1 && dir[n - 1] == '/') n--;
    if (n == 1) return p[0] == '/';
    return strncasecmp(p, dir, n) == 0 && (p[n] == '\0' || p[n] == '/');
}

/* Tìm dạng chuẩn thực (realpath của chính đường dẫn hoặc tổ tiên sâu nhất còn tồn tại ghép phần còn lại). */
static int resolve_canonical(const char *norm, char *out, size_t cap) {
    char *res = malloc(PATH_MAX + 16);
    char *tmp = malloc(FILES_PATH_MAX + 16);
    if (!res || !tmp) {
        free(res);
        free(tmp);
        return -1;
    }
    if (realpath(norm, res) != NULL) {
        int ok = strlen(res) < cap;
        if (ok) snprintf(out, cap, "%s", res);
        free(res);
        free(tmp);
        return ok ? 0 : -1;
    }
    /* Nếu thành phần cuối là liên kết gãy, không nối tiếp qua nó. */
    struct stat st;
    if (lstat(norm, &st) == 0 && S_ISLNK(st.st_mode)) {
        int ok = strlen(norm) < cap;
        if (ok) snprintf(out, cap, "%s", norm);
        free(res);
        free(tmp);
        return ok ? 0 : -1;
    }
    snprintf(tmp, FILES_PATH_MAX, "%s", norm);
    for (;;) {
        char *slash = strrchr(tmp, '/');
        if (!slash || slash == tmp) {
            int ok = strlen(norm) < cap;
            if (ok) snprintf(out, cap, "%s", norm);
            free(res);
            free(tmp);
            return ok ? 0 : -1;
        }
        *slash = '\0';
        if (realpath(tmp, res) != NULL) break;
    }
    const char *rest = norm + strlen(tmp);
    int n = strcmp(res, "/") == 0 ? snprintf(out, cap, "%s", rest) : snprintf(out, cap, "%s%s", res, rest);
    free(res);
    free(tmp);
    return (n > 0 && (size_t)n < cap) ? 0 : -1;
}

static int matches_system_dir(const char *p) {
    static const char *const sys_dirs[] = {
        "/system", "/system_ex", "/system_data", "/preinst", "/preinst2",
        "/dev", "/proc", "/update", "/mnt/sandbox", "/mnt/disc", "/mnt/pfs",
    };
    for (size_t i = 0; i < sizeof sys_dirs / sizeof sys_dirs[0]; i++) {
        if (path_under_ci(p, sys_dirs[i])) return 1;
    }
    return 0;
}

int files_is_system_path(const char *norm) {
    if (!norm || norm[0] != '/') return 1;
    if (matches_system_dir(norm)) return 1;
    char *canon = malloc(FILES_PATH_MAX);
    if (!canon) return 1; /* hết bộ nhớ: từ chối an toàn */
    int bad = resolve_canonical(norm, canon, FILES_PATH_MAX) != 0 || matches_system_dir(canon);
    free(canon);
    return bad;
}

static int matches_helper_dir(const char *p, int include_ancestors) {
    static const char *const dirs[] = {
        PSVH_DATA,
        "/user" PSVH_DATA,
        "/original_user" PSVH_DATA,
    };
    for (size_t i = 0; i < sizeof dirs / sizeof dirs[0]; i++) {
        if (path_under_ci(p, dirs[i])) return 1;
        if (include_ancestors && path_under_ci(dirs[i], p)) return 1;
    }
    return 0;
}

int files_is_helper_protected(const char *norm) {
    if (!norm || norm[0] != '/') return 1;
    if (matches_helper_dir(norm, 1)) return 1;
    char *canon = malloc(FILES_PATH_MAX);
    if (!canon) return 1;
    int bad = resolve_canonical(norm, canon, FILES_PATH_MAX) != 0 || matches_helper_dir(canon, 1);
    free(canon);
    return bad;
}

int files_can_write(const char *norm) {
    if (!norm || norm[0] != '/' || strcmp(norm, "/") == 0) return 0;
    if (strcasecmp(norm, "/mnt") == 0) return 0;
    if (files_is_system_path(norm)) return 0;
    if (matches_helper_dir(norm, 0)) return 0;
    char *canon = malloc(FILES_PATH_MAX);
    if (!canon) return 0;
    int ok = resolve_canonical(norm, canon, FILES_PATH_MAX) == 0 && !matches_helper_dir(canon, 0);
    free(canon);
    return ok;
}

int files_can_destroy(const char *norm, int allow_missing) {
    if (!norm || norm[0] != '/') return 0;
    if (files_is_root(norm)) return 0;
    if (files_is_system_path(norm)) return 0;
    if (files_is_helper_protected(norm)) return 0;
    /* Kiểm tra điểm gắn: không bao giờ xoá hay di chuyển điểm gắn ổ đĩa. */
    struct stat st, pst;
    if (lstat(norm, &st) != 0) {
        if (allow_missing && errno == ENOENT) return 1;
        return 0;
    }
    char *parent = malloc(FILES_PATH_MAX);
    if (!parent) return 0;
    files_parent_dir(norm, parent, FILES_PATH_MAX);
    int same_dev = (stat(parent, &pst) == 0 && st.st_dev == pst.st_dev);
    free(parent);
    return same_dev;
}

/* ── Tiện ích đường dẫn và exFAT ────────────────────────────────────────── */

void files_parent_dir(const char *path, char *out, size_t cap) {
    if (!out || cap == 0) return;
    if (!path || !path[0]) {
        snprintf(out, cap, "/");
        return;
    }
    size_t len = strlen(path);
    while (len > 1 && path[len - 1] == '/') len--;
    const char *slash = NULL;
    for (size_t i = len; i > 0; i--) {
        if (path[i - 1] == '/') {
            slash = path + i - 1;
            break;
        }
    }
    if (!slash || slash == path) {
        snprintf(out, cap, "/");
        return;
    }
    size_t n = (size_t)(slash - path);
    if (n >= cap) n = cap - 1;
    memcpy(out, path, n);
    out[n] = '\0';
}

const char *files_base_name(const char *path) {
    if (!path || !path[0]) return "";
    const char *slash = strrchr(path, '/');
    return slash ? slash + 1 : path;
}

int files_join(const char *dir, const char *name, char *out, size_t cap) {
    if (!dir || !name || !out || cap == 0) return -1;
    int n = strcmp(dir, "/") == 0 ? snprintf(out, cap, "/%s", name) : snprintf(out, cap, "%s/%s", dir, name);
    return (n > 0 && (size_t)n < cap) ? 0 : -1;
}

int files_unique_path(const char *dir, const char *name, int is_dir, char *out, size_t cap) {
    struct stat st;
    if (files_join(dir, name, out, cap) != 0) return -1;
    if (lstat(out, &st) != 0 && errno == ENOENT) return 0;

    const char *dot = (!is_dir && name[0]) ? strrchr(name, '.') : NULL;
    if (dot == name) dot = NULL; /* tệp ẩn dạng ".bashrc" không tách phần mở rộng */
    size_t stem_len = dot ? (size_t)(dot - name) : strlen(name);
    const char *ext = dot ? dot : "";

    for (int i = 2; i < 10000; i++) {
        char cand[512];
        int cn = snprintf(cand, sizeof cand, "%.*s (%d)%s", (int)stem_len, name, i, ext);
        if (cn <= 0 || (size_t)cn >= sizeof cand) return -1;
        if (files_join(dir, cand, out, cap) != 0) return -1;
        if (lstat(out, &st) != 0 && errno == ENOENT) return 0;
    }
    return -1;
}

int files_is_exfat(const char *path) {
    if (!path || path[0] != '/') return 0;
    char *probe = malloc(FILES_PATH_MAX);
    if (!probe) return 0;
    snprintf(probe, FILES_PATH_MAX, "%s", path);
    struct statfs sf;
    int ok = 0;
    for (;;) {
        if (statfs(probe, &sf) == 0) {
            ok = 1;
            break;
        }
        char *slash = strrchr(probe, '/');
        if (!slash || slash == probe) {
            if (probe[1] == '\0') break;
            probe[1] = '\0';
        } else {
            *slash = '\0';
        }
    }
    free(probe);
    if (!ok) return 0;
    return strncasecmp(sf.f_fstypename, "exfat", 5) == 0 ||
           strncasecmp(sf.f_fstypename, "msdos", 5) == 0 ||
           strncasecmp(sf.f_fstypename, "fat", 3) == 0;
}

int files_exfat_ignorable(const char *path, int err) {
    if (err == EOPNOTSUPP || err == ENOTSUP || err == ENOSYS) return 1;
    if ((err == EPERM || err == EINVAL) && files_is_exfat(path)) return 1;
    return 0;
}

/* Đổi tên an toàn (tham khảo cross_device.h): từ chối cứng nếu không chứng minh được mọi đầu nằm trên cùng một ổ. */
int files_safe_rename(const char *from, const char *to) {
    if (!from || !to || strlen(from) >= FILES_PATH_MAX || strlen(to) >= FILES_PATH_MAX) {
        errno = EINVAL;
        return -1;
    }
    struct stat st_from, st_from_dir, st_to_dir, st_to;
    if (lstat(from, &st_from) != 0) return -1;

    char *dir = malloc(FILES_PATH_MAX);
    if (!dir) {
        errno = ENOMEM;
        return -1;
    }
    files_parent_dir(from, dir, FILES_PATH_MAX);
    if (stat(dir, &st_from_dir) != 0) {
        int e = errno;
        free(dir);
        errno = e;
        return -1;
    }
    if (st_from.st_dev != st_from_dir.st_dev) {
        free(dir);
        errno = EXDEV;
        return -1;
    }

    files_parent_dir(to, dir, FILES_PATH_MAX);
    if (stat(dir, &st_to_dir) != 0) {
        int e = errno;
        free(dir);
        errno = e;
        return -1;
    }
    free(dir);

    if (st_from.st_dev != st_to_dir.st_dev) {
        errno = EXDEV;
        return -1;
    }
    if (lstat(to, &st_to) == 0 && st_to.st_dev != st_to_dir.st_dev) {
        errno = EXDEV;
        return -1;
    }
    return safe_rename(from, to);
}

int files_is_same_or_inside(const char *src, const char *dest) {
    if (!src || !dest) return 1;
    size_t sl = strlen(src);
    if (strcmp(src, dest) == 0) return 1;
    if (strncmp(dest, src, sl) == 0 && (dest[sl] == '/' || (sl == 1 && src[0] == '/'))) return 1;

    /* Kiểm tra thêm theo (st_dev, st_ino) đi ngược từ dest lên gốc để bắt cả liên kết tượng trưng và exFAT không phân biệt hoa thường. */
    struct stat sst;
    if (lstat(src, &sst) != 0) return 0;
    char *cur = malloc(FILES_PATH_MAX);
    if (!cur) return 1;
    snprintf(cur, FILES_PATH_MAX, "%s", dest);
    for (int depth = 0; depth < FILES_MAX_DEPTH; depth++) {
        struct stat dst;
        if (stat(cur, &dst) == 0 && dst.st_dev == sst.st_dev && dst.st_ino == sst.st_ino) {
            free(cur);
            return 1;
        }
        if (strcmp(cur, "/") == 0) break;
        char *slash = strrchr(cur, '/');
        if (!slash) break;
        if (slash == cur) cur[1] = '\0';
        else *slash = '\0';
    }
    free(cur);
    return 0;
}

int files_fsync_fd(int fd) {
    if (fsync(fd) == 0) return 0;
    if (errno == EINVAL || errno == ENOTSUP || errno == EOPNOTSUPP) return 0;
    return -1;
}

void files_fsync_parent(const char *path) {
    char *parent = malloc(FILES_PATH_MAX);
    if (!parent) return;
    files_parent_dir(path, parent, FILES_PATH_MAX);
    int dfd = open(parent, O_RDONLY);
    if (dfd >= 0) {
        (void)files_fsync_fd(dfd);
        close(dfd);
    }
    free(parent);
}

const char *files_errno_code(int err) {
    switch (err) {
    case ENOENT:
    case ENOTDIR: return "missing";
    case EEXIST: return "exists";
    case EACCES:
    case EPERM:
    case EROFS: return "permission";
    case ENOSPC:
    case EDQUOT: return "no_space";
    case EXDEV: return "cross_device";
    case EISDIR: return "is_dir";
    case ENOTEMPTY: return "not_empty";
    case ELOOP: return "link_loop";
    case ENAMETOOLONG: return "bad_path";
    default: return "io";
    }
}

int files_parse_conflict(const char *s, conflict_t *out) {
    if (!s || !out) return -1;
    if (strcmp(s, "skip") == 0) { *out = CONFLICT_SKIP; return 0; }
    if (strcmp(s, "replace") == 0) { *out = CONFLICT_REPLACE; return 0; }
    if (strcmp(s, "keep") == 0) { *out = CONFLICT_KEEP; return 0; }
    return -1;
}

static uint64_t fnv1a_64(const char *s) {
    uint64_t h = 14695981039346656037ULL;
    while (*s) {
        h ^= (unsigned char)*s++;
        h *= 1099511628211ULL;
    }
    return h;
}

int files_part_path(const char *target, uint64_t size, int64_t mtime, char *out, size_t cap) {
    char *dir = malloc(FILES_PATH_MAX);
    if (!dir) return -1;
    files_parent_dir(target, dir, FILES_PATH_MAX);
    const char *base = files_base_name(target);
    char part_name[300];
    int n = snprintf(part_name, sizeof part_name, ".%s.psvh-part.%llu.%lld",
                     base, (unsigned long long)size, (long long)mtime);
    if (n <= 0 || n >= 250) {
        /* Tên tệp quá dài: rút gọn bằng mã băm FNV-1a vẫn giữ nguyên size và mtime của nguồn. */
        n = snprintf(part_name, sizeof part_name, ".psvh-%016llx.part.%llu.%lld",
                     (unsigned long long)fnv1a_64(base), (unsigned long long)size, (long long)mtime);
    }
    int rc = (n > 0 && n < 255) ? files_join(dir, part_name, out, cap) : -1;
    free(dir);
    return rc;
}

/* ── Luồng và socket tốc độ cao ─────────────────────────────────────────── */

int files_start_joinable(pthread_t *t, void *(*fn)(void *), void *arg) {
    pthread_attr_t attr;
    pthread_attr_init(&attr);
    pthread_attr_setstacksize(&attr, 512 * 1024);
    int rc = pthread_create(t, &attr, fn, arg);
    pthread_attr_destroy(&attr);
    if (rc != 0) errno = rc;
    return rc == 0 ? 0 : -1;
}

void files_tune_socket(int fd, int opt) {
    static const int sizes[] = { FILES_SOCK_BUF, 2 * 1024 * 1024, 1024 * 1024, 512 * 1024, 384 * 1024, 256 * 1024, 128 * 1024 };
    static int told[2];
    int before = 0, after = 0, ok = 0;
    socklen_t n = sizeof before;
    (void)getsockopt(fd, SOL_SOCKET, opt, &before, &n);
    for (size_t i = 0; i < sizeof sizes / sizeof sizes[0] && !ok && sizes[i] > before; i++) {
        int sz = sizes[i];
        ok = setsockopt(fd, SOL_SOCKET, opt, &sz, sizeof sz) == 0;
    }
    n = sizeof after;
    (void)getsockopt(fd, SOL_SOCKET, opt, &after, &n);
    if (!__atomic_exchange_n(&told[opt == SO_SNDBUF], 1, __ATOMIC_ACQ_REL)) {
        plog("helper: %s buffer %d -> %d bytes", opt == SO_SNDBUF ? "send" : "receive", before, after);
    }
}

int files_send_all(int fd, const void *data, size_t len) {
    const uint8_t *p = (const uint8_t *)data;
    while (len > 0) {
        ssize_t w = send(fd, p, len, MSG_NOSIGNAL);
        if (w < 0 && errno == EINTR) continue;
        if (w <= 0) return -1;
        p += w;
        len -= (size_t)w;
    }
    return 0;
}

void sr_init(sock_reader_t *sr, int fd, uint8_t *buf, size_t cap, const uint8_t *extra, size_t extra_len, unsigned idle_ms) {
    sr->fd = fd;
    sr->buf = buf;
    sr->cap = cap;
    sr->pos = 0;
    sr->len = 0;
    sr->idle_ms = idle_ms;
    if (extra && extra_len > 0) {
        size_t take = extra_len < cap ? extra_len : cap;
        memcpy(buf, extra, take);
        sr->len = take;
    }
}

static ssize_t sr_fill(sock_reader_t *sr) {
    sr->pos = 0;
    sr->len = 0;
    uint64_t deadline = mono_ms() + sr->idle_ms;
    for (;;) {
        uint64_t now = mono_ms();
        if (now >= deadline) return -1;
        int wait_ms = (int)(deadline - now);
        if (wait_ms > 500) wait_ms = 500;
        struct pollfd p = { sr->fd, POLLIN, 0 };
        int pr = poll(&p, 1, wait_ms);
        if (pr < 0 && errno == EINTR) continue;
        if (pr < 0) return -1;
        if (pr == 0) continue;
        ssize_t n = recv(sr->fd, sr->buf, sr->cap, 0);
        if (n < 0 && (errno == EINTR || errno == EAGAIN || errno == EWOULDBLOCK)) continue;
        if (n <= 0) return n;
        sr->len = (size_t)n;
        return n;
    }
}

ssize_t sr_read_line(sock_reader_t *sr, char *out, size_t cap) {
    size_t got = 0;
    if (cap == 0) return -1;
    for (;;) {
        if (sr->pos == sr->len) {
            ssize_t r = sr_fill(sr);
            if (r <= 0) return -1;
        }
        uint8_t *nl = memchr(sr->buf + sr->pos, '\n', sr->len - sr->pos);
        if (nl) {
            size_t chunk = (size_t)(nl - (sr->buf + sr->pos));
            if (got + chunk >= cap) return -1;
            memcpy(out + got, sr->buf + sr->pos, chunk);
            got += chunk;
            sr->pos += chunk + 1;
            if (got > 0 && out[got - 1] == '\r') got--;
            out[got] = '\0';
            return (ssize_t)got;
        }
        size_t chunk = sr->len - sr->pos;
        if (got + chunk >= cap) return -1;
        memcpy(out + got, sr->buf + sr->pos, chunk);
        got += chunk;
        sr->pos = sr->len;
    }
}

ssize_t sr_read_chunk(sock_reader_t *sr, void *out, size_t want) {
    if (want == 0) return 0;
    if (sr->pos < sr->len) {
        size_t avail = sr->len - sr->pos;
        size_t take = avail < want ? avail : want;
        memcpy(out, sr->buf + sr->pos, take);
        sr->pos += take;
        return (ssize_t)take;
    }
    /* Đọc thẳng vào đích nếu yêu cầu lớn hơn bộ đệm đọc trước. */
    uint64_t deadline = mono_ms() + sr->idle_ms;
    for (;;) {
        uint64_t now = mono_ms();
        if (now >= deadline) return -1;
        int wait_ms = (int)(deadline - now);
        if (wait_ms > 500) wait_ms = 500;
        struct pollfd p = { sr->fd, POLLIN, 0 };
        int pr = poll(&p, 1, wait_ms);
        if (pr < 0 && errno == EINTR) continue;
        if (pr < 0) return -1;
        if (pr == 0) continue;
        ssize_t n = recv(sr->fd, out, want, 0);
        if (n < 0 && (errno == EINTR || errno == EAGAIN || errno == EWOULDBLOCK)) continue;
        return n;
    }
}

int sr_read_exact(sock_reader_t *sr, void *out, size_t len) {
    uint8_t *p = (uint8_t *)out;
    while (len > 0) {
        ssize_t n = sr_read_chunk(sr, p, len);
        if (n <= 0) return -1;
        p += n;
        len -= (size_t)n;
    }
    return 0;
}

int sr_drain(sock_reader_t *sr, uint64_t len) {
    uint8_t *sink = malloc(65536);
    if (!sink) return -1;
    while (len > 0) {
        size_t want = len > 65536 ? 65536 : (size_t)len;
        ssize_t n = sr_read_chunk(sr, sink, want);
        if (n <= 0) {
            free(sink);
            return -1;
        }
        len -= (uint64_t)n;
    }
    free(sink);
    return 0;
}

/* ── Bộ đệm phát luồng ──────────────────────────────────────────────────── */

int sout_init(stream_out_t *so, int fd, size_t cap) {
    memset(so, 0, sizeof *so);
    so->fd = fd;
    so->buf = malloc(cap);
    if (!so->buf) return -1;
    so->cap = cap;
    return 0;
}

void sout_free(stream_out_t *so) {
    free(so->buf);
    memset(so, 0, sizeof *so);
}

int sout_flush(stream_out_t *so) {
    if (so->err) return -1;
    if (so->len > 0) {
        if (files_send_all(so->fd, so->buf, so->len) != 0) {
            so->err = 1;
            return -1;
        }
        so->len = 0;
    }
    return 0;
}

static void sout_bytes(stream_out_t *so, const char *data, size_t n) {
    if (so->err || n == 0) return;
    if (n > so->cap) {
        if (sout_flush(so) != 0) return;
        if (files_send_all(so->fd, data, n) != 0) so->err = 1;
        return;
    }
    if (so->len + n > so->cap && sout_flush(so) != 0) return;
    memcpy(so->buf + so->len, data, n);
    so->len += n;
}

void sout_raw(stream_out_t *so, const char *fmt, ...) {
    if (so->err) return;
    char tmp[1024];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(tmp, sizeof tmp, fmt, ap);
    va_end(ap);
    if (n <= 0) return;
    if ((size_t)n < sizeof tmp) {
        sout_bytes(so, tmp, (size_t)n);
        return;
    }
    char *big = malloc((size_t)n + 1);
    if (!big) {
        so->err = 1;
        return;
    }
    va_start(ap, fmt);
    vsnprintf(big, (size_t)n + 1, fmt, ap);
    va_end(ap);
    sout_bytes(so, big, (size_t)n);
    free(big);
}

void sout_str(stream_out_t *so, const char *key, const char *val) {
    static const char hex[] = "0123456789ABCDEF";
    sout_raw(so, "\t%s=", key);
    if (!val || so->err) return;
    char chunk[512];
    size_t k = 0;
    for (const unsigned char *p = (const unsigned char *)val; *p; p++) {
        if (k + 4 >= sizeof chunk) {
            sout_bytes(so, chunk, k);
            k = 0;
        }
        if (*p < 0x20 || *p == '%' || *p == 0x7f) {
            chunk[k++] = '%';
            chunk[k++] = hex[*p >> 4];
            chunk[k++] = hex[*p & 15];
        } else {
            chunk[k++] = (char)*p;
        }
    }
    if (k > 0) sout_bytes(so, chunk, k);
}

void sout_int(stream_out_t *so, const char *key, long long val) {
    sout_raw(so, "\t%s=%lld", key, val);
}

static const char *entry_type_str(mode_t m) {
    if (S_ISDIR(m)) return "dir";
    if (S_ISREG(m)) return "file";
    if (S_ISLNK(m)) return "link";
    return "other";
}

void sout_entry_fields(stream_out_t *so, const char *full_path, const char *name, const struct stat *st, int include_path) {
    if (include_path) sout_str(so, "path", full_path);
    sout_str(so, "name", name);
    sout_str(so, "type", entry_type_str(st->st_mode));
    sout_int(so, "size", S_ISREG(st->st_mode) ? (long long)st->st_size : 0);
    sout_int(so, "mtime", st->st_mtime > 0 ? (long long)st->st_mtime : 0);
    sout_int(so, "mode", (long long)(st->st_mode & 07777));
    if (S_ISLNK(st->st_mode)) {
        char target[FILES_PATH_MAX];
        ssize_t rl = readlink(full_path, target, sizeof target - 1);
        if (rl >= 0) target[rl] = '\0';
        else target[0] = '\0';
        struct stat tst;
        int is_dir = (stat(full_path, &tst) == 0 && S_ISDIR(tst.st_mode)) ? 1 : 0;
        sout_str(so, "target", target);
        sout_int(so, "link_dir", is_dir);
    }
}

void files_reply_entry_fields(reply_t *r, const char *full_path, const char *name, const struct stat *st, int include_path) {
    if (include_path) reply_str(r, "path", full_path);
    reply_str(r, "name", name);
    reply_str(r, "type", entry_type_str(st->st_mode));
    reply_int(r, "size", S_ISREG(st->st_mode) ? (long long)st->st_size : 0);
    reply_int(r, "mtime", st->st_mtime > 0 ? (long long)st->st_mtime : 0);
    reply_int(r, "mode", (long long)(st->st_mode & 07777));
    if (S_ISLNK(st->st_mode)) {
        char target[FILES_PATH_MAX];
        ssize_t rl = readlink(full_path, target, sizeof target - 1);
        if (rl >= 0) target[rl] = '\0';
        else target[0] = '\0';
        struct stat tst;
        int is_dir = (stat(full_path, &tst) == 0 && S_ISDIR(tst.st_mode)) ? 1 : 0;
        reply_str(r, "target", target);
        reply_int(r, "link_dir", is_dir);
    }
}

/* ── Các lệnh trực tiếp ─────────────────────────────────────────────────── */

/* lstat hoặc fstatat khi đường dẫn dài >= 1024 byte (tham khảo mgmt_fs.c). */
static int entry_lstat(DIR *dir, const char *name, const char *full, struct stat *st) {
#ifdef PSVH_HOST
    (void)dir;
    (void)name;
    return lstat(full, st);
#else
    typedef int (*fstatat_fn)(int, const char *, struct stat *, int);
    static fstatat_fn at;
    static int looked;
    if (strlen(full) < FILES_PATH_MAX) return lstat(full, st);
    if (!looked) {
        at = (fstatat_fn)dlsym(RTLD_DEFAULT, "fstatat");
        looked = 1;
    }
    return at ? at(dirfd(dir), name, st, AT_SYMLINK_NOFOLLOW) : -1;
#endif
}

static void send_err_line(int fd, const char *code, const char *fmt, ...) {
    reply_t r;
    reply_init(&r);
    char msg[512];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(msg, sizeof msg, fmt, ap);
    va_end(ap);
    reply_fail(&r, code, "%s", msg);
    reply_raw(&r, "\n");
    if (r.buf && !r.oom) (void)files_send_all(fd, r.buf, r.len);
    reply_free(&r);
}

/* LIST <thư mục>: truyền thẳng từng mục bằng bộ đệm 64 KiB để xử lý thư mục 20.000+ mục mà không tốn nhiều RAM. */
static void stream_list(int fd, int argc, char **argv) {
    char *path = malloc(FILES_PATH_MAX);
    char *full = malloc(FILES_PATH_MAX + 264);
    if (!path || !full) {
        free(path);
        free(full);
        send_err_line(fd, "memory", "out of memory");
        return;
    }
    if (argc < 2 || files_normalize_path(argv[1], path, FILES_PATH_MAX) != 0) {
        free(path);
        free(full);
        send_err_line(fd, "bad_path", "LIST <folder>");
        return;
    }
    DIR *d = opendir(path);
    if (!d) {
        int e = errno;
        free(path);
        free(full);
        send_err_line(fd, files_errno_code(e), "%s", strerror(e));
        return;
    }
    stream_out_t so;
    if (sout_init(&so, fd, 64 * 1024) != 0) {
        closedir(d);
        free(path);
        free(full);
        send_err_line(fd, "memory", "out of memory");
        return;
    }
    sout_raw(&so, "OK");
    struct dirent *ent;
    while ((ent = readdir(d)) != NULL && !so.err) {
        const char *name = ent->d_name;
        if (name[0] == '.' && (name[1] == '\0' || (name[1] == '.' && name[2] == '\0'))) continue;
        if (files_join(path, name, full, FILES_PATH_MAX + 264) != 0) continue;
        struct stat st;
        if (entry_lstat(d, name, full, &st) != 0) continue;
        sout_raw(&so, "\nENTRY");
        sout_entry_fields(&so, full, name, &st, 0);
    }
    closedir(d);
    sout_raw(&so, "\n");
    (void)sout_flush(&so);
    sout_free(&so);
    free(path);
    free(full);
}

/* EXISTING <thư mục> <số lượng>: đọc <count> dòng tên tệp trên cùng kết nối, trả danh sách tên đã tồn tại. */
static void stream_existing(int fd, int argc, char **argv, const uint8_t *extra, size_t extra_len) {
    char *dir = malloc(FILES_PATH_MAX);
    char *full = malloc(FILES_PATH_MAX);
    uint8_t *rbuf = malloc(65536);
    char *line = malloc(1024);
    if (!dir || !full || !rbuf || !line) {
        free(dir); free(full); free(rbuf); free(line);
        send_err_line(fd, "memory", "out of memory");
        return;
    }
    if (argc < 3 || files_normalize_path(argv[1], dir, FILES_PATH_MAX) != 0) {
        free(dir); free(full); free(rbuf); free(line);
        send_err_line(fd, "bad_path", "EXISTING <folder> <count>");
        return;
    }
    long count = strtol(argv[2], NULL, 10);
    if (count < 0 || count > 100000) {
        free(dir); free(full); free(rbuf); free(line);
        send_err_line(fd, "bad_request", "invalid count");
        return;
    }
    sock_reader_t sr;
    sr_init(&sr, fd, rbuf, 65536, extra, extra_len, 15000);
    stream_out_t so;
    if (sout_init(&so, fd, 64 * 1024) != 0) {
        free(dir); free(full); free(rbuf); free(line);
        send_err_line(fd, "memory", "out of memory");
        return;
    }
    sout_raw(&so, "OK");
    for (long i = 0; i < count && !so.err; i++) {
        if (sr_read_line(&sr, line, 1024) < 0) {
            so.err = 1;
            break;
        }
        percent_decode(line);
        if (!line[0] || strchr(line, '/') || strcmp(line, ".") == 0 || strcmp(line, "..") == 0) continue;
        if (files_join(dir, line, full, FILES_PATH_MAX) != 0) continue;
        struct stat st;
        if (lstat(full, &st) == 0) {
            sout_raw(&so, "\nNAME");
            sout_str(&so, "name", line);
        }
    }
    sout_raw(&so, "\n");
    (void)sout_flush(&so);
    sout_free(&so);
    free(dir);
    free(full);
    free(rbuf);
    free(line);
}

/* STAT <đường dẫn> */
static int cmd_stat(int argc, char **argv, reply_t *r) {
    char *path = malloc(FILES_PATH_MAX);
    if (!path) return reply_fail(r, "memory", "out of memory");
    if (argc < 2 || files_normalize_path(argv[1], path, FILES_PATH_MAX) != 0) {
        free(path);
        return reply_fail(r, "bad_path", "STAT <path>");
    }
    struct stat st;
    if (lstat(path, &st) != 0) {
        int e = errno;
        free(path);
        return reply_fail(r, files_errno_code(e), "%s", strerror(e));
    }
    reply_raw(r, "OK");
    files_reply_entry_fields(r, path, strcmp(path, "/") == 0 ? "/" : files_base_name(path), &st, 1);
    reply_int(r, "dev", (long long)st.st_dev);
    free(path);
    return 0;
}

static int mkdir_parents(const char *path) {
    char *tmp = malloc(FILES_PATH_MAX);
    if (!tmp) {
        errno = ENOMEM;
        return -1;
    }
    snprintf(tmp, FILES_PATH_MAX, "%s", path);
    for (char *p = tmp + 1; *p; p++) {
        if (*p != '/') continue;
        *p = '\0';
        if (mkdir(tmp, 0777) != 0 && errno != EEXIST) {
            int e = errno;
            free(tmp);
            errno = e;
            return -1;
        }
        *p = '/';
    }
    free(tmp);
    return 0;
}

/* MKDIR <đường dẫn> [parents] */
static int cmd_mkdir(int argc, char **argv, reply_t *r) {
    char *path = malloc(FILES_PATH_MAX);
    if (!path) return reply_fail(r, "memory", "out of memory");
    if (argc < 2 || files_normalize_path(argv[1], path, FILES_PATH_MAX) != 0) {
        free(path);
        return reply_fail(r, "bad_path", "MKDIR <path> [parents]");
    }
    if (!files_can_write(path) || files_is_root(path)) {
        free(path);
        return reply_fail(r, "protected", "cannot create folder at %s", argv[1]);
    }
    int parents = argc > 2 && strcmp(argv[2], "parents") == 0;
    if (parents && mkdir_parents(path) != 0) {
        int e = errno;
        free(path);
        return reply_fail(r, files_errno_code(e), "%s", strerror(e));
    }
    if (mkdir(path, 0777) != 0) {
        int e = errno;
        if (e == EEXIST && parents) {
            struct stat st;
            if (stat(path, &st) == 0 && S_ISDIR(st.st_mode)) {
                free(path);
                reply_raw(r, "OK");
                return 0;
            }
        }
        free(path);
        return reply_fail(r, files_errno_code(e), "%s", strerror(e));
    }
    if (chmod(path, 0777) != 0 && !files_exfat_ignorable(path, errno)) {
        /* Không bắt buộc lỗi khi umask đã đặt quyền đọc ghi. */
    }
    free(path);
    reply_raw(r, "OK");
    return 0;
}

/* RENAME <nguồn> <đích>: cùng ổ đĩa, không bao giờ ghi đè (trừ đổi hoa thường đúng cùng tệp trên exFAT). */
static int cmd_rename(int argc, char **argv, reply_t *r) {
    char *from = malloc(FILES_PATH_MAX);
    char *to = malloc(FILES_PATH_MAX);
    if (!from || !to) {
        free(from); free(to);
        return reply_fail(r, "memory", "out of memory");
    }
    if (argc < 3 || files_normalize_path(argv[1], from, FILES_PATH_MAX) != 0 ||
        files_normalize_path(argv[2], to, FILES_PATH_MAX) != 0) {
        free(from); free(to);
        return reply_fail(r, "bad_path", "RENAME <from> <to>");
    }
    if (!files_can_destroy(from, 0) || !files_can_write(to) || files_is_root(to) || files_is_helper_protected(to)) {
        free(from); free(to);
        return reply_fail(r, "protected", "cannot rename %s", argv[1]);
    }
    if (strcmp(from, to) == 0) {
        free(from); free(to);
        return reply_fail(r, "same_path", "source and destination are identical");
    }
    if (files_is_same_or_inside(from, to)) {
        /* Cho phép đổi hoa thường đúng cùng tệp (foo -> Foo trên exFAT/APFS). */
        struct stat s1, s2;
        if (!(lstat(from, &s1) == 0 && lstat(to, &s2) == 0 && s1.st_dev == s2.st_dev && s1.st_ino == s2.st_ino && strcasecmp(from, to) == 0)) {
            free(from); free(to);
            return reply_fail(r, "into_self", "cannot move folder into itself");
        }
    }
    struct stat st_from, st_to;
    if (lstat(from, &st_from) != 0) {
        int e = errno;
        free(from); free(to);
        return reply_fail(r, files_errno_code(e), "%s", strerror(e));
    }
    if (lstat(to, &st_to) == 0) {
        int same_inode_case_change = (st_from.st_dev == st_to.st_dev && st_from.st_ino == st_to.st_ino &&
                                      strcmp(from, to) != 0 && strcasecmp(from, to) == 0);
        if (!same_inode_case_change) {
            free(from); free(to);
            return reply_fail(r, "exists", "%s already exists", argv[2]);
        }
    }
    if (files_safe_rename(from, to) != 0) {
        int e = errno;
        free(from); free(to);
        return reply_fail(r, files_errno_code(e), "%s", strerror(e));
    }
    free(from);
    free(to);
    reply_raw(r, "OK");
    return 0;
}

/* CHMOD <đường dẫn> <quyền bát phân> */
static int cmd_chmod(int argc, char **argv, reply_t *r) {
    char *path = malloc(FILES_PATH_MAX);
    if (!path) return reply_fail(r, "memory", "out of memory");
    if (argc < 3 || files_normalize_path(argv[1], path, FILES_PATH_MAX) != 0) {
        free(path);
        return reply_fail(r, "bad_path", "CHMOD <path> <octal_mode>");
    }
    if (!files_can_write(path) || files_is_root(path)) {
        free(path);
        return reply_fail(r, "protected", "cannot chmod %s", argv[1]);
    }
    char *end = NULL;
    unsigned long mode = strtoul(argv[2], &end, 8);
    if (!argv[2][0] || (end && *end != '\0') || mode > 07777ul) {
        free(path);
        return reply_fail(r, "bad_mode", "invalid mode %s", argv[2]);
    }
    struct stat st;
    if (lstat(path, &st) != 0) {
        int e = errno;
        free(path);
        return reply_fail(r, files_errno_code(e), "%s", strerror(e));
    }
    /* Không chạy chmod xuyên qua liên kết tượng trưng. */
    if (!S_ISLNK(st.st_mode)) {
        if (chmod(path, (mode_t)mode) != 0) {
            int e = errno;
            if (!files_exfat_ignorable(path, e)) {
                free(path);
                return reply_fail(r, files_errno_code(e), "%s", strerror(e));
            }
        }
    }
    free(path);
    reply_raw(r, "OK");
    return 0;
}

/* FS_STAT <đường dẫn>: dung lượng trống, ổ đĩa, định dạng tệp của đường dẫn (hoặc thư mục cha gần nhất). */
static int cmd_fs_stat(int argc, char **argv, reply_t *r) {
    char *path = malloc(FILES_PATH_MAX);
    if (!path) return reply_fail(r, "memory", "out of memory");
    if (argc < 2 || files_normalize_path(argv[1], path, FILES_PATH_MAX) != 0) {
        free(path);
        return reply_fail(r, "bad_path", "FS_STAT <path>");
    }
    struct statfs sf;
    struct stat st;
    for (;;) {
        if (statfs(path, &sf) == 0 && stat(path, &st) == 0) break;
        char *slash = strrchr(path, '/');
        if (!slash || slash == path) {
            if (path[1] == '\0') {
                int e = errno;
                free(path);
                return reply_fail(r, files_errno_code(e), "%s", strerror(e));
            }
            path[1] = '\0';
        } else {
            *slash = '\0';
        }
    }
    unsigned long long bsize = (unsigned long long)sf.f_bsize;
    unsigned long long total = (unsigned long long)sf.f_blocks * bsize;
    unsigned long long avail = (sf.f_bavail > 0) ? (unsigned long long)sf.f_bavail * bsize : 0;
    int exfat = strncasecmp(sf.f_fstypename, "exfat", 5) == 0 ||
                strncasecmp(sf.f_fstypename, "msdos", 5) == 0 ||
                strncasecmp(sf.f_fstypename, "fat", 3) == 0;
    reply_raw(r, "OK");
    reply_int(r, "total", (long long)total);
    reply_int(r, "free", (long long)avail);
    reply_int(r, "dev", (long long)st.st_dev);
    reply_str(r, "fs", sf.f_fstypename);
    reply_int(r, "exfat", exfat);
    free(path);
    return 0;
}

/* ── Phân phối lệnh ─────────────────────────────────────────────────────── */

void files_init(void) {
    files_jobs_init();
}

void files_shutdown(void) {
    files_jobs_shutdown();
}

static int split_args(char *line, char **argv, int max_args) {
    int argc = 0;
    for (char *p = line; p && argc < max_args;) {
        argv[argc++] = p;
        p = strchr(p, '\t');
        if (p) *p++ = '\0';
    }
    for (int i = 0; i < argc; i++) percent_decode(argv[i]);
    return argc;
}

int files_try_stream_command(int fd, char *line, const uint8_t *extra, size_t extra_len) {
    /* Kiểm tra tên lệnh trước khi cắt chuỗi gốc, tránh làm hỏng bộ phân tích lệnh thường. */
    size_t cmd_len = strcspn(line, "\t");
    int is_list = (cmd_len == 4 && memcmp(line, "LIST", 4) == 0);
    int is_existing = (cmd_len == 8 && memcmp(line, "EXISTING", 8) == 0);
    int is_job_paths = (cmd_len == 9 && memcmp(line, "JOB_PATHS", 9) == 0);
    int is_put = (cmd_len == 3 && memcmp(line, "PUT", 3) == 0);
    int is_put_batch = (cmd_len == 9 && memcmp(line, "PUT_BATCH", 9) == 0);
    int is_get = (cmd_len == 3 && memcmp(line, "GET", 3) == 0);
    int is_get_batch = (cmd_len == 9 && memcmp(line, "GET_BATCH", 9) == 0);
    if (!is_list && !is_existing && !is_job_paths && !is_put && !is_put_batch && !is_get && !is_get_batch) {
        return 0;
    }

    char *argv[10];
    int argc = split_args(line, argv, 10);
    if (argc == 0) return 0;
    if (is_list) {
        stream_list(fd, argc, argv);
        return 1;
    }
    if (is_existing) {
        stream_existing(fd, argc, argv, extra, extra_len);
        return 1;
    }
    if (is_job_paths) {
        return files_jobs_stream(fd, argv[0], argc, argv, extra, extra_len);
    }
    return files_xfer_stream(fd, argv[0], argc, argv, extra, extra_len);
}

int files_dispatch(int argc, char **argv, reply_t *r) {
    if (argc <= 0) return 0;
    const char *c = argv[0];
    if (!strcmp(c, "STAT")) { cmd_stat(argc, argv, r); return 1; }
    if (!strcmp(c, "MKDIR")) { cmd_mkdir(argc, argv, r); return 1; }
    if (!strcmp(c, "RENAME")) { cmd_rename(argc, argv, r); return 1; }
    if (!strcmp(c, "CHMOD")) { cmd_chmod(argc, argv, r); return 1; }
    if (!strcmp(c, "FS_STAT")) { cmd_fs_stat(argc, argv, r); return 1; }
    if (!strcmp(c, "PUT_CLEAN")) { cmd_put_clean(argc, argv, r); return 1; }
    return files_jobs_dispatch(argc, argv, r);
}
