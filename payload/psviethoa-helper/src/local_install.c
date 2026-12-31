/* Cài gói đã nằm trên máy hoặc trên ổ USB cắm vào máy. Trình cài của Sony chỉ nhận http://, nên helper mở một cổng riêng ở 127.0.0.1, chỉ phục vụ đúng tệp đó
 * và chỉ trong lúc cài: không byte nào đi qua mạng, và máy tính tắt đi thì lượt cài vẫn chạy.
 *
 * Cách làm và các bẫy (mở tệp theo từng yêu cầu để xoá gói xong là có lại chỗ trống, đếm khoảng byte chứ không cộng số byte đã gửi, mở lại đúng cổng cũ sau chế
 * độ nghỉ) theo ps5upload (payload/installer/loopback.c), GPL-3.0-or-later. Các trường trả lời giống PkgStreamServer của ứng dụng, đã chạy trên máy thật.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "games.h"
#include "files.h"

#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <unistd.h>

#define SLOTS         8    /* đang chạy và vừa xong, để ứng dụng mở lại còn đọc được kết quả */
#define RUNNING_MAX   4
#define CONNS         12
#define REQUEST_BYTES 8192
#define CHUNK         (1u << 20)
#define QUIET_MS      60000u          /* Sony còn hỏi lại vài yêu cầu muộn sau khi đã đọc đủ */
#define STALE_MS      (60u * 60000u)  /* im lặng lâu như vậy thì nhường chỗ khi hết chỗ: người dùng đã bỏ lượt tải trên máy */

enum { HANDING, COPYING, FINISHING, DONE, FAILED };
static const char *const state_names[] = { "handing", "copying", "finishing", "done", "failed" };

typedef struct { uint64_t from, to; } range_t;

typedef struct {
    int      used, workers;      /* workers: số luồng còn dùng ô này */
    char     id[12];
    char     path[FILES_PATH_MAX], name[128], content_id[40], url[128], icon[128];
    char     folder[8], title[10], label[20];
    char     version[64];        /* bản update PS5: phiên bản game phải thành sau khi cài; rỗng với mọi gói khác */
    dev_t    dev;
    ino_t    ino;
    time_t   mtime;
    uint64_t size, icon_at, icon_size;
    int      remove, accepted, verified, deleted, state, stop, conns, listener, port;
    char     error[24], detail[256];
    uint32_t code;
    char     before[256];        /* bản cùng gói đã cài từ trước, và dấu nhận ra nó */
    ino_t    before_ino;
    time_t   before_ctime;
    long long before_task;       /* lượt mới nhất của game này trong danh sách tải xuống trước khi cài */
    uint64_t landed;             /* lúc gói bắt đầu thấy nằm trên máy, 0 khi chưa */
    long long task;              /* lượt của chính gói này trong danh sách đó, 0 khi chưa thấy */
    uint64_t dropped, refused;   /* từ lúc nào lượt ấy không còn trong danh sách, hoặc mang mã lỗi; 0 khi không */
    range_t *ranges;
    size_t   range_count, range_cap;
    uint64_t covered, started, last_ms;
} job_t;

static pthread_mutex_t jobs_lock = PTHREAD_MUTEX_INITIALIZER; /* mọi trường của mọi ô */
static job_t jobs[SLOTS];

static int running(const job_t *j) { return j->used && j->state < DONE; }

/* Lý do đầu tiên được giữ. Gọi khi đang giữ jobs_lock. */
static void fail_locked(job_t *j, const char *error, uint32_t code, const char *detail) {
    if (j->state >= DONE) return;
    snprintf(j->error, sizeof j->error, "%s", error);
    snprintf(j->detail, sizeof j->detail, "%s", detail);
    j->code = code;
    j->state = FAILED;
    plog("local: %s failed: %s %s", j->path, error, detail);
}

static void fail(job_t *j, const char *error, uint32_t code, const char *detail) {
    pthread_mutex_lock(&jobs_lock);
    fail_locked(j, error, code, detail);
    pthread_mutex_unlock(&jobs_lock);
}

/* ── Gói ────────────────────────────────────────────────────────────────── */

static uint32_t be32(const uint8_t *p) { return (uint32_t)p[0] << 24 | (uint32_t)p[1] << 16 | (uint32_t)p[2] << 8 | p[3]; }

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

/* Mã, loại, chỗ của ảnh bìa và của tệp mô tả trong gói. 0 khi là gói cài được. */
int read_package(int fd, uint64_t size, psvh_package_info_t *info) {
    uint8_t h[0x80], e[32];
    uint64_t at = 0;
    if (!info) return -1;
    memset(info, 0, sizeof *info);
    if (read_at(fd, 0, h, sizeof h) != 0) return -1;
    size_t field = memcmp(h, "\x7F" "FIH", 4) == 0 ? 0x58 : memcmp(h, "\x7F" "LIH", 4) == 0 ? 0x30 : 0;
    if (field) {
        memcpy(&at, h + field, 8);
        if (at == 0 || at >= size || read_at(fd, at, h, sizeof h) != 0) return -1;
    }
    if (memcmp(h, "\x7F" "CNT", 4) != 0) return -1;
    memcpy(info->content_id, h + 0x40, 36);
    info->content_id[36] = 0;
    for (int i = 0; i < 36; i++) {
        char c = info->content_id[i];
        if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '-' || c == '_')) return -1;
    }
    snprintf(info->title, sizeof info->title, "%.9s", info->content_id + 7);
    if (!valid_title_id(info->title)) return -1;
    uint32_t type = be32(h + 0x74), flags = be32(h + 0x78), count = be32(h + 0x10), table = be32(h + 0x18);
    int addon = type == 0x1B || type == 0x1C || type == 0x21;
    snprintf(info->folder, sizeof info->folder, "%s", addon ? "addcont" : type == 0x1E || (flags & 0x40100000u) ? "patch" : "app");
    snprintf(info->label, sizeof info->label, "%.16s", info->content_id + 20);
    info->type = type;
    info->flags = flags;
    info->cnt_at = at;
    info->entry_count = count;
    info->entry_table = table;
    /* Gói PS4 bắt đầu thẳng bằng CNT, loại 0x1A tới 0x1E. CNT của gói PS5 (0x20, 0x21) mà nằm ngay đầu tệp là một gói PS5 bị cắt mất phần đầu. */
    info->ps4 = field ? 0 : 1;
    if (info->ps4 && type >= 0x20) return -1;
    int left = 2;
    for (uint32_t i = 0; left && i < count && i < 8192 && read_at(fd, at + table + i * 32ull, e, sizeof e) == 0; i++) {
        uint32_t id = be32(e);
        if (id != 0x1200 && id != (info->ps4 ? 0x1000u : 0x2000u)) continue;
        left--;
        uint64_t from = at + be32(e + 16), entry_size = be32(e + 20);
        if ((e[8] & 0x80) || entry_size == 0 || entry_size > (2u << 20) || from > size || entry_size > size - from) continue;
        if (id == 0x1200) info->icon_at = from, info->icon_size = entry_size;
        else info->param_at = from, info->param_size = entry_size;
    }
    return 0;
}

/* Bản update PS5 (gói nêu phiên bản mà nó cài đè lên) được máy nhập thẳng vào gói gốc: không có /user/patch/<mã>/patch.pkg, chỉ phiên bản của game đổi. */
static void read_update_version(int fd, const psvh_package_info_t *info, char *out, size_t cap) {
    char over[64];
    char *json = info->param_size ? malloc((size_t)info->param_size + 1) : NULL;
    out[0] = 0;
    if (!json) return;
    if (read_at(fd, info->param_at, json, (size_t)info->param_size) == 0) {
        json[info->param_size] = 0;
        if (json_find_string(json, "targetContentVersion", over, sizeof over) && over[0]) json_find_string(json, "contentVersion", out, cap);
    }
    free(json);
}

static int read_package_job(int fd, job_t *j) {
    psvh_package_info_t info;
    if (read_package(fd, j->size, &info) != 0) return -1;
    memcpy(j->content_id, info.content_id, sizeof j->content_id);
    memcpy(j->title, info.title, sizeof j->title);
    memcpy(j->label, info.label, sizeof j->label);
    memcpy(j->folder, info.folder, sizeof j->folder);
    /* Chỉ bản update PS5 được nhập vào gói gốc; của PS4 để lại patch.pkg như thường. */
    if (!info.ps4 && strcmp(info.folder, "patch") == 0) read_update_version(fd, &info, j->version, sizeof j->version);
    j->icon_at = info.icon_at;
    j->icon_size = info.icon_size;
    return 0;
}

/* Mở lại theo từng yêu cầu, và chỉ nhận đúng tệp lúc bắt đầu: không bao giờ gửi byte của tệp khác dưới tên gói này. */
static int open_source(const job_t *j) {
    struct stat st;
    int fd = open(j->path, O_RDONLY | O_NONBLOCK);
    if (fd < 0) return -1;
    if (fstat(fd, &st) != 0 || !S_ISREG(st.st_mode) || st.st_dev != j->dev || st.st_ino != j->ino || (uint64_t)st.st_size != j->size || st.st_mtime != j->mtime) {
        close(fd);
        errno = ESTALE;
        return -1;
    }
    return fd;
}

/* Các khoảng rời nhau đã sắp thứ tự: Sony đọc lại đầu, cuối và phần mô tả nhiều lần. Gọi khi đang giữ jobs_lock. */
static void cover(job_t *j, uint64_t from, uint64_t to) {
    size_t i = 0, k;
    j->last_ms = mono_ms();
    while (i < j->range_count && j->ranges[i].to < from) i++;
    for (k = i; k < j->range_count && j->ranges[k].from <= to; k++) {
        if (j->ranges[k].from < from) from = j->ranges[k].from;
        if (j->ranges[k].to > to) to = j->ranges[k].to;
        j->covered -= j->ranges[k].to - j->ranges[k].from;
    }
    if (k == i && j->range_count == j->range_cap) {
        size_t cap = j->range_cap ? j->range_cap * 2 : 64;
        range_t *grown = realloc(j->ranges, cap * sizeof *grown);
        if (!grown) return; /* đếm thiếu thì lượt cài chỉ được báo xong muộn hơn */
        j->ranges = grown;
        j->range_cap = cap;
    }
    memmove(j->ranges + i + 1, j->ranges + k, (j->range_count - k) * sizeof *j->ranges);
    j->range_count = j->range_count - (k - i) + 1;
    j->ranges[i] = (range_t){ from, to };
    j->covered += to - from;
}

/* ── HTTP ───────────────────────────────────────────────────────────────── */

static int header_value(const char *head, const char *name, char *out, size_t cap) {
    size_t n = strlen(name);
    out[0] = 0;
    for (const char *p = strstr(head, "\r\n"); p; p = strstr(p + 2, "\r\n")) {
        if (strncasecmp(p + 2, name, n) != 0 || p[2 + n] != ':') continue;
        const char *v = p + 3 + n;
        while (*v == ' ' || *v == '\t') v++;
        snprintf(out, cap, "%.*s", (int)strcspn(v, "\r\n"), v);
        return 1;
    }
    return 0;
}

static int number(const char *text, size_t n, uint64_t *out) {
    uint64_t v = 0;
    if (n == 0 || n > 19) return 0;
    for (size_t i = 0; i < n; i++) {
        if (text[i] < '0' || text[i] > '9') return 0;
        v = v * 10 + (uint64_t)(text[i] - '0');
    }
    *out = v;
    return 1;
}

/* [from, to) của một dòng Range. 200 = cả tệp, 206 = một đoạn, 416 = ngoài tệp. */
static int parse_range(const char *text, uint64_t size, uint64_t *from, uint64_t *to) {
    *from = 0;
    *to = size;
    if (strncasecmp(text, "bytes=", 6) != 0 || strchr(text, ',')) return 200;
    const char *a = text + 6, *dash = strchr(a, '-');
    uint64_t x = 0, y = 0;
    if (!dash || size == 0) return 416;
    const char *b = dash + 1;
    if (dash == a) {
        if (!number(b, strlen(b), &y) || y == 0) return 416;
        *from = y < size ? size - y : 0;
        return 206;
    }
    if (!number(a, (size_t)(dash - a), &x) || (*b && !number(b, strlen(b), &y))) return 416;
    if (*b && y < size) *to = y + 1;
    *from = x;
    return x < *to ? 206 : 416;
}

static int send_head(int fd, int status, uint64_t from, uint64_t to, uint64_t size, int keep, int icon) {
    char h[640], range[96] = "", date[64];
    time_t now = time(NULL);
    struct tm t;
    gmtime_r(&now, &t);
    strftime(date, sizeof date, "%a, %d %b %Y %H:%M:%S GMT", &t);
    if (status == 206) snprintf(range, sizeof range, "Content-Range: bytes %llu-%llu/%llu\r\n", (unsigned long long)from, (unsigned long long)to - 1, (unsigned long long)size);
    if (status == 416) snprintf(range, sizeof range, "Content-Range: bytes */%llu\r\n", (unsigned long long)size);
    int n = snprintf(h, sizeof h,
                     "HTTP/1.1 %s\r\nDate: %s\r\nLast-Modified: Wed, 01 Jan 2020 00:00:00 GMT\r\nAccept-Ranges: bytes\r\nContent-Type: %s\r\n%sContent-Length: %llu\r\n"
                     "Connection: %s\r\n\r\n",
                     status == 200 ? "200 OK" : status == 206 ? "206 Partial Content" : status == 416 ? "416 Range Not Satisfiable" : status == 404 ? "404 Not Found" : "410 Gone", date,
                     icon ? "image/png" : "application/octet-stream", range, (unsigned long long)(status < 300 ? to - from : 0), keep ? "keep-alive" : "close");
    return files_send_all(fd, h, (size_t)n);
}

/* 1 khi kết nối còn dùng tiếp được. */
static int answer(job_t *j, int fd, const char *head, char *buf) {
    char target[256], value[128];
    int is_head = strncmp(head, "HEAD ", 5) == 0;
    if (!is_head && strncmp(head, "GET ", 4) != 0) return 0;
    const char *path = head + (is_head ? 5 : 4);
    snprintf(target, sizeof target, "%.*s", (int)strcspn(path, " ?\r\n"), path);
    int keep = strstr(path, " HTTP/1.1\r\n") != NULL;
    if (header_value(head, "Connection", value, sizeof value) && strcasecmp(value, "close") == 0) keep = 0;
    int icon = j->icon[0] && strcmp(target, strchr(j->icon + 7, '/')) == 0;
    if (!icon && strcmp(target, strchr(j->url + 7, '/')) != 0) return send_head(fd, 404, 0, 0, 0, keep, 0) == 0 && keep;

    pthread_mutex_lock(&jobs_lock);
    int over = j->state == FAILED || j->deleted;
    j->last_ms = mono_ms();
    pthread_mutex_unlock(&jobs_lock);
    if (over) return (void)send_head(fd, 410, 0, 0, 0, 0, 0), 0;

    uint64_t size = icon ? j->icon_size : j->size, base = icon ? j->icon_at : 0, from = 0, to = size;
    int status = header_value(head, "Range", value, sizeof value) ? parse_range(value, size, &from, &to) : 200;
    if (status == 416) return send_head(fd, 416, 0, 0, size, keep, icon) == 0 && keep;
    int in = open_source(j);
    if (in < 0) {
        fail(j, "pkg_gone", 0, j->path);
        return (void)send_head(fd, 410, 0, 0, 0, 0, 0), 0;
    }
    int ok = send_head(fd, status, from, to, size, keep, icon) == 0;
    while (ok && !is_head && from < to) {
        size_t want = to - from < CHUNK ? (size_t)(to - from) : CHUNK;
        ssize_t n = pread(in, buf, want, (off_t)(base + from));
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) {
            /* Rút ổ giữa chừng: báo ngay, không để Sony hỏi lại mãi một ổ không còn. */
            char why[256];
            snprintf(why, sizeof why, "%.180s: %s", j->path, n == 0 ? "cut short" : strerror(errno));
            fail(j, "pkg_gone", 0, why);
            ok = 0;
            break;
        }
        ok = files_send_all(fd, buf, (size_t)n) == 0;
        pthread_mutex_lock(&jobs_lock);
        if (ok && !icon) cover(j, from, from + (uint64_t)n);
        if (j->state == FAILED) ok = 0;
        pthread_mutex_unlock(&jobs_lock);
        from += (uint64_t)n;
    }
    close(in);
    return ok && keep;
}

typedef struct {
    job_t *j;
    int    fd;
} conn_t;

static int job_over(job_t *j) {
    pthread_mutex_lock(&jobs_lock);
    int over = j->state == FAILED || j->stop;
    pthread_mutex_unlock(&jobs_lock);
    return over;
}

static void *conn_worker(void *arg) {
    conn_t c = *(conn_t *)arg;
    free(arg);
    name_thread("psvh-pkg");
    struct timeval tv = { 60, 0 };
    int yes = 1;
    setsockopt(c.fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof tv);
    setsockopt(c.fd, IPPROTO_TCP, TCP_NODELAY, &yes, sizeof yes);
    char *head = malloc(REQUEST_BYTES + 1), *buf = malloc(CHUNK), *end = NULL;
    size_t n = 0;
    int keep = head && buf, quiet = 0;
    while (keep && !job_over(c.j)) {
        head[n] = 0;
        if (!(end = strstr(head, "\r\n\r\n"))) {
            struct pollfd p = { c.fd, POLLIN, 0 };
            int ready = n < REQUEST_BYTES ? poll(&p, 1, 500) : -1;
            /* Kết nối giữ sẵn: xem lại lượt cài còn chạy không, và một phút không ai hỏi gì thì đóng. */
            if (ready == 0 && ++quiet < 120) continue;
            ssize_t got = ready > 0 ? recv(c.fd, head + n, REQUEST_BYTES - n, 0) : -1;
            if (got <= 0) break;
            n += (size_t)got;
            quiet = 0;
            continue;
        }
        size_t one = (size_t)(end + 4 - head);
        end[2] = 0; /* giữ lại dòng cuối kèm \r\n để header_value so được */
        keep = answer(c.j, c.fd, head, buf);
        memmove(head, head + one, n - one);
        n -= one;
    }
    free(head);
    free(buf);
    close(c.fd);
    pthread_mutex_lock(&jobs_lock);
    c.j->conns--;
    c.j->workers--;
    pthread_mutex_unlock(&jobs_lock);
    return NULL;
}

/* port = 0: máy chọn. Chỉ nghe ở 127.0.0.1. */
static int listen_local(int port, int *got) {
    struct sockaddr_in at;
    socklen_t n = sizeof at;
    int fd = socket(AF_INET, SOCK_STREAM, 0), yes = 1;
    if (fd < 0) return -1;
    setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof yes);
    memset(&at, 0, sizeof at);
    at.sin_family = AF_INET;
    at.sin_port = htons((uint16_t)port);
    at.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    if (bind(fd, (struct sockaddr *)&at, sizeof at) != 0 || listen(fd, CONNS) != 0 || getsockname(fd, (struct sockaddr *)&at, &n) != 0) {
        int e = errno;
        close(fd);
        errno = e;
        return -1;
    }
    fcntl(fd, F_SETFL, fcntl(fd, F_GETFL, 0) | O_NONBLOCK);
    if (got) *got = ntohs(at.sin_port);
    return fd;
}

/* ── Theo dõi một lượt cài ──────────────────────────────────────────────── */

/* Nhãn để tìm lượt cài trong danh sách tải xuống: chỉ DLC có. */
static const char *task_label(const job_t *j) { return strcmp(j->folder, "addcont") == 0 ? j->label : ""; }

/* Gói đã nằm đúng chỗ (không phải bản cũ còn nguyên từ trước khi cài lại), hoặc phiên bản của game đã đổi với bản update PS5; và máy đã đóng xong lượt cài. */
static int installed_now(job_t *j) {
    char path[256], version[64];
    struct stat st;
    install_record_t rec;
    if (!j->version[0] || !title_version(j->title, version, sizeof version) || strcmp(version, j->version) != 0) {
        if (!install_find(j->folder, j->title, j->label, j->content_id, path, sizeof path) || stat(path, &st) != 0) return 0;
        if (strcmp(path, j->before) == 0 && st.st_ino == j->before_ino && st.st_ctime == j->before_ctime) return 0;
    }
    if (!j->landed) j->landed = mono_ms();
    /* Không đọc được danh sách, hoặc máy không ghi lượt này vào đó: cho máy ba giây rồi tin vào tệp. Có ghi mà không bao giờ ghi giờ cài xong: một phút. */
    int listed = install_record(j->title, task_label(j), &rec) && rec.task != j->before_task;
    return listed && rec.closed ? 1 : mono_ms() - j->landed > (listed ? 60000u : 3000u);
}

/* Máy im lâu như vậy thì hỏi danh sách tải xuống xem nó còn giữ lượt này không. */
static uint64_t stall_ms(void) {
#ifdef PSVH_HOST
    if (getenv("PSVH_STALL_MS")) return strtoull(getenv("PSVH_STALL_MS"), NULL, 10);
#endif
    return 20000;
}

/* Máy đã bỏ lượt này: bị xoá khỏi mục Tải xuống, hoặc dừng với một mã lỗi. Không có gì tới nữa nên đợi thêm là đợi mãi. Lỗi khi đang chép có thể tự hết (máy
 * thử lại) nên chờ lâu hơn; lỗi sau khi đã đọc đủ thì không. 1 khi đã ghi lý do vào ô. */
static int given_up(job_t *j, int copying) {
    install_record_t rec;
    uint64_t now = mono_ms(), wait = stall_ms();
    int listed = install_record(j->title, task_label(j), &rec) && rec.task != j->before_task;
    if (listed && !j->task) j->task = rec.task;
    int gone = j->task && !listed, error = listed && rec.task == j->task && rec.error && !rec.closed;
    j->dropped = gone ? (j->dropped ? j->dropped : now) : 0;
    j->refused = error ? (j->refused ? j->refused : now) : 0;
    if (gone && now - j->dropped >= wait / 2) return fail(j, "pkg_dropped", 0, j->content_id), 1;
    if (error && now - j->refused >= (copying ? wait * 2 : wait / 5)) return fail(j, "sony", rec.error, j->content_id), 1;
    return 0;
}

static void finish(job_t *j, int verified) {
    int deleted = 0;
    if (verified && j->remove) {
        int fd = open_source(j);
        if (fd >= 0) {
            close(fd);
            deleted = unlink(j->path) == 0;
            if (deleted) files_fsync_parent(j->path);
        }
        plog("local: %s %s", j->path, deleted ? "deleted after the install" : "could not be deleted");
    }
    pthread_mutex_lock(&jobs_lock);
    if (j->state < DONE) {
        j->verified = verified;
        j->deleted = deleted;
        j->state = DONE;
    }
    pthread_mutex_unlock(&jobs_lock);
    plog("local: %s done, verified=%d", j->path, verified);
}

static void *serve_worker(void *arg) {
    job_t *j = arg;
    name_thread("psvh-pkg-srv");
    uint64_t checked = 0, broken = 0, complete = 0;
    for (;;) {
        pthread_mutex_lock(&jobs_lock);
        int state = j->state, conns = j->conns, stop = j->stop, accepted = j->accepted;
        uint64_t idle = mono_ms() - j->last_ms, covered = j->covered;
        if (state == COPYING && accepted && covered >= j->size) j->state = state = FINISHING;
        pthread_mutex_unlock(&jobs_lock);
        if (stop && state < DONE) {
            fail(j, "pkg_cancelled", 0, j->path);
            state = FAILED;
        }
        if (state == FAILED || (state == DONE && conns == 0 && (idle > QUIET_MS || j->deleted || stop))) break;

        if (mono_ms() - checked > 1000) {
            checked = mono_ms();
            int fd = state < DONE ? open_source(j) : -1;
            if (fd >= 0) close(fd);
            else if (state < DONE) {
                fail(j, "pkg_gone", 0, j->path);
                continue;
            }
            /* Đang chép thì chỉ hỏi lúc mới bắt đầu (để biết lượt nào là của mình) và khi máy im. */
            if ((state == FINISHING || (state == COPYING && accepted && (!j->task || idle >= stall_ms()))) && given_up(j, state == COPYING)) continue;
            if (state == FINISHING) {
                if (!complete) complete = checked;
                uint64_t limit = 120000 + (j->size >> 27) * 1000;
                int verified = installed_now(j);
                /* Xoá gói chỉ khi Sony đã thôi đọc hẳn. */
                if (verified && (!j->remove || (conns == 0 && idle > 3000) || idle > 15000)) finish(j, 1);
                else if (!verified && checked - complete > (limit < 900000 ? limit : 900000) && conns == 0 && idle > QUIET_MS) finish(j, 0);
            }
        }

        struct pollfd p = { j->listener, POLLIN, 0 };
        int n = poll(&p, 1, 250), fd = -1;
        if (n > 0) fd = accept(j->listener, NULL, NULL);
        if (n < 0 || (n > 0 && fd < 0 && errno != EINTR && errno != EAGAIN && errno != ECONNABORTED)) {
            /* Chế độ nghỉ làm hỏng cổng nghe. Sony đang giữ URL có số cổng này, nên phải mở lại đúng nó. */
            if (!broken) broken = mono_ms();
            if (mono_ms() - broken > 2000) {
                close(j->listener);
                j->listener = listen_local(j->port, NULL);
                plog("local: port %d reopened -> %d", j->port, j->listener);
                broken = 0;
            }
            nap_ms(100);
            continue;
        }
        broken = 0;
        if (fd < 0) continue;
        fcntl(fd, F_SETFL, fcntl(fd, F_GETFL, 0) & ~O_NONBLOCK);
        conn_t *c = malloc(sizeof *c);
        pthread_t t;
        pthread_mutex_lock(&jobs_lock);
        int room = c && j->conns < CONNS;
        if (room) j->conns++, j->workers++, j->last_ms = mono_ms();
        pthread_mutex_unlock(&jobs_lock);
        if (room) *c = (conn_t){ j, fd };
        if (!room || start_thread(&t, conn_worker, c) != 0) {
            pthread_mutex_lock(&jobs_lock);
            if (room) j->conns--, j->workers--;
            pthread_mutex_unlock(&jobs_lock);
            free(c);
            close(fd);
        }
    }
    if (j->listener >= 0) close(j->listener);
    pthread_mutex_lock(&jobs_lock);
    j->listener = -1;
    j->workers--;
    pthread_mutex_unlock(&jobs_lock);
    return NULL;
}

/* Lệnh giao gói có thể mất nhiều phút, và lượt cài khác có thể đang giữ khoá: chạy riêng để máy tính không phải chờ. */
static void *hand_worker(void *arg) {
    job_t *j = arg;
    name_thread("psvh-pkg-hand");
    reply_t r;
    reply_init(&r);
    long wait_s = 15 * 60 + (long)(j->size >> 32) * 60;
    int rc;
    while ((rc = install_submit(j->url, j->name, j->icon, wait_s, &r)) != 0 && r.buf && strncmp(r.buf, "ERR\terror=busy\t", 15) == 0 && !job_over(j)) {
        reply_reset(&r);
        nap_ms(2000);
    }
    /* Ghi lại ngay lượt nào là của gói này: lượt bị xoá trên máy rồi thì không còn gì để so. */
    install_record_t rec;
    long long task = rc == 0 && install_record(j->title, task_label(j), &rec) && rec.task != j->before_task ? rec.task : 0;
    pthread_mutex_lock(&jobs_lock);
    if (rc == 0) {
        j->accepted = 1;
        j->task = task;
        j->last_ms = mono_ms();
        if (j->state == HANDING) j->state = COPYING;
    } else {
        /* "ERR\terror=<mã>\tdetail=<chữ>[\tcode=<8 hex>]" */
        char *fields = r.buf ? r.buf : (char *)"", *error = strstr(fields, "\terror="), *detail = strstr(fields, "\tdetail="), *code = strstr(fields, "\tcode=");
        uint32_t sony = code ? (uint32_t)strtoul(code + 6, NULL, 16) : 0;
        char e[24] = "sony", d[256] = "";
        if (error) snprintf(e, sizeof e, "%.*s", (int)strcspn(error + 7, "\t"), error + 7);
        if (detail) snprintf(d, sizeof d, "%.*s", (int)strcspn(detail + 8, "\t"), detail + 8);
        percent_decode(d);
        fail_locked(j, e, sony, d);
    }
    j->workers--;
    pthread_mutex_unlock(&jobs_lock);
    reply_free(&r);
    return NULL;
}

/* ── Lệnh ───────────────────────────────────────────────────────────────── */

int local_install_busy(void) {
    int busy = 0;
    pthread_mutex_lock(&jobs_lock);
    for (int i = 0; i < SLOTS; i++) busy |= running(&jobs[i]) && mono_ms() - jobs[i].last_ms < 10 * 60000u;
    pthread_mutex_unlock(&jobs_lock);
    return busy;
}

static job_t *find_job(const char *id) {
    for (int i = 0; i < SLOTS; i++)
        if (jobs[i].used && strcmp(jobs[i].id, id) == 0) return &jobs[i];
    return NULL;
}

/* Ô trống, hoặc ô đã xong cũ nhất. Gọi khi đang giữ jobs_lock. */
static job_t *free_slot(void) {
    job_t *best = NULL;
    int busy = 0;
    for (int i = 0; i < SLOTS; i++) {
        job_t *j = &jobs[i];
        busy += running(j);
        if (running(j) && mono_ms() - j->last_ms > STALE_MS && !j->stop) j->stop = 1;
        if (j->used && (running(j) || j->workers)) continue;
        if (!best || !j->used || (best->used && j->started < best->started)) best = j;
    }
    return busy < RUNNING_MAX ? best : NULL;
}

/* Nơi Sony giữ gói đã cài và đang tải: cài lại từ chính bản đã cài thì Sony xoá nó trước khi đọc. */
static int kept_by_sony(const char *path) {
    static const char *const kept[] = { "/user/app/", "/user/patch/", "/user/addcont/", "/user/bgft/", "/user/download/" };
    if (strncmp(path, "/mnt/ext", 8) == 0) path = strchr(path + 8, '/') ? strchr(path + 8, '/') : "";
    for (size_t i = 0; i < sizeof kept / sizeof kept[0]; i++)
        if (strncmp(path, kept[i], strlen(kept[i])) == 0) return 1;
    return 0;
}

/* LOCAL_INSTALL <gói> <tên> keep|delete */
int cmd_local_install(int argc, char **argv, reply_t *r) {
    job_t *t = calloc(1, sizeof *t), *j = NULL;
    char source[GAME_PATH_MAX];
    struct stat st;
    int rc = -1, fd = -1;
    if (!t) return reply_fail(r, "memory", "out of memory");
    t->listener = -1;
    if (argc < 2 || files_normalize_path(argv[1], t->path, sizeof t->path) != 0) {
        reply_fail(r, "bad_path", "%s", argc > 1 ? argv[1] : "LOCAL_INSTALL <package> <name> keep|delete");
        goto out;
    }
    snprintf(t->name, sizeof t->name, "%s", argc > 2 && strlen(argv[2]) < sizeof t->name ? argv[2] : "");
    t->remove = argc > 3 && strcmp(argv[3], "delete") == 0;
    if ((fd = open(t->path, O_RDONLY | O_NONBLOCK)) < 0 || fstat(fd, &st) != 0) {
        reply_fail(r, errno == ENOENT || errno == ENOTDIR ? "missing" : files_errno_code(errno), "%s: %s", t->path, strerror(errno));
        goto out;
    }
    if (kept_by_sony(t->path)) {
        reply_fail(r, "pkg_kept", "%s", t->path);
        goto out;
    }
    t->dev = st.st_dev;
    t->ino = st.st_ino;
    t->mtime = st.st_mtime;
    t->size = (uint64_t)st.st_size;
    if (!S_ISREG(st.st_mode) || read_package_job(fd, t) != 0) {
        reply_fail(r, "pkg_invalid", "%s", t->path);
        goto out;
    }
    /* DLC không đụng tới bản gốc nên cài được cho cả game từ thư mục. */
    if (strcmp(t->folder, "addcont") != 0 && games_source(t->title, source, sizeof source) != GAME_FROM_NONE && games_held(t->title)) {
        reply_fail(r, "game_folder", "%s", source);
        goto out;
    }
    if (install_find(t->folder, t->title, t->label, t->content_id, t->before, sizeof t->before) && stat(t->before, &st) == 0) {
        t->before_ino = st.st_ino;
        t->before_ctime = st.st_ctime;
    }
    install_record_t rec;
    t->before_task = install_record(t->title, task_label(t), &rec) ? rec.task : -1;
    if (!t->name[0]) snprintf(t->name, sizeof t->name, "%s", t->content_id);

    unsigned char random[12];
    int source_fd = open("/dev/urandom", O_RDONLY);
    if (source_fd < 0 || read(source_fd, random, sizeof random) != (ssize_t)sizeof random) {
        uint64_t now = mono_ms();
        memcpy(random, &now, sizeof now);
    }
    if (source_fd >= 0) close(source_fd);
    char token[17];
    for (int i = 0; i < 4; i++) snprintf(t->id + i * 2, 3, "%02x", random[i]);
    for (int i = 0; i < 8; i++) snprintf(token + i * 2, 3, "%02x", random[4 + i]);

    if ((t->listener = listen_local(0, &t->port)) < 0) {
        reply_fail(r, "socket", "%s", strerror(errno));
        goto out;
    }
    snprintf(t->url, sizeof t->url, "http://127.0.0.1:%d/%s/%s.pkg", t->port, token, t->content_id);
    if (t->icon_size) snprintf(t->icon, sizeof t->icon, "http://127.0.0.1:%d/%s/icon0.png", t->port, token);

    pthread_mutex_lock(&jobs_lock);
    for (int i = 0; i < SLOTS && !j; i++)
        if (running(&jobs[i]) && !jobs[i].stop && strcmp(jobs[i].path, t->path) == 0) j = &jobs[i];
    int resumed = j != NULL;
    if (!j && (j = free_slot()) != NULL) {
        free(j->ranges);
        t->used = 1;
        t->workers = 2;
        t->started = t->last_ms = mono_ms();
        *j = *t;
        t->listener = -1;
    }
    char id[12] = "";
    if (j) snprintf(id, sizeof id, "%s", j->id);
    pthread_mutex_unlock(&jobs_lock);
    if (!j) {
        reply_fail(r, "pkg_busy", "%d packages are being installed", RUNNING_MAX);
        goto out;
    }
    if (!resumed) {
        pthread_t thread;
        plog("local: %s (%llu bytes) on port %d", j->path, (unsigned long long)j->size, j->port);
        int served = start_thread(&thread, serve_worker, j) == 0;
        int handed = served && start_thread(&thread, hand_worker, j) == 0;
        if (!handed) {
            fail(j, "thread", 0, strerror(errno));
            pthread_mutex_lock(&jobs_lock);
            j->workers -= served ? 1 : 2;
            if (!served) close(j->listener), j->listener = -1;
            pthread_mutex_unlock(&jobs_lock);
        }
    }
    reply_raw(r, "OK");
    reply_str(r, "id", id);
    reply_int(r, "resumed", resumed);
    rc = 0;
out:
    if (fd >= 0) close(fd);
    if (t->listener >= 0) close(t->listener);
    free(t);
    return rc;
}

static void describe(const job_t *j, reply_t *r) {
    reply_raw(r, "\nINSTALL");
    reply_str(r, "id", j->id);
    reply_str(r, "path", j->path);
    reply_str(r, "name", j->name);
    reply_str(r, "content_id", j->content_id);
    reply_str(r, "state", state_names[j->state]);
    reply_int(r, "bytes", (long long)j->covered);
    reply_int(r, "total", (long long)j->size);
    reply_int(r, "idle_ms", (long long)(mono_ms() - j->last_ms));
    reply_int(r, "verified", j->verified);
    reply_int(r, "deleted", j->deleted);
    if (j->state != FAILED) return;
    reply_str(r, "error", j->error);
    reply_str(r, "detail", j->detail);
    if (j->code) reply_hex(r, "code", j->code, 8);
}

/* LOCAL_STATUS [id] */
int cmd_local_status(int argc, char **argv, reply_t *r) {
    int rc = 0;
    pthread_mutex_lock(&jobs_lock);
    if (argc > 1 && argv[1][0]) {
        const job_t *j = find_job(argv[1]);
        if (j) reply_raw(r, "OK"), describe(j, r);
        else rc = reply_fail(r, "no_install", "%s", argv[1]);
    } else {
        reply_raw(r, "OK");
        uint64_t below = UINT64_MAX;
        for (;;) {
            const job_t *next = NULL;
            for (int i = 0; i < SLOTS; i++)
                if (jobs[i].used && jobs[i].started < below && (!next || jobs[i].started > next->started)) next = &jobs[i];
            if (!next) break;
            below = next->started;
            for (int i = 0; i < SLOTS; i++)
                if (jobs[i].used && jobs[i].started == below) describe(&jobs[i], r);
        }
    }
    pthread_mutex_unlock(&jobs_lock);
    return rc;
}

/* LOCAL_CANCEL <id> */
int cmd_local_cancel(int argc, char **argv, reply_t *r) {
    pthread_mutex_lock(&jobs_lock);
    job_t *j = argc > 1 ? find_job(argv[1]) : NULL;
    int live = j && running(j);
    if (live) j->stop = 1;
    pthread_mutex_unlock(&jobs_lock);
    if (!live) return reply_fail(r, "no_install", "%s", argc > 1 ? argv[1] : "");
    reply_raw(r, "OK");
    return 0;
}
