/* Thư viện Sony giả lập cho bản chạy trên máy tính: đủ để test giao thức, stream gói, FTP và quản lý save mà không cần PS5.
 *
 * Điều khiển bằng biến môi trường: PSVH_ROOT (thư mục đóng vai ổ đĩa của máy), PSVH_FAIL (mã lỗi hex mà lệnh cài trả về), PSVH_FAIL_TIMES (số lần
 * trả lỗi trước khi nhận), PSVH_SLOW_MS (Sony trả lời lệnh cài chậm bao lâu), PSVH_RATE (giới hạn tốc độ tải, MB/s), PSVH_FAIL_REG (id | type | flags:
 * bước ghi tài khoản nào hỏng), PSVH_MUSIC (một ứng dụng khác chạy cùng game), PSVH_NO_APPS (không đọc được danh sách ứng dụng), PSVH_LAUNCH_MS (mở game mất bao lâu), PSVH_INSTALL_DELAY_MS (trình cài chậm lúc khởi tạo), PSVH_DIE_AT (rename: tắt helper ngay trước lần thay save thật). Có tệp
 * $PSVH_ROOT/accept-broken thì accept trả lỗi 163 như máy vừa thức dậy.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#define PSVH_HOST_RAW 1
#include "host.h"
#include "ps5/kernel.h"
#include "../src/psvh.h"

#include <arpa/inet.h>
#include <errno.h>
#include <netinet/in.h>
#include <pthread.h>
#include <stdarg.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <time.h>

#undef st_mtim
#undef accept
#undef mkdir
#undef rename
#undef stat
#undef lstat
#undef statfs
#undef statvfs
#undef chmod
#undef readlink
#undef symlink
#undef utimes
#undef realpath

static const char *root(void) {
    static const char *r;
    if (!r) r = getenv("PSVH_ROOT") ? getenv("PSVH_ROOT") : "/tmp/psvh-root";
    return r;
}

const char *host_path(const char *path) {
    static _Thread_local char ring[4][2048];
    static _Thread_local int at;
    if (!path || path[0] != '/' || strncmp(path, root(), strlen(root())) == 0) return path;
    char through[2048];
    path = host_through_mounts(path, through, sizeof through);
    char *out = ring[at = (at + 1) & 3];
    snprintf(out, sizeof ring[0], "%s%s", root(), path);
    return out;
}

int host_accept(int fd, struct sockaddr *from, socklen_t *n) {
    struct stat st;
    if (stat(host_path("/accept-broken"), &st) == 0) {
        errno = 163;
        return -1;
    }
    return accept(fd, from, n);
}

/* PSVH_DIE_STEP=<n>: mất điện ngay trước lần thứ n helper đổi một mục registry, hay đổi tên hoặc xoá một tệp của phần đăng nhập PSN giả. PSVH_FAIL_STEP=<n>: riêng lần thứ n bị từ chối. */
static int power_cut(const char *path) {
    static int left = -1;
    const char *die = getenv("PSVH_DIE_STEP"), *fail = getenv("PSVH_FAIL_STEP");
    if (left < 0) left = die ? atoi(die) : fail ? atoi(fail) : 0;
    if (!left || !(strstr(path, "/signin/") || strstr(path, "/priv/home/") || strstr(path, "/sim/reg/")) || --left != 0) return 0;
    if (die) _exit(9);
    errno = ENOSPC;
    return -1;
}

/* PSVH_FULL_STEP=<n>: từ tệp thứ n helper ghi vào thư mục signin trở đi, ổ /data đã đầy. Xoá tệp và ổ của người dùng thì vẫn được. */
static int disk_full(const char *path) {
    static int left = -1;
    if (left < 0) left = getenv("PSVH_FULL_STEP") ? atoi(getenv("PSVH_FULL_STEP")) : 0;
    if (!left || !strstr(path, "/signin/")) return 0;
    if (left > 1) return left--, 0;
    errno = ENOSPC;
    return 1;
}

int host_unlink(const char *path) {
    if (power_cut(path) != 0) return -1;
    return (unlink)(host_path(path)); /* ngoặc: hàm thật, không phải macro trong host.h */
}

int host_rename(const char *from, const char *to) {
    if (power_cut(from) != 0 || disk_full(from)) return -1;
    if (getenv("PSVH_DIE_AT") && strcmp(getenv("PSVH_DIE_AT"), "rename") == 0 && strstr(from, ".psvh-tmp")) _exit(9);
    return rename(host_path(from), host_path(to));
}

/* Chế độ giả lập ổ USB thứ hai (PSVH_USB_DEV=1), exFAT (PSVH_USB_EXFAT=1), FAT32 (PSVH_USB_FAT32=1) và giới hạn dung lượng trống (PSVH_USB_FREE / PSVH_DATA_FREE). */
static const char *strip_root(const char *path) {
    if (!path) return "";
    const char *r = root();
    size_t rl = strlen(r);
    if (rl > 0 && strncmp(path, r, rl) == 0 && (path[rl] == '/' || path[rl] == '\0')) return path[rl] ? path + rl : "/";
    return path;
}

static int is_usb0_path(const char *path) {
    const char *p = strip_root(path);
    return strcmp(p, "/mnt/usb0") == 0 || strncmp(p, "/mnt/usb0/", 10) == 0;
}

static int is_data_path(const char *path) {
    const char *p = strip_root(path);
    return strcmp(p, "/data") == 0 || strncmp(p, "/data/", 6) == 0;
}

int host_lstat(const char *path, struct stat *st) {
    int rc = lstat(host_path(path), st);
    if (rc == 0 && getenv("PSVH_USB_DEV") && is_usb0_path(path)) st->st_dev ^= 0x10000;
    return rc;
}

int host_stat(const char *path, struct stat *st) {
    char cur[2048];
    snprintf(cur, sizeof cur, "%s", path ? path : "");
    for (int hop = 0; hop < 16; hop++) {
        struct stat lst;
        const char *hp = host_path(cur);
        if (lstat(hp, &lst) != 0) return -1;
        if (!S_ISLNK(lst.st_mode)) {
            int rc = stat(hp, st);
            if (rc == 0 && getenv("PSVH_USB_DEV") && is_usb0_path(cur)) st->st_dev ^= 0x10000;
            return rc;
        }
        char target[2048];
        ssize_t rl = readlink(hp, target, sizeof target - 1);
        if (rl < 0) return -1;
        target[rl] = '\0';
        if (target[0] == '/' && strncmp(target, root(), strlen(root())) != 0) {
            snprintf(cur, sizeof cur, "%s", target);
        } else {
            int rc = stat(hp, st);
            if (rc == 0 && getenv("PSVH_USB_DEV") && is_usb0_path(cur)) st->st_dev ^= 0x10000;
            return rc;
        }
    }
    errno = ELOOP;
    return -1;
}

int host_statfs(const char *path, struct statfs *sf) {
    int rc = statfs(host_path(path), sf);
    if (rc != 0) return rc;
    host_name_mount(strip_root(path), sf);
    if (is_usb0_path(path)) {
        if (getenv("PSVH_USB_EXFAT")) snprintf(sf->f_fstypename, sizeof sf->f_fstypename, "exfatfs");
        if (getenv("PSVH_USB_FAT32")) snprintf(sf->f_fstypename, sizeof sf->f_fstypename, "msdosfs");
        if (getenv("PSVH_USB_FREE")) {
            unsigned long long bytes = strtoull(getenv("PSVH_USB_FREE"), NULL, 10);
            sf->f_bsize = 4096;
            sf->f_bavail = bytes / 4096;
            sf->f_bfree = sf->f_bavail;
        }
    } else if (is_data_path(path) && getenv("PSVH_DATA_FREE")) {
        unsigned long long bytes = strtoull(getenv("PSVH_DATA_FREE"), NULL, 10);
        sf->f_bsize = 4096;
        sf->f_bavail = bytes / 4096;
        sf->f_bfree = sf->f_bavail;
    }
    return 0;
}

int host_statvfs(const char *path, struct statvfs *sf) {
    struct statfs f;
    if (statvfs(host_path(path), sf) != 0 || host_statfs(path, &f) != 0) return -1;
    sf->f_frsize = f.f_bsize;
    sf->f_bavail = (fsblkcnt_t)f.f_bavail;
    return 0;
}

int host_chmod(const char *path, mode_t mode) {
    if (getenv("PSVH_USB_EXFAT") && is_usb0_path(path)) {
        errno = EOPNOTSUPP;
        return -1;
    }
    return chmod(host_path(path), mode);
}

ssize_t host_readlink(const char *path, char *buf, size_t cap) {
    return readlink(host_path(path), buf, cap);
}

int host_symlink(const char *target, const char *linkpath) {
    if (getenv("PSVH_USB_EXFAT") && is_usb0_path(linkpath)) {
        errno = EOPNOTSUPP;
        return -1;
    }
    return symlink(target, host_path(linkpath));
}

int host_utimes(const char *path, const struct timeval times[2]) {
    return utimes(host_path(path), times);
}

static char g_real_root[2048];
static pthread_once_t g_real_root_once = PTHREAD_ONCE_INIT;
static void init_real_root(void) {
    if (!realpath(root(), g_real_root)) snprintf(g_real_root, sizeof g_real_root, "%s", root());
}

char *host_realpath(const char *path, char *resolved) {
    pthread_once(&g_real_root_once, init_real_root);
    char cur[2048];
    snprintf(cur, sizeof cur, "%s", path ? path : "");
    /* Theo liên kết tuyệt đối dạng PS5 trước khi gọi realpath của hệ điều hành. */
    for (int hop = 0; hop < 16; hop++) {
        struct stat lst;
        const char *hp = host_path(cur);
        if (lstat(hp, &lst) != 0 || !S_ISLNK(lst.st_mode)) break;
        char target[2048];
        ssize_t rl = readlink(hp, target, sizeof target - 1);
        if (rl < 0) break;
        target[rl] = '\0';
        if (target[0] == '/' && strncmp(target, root(), strlen(root())) != 0) {
            snprintf(cur, sizeof cur, "%s", target);
        } else {
            break;
        }
    }
    char raw[4096];
    if (!realpath(host_path(cur), raw)) return NULL;
    const char *out = raw;
    size_t rl = strlen(g_real_root);
    if (rl > 0 && strncmp(raw, g_real_root, rl) == 0 && (raw[rl] == '/' || raw[rl] == '\0')) {
        out = raw[rl] ? raw + rl : "/";
    }
    if (!resolved) return strdup(out);
    snprintf(resolved, 1024, "%s", out);
    return resolved;
}

/* ── Quyền tiến trình ───────────────────────────────────────────────────── */

static uint64_t authid = 0x4800000000000006ULL;
uint32_t kernel_get_fw_version(void) { return getenv("PSVH_FW") ? (uint32_t)strtoul(getenv("PSVH_FW"), NULL, 16) : 0x10200000u; }
int32_t  kernel_set_ucred_authid(pid_t p, uint64_t a) { (void)p; authid = a; return 0; }
uint64_t kernel_get_ucred_authid(pid_t p) { (void)p; return authid; }
int32_t  kernel_set_ucred_caps(pid_t p, const uint8_t c[16]) { (void)p; (void)c; return 0; }
int32_t  kernel_set_ucred_attrs(pid_t p, const uint8_t a[32]) { (void)p; (void)a; return 0; }
intptr_t kernel_get_root_vnode(void) { return 1; }
int32_t  kernel_set_proc_rootdir(pid_t p, intptr_t v) { (void)p; (void)v; return 0; }
int32_t  kernel_set_proc_jaildir(pid_t p, intptr_t v) { (void)p; (void)v; return 0; }
int32_t  kernel_set_ucred_uid(pid_t p, uid_t u) { (void)p; (void)u; return 0; }
int32_t  kernel_set_ucred_ruid(pid_t p, uid_t u) { (void)p; (void)u; return 0; }
int32_t  kernel_set_ucred_svuid(pid_t p, uid_t u) { (void)p; (void)u; return 0; }
int32_t  kernel_set_ucred_rgid(pid_t p, gid_t g) { (void)p; (void)g; return 0; }
int32_t  kernel_set_ucred_svgid(pid_t p, gid_t g) { (void)p; (void)g; return 0; }

int sceKernelSendNotificationRequest(int a, void *req, size_t n, int b);
int sceKernelSendNotificationRequest(int a, void *req, size_t n, int b) {
    (void)a; (void)n; (void)b;
    fprintf(stderr, "[toast] %s\n", (const char *)req + 45);
    return 0;
}

/* ── Trình cài: tải gói bằng HTTP Range như máy thật rồi đặt vào /user/app ─ */

typedef struct {
    const char *uri, *ex_uri, *scenario, *content_id, *name, *icon;
    uint64_t after_icon, reserved[7];
} meta_t;

typedef struct {
    char     host[64];
    int      port;
    char     path[256];
    char     name[128];
    uint64_t total;
    uint64_t next;      /* byte kế tiếp chưa ai nhận */
    int      failed;
    int      fd;
    long     item;      /* dòng của lượt này trong danh sách tải xuống */
    uint64_t awake;     /* máy nghỉ tới lúc này, 0 khi chưa nghỉ */
    pthread_mutex_t lock;
} job_t;

static int http_open(const job_t *j) {
    struct sockaddr_in a;
    memset(&a, 0, sizeof a);
    a.sin_family = AF_INET;
    a.sin_port = htons((uint16_t)j->port);
    inet_pton(AF_INET, j->host, &a.sin_addr);
    int s = socket(AF_INET, SOCK_STREAM, 0);
    if (s >= 0 && connect(s, (struct sockaddr *)&a, sizeof a) != 0) {
        close(s);
        s = -1;
    }
    return s;
}

/* Một yêu cầu trên kết nối giữ nguyên. Trả về mã trạng thái; thân (nếu có) ghi vào fd ở vị trí from. */
static int http_get(int s, const job_t *j, const char *method, const char *path, uint64_t from, uint64_t to, int fd, uint64_t *total) {
    char head[2048];
    int n = snprintf(head, sizeof head, "%s %s?product=0287&serverIpAddr=127.0.0.1&r=00000000 HTTP/1.1\r\nHost: %s:%d\r\nUser-Agent: libhttp/10.20 (PlayStation 5)\r\n", method, path, j->host, j->port);
    if (to > from) n += snprintf(head + n, sizeof head - (size_t)n, "Range: bytes=%llu-%llu\r\n", (unsigned long long)from, (unsigned long long)to - 1);
    n += snprintf(head + n, sizeof head - (size_t)n, "\r\n");
    if (send(s, head, (size_t)n, 0) != n) return -1;
    size_t got = 0;
    char *end = NULL;
    while (!end && got + 1 < sizeof head) {
        ssize_t r = recv(s, head + got, 1, 0);
        if (r <= 0) return -1;
        got += (size_t)r;
        head[got] = 0;
        end = strstr(head, "\r\n\r\n");
    }
    int status = 0;
    sscanf(head, "HTTP/1.1 %d", &status);
    const char *cl = strcasestr(head, "Content-Length:");
    const char *cr = strcasestr(head, "Content-Range:");
    uint64_t length = cl ? strtoull(cl + 15, NULL, 10) : 0;
    if (total) *total = cr && strchr(cr, '/') ? strtoull(strchr(cr, '/') + 1, NULL, 10) : length;
    if (strcmp(method, "HEAD") == 0) return status;
    char *buf = malloc(1 << 20);
    double rate = getenv("PSVH_RATE") ? atof(getenv("PSVH_RATE")) * 1e6 : 0;
    uint64_t done = 0;
    while (buf && done < length) {
        size_t want = length - done > (1 << 20) ? (1 << 20) : (size_t)(length - done);
        ssize_t r = recv(s, buf, want, 0);
        if (r <= 0) {
            free(buf);
            return -1;
        }
        if (fd >= 0 && status < 300) pwrite(fd, buf, (size_t)r, (off_t)(from + done));
        done += (uint64_t)r;
        if (rate > 0) usleep((useconds_t)((double)r / rate * 1e6));
    }
    free(buf);
    return status;
}

#define PIECE (8u << 20)
#define DROPPED (-2)

/* PSVH_BREAK_AT / PSVH_DROP_AT = số byte: tới đó máy bỏ cuộc với một mã lỗi, hoặc người dùng xoá lượt tải trong mục Tải xuống. PSVH_REST_AT, PSVH_REST_MS: tới đó
 * máy ngừng xin dữ liệu một lúc (tạm dừng, chế độ nghỉ) rồi tải tiếp. */
static uint64_t stop_at(const char *name) { return getenv(name) ? strtoull(getenv(name), NULL, 10) : UINT64_MAX; }

static void *download_worker(void *arg) {
    job_t *j = arg;
    int s = http_open(j);
    for (;;) {
        pthread_mutex_lock(&j->lock);
        uint64_t from = j->next, to = from + PIECE < j->total ? from + PIECE : j->total;
        j->next = to;
        int stop = j->failed || from >= j->total;
        if (!stop && from >= stop_at("PSVH_BREAK_AT")) j->failed = -1, stop = 1;
        if (!stop && from >= stop_at("PSVH_DROP_AT")) j->failed = DROPPED, stop = 1;
        pthread_mutex_unlock(&j->lock);
        if (stop) break;
        if (from >= stop_at("PSVH_REST_AT")) {
            pthread_mutex_lock(&j->lock);
            if (!j->awake) j->awake = mono_ms() + strtoull(getenv("PSVH_REST_MS"), NULL, 10);
            uint64_t awake = j->awake;
            pthread_mutex_unlock(&j->lock);
            while (mono_ms() < awake) usleep(20000);
        }
        int status = s >= 0 ? http_get(s, j, "GET", j->path, from, to, j->fd, NULL) : -1;
        if (status < 0) {
            /* Đứt giữa chừng: máy thật nối lại và xin lại đúng đoạn đó. */
            if (s >= 0) close(s);
            s = http_open(j);
            status = s >= 0 ? http_get(s, j, "GET", j->path, from, to, j->fd, NULL) : -1;
        }
        if (status != 206) {
            pthread_mutex_lock(&j->lock);
            j->failed = status ? status : -1;
            pthread_mutex_unlock(&j->lock);
        }
    }
    if (s >= 0) close(s);
    return NULL;
}

static void make_dirs(const char *path) {
    char tmp[2048];
    snprintf(tmp, sizeof tmp, "%s", path);
    for (char *p = tmp + 1; *p; p++)
        if (*p == '/') {
            *p = 0;
            mkdir(tmp, 0777);
            *p = '/';
        }
}

static uint32_t host_be32(const unsigned char *p) { return (uint32_t)p[0] << 24 | (uint32_t)p[1] << 16 | (uint32_t)p[2] << 8 | p[3]; }

/* Bản update PS5 (param.json nêu phiên bản nó cài đè lên): máy thật nhập nó vào gói gốc, không để lại patch.pkg, chỉ đổi param.json của game (đo trên firmware
 * 10.20). 1 khi gói thuộc loại đó. */
static int merge_update(int fd, off_t cnt, const unsigned char *head, const char *title) {
    unsigned char e[32];
    char over[64], version[64] = "", to[2048];
    if (host_be32(head + 0x74) < 0x20) return 0;
    for (uint32_t i = 0; i < host_be32(head + 0x10) && i < 8192; i++) {
        if (pread(fd, e, sizeof e, cnt + host_be32(head + 0x18) + (off_t)i * 32) != (ssize_t)sizeof e) return 0;
        if (host_be32(e) != 0x2000) continue;
        size_t n = host_be32(e + 20);
        char *json = calloc(1, n + 1);
        int update = pread(fd, json, n, cnt + host_be32(e + 16)) == (ssize_t)n && json_find_string(json, "targetContentVersion", over, sizeof over) && over[0];
        if (update) {
            json_find_string(json, "contentVersion", version, sizeof version);
            snprintf(to, sizeof to, "%s/user/appmeta/%s/param.json", root(), title);
            make_dirs(to);
            FILE *f = fopen(to, "wb");
            if (f) fwrite(json, 1, n, f), fclose(f);
            fprintf(stderr, "[sony] updated %s from %s to %s\n", title, over, version);
        }
        free(json);
        return update;
    }
    return 0;
}

/* Gói tới khi máy chưa đóng xong lượt trước của cùng game: máy thật huỷ lượt trước, từ chối gói mới, và game kẹt cho tới khi bị gỡ. */
static void stuck_path(const char *title, char *out, size_t cap) { snprintf(out, cap, "%s/.stuck-%s", root(), title); }

static void *install_worker(void *arg) {
    job_t *j = arg;
    char part[2048], id[40] = "";
    snprintf(part, sizeof part, "%s/user/bgft/%d.part", root(), rand());
    make_dirs(part);
    j->fd = open(part, O_RDWR | O_CREAT | O_TRUNC, 0644);
    pthread_t t[4];
    for (int i = 0; i < 4; i++) pthread_create(&t[i], NULL, download_worker, j);
    for (int i = 0; i < 4; i++) pthread_join(t[i], NULL);
    unsigned char head[0x90];
    off_t at = 0;
    for (int step = 0; step < 2; step++) {
        if (pread(j->fd, head, sizeof head, at) != (ssize_t)sizeof head) break;
        if (memcmp(head, "\x7F" "CNT", 4) == 0) {
            memcpy(id, head + 0x40, 36);
            break;
        }
        uint64_t next;
        memcpy(&next, head + (memcmp(head, "\x7F" "FIH", 4) == 0 ? 0x58 : 0x30), 8);
        at = (off_t)next;
    }
    int merged = !j->failed && strlen(id) == 36 && (host_be32(head + 0x78) & 0x40100000u) && merge_update(j->fd, at, head, (char[10]){ id[7], id[8], id[9], id[10], id[11], id[12], id[13], id[14], id[15], 0 });
    close(j->fd);
    if (j->failed == DROPPED) host_task_dropped(j->item);
    else if (j->failed) host_task_failed(j->item, 0x80431068u);
    else host_task_loaded(j->item);
    if (getenv("PSVH_LATE_FAIL")) {
        /* Dữ liệu đã tới đủ nhưng máy không cài được: lỗi chỉ hiện trong danh sách tải xuống. */
        host_task_failed(j->item, (unsigned)strtoul(getenv("PSVH_LATE_FAIL"), NULL, 16));
        unlink(part);
        free(j);
        return NULL;
    }
    if (merged) unlink(part);
    else if (j->failed || strlen(id) != 36) {
        fprintf(stderr, "[sony] download failed (%d)\n", j->failed);
        unlink(part);
    } else {
        /* content_type 0x21 / 0x1B / 0x1C là DLC; cờ 0x40100000 là bản vá. */
        uint32_t type = (uint32_t)head[0x74] << 24 | head[0x75] << 16 | head[0x76] << 8 | head[0x77];
        uint32_t flags = (uint32_t)head[0x78] << 24 | head[0x79] << 16 | head[0x7a] << 8 | head[0x7b];
        char title[10], to[2048];
        snprintf(title, sizeof title, "%.9s", id + 7);
        if (type == 0x21 || type == 0x1B || type == 0x1C) snprintf(to, sizeof to, "%s/user/addcont/%s/%.16s/ac.pkg", root(), title, id + 20);
        else if (flags & 0x40100000u) snprintf(to, sizeof to, "%s/user/patch/%s/patch.pkg", root(), title);
        else snprintf(to, sizeof to, "%s/user/app/%s/app.pkg", root(), title);
        make_dirs(to);
        rename(part, to);
        if (strstr(to, "/user/app/")) host_app_row(title, 1);
        fprintf(stderr, "[sony] installed %s -> %s (%llu bytes)\n", id, to + strlen(root()), (unsigned long long)j->total);
    }
    if (!j->failed) {
        usleep((useconds_t)(getenv("PSVH_CLOSE_MS") ? atoi(getenv("PSVH_CLOSE_MS")) : 200) * 1000);
        if (strlen(id) != 36 || (stuck_path((char[10]){ id[7], id[8], id[9], id[10], id[11], id[12], id[13], id[14], id[15], 0 }, part, sizeof part), access(part, F_OK) != 0)) host_task_closed(j->item);
    }
    free(j);
    return NULL;
}

int sceAppInstUtilInitialize(void);
int sceAppInstUtilInitialize(void) {
    if (getenv("PSVH_INSTALL_DELAY_MS")) {
        usleep((useconds_t)strtoul(getenv("PSVH_INSTALL_DELAY_MS"), NULL, 10) * 1000u);
    }
    return 0;
}

int sceAppInstUtilInstallByPackage(meta_t *m, void *pkg, void *playgo);
int sceAppInstUtilInstallByPackage(meta_t *m, void *pkg, void *playgo) {
    static int failures;
    (void)pkg; (void)playgo;
    if (getenv("PSVH_SLOW_MS")) usleep((useconds_t)atoi(getenv("PSVH_SLOW_MS")) * 1000);
    if (m->after_icon != 0) return (int)0x80B2116F;
    if (authid != AUTHID_SYSTEM && authid != AUTHID_SHELLCORE) return (int)0x80B22404;
    if (getenv("PSVH_FAIL")) {
        int times = getenv("PSVH_FAIL_TIMES") ? atoi(getenv("PSVH_FAIL_TIMES")) : 1 << 30;
        if (failures++ < times) return (int)strtoul(getenv("PSVH_FAIL"), NULL, 16);
    }
    job_t *j = calloc(1, sizeof *j);
    pthread_mutex_init(&j->lock, NULL);
    if (sscanf(m->uri, "http://%63[^:/]:%d%255s", j->host, &j->port, j->path) != 3) {
        free(j);
        return (int)0x80A30003;
    }
    snprintf(j->name, sizeof j->name, "%s", m->name);
    const char *file = strrchr(j->path, '/');
    char title[10] = "", stuck[2048];
    if (file && strlen(file) > 36) snprintf(title, sizeof title, "%.9s", file + 8);
    stuck_path(title, stuck, sizeof stuck);
    if (title[0] && access(stuck, F_OK) == 0) {
        free(j);
        return (int)0x80B21141;
    }
    long before = title[0] ? host_task_open(title) : 0;
    if (before) {
        host_task_failed(before, 0x80B21141u);
        close(open(stuck, O_WRONLY | O_CREAT, 0644));
        fprintf(stderr, "[sony] %s is stuck: a package came before the last one was done\n", title);
        free(j);
        return (int)0x80B21141;
    }
    /* Máy đọc phần đầu gói trước khi trả lời: máy tính không tới được thì từ chối ngay bằng mã mạng. */
    int s = http_open(j);
    if (s < 0) {
        free(j);
        return (int)0x80431068;
    }
    int status = http_get(s, j, "HEAD", j->path, 0, 0, -1, &j->total);
    if (status == 200) status = http_get(s, j, "GET", j->path, 0, 0x10000 < j->total ? 0x10000 : j->total, -1, &j->total);
    close(s);
    if (status != 206) {
        free(j);
        return (int)0x80B22404;
    }
    /* Ảnh bìa và bảng CRC: máy thật cũng hỏi, thiếu thì bỏ qua. */
    if (m->icon && m->icon[0]) {
        job_t icon = *j;
        if (sscanf(m->icon, "http://%63[^:/]:%d%255s", icon.host, &icon.port, icon.path) == 3 && (s = http_open(&icon)) >= 0) {
            fprintf(stderr, "[sony] icon -> %d\n", http_get(s, &icon, "GET", icon.path, 0, 0, -1, NULL));
            close(s);
        }
    }
    char crc[256];
    snprintf(crc, sizeof crc, "%s", j->path);
    if (strlen(crc) > 4 && (s = http_open(j)) >= 0) {
        strcpy(crc + strlen(crc) - 4, ".crc");
        fprintf(stderr, "[sony] crc -> %d\n", http_get(s, j, "GET", crc, 0, 0, -1, NULL));
        close(s);
    }
    fprintf(stderr, "[sony] accepted \"%s\" %llu bytes from %s\n", j->name, (unsigned long long)j->total, m->uri);
    if (title[0]) {
        char content[37];
        snprintf(content, sizeof content, "%.36s", file + 1);
        j->item = host_task_add(content, j->total);
    }
    pthread_t t;
    pthread_create(&t, NULL, install_worker, j);
    pthread_detach(t);
    return 0;
}

/* ── Save: ảnh giả là một tệp gói đơn giản, "gắn" là xả ra thư mục ──────── */

/* Bố cục: byte 0 = 0x02 (PS5) / 0x01 (PS4); ở 0x1000: "PSVHSAVE", u32 số tệp, rồi mỗi tệp {u32 độ dài tên, u32 cỡ, tên, nội dung}. */
static char mounted_image[2048];
static char mounted_at[2048];

int host_is_mounted(const char *path) {
    struct stat st;
    if (strncmp(path, "/mnt/", 5) == 0) return stat(host_path(path), &st) == 0; /* ổ giả: có thư mục là đang gắn */
    return mounted_at[0] && strcmp(host_path(path), mounted_at) == 0;
}

static void wipe(const char *dir) {
    DIR *d = opendir(dir);
    if (!d) return;
    struct dirent *e;
    while ((e = readdir(d)) != NULL) {
        char p[2048];
        struct stat st;
        if (!strcmp(e->d_name, ".") || !strcmp(e->d_name, "..")) continue;
        snprintf(p, sizeof p, "%s/%s", dir, e->d_name);
        if (lstat(p, &st) == 0 && S_ISDIR(st.st_mode)) {
            wipe(p);
            rmdir(p);
        } else {
            unlink(p);
        }
    }
    closedir(d);
}

int sceFsInitMountSaveDataOpt(void *o);
int sceFsInitMountSaveDataOpt(void *o) { (void)o; return 0; }
int sceFsInitUmountSaveDataOpt(void *o);
int sceFsInitUmountSaveDataOpt(void *o) { (void)o; return 0; }

int sceFsMountSaveData(void *o, const char *image, const char *at, uint8_t *key);
int sceFsMountSaveData(void *o, const char *image, const char *at, uint8_t *key) {
    (void)o; (void)key;
    FILE *f = fopen(host_path(image), "rb");
    char magic[8];
    uint32_t count = 0;
    if (!f || fseek(f, 0x1000, SEEK_SET) != 0 || fread(magic, 1, 8, f) != 8 || memcmp(magic, "PSVHSAVE", 8) != 0 || fread(&count, 4, 1, f) != 1) {
        if (f) fclose(f);
        errno = EINVAL;
        return -1;
    }
    snprintf(mounted_image, sizeof mounted_image, "%s", host_path(image));
    snprintf(mounted_at, sizeof mounted_at, "%s", host_path(at));
    wipe(mounted_at);
    for (uint32_t i = 0; i < count; i++) {
        uint32_t nl, size;
        char name[512], path[2700];
        fread(&nl, 4, 1, f);
        fread(&size, 4, 1, f);
        if (nl >= sizeof name) break;
        fread(name, 1, nl, f);
        name[nl] = 0;
        snprintf(path, sizeof path, "%s/%s", mounted_at, name);
        make_dirs(path);
        char *data = malloc(size + 1);
        fread(data, 1, size, f);
        FILE *w = fopen(path, "wb");
        if (w) {
            fwrite(data, 1, size, w);
            fclose(w);
        }
        free(data);
    }
    fclose(f);
    return 3;
}

static void pack(FILE *f, const char *dir, const char *prefix, uint32_t *count) {
    struct dirent **list;
    int n = scandir(dir, &list, NULL, alphasort);
    for (int i = 0; i < n; i++) {
        char path[2048], name[1024];
        struct stat st;
        if (strcmp(list[i]->d_name, ".") && strcmp(list[i]->d_name, "..")) {
            snprintf(path, sizeof path, "%s/%s", dir, list[i]->d_name);
            snprintf(name, sizeof name, "%s%s", prefix, list[i]->d_name);
            if (stat(path, &st) == 0 && S_ISDIR(st.st_mode)) {
                strcat(name, "/");
                pack(f, path, name, count);
            } else {
                uint32_t nl = (uint32_t)strlen(name), size = (uint32_t)st.st_size;
                char *data = malloc(size + 1);
                FILE *r = fopen(path, "rb");
                if (r) {
                    fread(data, 1, size, r);
                    fclose(r);
                }
                fwrite(&nl, 4, 1, f);
                fwrite(&size, 4, 1, f);
                fwrite(name, 1, nl, f);
                fwrite(data, 1, size, f);
                free(data);
                (*count)++;
            }
        }
        free(list[i]);
    }
    if (n >= 0) free(list);
}

int sceFsUmountSaveData(void *o, const char *at, int handle, int ignore);
int sceFsUmountSaveData(void *o, const char *at, int handle, int ignore) {
    (void)o; (void)handle; (void)ignore;
    if (!mounted_at[0] || strcmp(host_path(at), mounted_at) != 0) {
        errno = EINVAL;
        return -1;
    }
    unsigned char head[0x1000] = {0};
    struct stat before;
    stat(mounted_image, &before);
    FILE *f = fopen(mounted_image, "rb");
    if (f) {
        fread(head, 1, sizeof head, f);
        fclose(f);
    }
    char tmp[2100];
    snprintf(tmp, sizeof tmp, "%s.new", mounted_image);
    f = fopen(tmp, "wb");
    uint32_t count = 0;
    fwrite(head, 1, sizeof head, f);
    fwrite("PSVHSAVE", 1, 8, f);
    fwrite(&count, 4, 1, f);
    pack(f, mounted_at, "", &count);
    fseek(f, 0x1008, SEEK_SET);
    fwrite(&count, 4, 1, f);
    fclose(f);
    /* Ảnh PFS có cỡ cố định: giữ cỡ cũ. */
    truncate(tmp, before.st_size);
    rename(tmp, mounted_image);
    wipe(mounted_at);
    mounted_at[0] = mounted_image[0] = 0;
    return 0;
}

/* ── Người dùng, registry ───────────────────────────────────────────────── */

static struct { uint32_t uid; char name[17]; uint64_t account; } people[] = {
    { 0x1a2b3c4d, "PSVIETHOA", 0x4f1c0a77d2e6b913ULL },
    { 0x2b3c4d5e, "Player 2", 0 },
};

/* PSVH_SAME_NAME: hai người dùng trùng tên. PSVH_NO_USER_ID: máy không cho đọc mã người dùng trong ô tài khoản. */
static const char *name_of(size_t i) { return people[getenv("PSVH_SAME_NAME") ? 0 : i].name; }

int sceUserServiceInitialize(void *p);
int sceUserServiceInitialize(void *p) { (void)p; return 0; }
int sceUserServiceGetForegroundUser(int *uid);
/* sim/front: bài kiểm tra đổi người dùng trên máy giả, như khi chọn Đổi người dùng bằng tay cầm. */
int sceUserServiceGetForegroundUser(int *uid) {
    unsigned chosen = 0;
    FILE *f = fopen(host_path("/sim/front"), "r");
    if (f) {
        if (fscanf(f, "%x", &chosen) != 1) chosen = 0;
        fclose(f);
    }
    *uid = getenv("PSVH_NO_FRONT") ? -1 : (int)(chosen ? chosen : people[0].uid);
    return 0;
}
int sceUserServiceGetUserName(int uid, char *out, size_t cap);
int sceUserServiceGetUserName(int uid, char *out, size_t cap) {
    for (size_t i = 0; i < sizeof people / sizeof people[0]; i++)
        if (people[i].uid == (uint32_t)uid) {
            snprintf(out, cap, "%s", name_of(i));
            return 0;
        }
    return -1;
}
/* sim/reg/<khoá>: khi có thư mục này thì các mục registry là tệp, để bài kiểm tra (và công cụ giả ở ngoài helper) đọc và ghi như trên máy thật. Số viết thập phân, chữ viết nguyên văn;
 * không có tệp = mục máy không cho đọc. sim/reg/<khoá>.locked = mục máy không cho ghi. Tên và mã người dùng vẫn lấy từ bảng people. */
static const char *reg_file(int key, const char *more) {
    static __thread char path[64];
    struct stat st;
    if ((key - 125829632) % 65536 == 0 || (key - 125829376) % 65536 == 0 || stat(host_path("/sim/reg"), &st) != 0) return NULL;
    snprintf(path, sizeof path, "/sim/reg/%d%s", key, more);
    return path;
}
static long reg_read(const char *path, char *out, size_t cap) {
    FILE *f = fopen(host_path(path), "rb");
    if (!f) return -1;
    size_t n = fread(out, 1, cap, f);
    fclose(f);
    return (long)n;
}
static int reg_write(int key, const void *data, size_t n) {
    char more[8];
    if (power_cut("/sim/reg/") != 0) return (int)0x800D0203;
    if (reg_read(reg_file(key, ".locked"), more, sizeof more) >= 0) return (int)0x800D0203;
    FILE *f = fopen(host_path(reg_file(key, "")), "wb");
    if (!f) return -1;
    fwrite(data, 1, n, f);
    fclose(f);
    return 0;
}
int sceRegMgrGetStr(int key, char *out, size_t cap);
int sceRegMgrGetStr(int key, char *out, size_t cap) {
    if (reg_file(key, "")) {
        memset(out, 0, cap);
        return reg_read(reg_file(key, ""), out, cap) < 0 ? (int)0x800D0202 : 0;
    }
    int slot = (key - 125829632) / 65536;
    if ((key - 125829632) % 65536 == 125874183 - 125829632) { /* kiểu tài khoản */
        snprintf(out, cap, "np");
        return 0;
    }
    if (slot < 0 || slot >= (int)(sizeof people / sizeof people[0])) return -1;
    snprintf(out, cap, "%s", name_of((size_t)slot));
    return 0;
}
int sceRegMgrGetBin(int key, void *out, size_t cap);
int sceRegMgrGetBin(int key, void *out, size_t cap) {
    int slot = (key - 125830400) / 65536;
    if (slot < 0 || slot >= (int)(sizeof people / sizeof people[0]) || cap != 8) return -1;
    if (getenv("PSVH_NO_ACCOUNT")) memset(out, 0, 8);
    else memcpy(out, &people[slot].account, 8);
    return 0;
}
__attribute__((visibility("default"))) int sceRegMgrSetBin(int key, const void *in, size_t n);
int sceRegMgrSetBin(int key, const void *in, size_t n) {
    int slot = (key - 125830400) / 65536;
    if (slot < 0 || slot >= (int)(sizeof people / sizeof people[0]) || n != 8) return -1;
    memcpy(&people[slot].account, in, 8);
    return 0;
}
__attribute__((visibility("default"))) int sceRegMgrSetStr(int key, const void *in, size_t n);
static int registry_fails(const char *what) { return getenv("PSVH_FAIL_REG") && strcmp(getenv("PSVH_FAIL_REG"), what) == 0; }
int sceRegMgrSetStr(int key, const void *in, size_t n) { if (reg_file(key, "")) return reg_write(key, in, strnlen(in, n)); return n == 17 && !registry_fails("type") ? 0 : (int)0x800D0208; }
/* Các số nguyên của registry mà helper đọc lại: ô người dùng, công tắc Remote Play, quyền từng người, 32 thiết bị đã ghép. */
static struct { int key, value; } numbers[64];
static int *number(int key) {
    for (size_t i = 0; i < sizeof numbers / sizeof numbers[0]; i++)
        if (!numbers[i].key || numbers[i].key == key) {
            if (!numbers[i].key && key == 1098973184 && getenv("PSVH_REMOTE_ON")) numbers[i].value = 1;
            numbers[i].key = key;
            return &numbers[i].value;
        }
    return NULL;
}
__attribute__((visibility("default"))) int sceRegMgrSetInt(int key, int v);
int sceRegMgrSetInt(int key, int v) {
    if (reg_file(key, "")) {
        char text[16];
        return reg_write(key, text, (size_t)snprintf(text, sizeof text, "%d", v));
    }
    if (registry_fails("flags")) return (int)0x800D0203;
    int *n = number(key);
    if (n) *n = v;
    return n ? 0 : -1;
}
__attribute__((visibility("default"))) int sceRegMgrGetInt(int key, int *v);
int sceRegMgrGetInt(int key, int *v) {
    if (reg_file(key, "")) {
        char text[32] = "";
        if (reg_read(reg_file(key, ""), text, sizeof text - 1) < 0) return (int)0x800D0202;
        *v = atoi(text);
        return 0;
    }
    for (size_t i = 0; i < sizeof people / sizeof people[0]; i++)
        if (key == 125829376 + (int)i * 65536) {
            if (getenv("PSVH_NO_USER_ID")) return (int)0x800D0202;
            *v = (int)people[i].uid;
            return 0;
        }
    int *n = number(key);
    *v = n ? *n : 0;
    return n ? 0 : -1;
}
__attribute__((visibility("default"))) int sceSystemServiceParamGetInt(int what, int *value);
int sceSystemServiceParamGetInt(int what, int *value) { *value = what == 1 && getenv("PSVH_LANG") ? atoi(getenv("PSVH_LANG")) : 1; return 0; }
__attribute__((visibility("default"))) int sceUserServiceGetLoginUserIdList(int *ids);
int sceUserServiceGetLoginUserIdList(int *ids) {
    ids[0] = -1;
    ids[1] = (int)people[0].uid;
    return 0;
}

/* Remote Play. Bài kiểm tra đóng vai thiết bị đang ghép qua tệp sim/remoteplay: "<trạng thái> <mã lỗi hex>", hoặc "device" = bảng thiết bị dài thêm mà máy không nói gì.
 * Mỗi lần helper bỏ một mã thì sim/remoteplay.dropped dài thêm một byte. */
static int pin_live;
__attribute__((visibility("default"))) int sceRemoteplayInitialize(void *p, size_t n);
int sceRemoteplayInitialize(void *p, size_t n) {
    static int ready;
    if (p || n) return (int)0x80FC0001;
    return ready++ ? (int)0x80FC0003 : 0;
}
__attribute__((visibility("default"))) int sceRemoteplayGeneratePinCode(uint32_t *pin);
int sceRemoteplayGeneratePinCode(uint32_t *pin) {
    static uint32_t next = 4071985;  /* có số 0 ở đầu */
    if (getenv("PSVH_PIN_FAIL")) return (int)strtoul(getenv("PSVH_PIN_FAIL"), NULL, 16);
    *pin = next++;
    pin_live = 1;
    return 0;
}
__attribute__((visibility("default"))) int sceRemoteplayConfirmDeviceRegist(int *status, int *error);
int sceRemoteplayConfirmDeviceRegist(int *status, int *error) {
    char line[64] = "";
    unsigned code = 0;
    *status = *error = 0;
    FILE *f = fopen(host_path("/sim/remoteplay"), "r");
    if (!f) return 0;
    if (!fgets(line, sizeof line, f)) line[0] = 0;
    fclose(f);
    if (strncmp(line, "device", 6) == 0) *number(1090584832) = (int)people[0].uid;
    else if (sscanf(line, "%d %x", status, &code) == 2) *error = (int)code;
    return pin_live ? 0 : (int)0x80FC0005;
}
__attribute__((visibility("default"))) int sceRemoteplayGetConnectionStatus(int uid, int *status);
int sceRemoteplayGetConnectionStatus(int uid, int *status) {
    struct stat st;
    if (uid != (int)people[0].uid || !status) return (int)0x80FC0001;
    *status = stat(host_path("/sim/remoteplay.session"), &st) == 0;
    return 0;
}
__attribute__((visibility("default"))) int sceRemoteplayNotifyPinCodeError(int v);
int sceRemoteplayNotifyPinCodeError(int v) {
    FILE *f = fopen(host_path("/sim/remoteplay.dropped"), "a");
    if (f) {
        fputc('0' + v, f);
        fclose(f);
    }
    pin_live = 0;
    return 0;
}

/* ── Máy: cảm biến, ổ đĩa, tiến trình, mở / đóng / gỡ game ───────────────── */

#define EXPORT __attribute__((visibility("default")))

EXPORT int sceKernelGetHwModelName(char *out);
int sceKernelGetHwModelName(char *out) { strcpy(out, "CFI-1215A"); return 0; }
EXPORT int sceKernelGetCpuTemperature(int *out);
int sceKernelGetCpuTemperature(int *out) { *out = 58 + (int)(time(NULL) % 7); return 0; }
EXPORT int sceKernelGetSocSensorTemperature(int id, int *out);
int sceKernelGetSocSensorTemperature(int id, int *out) { (void)id; *out = 52 + (int)(time(NULL) % 5); return 0; }

typedef struct {
    int pid;
    long rss_pages;
    uint32_t app_id;
    char title[16];
    char name[24];
} process_t;

static char running[16];
static int  game_pid = 140; /* mỗi lần mở game là một tiến trình mới */
static pthread_mutex_t running_lock = PTHREAD_MUTEX_INITIALIZER;
static void set_running(const char *id) {
    pthread_mutex_lock(&running_lock);
    snprintf(running, sizeof running, "%s", id);
    pthread_mutex_unlock(&running_lock);
    host_dump_running(id);
}
const char *host_running_title(void) {
    static _Thread_local char copy[16];
    pthread_mutex_lock(&running_lock);
    memcpy(copy, running, sizeof copy);
    pthread_mutex_unlock(&running_lock);
    return copy;
}

/* Pid và mã của game giả đang chạy, 0 khi không có (host_cheats.c). */
int host_running(char title[16]);
int host_running(char title[16]) {
    snprintf(title, 16, "%s", host_running_title());
    return title[0] ? game_pid : 0;
}

int host_processes(process_t *out, int cap);
int host_processes(process_t *out, int cap) {
    static const char *const names[] = { "mini-syscore.elf", "SceShellCore", "SceShellUI", "ftpsrv.elf", "kstuff.elf", "psviethoa-helper" };
    int n = 0;
    memset(out, 0, sizeof *out * (size_t)cap);
    for (size_t i = 0; i < sizeof names / sizeof names[0] && n < cap; i++, n++) {
        out[n].pid = i == 5 ? getpid() : 40 + (int)i * 7;
        out[n].rss_pages = 900 + (long)i * 411;
        snprintf(out[n].name, sizeof out[n].name, "%s", names[i]);
    }
    char others[8][24];
    for (int i = 0, k = host_other_processes(others, 8); i < k && n < cap; i++, n++) {
        out[n].pid = 200 + i;
        snprintf(out[n].name, sizeof out[n].name, "%s", others[i]);
    }
    if (getenv("PSVH_NO_APPS")) return -1; /* máy không cho biết ứng dụng nào đang chạy */
    if (getenv("PSVH_MUSIC") && n < cap) { /* ứng dụng nghe nhạc chạy cùng lúc, đứng trước game trong danh sách */
        out[n].pid = 140;
        out[n].app_id = 0x60000005;
        snprintf(out[n].title, sizeof out[n].title, "PPSA01650");
        snprintf(out[n].name, sizeof out[n].name, "eboot.bin");
        n++;
    }
    const char *game = host_running_title();
    if (game[0] && n < cap) {
        out[n].pid = game_pid;
        out[n].rss_pages = 1500000;
        out[n].app_id = 0x60000007;
        snprintf(out[n].title, sizeof out[n].title, "%s", game);
        snprintf(out[n].name, sizeof out[n].name, "eboot.bin");
        n++;
    }
    return n;
}

int host_mounts(struct statfs **out);
int host_mounts(struct statfs **out) {
    static const struct { const char *at, *from, *fs; double total, avail; } fake[] = {
        { "/user", "/dev/ssd0.user", "bfs", 667.2, 214.6 },
        { "/mnt/ext1", "/dev/nvme1.ext", "bfs", 1907.7, 1102.3 },
        { "/mnt/usb0", "/dev/da0s1", "exfatfs", 465.7, 88.1 },
    };
    struct statfs *m = calloc(3 + 64, sizeof *m);
    int n = 0;
    for (int i = 0; i < 3; i++) {
        struct stat st;
        if (i > 0 && stat(host_path(fake[i].at), &st) != 0) continue;
        snprintf(m[n].f_mntonname, sizeof m[n].f_mntonname, "%s", fake[i].at);
        snprintf(m[n].f_mntfromname, sizeof m[n].f_mntfromname, "%s", fake[i].from);
        snprintf(m[n].f_fstypename, sizeof m[n].f_fstypename, "%s", fake[i].fs);
        m[n].f_bsize = 65536;
        m[n].f_blocks = (uint64_t)(fake[i].total * 1073741824.0 / 65536);
        m[n].f_bavail = (uint64_t)(fake[i].avail * 1073741824.0 / 65536);
        n++;
    }
    *out = m;
    return n + host_game_mounts(m + n, 64);
}

EXPORT int sceSystemServiceLaunchApp(const char *id, char **argv, void *ctx);
int sceSystemServiceLaunchApp(const char *id, char **argv, void *ctx) {
    char path[256];
    struct stat st;
    (void)argv; (void)ctx;
    snprintf(path, sizeof path, "/user/app/%s", id);
    if (stat(host_path(path), &st) != 0) return (int)0x80940011;
    char stuck[2048];
    stuck_path(id, stuck, sizeof stuck);
    if (stat(stuck, &st) == 0) return (int)0x80B21141;
    /* Không có gói thì game phải thấy được qua mối nối. */
    snprintf(path, sizeof path, "/user/app/%s/app.pkg", id);
    if (stat(host_path(path), &st) != 0 && (snprintf(path, sizeof path, "/system_ex/app/%s/eboot.bin", id), stat(host_path(path), &st) != 0)) return (int)0x80020002;
    if (getenv("PSVH_LAUNCH_MS")) usleep((useconds_t)atoi(getenv("PSVH_LAUNCH_MS")) * 1000);
    game_pid++;
    set_running(id);
    /* Máy thật có lúc báo lỗi ngay sau khi cài update mà game vẫn mở. */
    if (getenv("PSVH_LAUNCH_ERR")) return (int)0x816b000d;
    return 0x60000007;
}
EXPORT int sceSystemServiceGetAppIdOfRunningBigApp(void);
int sceSystemServiceGetAppIdOfRunningBigApp(void) { return host_running_title()[0] ? 0x60000007 : 0; }
EXPORT int sceSystemServiceKillApp(int id, int a, int b, int c);
int sceSystemServiceKillApp(int id, int a, int b, int c) {
    (void)a; (void)b; (void)c;
    if (id != 0x60000007) return -1;
    set_running("");
    return 0;
}

static int uninstall(const char *kind, const char *id, const char *label) {
    char path[256];
    if (authid != AUTHID_SHELLCORE) return (int)0x80B21106;
    int app = strcmp(kind, "app") == 0, early = 0;
    if (app) {
        host_tile_call("uninstall", id);
    }
    if (app && host_before_uninstall(id, &early)) return early;
    snprintf(path, sizeof path, "/user/%s/%s%s%s", kind, id, label ? "/" : "", label ? label : "");
    const char *real = host_path(path);
    wipe(real);
    if (app) {
        char stuck[2048];
        stuck_path(id, stuck, sizeof stuck);
        unlink(stuck);
    }
    if (app && !getenv("PSVH_TILE_UNINSTALL_KEEP_ROW")) host_app_row(id, 0);
    return rmdir(real) == 0 ? 0 : (int)0x80A30004;
}
EXPORT int sceAppInstUtilAppUnInstall(const char *id, int *a, int *b);
int sceAppInstUtilAppUnInstall(const char *id, int *a, int *b) { (void)a; (void)b; return uninstall("app", id, NULL); }
EXPORT int sceAppInstUtilAppUnInstallPat(const char *id);
int sceAppInstUtilAppUnInstallPat(const char *id) { return uninstall("patch", id, NULL); }
EXPORT int sceAppInstUtilAppUnInstallAddcont(const char *id, const char *label);
int sceAppInstUtilAppUnInstallAddcont(const char *id, const char *label) { return uninstall("addcont", id, label); }
EXPORT int sceSystemServiceRequestReboot(void);
int sceSystemServiceRequestReboot(void) { fprintf(stderr, "[sony] reboot\n"); return 0; }
EXPORT int sceSystemStateMgrTurnOff(int a);
int sceSystemStateMgrTurnOff(int a) { (void)a; fprintf(stderr, "[sony] power off\n"); return 0; }
EXPORT int sceSystemStateMgrEnterStandby(void);
int sceSystemStateMgrEnterStandby(void) { fprintf(stderr, "[sony] rest mode\n"); return 0; }
