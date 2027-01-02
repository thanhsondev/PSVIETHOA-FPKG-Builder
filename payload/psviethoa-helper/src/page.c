/* Máy chủ HTTP cục bộ của PSVIETHOA Helper và các lệnh bổ sung cho trang.
 * Trang chỉ được phép dùng allow-list trong psvh_run_command; không có CORS.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"
#include "files.h"
#include "save_owner.h"

#include <arpa/inet.h>
#include <ctype.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <ifaddrs.h>
#include <limits.h>
#include <netdb.h>
#include <netinet/in.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <time.h>
#include <unistd.h>

#ifndef MSG_NOSIGNAL
#define MSG_NOSIGNAL 0
#endif
#ifndef O_NOFOLLOW
#define O_NOFOLLOW 0
#endif

extern const unsigned char psvh_page_index_gz[];
extern const unsigned int psvh_page_index_gz_len;
extern const unsigned char psvh_page_icon0[];
extern const unsigned int psvh_page_icon0_len;
extern const unsigned char psvh_page_mark[];
extern const unsigned int psvh_page_mark_len;
extern const unsigned char psvh_page_css_gz[];
extern const unsigned int psvh_page_css_gz_len;
extern const unsigned char psvh_page_js_gz[];
extern const unsigned int psvh_page_js_gz_len;
#define DECL_TEXT(x) extern const unsigned char psvh_page_text_##x##_gz[]; extern const unsigned int psvh_page_text_##x##_gz_len
DECL_TEXT(vi); DECL_TEXT(zh); DECL_TEXT(ko); DECL_TEXT(ru); DECL_TEXT(fr); DECL_TEXT(de); DECL_TEXT(it); DECL_TEXT(es); DECL_TEXT(ar);

#define PAGE_HEAD_MAX 8192u
#define PAGE_API_MAX (64u * 1024u)
#define PAGE_INBOX_MAX (4u * 1024u * 1024u)
#define PAGE_CONNECTIONS 8
#define PAGE_IDLE_MS 10000u

typedef struct {
    int tile;
    int lan;
    int listener;
    int stop;
    int rebind;
    int active;
    pthread_mutex_t lock;
    pthread_cond_t cv;
    pthread_t thread;
} page_state_t;
static page_state_t g_page = { .tile = 1, .listener = -1, .lock = PTHREAD_MUTEX_INITIALIZER, .cv = PTHREAD_COND_INITIALIZER };
static unsigned g_page_temp_id;

static unsigned page_temp_id(void) {
    return __atomic_fetch_add(&g_page_temp_id, 1u, __ATOMIC_RELAXED);
}

int psvh_page_port(void) {
#ifdef PSVH_HOST
    const char *text = getenv("PSVH_PAGE_PORT");
    if (text && *text) {
        char *end = NULL;
        long port = strtol(text, &end, 10);
        if (end && !*end && port > 0 && port <= 65535) return (int)port;
    }
    text = getenv("PSVH_PORT");
    if (text && *text) {
        char *end = NULL;
        long port = strtol(text, &end, 10);
        if (end && !*end && port > 0 && port <= 65533) return (int)port + 2;
    }
#endif
    return PSVH_PAGE_PORT;
}

static int page_loader_port(void) {
#ifdef PSVH_HOST
    const char *text = getenv("PSVH_LOADER_PORT");
    if (text && *text) {
        char *end = NULL;
        long port = strtol(text, &end, 10);
        if (end && !*end && port > 0 && port <= 65535) return (int)port;
    }
#endif
    return 9021;
}

static const char *page_root(void) { const char *p = getenv("PSVH_PAGE_DIR"); return p && *p ? p : NULL; }

static int write_atomic_page(const char *path, const void *data, size_t len) {
    char tmp[1024];
    int n = snprintf(tmp, sizeof tmp, "%s.tmp.%ld.%u", path, (long)getpid(), page_temp_id());
    if (n <= 0 || (size_t)n >= sizeof tmp) return -1;
    int fd = open(tmp, O_WRONLY | O_CREAT | O_TRUNC | O_NOFOLLOW, 0644);
    if (fd < 0) return -1;
    const unsigned char *p = (const unsigned char *)data;
    size_t done = 0;
    while (done < len) {
        ssize_t w = write(fd, p + done, len - done);
        if (w < 0 && errno == EINTR) continue;
        if (w <= 0) { close(fd); unlink(tmp); return -1; }
        done += (size_t)w;
    }
    if (fsync(fd) != 0 || close(fd) != 0 || rename(tmp, path) != 0) { unlink(tmp); return -1; }
    return 0;
}

static void page_load_settings(void) {
    char text[512];
    int tile = 1, lan = 1;
    if (read_small_file(PSVH_DATA "/page.json", text, sizeof text) > 0) {
        const char *p = strstr(text, "\"tile\"");
        if (p) {
            p += strlen("\"tile\"");
            while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n' || *p == ':') p++;
            if (!strncmp(p, "true", 4)) tile = 1;
            else if (!strncmp(p, "false", 5)) tile = 0;
        }
        p = strstr(text, "\"lan\"");
        if (p) {
            p += strlen("\"lan\"");
            while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n' || *p == ':') p++;
            if (!strncmp(p, "true", 4)) lan = 1;
            else if (!strncmp(p, "false", 5)) lan = 0;
        }
    }
    pthread_mutex_lock(&g_page.lock);
    g_page.tile = tile;
    g_page.lan = lan;
    pthread_mutex_unlock(&g_page.lock);
}

static int page_save_settings_locked(void) {
    char text[128];
    int n = snprintf(text, sizeof text, "{\"tile\":%s,\"lan\":%s}\n", g_page.tile ? "true" : "false", g_page.lan ? "true" : "false");
    return write_atomic_page(PSVH_DATA "/page.json", text, (size_t)n);
}

static int send_all_page(int fd, const void *data, size_t len) {
    const unsigned char *p = (const unsigned char *)data;
    while (len) {
        ssize_t n = send(fd, p, len, MSG_NOSIGNAL);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return -1;
        p += n; len -= (size_t)n;
    }
    return 0;
}

static int wait_read(int fd, unsigned ms) {
    struct pollfd p = { fd, POLLIN, 0 };
    int n;
    do n = poll(&p, 1, (int)ms); while (n < 0 && errno == EINTR);
    return n > 0 && (p.revents & (POLLIN | POLLHUP));
}

static int read_exact_page(int fd, unsigned char *buf, size_t want) {
    size_t got = 0;
    uint64_t end = mono_ms() + PAGE_IDLE_MS;
    while (got < want) {
        uint64_t now = mono_ms();
        if (now >= end || !wait_read(fd, (unsigned)(end - now))) return -1;
        ssize_t n = recv(fd, buf + got, want - got, 0);
        if (n <= 0) return -1;
        got += (size_t)n;
    }
    return 0;
}

static int header_value(const char *head, const char *name, char *out, size_t cap) {
    size_t n = strlen(name);
    out[0] = 0;
    const char *p = head;
    while ((p = strstr(p, "\r\n")) != NULL) {
        p += 2;
        if (strncasecmp(p, name, n) == 0 && p[n] == ':') {
            p += n + 1; while (*p == ' ' || *p == '\t') p++;
            size_t len = strcspn(p, "\r\n"); if (len >= cap) len = cap - 1;
            memcpy(out, p, len); out[len] = 0; return 1;
        }
    }
    return 0;
}

static int parse_uint(const char *s, uint64_t *out) {
    if (!s || !*s) return 0; uint64_t n = 0;
    for (; *s; s++) { if (*s < '0' || *s > '9' || n > (UINT64_MAX - (unsigned)(*s - '0')) / 10) return 0; n = n * 10 + (unsigned)(*s - '0'); }
    *out = n; return 1;
}

static int host_allowed(const char *host, int lan) {
    if (!host || !*host) return 0;
    char local[32];
    char loopback[32];
    snprintf(local, sizeof local, "localhost:%d", psvh_page_port());
    snprintf(loopback, sizeof loopback, "127.0.0.1:%d", psvh_page_port());
    if (!lan) return !strcasecmp(host, loopback) || !strcasecmp(host, local);
    if (!strcasecmp(host, local) || !strcasecmp(host, loopback)) return 1;
    const char *colon = strrchr(host, ':');
    char port[8];
    snprintf(port, sizeof port, "%d", psvh_page_port());
    if (!colon || strcmp(colon + 1, port) != 0 || colon == host) return 0;
    char ip[64]; size_t n = (size_t)(colon - host); if (n >= sizeof ip) return 0;
    memcpy(ip, host, n); ip[n] = 0;
    struct in_addr v4; return inet_pton(AF_INET, ip, &v4) == 1;
}

static int origin_allowed(const char *origin, const char *host) {
    if (!origin || !*origin) return 1;
    char want[256]; int n = snprintf(want, sizeof want, "http://%s", host);
    return n > 0 && (size_t)n < sizeof want && !strcmp(origin, want);
}

static int page_asset(const char *name, unsigned char **out, size_t *len, int *gzip) {
    const char *root = page_root();
    if (root) {
        char path[1024]; int n = snprintf(path, sizeof path, "%s/%s", root, name);
        if (n <= 0 || (size_t)n >= sizeof path) return -1;
        FILE *f = fopen(path, "rb"); if (!f) return -1;
        if (fseek(f, 0, SEEK_END) != 0) { fclose(f); return -1; }
        long size = ftell(f); if (size < 0 || size > 8 * 1024 * 1024) { fclose(f); return -1; }
        rewind(f); unsigned char *buf = malloc((size_t)size + 1); if (!buf) { fclose(f); return -1; }
        size_t got = fread(buf, 1, (size_t)size, f); fclose(f); if (got != (size_t)size) { free(buf); return -1; }
        *out = buf; *len = got; *gzip = 0; return 0;
    }
    const unsigned char *data = NULL; unsigned int n = 0; int gz = 1;
    if (!strcmp(name, "index.html")) data = psvh_page_index_gz, n = psvh_page_index_gz_len;
    else if (!strcmp(name, "page.css")) data = psvh_page_css_gz, n = psvh_page_css_gz_len;
    else if (!strcmp(name, "page.js")) data = psvh_page_js_gz, n = psvh_page_js_gz_len;
    else if (!strcmp(name, "icon0.png")) data = psvh_page_icon0, n = psvh_page_icon0_len, gz = 0;
    else if (!strcmp(name, "mark.png")) data = psvh_page_mark, n = psvh_page_mark_len, gz = 0;
    else if (!strncmp(name, "text/", 5)) {
#define PICK_TEXT(x) if (!strcmp(name, "text/" #x ".json")) data = psvh_page_text_##x##_gz, n = psvh_page_text_##x##_gz_len
        PICK_TEXT(vi); else PICK_TEXT(zh); else PICK_TEXT(ko); else PICK_TEXT(ru); else PICK_TEXT(fr); else PICK_TEXT(de); else PICK_TEXT(it); else PICK_TEXT(es); else PICK_TEXT(ar);
#undef PICK_TEXT
    }
    if (!data) return -1;
    unsigned char *copy = malloc(n ? n : 1); if (!copy) return -1; memcpy(copy, data, n); *out = copy; *len = n; *gzip = gz; return 0;
}

static const char *content_type(const char *name) {
    if (strstr(name, ".json")) return "application/json; charset=utf-8";
    if (strstr(name, ".png")) return "image/png";
    if (strstr(name, ".css")) return "text/css; charset=utf-8";
    if (strstr(name, ".js")) return "text/javascript; charset=utf-8";
    return "text/html; charset=utf-8";
}

static void http_error(int fd, int code, const char *text) {
    char h[256]; int n = snprintf(h, sizeof h, "HTTP/1.1 %d %s\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", code, text); if (n > 0) send_all_page(fd, h, (size_t)n);
}

static int send_asset(int fd, const char *name, int cache) {
    unsigned char *data = NULL; size_t len = 0; int gz = 0;
    if (page_asset(name, &data, &len, &gz) != 0) { http_error(fd, 404, "Not Found"); return -1; }
    char h[512]; int n = snprintf(h, sizeof h, "HTTP/1.1 200 OK\r\nContent-Type: %s\r\n%sCache-Control: %s\r\nContent-Length: %llu\r\nConnection: close\r\n\r\n", content_type(name), gz ? "Content-Encoding: gzip\r\n" : "", cache ? "max-age=86400" : "no-store", (unsigned long long)len);
    int rc = n > 0 && send_all_page(fd, h, (size_t)n) == 0 ? send_all_page(fd, data, len) : -1; free(data); return rc;
}

static int decode_path_component(const char *in, char *out, size_t cap) {
    size_t n = strlen(in); if (!n || n >= cap) return -1; snprintf(out, cap, "%s", in); percent_decode(out);
    if (!out[0] || strchr(out, '/') || strchr(out, '\\') || strstr(out, "..")) return -1; return 0;
}

static int send_file_path(int fd, const char *path, const char *type, int cache) {
    struct stat st; if (stat(path, &st) != 0 || !S_ISREG(st.st_mode) || st.st_size < 0 || st.st_size > 16 * 1024 * 1024) { http_error(fd, 404, "Not Found"); return -1; }
    int f = open(path, O_RDONLY); if (f < 0) { http_error(fd, 404, "Not Found"); return -1; }
    char h[512]; int n = snprintf(h, sizeof h, "HTTP/1.1 200 OK\r\nContent-Type: %s\r\nCache-Control: %s\r\nContent-Length: %llu\r\nConnection: close\r\n\r\n", type, cache ? "max-age=86400" : "no-store", (unsigned long long)st.st_size);
    if (n <= 0 || send_all_page(fd, h, (size_t)n) != 0) { close(f); return -1; }
    unsigned char buf[64 * 1024]; ssize_t got;
    while ((got = read(f, buf, sizeof buf)) > 0) if (send_all_page(fd, buf, (size_t)got) != 0) break;
    close(f); return 0;
}

static int send_icon(int fd, const char *title) {
    if (!valid_title_id(title)) { http_error(fd, 404, "Not Found"); return -1; }
    char path[512]; const char *const places[] = { "/user/appmeta/%s/icon0.png", "/user/app/%s/sce_sys/icon0.png", "/user/appmeta/%s/sce_sys/icon0.png", "/user/app/%s/icon0.png" };
    for (size_t i = 0; i < sizeof places / sizeof places[0]; i++) { snprintf(path, sizeof path, places[i], title); if (access(path, R_OK) == 0) return send_file_path(fd, path, "image/png", 1); }
    http_error(fd, 404, "Not Found"); return -1;
}

/* Đọc vị trí ảnh bìa trong bảng CNT, chỉ đọc phần đầu và một bảng nhỏ. */
static int package_icon_span(const char *path, uint64_t *at_out, uint64_t *size_out, int *ps4_out) {
    struct stat st; if (stat(path, &st) != 0 || !S_ISREG(st.st_mode) || st.st_size < 0x80) return -1;
    int fd = open(path, O_RDONLY); if (fd < 0) return -1;
    unsigned char h[0x80]; if (read(fd, h, sizeof h) != (ssize_t)sizeof h) { close(fd); return -1; }
    uint64_t base = 0; int ps4 = 0;
    if (!memcmp(h, "\x7f" "FIH", 4)) { ps4 = 1; memcpy(&base, h + 0x58, 8); }
    else if (!memcmp(h, "\x7f" "LIH", 4)) { ps4 = 1; memcpy(&base, h + 0x30, 8); }
    if (base) { if (base >= (uint64_t)st.st_size || pread(fd, h, sizeof h, (off_t)base) != (ssize_t)sizeof h) { close(fd); return -1; } }
    if (memcmp(h, "\x7f" "CNT", 4) != 0) { close(fd); return -1; }
    uint32_t count = ((uint32_t)h[0x10] << 24) | ((uint32_t)h[0x11] << 16) | ((uint32_t)h[0x12] << 8) | h[0x13];
    uint32_t table = ((uint32_t)h[0x18] << 24) | ((uint32_t)h[0x19] << 16) | ((uint32_t)h[0x1a] << 8) | h[0x1b];
    for (uint32_t i = 0; i < count && i < 8192; i++) {
        unsigned char e[32]; uint64_t pos = base + table + (uint64_t)i * 32; if (pos + sizeof e > (uint64_t)st.st_size || pread(fd, e, sizeof e, (off_t)pos) != (ssize_t)sizeof e) break;
        uint32_t kind = ((uint32_t)e[0] << 24) | ((uint32_t)e[1] << 16) | ((uint32_t)e[2] << 8) | e[3];
        uint64_t at = base + (((uint64_t)e[16] << 24) | ((uint64_t)e[17] << 16) | ((uint64_t)e[18] << 8) | e[19]);
        uint64_t size = ((uint64_t)e[20] << 24) | ((uint64_t)e[21] << 16) | ((uint64_t)e[22] << 8) | e[23];
        if (kind == 0x1200 && !(e[8] & 0x80) && size > 0 && size <= 2u * 1024u * 1024u && at <= (uint64_t)st.st_size && size <= (uint64_t)st.st_size - at) { if (at_out) *at_out = at; if (size_out) *size_out = size; if (ps4_out) *ps4_out = ps4; close(fd); return 0; }
    }
    close(fd); if (ps4_out) *ps4_out = ps4; return 1;
}

static int send_package_icon(int fd, const char *path) {
    uint64_t at = 0, size = 0; if (package_icon_span(path, &at, &size, NULL) != 0) { http_error(fd, 404, "Not Found"); return -1; }
    int f = open(path, O_RDONLY); if (f < 0 || lseek(f, (off_t)at, SEEK_SET) < 0) { if (f >= 0) close(f); http_error(fd, 404, "Not Found"); return -1; }
    char h[256]; int n = snprintf(h, sizeof h, "HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nCache-Control: max-age=86400\r\nContent-Length: %llu\r\nConnection: close\r\n\r\n", (unsigned long long)size); if (n <= 0 || send_all_page(fd, h, (size_t)n) != 0) { close(f); return -1; }
    unsigned char b[64 * 1024]; uint64_t left = size; while (left) { size_t want = left < sizeof b ? (size_t)left : sizeof b; ssize_t got = read(f, b, want); if (got <= 0 || send_all_page(fd, b, (size_t)got) != 0) break; left -= (uint64_t)got; } close(f); return left ? -1 : 0;
}

static uint32_t page_be32(const unsigned char *p) {
    return (uint32_t)p[0] << 24 | (uint32_t)p[1] << 16 | (uint32_t)p[2] << 8 | p[3];
}

static int package_entry(const char *path, const psvh_package_info_t *info, uint64_t total, uint32_t wanted, uint64_t *at, uint64_t *size) {
    int fd = open(path, O_RDONLY);
    if (fd < 0) return -1;
    unsigned char e[32];
    for (uint32_t i = 0; i < info->entry_count && i < 8192; i++) {
        uint64_t pos = info->cnt_at + info->entry_table + (uint64_t)i * sizeof e;
        if (pos > total || sizeof e > total - pos || pread(fd, e, sizeof e, (off_t)pos) != (ssize_t)sizeof e) break;
        if (page_be32(e) != wanted) continue;
        uint64_t entry_at = info->cnt_at + page_be32(e + 16);
        uint64_t entry_size = page_be32(e + 20);
        if ((e[8] & 0x80) || entry_at > total || entry_size > total - entry_at) break;
        if (at) *at = entry_at;
        if (size) *size = entry_size;
        close(fd);
        return 0;
    }
    close(fd);
    return -1;
}

static int package_entry_read(const char *path, uint64_t at, uint64_t size, unsigned char **out) {
    if (!size || size > 256u * 1024u) return -1;
    int fd = open(path, O_RDONLY);
    if (fd < 0) return -1;
    unsigned char *buf = malloc((size_t)size + 1);
    if (!buf) {
        close(fd);
        return -1;
    }
    size_t got = 0;
    while (got < size) {
        ssize_t n = pread(fd, buf + got, (size_t)size - got, (off_t)(at + got));
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) {
            free(buf);
            close(fd);
            return -1;
        }
        got += (size_t)n;
    }
    close(fd);
    buf[size] = 0;
    *out = buf;
    return 0;
}

/* ── Trả lời chữ và đọc tham số ─────────────────────────────────────────── */

static void send_text_reply(int fd, reply_t *r) {
    reply_raw(r, "\n");
    if (!r->buf || r->oom) { reply_free(r); http_error(fd, 500, "Internal Server Error"); return; }
    char h[256];
    int n = snprintf(h, sizeof h, "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: %llu\r\nConnection: close\r\n\r\n", (unsigned long long)r->len);
    if (n > 0 && send_all_page(fd, h, (size_t)n) == 0) send_all_page(fd, r->buf, r->len);
    reply_free(r);
}

/* Giá trị của name trong "a=1&b=2", đã giải mã. 1 = có và vừa bộ đệm. */
static int query_value(const char *query, const char *name, char *out, size_t cap) {
    size_t n = strlen(name);
    out[0] = 0;
    for (const char *p = query; p && *p; p = strchr(p, '&') ? strchr(p, '&') + 1 : NULL) {
        if (strncmp(p, name, n) != 0 || p[n] != '=') continue;
        size_t len = strcspn(p + n + 1, "&");
        if (len >= cap) return 0;
        memcpy(out, p + n + 1, len);
        out[len] = 0;
        if (strstr(out, "%00")) { out[0] = 0; return 0; }
        percent_decode(out);
        return 1;
    }
    return 0;
}

/* ── Tải tệp lên từ điện thoại, theo từng đoạn ─────────────────────────────
 * Đoạn nào tới thì ghi thẳng ra đĩa vào tệp dở nằm cạnh tệp đích (files_part_path: tên có cỡ và ngày của tệp gốc, nên chỉ nối tiếp đúng tệp đó). Không
 * giữ gì trong bộ nhớ ngoài một bộ đệm. Đứt mạng thì tệp dở còn nguyên, máy khách hỏi "đã nhận tới đâu" rồi gửi tiếp từ đó. */
#define UPLOAD_SLOTS     8
#define UPLOAD_CHUNK_MAX (64u * 1024u * 1024u)
#define UPLOAD_BUF       (512u * 1024u)
#define UPLOAD_IDLE_MS   15000u
/* Máy khác giữ một tệp dở bao lâu sau lần cuối nó gửi gì. */
#define UPLOAD_HOLD_MS   30000u
/* Helper vừa khởi động lại, có khi vì mất điện: phần chưa kịp fsync của tệp dở không đáng tin, lùi lại hai nhịp fsync. */
#define UPLOAD_STEP_BACK (2ull * FILES_FSYNC_EVERY)
#define FAT32_FILE_MAX   0xffffffffull

typedef struct {
    char     part[FILES_PATH_MAX];
    char     who[40];
    uint64_t good;    /* số byte đầu tệp chắc chắn đúng */
    uint64_t seen;
    unsigned turn;    /* yêu cầu mới của cùng máy thay cho yêu cầu cũ đang treo */
    int      writing;
} upload_t;

typedef struct {
    char     target[FILES_PATH_MAX];
    char     final[FILES_PATH_MAX];
    char     part[FILES_PATH_MAX];
    char     parent[FILES_PATH_MAX];
    char     text[FILES_PATH_MAX * 3];
    char     who[40];
    uint64_t size;
    uint64_t at;
    int64_t  mtime;
    int      replace;
} upload_req_t;

static upload_t g_uploads[UPLOAD_SLOTS];
static pthread_mutex_t g_upload_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_mutex_t g_upload_finish = PTHREAD_MUTEX_INITIALIZER;

/* Chỉ bên trong /data, /user/data, /mnt/usb<n> và /mnt/ext<n>. */
static int upload_place(const char *path) {
    static const char *const fixed[] = { "/data/", "/user/data/" };
    static const char *const drives[] = { "/mnt/usb", "/mnt/ext" };
    for (size_t i = 0; i < sizeof fixed / sizeof fixed[0]; i++) if (!strncmp(path, fixed[i], strlen(fixed[i])) && path[strlen(fixed[i])]) return 1;
    for (size_t i = 0; i < sizeof drives / sizeof drives[0]; i++) {
        if (strncmp(path, drives[i], strlen(drives[i])) != 0) continue;
        const char *p = path + strlen(drives[i]);
        if (!isdigit((unsigned char)*p)) continue;
        while (isdigit((unsigned char)*p)) p++;
        if (p[0] == '/' && p[1]) return 1;
    }
    return 0;
}

static uint64_t upload_part_size(const char *part) {
    struct stat st;
    return lstat(part, &st) == 0 && S_ISREG(st.st_mode) && st.st_size > 0 ? (uint64_t)st.st_size : 0;
}

/* Giữ tệp dở cho một yêu cầu. NULL: máy khác đang tải đúng tệp này, hoặc hết chỗ. */
static upload_t *upload_enter(const char *part, const char *who, unsigned *turn) {
    pthread_mutex_lock(&g_upload_lock);
    upload_t *u = NULL, *spare = NULL;
    uint64_t now = mono_ms();
    for (int i = 0; i < UPLOAD_SLOTS; i++) {
        upload_t *e = &g_uploads[i];
        if (e->part[0] && !strcmp(e->part, part)) { u = e; break; }
        if (!e->writing && (!spare || (spare->part[0] && (!e->part[0] || e->seen < spare->seen)))) spare = e;
    }
    if (u && strcmp(u->who, who) != 0 && (u->writing || now - u->seen < UPLOAD_HOLD_MS)) u = NULL;
    else if (!u && spare) {
        u = spare;
        memset(u, 0, sizeof *u);
        snprintf(u->part, sizeof u->part, "%s", part);
        uint64_t have = upload_part_size(part);
        u->good = have > UPLOAD_STEP_BACK ? have - UPLOAD_STEP_BACK : 0;
    }
    if (u) {
        snprintf(u->who, sizeof u->who, "%s", who);
        u->seen = now;
        unsigned mine = *turn = ++u->turn;
        /* Kết nối cũ của chính máy này có thể còn treo: nó thấy turn đã đổi thì tự buông. */
        for (int i = 0; u && u->writing && i < 400; i++) {
            pthread_mutex_unlock(&g_upload_lock);
            nap_ms(10);
            pthread_mutex_lock(&g_upload_lock);
            if (u->turn != mine || strcmp(u->part, part) != 0) u = NULL;
        }
        if (u && u->writing) u = NULL;
    }
    if (u) {
        uint64_t have = upload_part_size(part);
        if (u->good > have) u->good = have;
        u->writing = 1;
    }
    pthread_mutex_unlock(&g_upload_lock);
    return u;
}

static void upload_leave(upload_t *u, uint64_t good, int over) {
    pthread_mutex_lock(&g_upload_lock);
    u->good = good;
    u->seen = mono_ms();
    u->writing = 0;
    if (over) u->part[0] = 0;
    pthread_mutex_unlock(&g_upload_lock);
}

static int upload_current(upload_t *u, unsigned turn) {
    pthread_mutex_lock(&g_upload_lock);
    int ok = u->turn == turn;
    pthread_mutex_unlock(&g_upload_lock);
    pthread_mutex_lock(&g_page.lock);
    ok = ok && !g_page.stop;
    pthread_mutex_unlock(&g_page.lock);
    return ok;
}

/* Đọc và bỏ phần thân còn lại: đóng kết nối khi máy khách còn đang gửi thì nó chỉ thấy "đứt mạng", không thấy lý do. */
static void drain_body(int fd, uint64_t left) {
    unsigned char *buf = malloc(64 * 1024);
    uint64_t end = mono_ms() + 20000;
    while (buf && left && mono_ms() < end && wait_read(fd, 5000)) {
        ssize_t n = recv(fd, buf, left < 64 * 1024 ? (size_t)left : 64 * 1024, 0);
        if (n <= 0) break;
        left -= (uint64_t)n;
    }
    free(buf);
}

/* Đọc và kiểm tra yêu cầu. Trả 0, hoặc -1 khi đã ghi lỗi vào r. */
static int upload_parse(const char *query, upload_req_t *q, reply_t *r) {
    char number[32];
    if (!query_value(query, "path", q->text, sizeof q->text) || files_normalize_path(q->text, q->target, sizeof q->target) != 0) { reply_fail(r, "bad_path", "upload path"); return -1; }
    if (!query_value(query, "size", number, sizeof number) || !parse_uint(number, &q->size) || q->size > INT64_MAX) { reply_fail(r, "bad_request", "size"); return -1; }
    if (!query_value(query, "id", q->who, sizeof q->who) || !q->who[0]) { reply_fail(r, "bad_request", "id"); return -1; }
    uint64_t mtime = 0;
    if (query_value(query, "mtime", number, sizeof number) && !parse_uint(number, &mtime)) { reply_fail(r, "bad_request", "mtime"); return -1; }
    q->mtime = (int64_t)(mtime > INT32_MAX ? 0 : mtime);
    if (query_value(query, "at", number, sizeof number) && !parse_uint(number, &q->at)) { reply_fail(r, "bad_request", "at"); return -1; }
    char how[16];
    q->replace = query_value(query, "how", how, sizeof how) && !strcmp(how, "replace");

    const char *base = files_base_name(q->target);
    for (const char *p = base; *p; p++) if ((unsigned char)*p < 32 || *p == '\\') { reply_fail(r, "bad_path", "file name"); return -1; }
    if (strlen(base) > 255) { reply_fail(r, "bad_path", "file name too long"); return -1; }
    if (!upload_place(q->target) || files_is_root(q->target) || !files_can_write(q->target)) { reply_fail(r, "protected", "uploads go to /data, /user/data and the drives only"); return -1; }

    struct stat st;
    files_parent_dir(q->target, q->parent, sizeof q->parent);
    if (stat(q->parent, &st) != 0 || !S_ISDIR(st.st_mode)) { reply_fail(r, "missing", "the folder is not there"); return -1; }
    /* Thư mục là liên kết trỏ ra chỗ khác: xét chỗ thật. */
    char *real = malloc(PATH_MAX + 16);
    int inside = real && realpath(q->parent, real) != NULL;
    if (inside) { strcat(real, "/x"); inside = upload_place(real); }
    free(real);
    if (!inside) { reply_fail(r, "protected", "the folder leads out of the allowed drives"); return -1; }
    if (lstat(q->target, &st) == 0 && S_ISDIR(st.st_mode)) { reply_fail(r, "is_dir", "a folder has this name"); return -1; }

    struct statfs sf;
    if (statfs(q->parent, &sf) == 0 && q->size > FAT32_FILE_MAX && (!strncasecmp(sf.f_fstypename, "msdos", 5) || !strncasecmp(sf.f_fstypename, "fat", 3))) { reply_fail(r, "fat32_limit", "FAT32 holds files below 4 GB only"); return -1; }
    if (files_part_path(q->target, q->size, q->mtime, q->part, sizeof q->part) != 0) { reply_fail(r, "bad_path", "path too long"); return -1; }
    return 0;
}

static int upload_room(const upload_req_t *q, uint64_t good, reply_t *r) {
    struct statfs sf;
    uint64_t need = q->size - good, have = upload_part_size(q->part);
    if (statfs(q->parent, &sf) != 0 || sf.f_bsize <= 0) return 0;
    /* Phần của tệp dở sắp được ghi đè đã chiếm chỗ rồi. */
    uint64_t avail = (sf.f_bavail > 0 ? (uint64_t)sf.f_bavail * (uint64_t)sf.f_bsize : 0) + (have > good ? have - good : 0);
    if (need <= avail) return 0;
    reply_fail(r, "no_space", "need %llu bytes, free %llu bytes", (unsigned long long)need, (unsigned long long)avail);
    reply_int(r, "need", (long long)need);
    reply_int(r, "free", (long long)avail);
    reply_int(r, "missing", (long long)(need - avail));
    return -1;
}

/* Đã đủ byte: đặt ngày, đổi tên vào chỗ. Tên đã có mà không được phép thay thì thêm số, không bao giờ đè lên tệp người dùng chưa được hỏi. */
static int upload_finish(upload_req_t *q) {
    (void)chmod(q->part, 0644);
    if (q->mtime > 0) {
        struct timeval tv[2] = { { (time_t)q->mtime, 0 }, { (time_t)q->mtime, 0 } };
        (void)utimes(q->part, tv);
    }
    struct stat st;
    int rc = 0, e = 0;
    pthread_mutex_lock(&g_upload_finish);
    snprintf(q->final, sizeof q->final, "%s", q->target);
    if (!q->replace && lstat(q->target, &st) == 0 && files_unique_path(q->parent, files_base_name(q->target), 0, q->final, sizeof q->final) != 0) { rc = -1; e = EEXIST; }
    if (rc == 0 && files_safe_rename(q->part, q->final) != 0) { rc = -1; e = errno; }
    pthread_mutex_unlock(&g_upload_finish);
    if (rc == 0) files_fsync_parent(q->final);
    errno = e;
    return rc;
}

/* Nhận một đoạn. *good tăng theo phần đã nằm trên đĩa. Trả 0 xong, 1 đứt mạng hoặc bị thay, -1 lỗi đĩa (errno). */
static int upload_receive(int fd, int f, upload_t *u, unsigned turn, const unsigned char *extra, size_t extra_len, uint64_t *left, uint64_t *good) {
    unsigned char *buf = malloc(UPLOAD_BUF);
    if (!buf) { errno = ENOMEM; return -1; }
    uint64_t unsynced = 0;
    int rc = 0, e = 0;
    while (*left && rc == 0) {
        size_t want = *left < UPLOAD_BUF ? (size_t)*left : UPLOAD_BUF, have = 0;
        uint64_t end = mono_ms() + UPLOAD_IDLE_MS;
        while (have < want) {
            if (extra_len) {
                size_t n = extra_len < want - have ? extra_len : want - have;
                memcpy(buf + have, extra, n);
                extra += n; extra_len -= n; have += n;
                continue;
            }
            if (!upload_current(u, turn) || mono_ms() >= end) { rc = 1; break; }
            if (!wait_read(fd, 250)) continue;
            ssize_t n = recv(fd, buf + have, want - have, 0);
            if (n < 0 && errno == EINTR) continue;
            if (n <= 0) { rc = 1; break; }
            have += (size_t)n;
            end = mono_ms() + UPLOAD_IDLE_MS;
        }
        size_t done = 0;
        while (done < have) {
            ssize_t n = write(f, buf + done, have - done);
            if (n < 0 && errno == EINTR) continue;
            if (n <= 0) { e = n < 0 ? errno : ENOSPC; rc = -1; break; }
            done += (size_t)n;
        }
        *good += done; *left -= done; unsynced += done;
        if (rc >= 0 && unsynced >= FILES_FSYNC_EVERY) {
            if (files_fsync_fd(f) != 0) { e = errno; rc = -1; }
            unsynced = 0;
        }
    }
    if (rc >= 0 && unsynced && files_fsync_fd(f) != 0) { e = errno; rc = -1; }
    free(buf);
    errno = e;
    return rc;
}

static void upload_put(int fd, upload_req_t *q, upload_t *u, unsigned turn, uint64_t body_len, const unsigned char *extra, size_t extra_len) {
    reply_t r;
    reply_init(&r);
    uint64_t good = u->good, left = body_len;
    if (q->at != good || body_len > q->size - good) {
        upload_leave(u, good, 0);
        drain_body(fd, left - extra_len);
        reply_fail(&r, q->at != good ? "wrong_offset" : "bad_request", "expected %llu", (unsigned long long)good);
        reply_int(&r, "got", (long long)good);
        send_text_reply(fd, &r);
        return;
    }
    if (upload_room(q, good, &r) != 0) {
        upload_leave(u, good, 0);
        drain_body(fd, left - extra_len);
        send_text_reply(fd, &r);
        return;
    }
    struct stat st;
    int f = open(q->part, O_WRONLY | O_CREAT | O_NOFOLLOW, 0644), rc = -1;
    if (f >= 0 && fstat(f, &st) == 0 && S_ISREG(st.st_mode) && ((uint64_t)st.st_size == good || ftruncate(f, (off_t)good) == 0) && lseek(f, (off_t)good, SEEK_SET) >= 0) {
        files_tune_socket(fd, SO_RCVBUF);
        rc = upload_receive(fd, f, u, turn, extra, extra_len, &left, &good);
        extra_len = 0;
    }
    int e = errno;
    if (f >= 0 && close(f) != 0 && rc == 0) { rc = -1; e = errno; }
    if (rc == 1) { upload_leave(u, good, 0); reply_free(&r); return; }
    int over = 0;
    if (rc == 0 && good == q->size) {
        if (upload_finish(q) == 0) over = 1;
        else { rc = -1; e = errno; }
    }
    upload_leave(u, good, over);
    if (rc != 0) {
        drain_body(fd, left > extra_len ? left - extra_len : 0);
        reply_fail(&r, files_errno_code(e), "%s", strerror(e));
        reply_int(&r, "got", (long long)good);
    } else {
        reply_raw(&r, "OK");
        reply_int(&r, "got", (long long)good);
        if (over) { reply_int(&r, "done", 1); reply_str(&r, "path", q->final); }
    }
    send_text_reply(fd, &r);
}

/* POST /upload?op=where|put|drop&path=…&size=…&mtime=…&id=…&at=…&how=keep|replace */
static void handle_upload(int fd, const char *query, uint64_t body_len, const unsigned char *extra, size_t extra_len) {
    char op[8];
    if (extra_len > body_len) extra_len = (size_t)body_len;
    upload_req_t *q = calloc(1, sizeof *q);
    if (!q) { http_error(fd, 500, "Internal Server Error"); return; }
    reply_t r;
    reply_init(&r);
    if (!query_value(query, "op", op, sizeof op) || (strcmp(op, "where") && strcmp(op, "put") && strcmp(op, "drop"))) (void)reply_fail(&r, "bad_request", "op=where|put|drop");
    else if (upload_parse(query, q, &r) == 0) {
        unsigned turn = 0;
        upload_t *u = upload_enter(q->part, q->who, &turn);
        struct stat st;
        if (!u) (void)reply_fail(&r, "upload_busy", "another device is uploading this file");
        else if (!strcmp(op, "put")) { reply_free(&r); upload_put(fd, q, u, turn, body_len, extra, extra_len); free(q); return; }
        else if (!strcmp(op, "drop")) {
            int rc = unlink(q->part), e = errno;
            upload_leave(u, 0, 1);
            if (rc != 0 && e != ENOENT) (void)reply_fail(&r, files_errno_code(e), "%s", strerror(e));
            else reply_raw(&r, "OK");
        } else {
            uint64_t good = u->good;
            int full = upload_room(q, good, &r);
            upload_leave(u, good, 0);
            if (!full) { reply_raw(&r, "OK"); reply_int(&r, "got", (long long)good); reply_int(&r, "exists", lstat(q->target, &st) == 0); }
        }
    }
    free(q);
    drain_body(fd, body_len - extra_len);
    send_text_reply(fd, &r);
}

/* ── Tải một tệp về điện thoại ──────────────────────────────────────────────
 * Trình duyệt chỉ tải về được bằng GET, mà GET không mang X-PSVH theo được. Trang xin một vé bằng POST (đủ mọi kiểm tra), rồi mở /file/<vé>/<tên>. */
#define TICKETS   16
#define TICKET_MS (30u * 60u * 1000u)
typedef struct { char key[33]; char path[FILES_PATH_MAX]; uint64_t until; } ticket_t;
static ticket_t g_tickets[TICKETS];
static pthread_mutex_t g_ticket_lock = PTHREAD_MUTEX_INITIALIZER;

static void ticket_random(unsigned char *out, size_t n) {
#ifdef PSVH_HOST
    arc4random_buf(out, n);
#else
    int fd = open("/dev/urandom", O_RDONLY);
    size_t got = 0;
    while (fd >= 0 && got < n) {
        ssize_t k = read(fd, out + got, n - got);
        if (k <= 0) break;
        got += (size_t)k;
    }
    if (fd >= 0) close(fd);
    if (got < n) memset(out, 0, n); /* không có số ngẫu nhiên thì không phát vé */
#endif
}

static void handle_ticket(int fd, const char *query) {
    reply_t r;
    reply_init(&r);
    char *text = malloc(FILES_PATH_MAX * 3), *path = malloc(FILES_PATH_MAX);
    struct stat st;
    unsigned char raw[16];
    static const unsigned char none[16];
    if (!text || !path) (void)reply_fail(&r, "memory", "out of memory");
    else if (!query_value(query, "path", text, FILES_PATH_MAX * 3) || files_normalize_path(text, path, FILES_PATH_MAX) != 0) (void)reply_fail(&r, "bad_path", "path");
    else if (stat(path, &st) != 0) (void)reply_fail(&r, "missing", "the file is not there");
    else if (!S_ISREG(st.st_mode)) (void)reply_fail(&r, "not_file", "not a regular file");
    else {
        ticket_random(raw, sizeof raw);
        if (!memcmp(raw, none, sizeof raw)) (void)reply_fail(&r, "io", "no random numbers");
        else {
            pthread_mutex_lock(&g_ticket_lock);
            ticket_t *t = &g_tickets[0];
            for (int i = 1; i < TICKETS; i++) if (g_tickets[i].until < t->until) t = &g_tickets[i];
            for (size_t i = 0; i < sizeof raw; i++) snprintf(t->key + i * 2, 3, "%02x", raw[i]);
            snprintf(t->path, sizeof t->path, "%s", path);
            t->until = mono_ms() + TICKET_MS;
            reply_raw(&r, "OK");
            reply_str(&r, "ticket", t->key);
            reply_int(&r, "size", (long long)st.st_size);
            pthread_mutex_unlock(&g_ticket_lock);
        }
    }
    free(text); free(path);
    send_text_reply(fd, &r);
}

/* "bytes=a-b", "bytes=a-". 1 = dùng được. */
static int parse_range(const char *text, uint64_t size, uint64_t *from, uint64_t *to) {
    char a[24], b[24];
    if (strncmp(text, "bytes=", 6) != 0) return 0;
    text += 6;
    size_t n = strcspn(text, "-");
    if (!n || n >= sizeof a || text[n] != '-') return 0;
    memcpy(a, text, n); a[n] = 0;
    if (strlen(text + n + 1) >= sizeof b) return 0;
    snprintf(b, sizeof b, "%s", text + n + 1);
    if (!parse_uint(a, from) || *from >= size) return 0;
    *to = size - 1;
    if (b[0] && (!parse_uint(b, to) || *to < *from)) return 0;
    if (*to >= size) *to = size - 1;
    return 1;
}

static void handle_file(int fd, const char *rest, const char *head) {
    char *path = malloc(FILES_PATH_MAX);
    int found = 0;
    pthread_mutex_lock(&g_ticket_lock);
    for (int i = 0; path && !found && i < TICKETS; i++) {
        ticket_t *t = &g_tickets[i];
        if (!t->key[0] || t->until < mono_ms() || strncmp(rest, t->key, 32) != 0 || (rest[32] && rest[32] != '/')) continue;
        snprintf(path, FILES_PATH_MAX, "%s", t->path);
        t->until = mono_ms() + TICKET_MS;
        found = 1;
    }
    pthread_mutex_unlock(&g_ticket_lock);
    struct stat st;
    int f = found ? open(path, O_RDONLY) : -1;
    if (f < 0 || fstat(f, &st) != 0 || !S_ISREG(st.st_mode)) { if (f >= 0) close(f); free(path); http_error(fd, 404, "Not Found"); return; }
    uint64_t size = (uint64_t)st.st_size, from = 0, to = size ? size - 1 : 0;
    char range[64];
    int part = header_value(head, "Range", range, sizeof range) && parse_range(range, size, &from, &to);
    uint64_t left = size ? to - from + 1 : 0;

    /* Tên tệp theo RFC 5987: mọi byte ngoài chữ và số đều mã hoá. */
    char name[800];
    size_t at = 0;
    for (const unsigned char *p = (const unsigned char *)files_base_name(path); *p && at + 4 < sizeof name; p++) at += (size_t)snprintf(name + at, sizeof name - at, isalnum(*p) || *p == '.' || *p == '-' || *p == '_' ? "%c" : "%%%02X", *p);
    char *h = malloc(2048);
    unsigned char *buf = malloc(256 * 1024);
    int n = 0;
    if (h) {
        n = snprintf(h, 2048, "HTTP/1.1 %s\r\nContent-Type: application/octet-stream\r\nX-Content-Type-Options: nosniff\r\nContent-Disposition: attachment; filename*=UTF-8''%s\r\nCache-Control: no-store\r\nAccept-Ranges: bytes\r\nContent-Length: %llu\r\n",
                     part ? "206 Partial Content" : "200 OK", name, (unsigned long long)left);
        if (part && n > 0 && n < 1900) n += snprintf(h + n, 2048 - (size_t)n, "Content-Range: bytes %llu-%llu/%llu\r\n", (unsigned long long)from, (unsigned long long)to, (unsigned long long)size);
        if (n > 0 && n < 2000) n += snprintf(h + n, 2048 - (size_t)n, "Connection: close\r\n\r\n");
    }
    /* Điện thoại ghi chậm hoặc đang hỏi người dùng lưu vào đâu: đợi lâu hơn các trang thường. */
    struct timeval tv = { 120, 0 };
    (void)setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof tv);
    files_tune_socket(fd, SO_SNDBUF);
    if (h && buf && n > 0 && n < 2048 && lseek(f, (off_t)from, SEEK_SET) >= 0 && send_all_page(fd, h, (size_t)n) == 0) {
        while (left) {
            ssize_t got = read(f, buf, left < 256 * 1024 ? (size_t)left : 256 * 1024);
            if (got < 0 && errno == EINTR) continue;
            if (got <= 0 || send_all_page(fd, buf, (size_t)got) != 0) break;
            left -= (uint64_t)got;
        }
    }
    close(f);
    free(h); free(buf); free(path);
}

static int page_api_allow_stream(char *body) {
    char cmd[32]; size_t n = strcspn(body, "\t\r\n"); if (n == 0 || n >= sizeof cmd) return 0; memcpy(cmd, body, n); cmd[n] = 0;
    return !strcmp(cmd, "LIST") || !strcmp(cmd, "EXISTING") || !strcmp(cmd, "JOB_PATHS");
}

static void handle_api(int fd, const char *peer, unsigned char *body, size_t len) {
    char *line = (char *)body; size_t off = strcspn((char *)body, "\r\n");
    if (off < len) { body[off] = 0; off++; while (off < len && (body[off] == '\r' || body[off] == '\n')) off++; }
    else { body[len] = 0; off = len; }
    if (page_api_allow_stream(line)) {
        static const char h[] = "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nConnection: close\r\n\r\n";
        if (send_all_page(fd, h, sizeof h - 1) == 0) (void)files_try_stream_command(fd, line, body + off, len - off);
        return;
    }
    reply_t r; reply_init(&r); int stop = 0; psvh_run_command(line, peer, &r, &stop, 1); reply_raw(&r, "\n");
    if (!r.buf || r.oom) { reply_free(&r); http_error(fd, 500, "Internal Server Error"); return; }
    char h[256]; int n = snprintf(h, sizeof h, "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: %llu\r\nConnection: close\r\n\r\n", (unsigned long long)r.len);
    if (n > 0 && send_all_page(fd, h, (size_t)n) == 0) send_all_page(fd, r.buf, r.len); reply_free(&r);
    if (stop) {
        page_stop();
        psvh_request_stop();
    }
}

static void handle_request(int fd, const char *peer) {
    unsigned char head[PAGE_HEAD_MAX + 1]; size_t got = 0; head[0] = 0; uint64_t deadline = mono_ms() + PAGE_IDLE_MS;
    while (got < PAGE_HEAD_MAX) {
        uint64_t now = mono_ms(); if (now >= deadline || !wait_read(fd, (unsigned)(deadline - now))) { http_error(fd, 408, "Request Timeout"); return; }
        ssize_t n = recv(fd, head + got, PAGE_HEAD_MAX - got, 0); if (n <= 0) return; got += (size_t)n; head[got] = 0;
        if (strstr((char *)head, "\r\n\r\n")) break;
    }
    char *end = strstr((char *)head, "\r\n\r\n"); if (!end) { http_error(fd, 431, "Request Header Fields Too Large"); return; }
    size_t head_len = (size_t)(end + 4 - (char *)head), extra = got - head_len;
    char method[16], target[4096], version[16]; if (sscanf((char *)head, "%15s %4095s %15s", method, target, version) != 3) { http_error(fd, 400, "Bad Request"); return; }
    char host[256], origin[512], token[32]; header_value((char *)head, "Host", host, sizeof host); header_value((char *)head, "Origin", origin, sizeof origin); header_value((char *)head, "X-PSVH", token, sizeof token);
    pthread_mutex_lock(&g_page.lock); int lan = g_page.lan; pthread_mutex_unlock(&g_page.lock);
    if (!host_allowed(host, lan) || !origin_allowed(origin, host)) { http_error(fd, 403, "Forbidden"); return; }
    if (!strcasecmp(method, "OPTIONS")) { http_error(fd, 405, "Method Not Allowed"); return; }
    int is_post = !strcasecmp(method, "POST");
    if (is_post && strcmp(token, "1") != 0) { http_error(fd, 403, "Forbidden"); return; }
    if (strcasecmp(method, "GET") && !is_post) { http_error(fd, 405, "Method Not Allowed"); return; }
    uint64_t body_len = 0; if (is_post) { char cl[64]; if (!header_value((char *)head, "Content-Length", cl, sizeof cl) || !parse_uint(cl, &body_len)) { http_error(fd, 411, "Length Required"); return; } size_t limit = !strncmp(target, "/upload?", 8) ? UPLOAD_CHUNK_MAX : !strncmp(target, "/inbox/", 7) ? PAGE_INBOX_MAX : PAGE_API_MAX; if (body_len > limit) { http_error(fd, 413, "Payload Too Large"); return; } }
    /* Đoạn tải lên đi thẳng ra đĩa, không gom vào bộ nhớ. */
    if (is_post && !strncmp(target, "/upload?", 8)) { handle_upload(fd, target + 8, body_len, head + head_len, extra); return; }
    if (is_post && !strncmp(target, "/ticket?", 8)) { handle_ticket(fd, target + 8); return; }
    unsigned char *body = NULL; if (is_post) { body = malloc((size_t)body_len + 2); if (!body) { http_error(fd, 500, "Internal Server Error"); return; } if (extra > body_len) extra = (size_t)body_len; memcpy(body, head + head_len, extra); if (extra < body_len && read_exact_page(fd, body + extra, (size_t)body_len - extra) != 0) { free(body); http_error(fd, 408, "Request Timeout"); return; } body[body_len] = 0; }
    if (!is_post) {
        if (!strcmp(target, "/") || !strncmp(target, "/?", 2)) send_asset(fd, "index.html", 0);
        else if (!strncmp(target, "/file/", 6)) handle_file(fd, target + 6, (char *)head);
        else if (!strcmp(target, "/page.css")) send_asset(fd, "page.css", 0);
        else if (!strcmp(target, "/page.js")) send_asset(fd, "page.js", 0);
        else if (!strcmp(target, "/mark.png")) send_asset(fd, "mark.png", 1);
        else if (!strncmp(target, "/text/", 6) && !strchr(target + 6, '?')) { char name[128], asset[160]; if (decode_path_component(target + 6, name, sizeof name) == 0 && strstr(name, ".json") && snprintf(asset, sizeof asset, "text/%s", name) > 0) send_asset(fd, asset, 0); else http_error(fd, 404, "Not Found"); }
        else if (!strncmp(target, "/icon/pkg?path=", 15)) { char path[1024], norm[1024]; snprintf(path, sizeof path, "%s", target + 15); percent_decode(path); if (path[0] && files_normalize_path(path, norm, sizeof norm) == 0) send_package_icon(fd, norm); else http_error(fd, 404, "Not Found"); }
        else if (!strncmp(target, "/icon/", 6)) {
            char id[32];
            const char *query = strchr(target + 6, '?');
            size_t id_len = query ? (size_t)(query - (target + 6)) : strlen(target + 6);
            if (id_len == 0 || id_len >= sizeof id) http_error(fd, 404, "Not Found");
            else {
                memcpy(id, target + 6, id_len);
                id[id_len] = 0;
                char decoded[32];
                if (decode_path_component(id, decoded, sizeof decoded) == 0) send_icon(fd, decoded); else http_error(fd, 404, "Not Found");
            }
        }
        else http_error(fd, 404, "Not Found");
        return;
    }
    if (!strncmp(target, "/api", 4) && (!target[4] || target[4] == '?')) handle_api(fd, peer, body, (size_t)body_len);
    else if (!strncmp(target, "/inbox/", 7)) {
        char name[256]; snprintf(name, sizeof name, "%s", target + 7); char *q = strchr(name, '?'); if (q) *q = 0;
        percent_decode(name); if (!name[0] || strchr(name, '/') || strchr(name, '\\') || !strcmp(name, ".") || !strcmp(name, "..") || strlen(name) >= 200) { free(body); http_error(fd, 400, "Bad Request"); return; }
        char path[512], tmp[560]; snprintf(path, sizeof path, "%s/inbox/%s", PSVH_DATA, name); int n_tmp = snprintf(tmp, sizeof tmp, "%s.tmp.%ld.%u", path, (long)getpid(), page_temp_id()); if (n_tmp <= 0 || (size_t)n_tmp >= sizeof tmp) { free(body); http_error(fd, 500, "Internal Server Error"); return; } int f = open(tmp, O_WRONLY | O_CREAT | O_EXCL, 0600); if (f < 0 || write(f, body, (size_t)body_len) != (ssize_t)body_len || fsync(f) != 0 || close(f) != 0 || rename(tmp, path) != 0) { if (f >= 0) close(f); unlink(tmp); free(body); http_error(fd, 500, "Internal Server Error"); return; }
        reply_t r; reply_init(&r); reply_raw(&r, "OK"); reply_str(&r, "path", path); reply_raw(&r, "\n"); char h[256]; int n = snprintf(h, sizeof h, "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: %llu\r\nConnection: close\r\n\r\n", (unsigned long long)r.len); if (n > 0) { send_all_page(fd, h, (size_t)n); send_all_page(fd, r.buf, r.len); } reply_free(&r);
    } else http_error(fd, 404, "Not Found");
    free(body);
}

static int page_open_listener(int lan) {
    int fd = socket(AF_INET, SOCK_STREAM, 0); if (fd < 0) return -1; int yes = 1; setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof yes);
    struct sockaddr_in at; memset(&at, 0, sizeof at); at.sin_family = AF_INET; at.sin_addr.s_addr = htonl(lan ? INADDR_ANY : INADDR_LOOPBACK); at.sin_port = htons((uint16_t)psvh_page_port());
    if (bind(fd, (struct sockaddr *)&at, sizeof at) != 0 || listen(fd, 32) != 0) { int e = errno; close(fd); errno = e; return -1; }
    fcntl(fd, F_SETFL, fcntl(fd, F_GETFL, 0) | O_NONBLOCK); return fd;
}

typedef struct { int fd; char peer[INET_ADDRSTRLEN]; } page_client_t;
static void *page_client(void *arg) { page_client_t c = *(page_client_t *)arg; free(arg); name_thread("psvh-page-client"); struct timeval tv = { 15, 0 }; setsockopt(c.fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof tv); handle_request(c.fd, c.peer); shutdown(c.fd, SHUT_WR); close(c.fd); pthread_mutex_lock(&g_page.lock); g_page.active--; pthread_cond_broadcast(&g_page.cv); pthread_mutex_unlock(&g_page.lock); return NULL; }

static void *page_worker(void *arg) {
    (void)arg;
    name_thread("psvh-page");
    page_load_settings();
    uint64_t broken_since = 0;
    for (;;) {
        pthread_mutex_lock(&g_page.lock); int stop = g_page.stop, rebind = g_page.rebind, lan = g_page.lan; g_page.rebind = 0; int old = g_page.listener; pthread_mutex_unlock(&g_page.lock);
        if (stop) break;
        if (old < 0 || rebind) { if (old >= 0) close(old); int fd = page_open_listener(lan); pthread_mutex_lock(&g_page.lock); g_page.listener = fd; pthread_mutex_unlock(&g_page.lock); if (fd < 0) nap_ms(500); continue; }
        struct pollfd p = { old, POLLIN, 0 };
        int n = poll(&p, 1, 250);
        rest_tick();
        if (n < 0 ? errno != EINTR : n > 0 && !(p.revents & POLLIN)) {
            if (!broken_since) broken_since = mono_ms();
            if (mono_ms() - broken_since > 5000) {
                close(old);
                pthread_mutex_lock(&g_page.lock);
                if (g_page.listener == old) g_page.listener = -1;
                pthread_mutex_unlock(&g_page.lock);
                broken_since = 0;
            }
            nap_ms(100);
            continue;
        }
        if (n <= 0) continue;
        broken_since = 0;
        if (!(p.revents & POLLIN)) continue;
        pthread_mutex_lock(&g_page.lock);
        int full = g_page.active >= PAGE_CONNECTIONS;
        pthread_mutex_unlock(&g_page.lock);
        if (full) { nap_ms(10); continue; }
        struct sockaddr_in from; socklen_t sn = sizeof from; int fd = accept(old, (struct sockaddr *)&from, &sn); if (fd < 0) continue;
        int flags = fcntl(fd, F_GETFL, 0);
        if (flags >= 0) (void)fcntl(fd, F_SETFL, flags & ~O_NONBLOCK);
        pthread_mutex_lock(&g_page.lock); if (g_page.active >= PAGE_CONNECTIONS) { pthread_mutex_unlock(&g_page.lock); http_error(fd, 503, "Service Unavailable"); close(fd); continue; } g_page.active++; pthread_mutex_unlock(&g_page.lock);
        page_client_t *c = calloc(1, sizeof *c); if (!c) { pthread_mutex_lock(&g_page.lock); g_page.active--; pthread_mutex_unlock(&g_page.lock); close(fd); continue; } c->fd = fd; inet_ntop(AF_INET, &from.sin_addr, c->peer, sizeof c->peer); pthread_t t; if (start_thread(&t, page_client, c) != 0) { free(c); close(fd); pthread_mutex_lock(&g_page.lock); g_page.active--; pthread_mutex_unlock(&g_page.lock); }
    }
    pthread_mutex_lock(&g_page.lock); if (g_page.listener >= 0) { close(g_page.listener); g_page.listener = -1; } pthread_mutex_unlock(&g_page.lock); return NULL;
}

void page_start(void) { page_load_settings(); pthread_mutex_lock(&g_page.lock); if (!g_page.thread) { g_page.stop = 0; if (start_thread(&g_page.thread, page_worker, NULL) != 0) g_page.thread = 0; } pthread_mutex_unlock(&g_page.lock); }
void page_stop(void) { pthread_mutex_lock(&g_page.lock); g_page.stop = 1; if (g_page.listener >= 0) { close(g_page.listener); g_page.listener = -1; } pthread_mutex_unlock(&g_page.lock); }

static void page_address(char *out, size_t cap, int lan) {
    if (!lan) { out[0] = 0; return; }
    struct ifaddrs *ifs = NULL;
    if (getifaddrs(&ifs) == 0) { for (struct ifaddrs *i = ifs; i; i = i->ifa_next) if (i->ifa_addr && i->ifa_addr->sa_family == AF_INET) { struct sockaddr_in *a = (struct sockaddr_in *)i->ifa_addr; if (ntohl(a->sin_addr.s_addr) != INADDR_LOOPBACK) { char ip[64]; if (inet_ntop(AF_INET, &a->sin_addr, ip, sizeof ip)) { snprintf(out, cap, "%s:%d", ip, psvh_page_port()); freeifaddrs(ifs); return; } } } freeifaddrs(ifs); }
    snprintf(out, cap, "127.0.0.1:%d", psvh_page_port());
}

int page_status(reply_t *r) {
    pthread_mutex_lock(&g_page.lock);
    int lan = g_page.lan;
    int tile = g_page.tile;
    pthread_mutex_unlock(&g_page.lock);
    int busy = 0;
    int failed = 0;
    char state[16] = "off";
    char error[64] = "";
    tile_state(&busy, &failed, state, sizeof state, error, sizeof error);
    reply_raw(r, "OK");
    reply_int(r, "port", psvh_page_port());
    reply_int(r, "lan", lan);
    char address[128];
    page_address(address, sizeof address, lan);
    reply_str(r, "address", address);
    page_address(address, sizeof address, 1);
    address[strcspn(address, ":")] = 0;
    reply_str(r, "ip", strcmp(address, "127.0.0.1") ? address : "");
    reply_int(r, "tile", tile);
    reply_str(r, "tile_state", busy ? (!strcmp(state, "removing") ? "removing" : "adding") : (failed ? "failed" : state));
    reply_str(r, "tile_error", error);
    return 0;
}

int page_set_option(const char *what, const char *value, reply_t *r) {
    int on; if (!value || (strcmp(value, "on") && strcmp(value, "off"))) return reply_fail(r, "bad_value", "PAGE option must be on or off"); on = !strcmp(value, "on");
    pthread_mutex_lock(&g_page.lock);
    int old_tile = g_page.tile, old_lan = g_page.lan, old_rebind = g_page.rebind;
    if (!strcmp(what, "tile")) g_page.tile = on;
    else if (!strcmp(what, "lan")) { if (g_page.lan != on) { g_page.lan = on; g_page.rebind = 1; } }
    else { pthread_mutex_unlock(&g_page.lock); return reply_fail(r, "bad_value", "unknown PAGE option"); }
    int rc = page_save_settings_locked();
    if (rc != 0) { g_page.tile = old_tile; g_page.lan = old_lan; g_page.rebind = old_rebind; }
    pthread_mutex_unlock(&g_page.lock);
    if (rc != 0) return reply_fail(r, "write_failed", "could not save page settings");
    if (!strcmp(what, "tile")) tile_request(on, (uint16_t)psvh_page_port());
    return page_status(r);
}

int page_append_log(const char *text, reply_t *r) {
    if (!text || strlen(text) > 2048 || strchr(text, '\r') || strchr(text, '\n')) return reply_fail(r, "bad_text", "PAGE_LOG text is one line");
    pthread_mutex_lock(&g_page.lock);
    char old[65537]; int n = read_small_file(PSVH_DATA "/page.log", old, sizeof old); if (n < 0) n = 0; size_t oldlen = (size_t)n, add = strlen(text); size_t keep = oldlen + add + 1; if (keep > 65536) { size_t drop = keep - 65536; if (drop >= oldlen) oldlen = 0; else { memmove(old, old + drop, oldlen - drop); oldlen -= drop; } }
    char *buf = malloc(oldlen + add + 2); if (!buf) { pthread_mutex_unlock(&g_page.lock); return reply_fail(r, "memory", "out of memory"); } memcpy(buf, old, oldlen); memcpy(buf + oldlen, text, add); buf[oldlen + add] = '\n'; int rc = write_atomic_page(PSVH_DATA "/page.log", buf, oldlen + add + 1); free(buf); pthread_mutex_unlock(&g_page.lock); if (rc != 0) return reply_fail(r, "write_failed", "could not write page log"); reply_raw(r, "OK"); return 0;
}

int page_tile_setting(void) { pthread_mutex_lock(&g_page.lock); int value = g_page.tile; pthread_mutex_unlock(&g_page.lock); return value; }
void page_auto_disable_tile(void) { pthread_mutex_lock(&g_page.lock); if (g_page.tile) { g_page.tile = 0; (void)page_save_settings_locked(); } pthread_mutex_unlock(&g_page.lock); }

static int page_connect_loader(int fd, const struct sockaddr_in *address) {
    int flags = fcntl(fd, F_GETFL, 0);
    if (flags < 0 || fcntl(fd, F_SETFL, flags | O_NONBLOCK) != 0) return -1;
    int rc = connect(fd, (const struct sockaddr *)address, sizeof *address);
    if (rc != 0 && errno != EINPROGRESS) { (void)fcntl(fd, F_SETFL, flags); return -1; }
    if (rc != 0) {
        struct pollfd p = { fd, POLLOUT, 0 };
        do rc = poll(&p, 1, 5000); while (rc < 0 && errno == EINTR);
        if (rc <= 0 || !(p.revents & POLLOUT)) { (void)fcntl(fd, F_SETFL, flags); return -1; }
        int error = 0; socklen_t size = sizeof error;
        if (getsockopt(fd, SOL_SOCKET, SO_ERROR, &error, &size) != 0 || error != 0) { (void)fcntl(fd, F_SETFL, flags); return -1; }
    }
    if (fcntl(fd, F_SETFL, flags) != 0) return -1;
    struct timeval send_timeout = { 5, 0 };
    (void)setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &send_timeout, sizeof send_timeout);
    return 0;
}

int page_payload_run(const char *path, reply_t *r) {
    char norm[1024];
    struct stat st;
    if (!path || files_normalize_path(path, norm, sizeof norm) != 0 || stat(norm, &st) != 0)
        return reply_fail(r, "missing", "payload is missing");
    const char *base = files_base_name(norm);
    size_t bl = strlen(base);
    if (bl < 4 || (strcasecmp(base + bl - 4, ".elf") && strcasecmp(base + bl - 4, ".bin")) || strstr(base, "psviethoa-helper"))
        return reply_fail(r, "not_elf", "not an ELF payload");
    if (!S_ISREG(st.st_mode) || st.st_size <= 0 || st.st_size > 128 * 1024 * 1024)
        return reply_fail(r, "too_big", "payload is empty or too large");

    int f = open(norm, O_RDONLY);
    if (f < 0) return reply_fail(r, "missing", "payload is missing");
    unsigned char magic[4];
    if (read(f, magic, sizeof magic) != (ssize_t)sizeof magic || memcmp(magic, "\x7f" "ELF", sizeof magic) != 0) {
        close(f);
        return reply_fail(r, "not_elf", "not an ELF payload");
    }
    if (lseek(f, 0, SEEK_SET) < 0) { close(f); return reply_fail(r, "missing", "payload could not be read"); }

    int s = socket(AF_INET, SOCK_STREAM, 0);
    if (s < 0) { close(f); return reply_fail(r, "no_loader", "ELF loader is not listening"); }
    struct sockaddr_in address = { .sin_family = AF_INET, .sin_port = htons((uint16_t)page_loader_port()) };
    (void)inet_pton(AF_INET, "127.0.0.1", &address.sin_addr);
    if (page_connect_loader(s, &address) != 0) {
        close(s); close(f);
        return reply_fail(r, "no_loader", "ELF loader is not listening");
    }

    unsigned char buf[64 * 1024];
    ssize_t n;
    uint64_t total = 0;
    while ((n = read(f, buf, sizeof buf)) > 0) {
        if (send_all_page(s, buf, (size_t)n) != 0) {
            close(s); close(f);
            return reply_fail(r, "loader_refused", "ELF loader stopped accepting data");
        }
        total += (uint64_t)n;
    }
    if (n < 0) {
        close(s); close(f);
        return reply_fail(r, "missing", "payload could not be read");
    }
    shutdown(s, SHUT_WR);
    close(s);
    close(f);
    reply_raw(r, "OK");
    reply_int(r, "bytes", (long long)total);
    return 0;
}

/* PKG_INFO chỉ đọc phần đầu có giới hạn. Nhận dạng CNT và các trường tên/phiên bản mà trình cài cục bộ dùng. */
int cmd_pkg_info(int argc, char **argv, reply_t *r) {
    if (argc < 2) return reply_fail(r, "missing", "PKG_INFO <path>");
    struct stat st; if (stat(argv[1], &st) != 0 || !S_ISREG(st.st_mode)) return reply_fail(r, "missing", "package is missing");
    int fd = open(argv[1], O_RDONLY);
    if (fd < 0) return reply_fail(r, "missing", "package is missing");
    psvh_package_info_t info;
    int valid = read_package(fd, (uint64_t)st.st_size, &info);
    close(fd);
    if (valid != 0) return reply_fail(r, "bad_package", "not a package");
    char name[256] = "";
    char version[64] = "";
    uint64_t param_at = 0, param_size = 0;
    unsigned char *param = NULL;
    if (package_entry(argv[1], &info, (uint64_t)st.st_size, info.ps4 ? 0x1000 : 0x2000, &param_at, &param_size) == 0 && package_entry_read(argv[1], param_at, param_size, &param) == 0) {
        if (info.ps4) {
            save_sfo_text(param, (size_t)param_size, "TITLE", name, sizeof name);
            save_sfo_text(param, (size_t)param_size, "APP_VER", version, sizeof version);
        } else {
            json_find_string((char *)param, "titleName", name, sizeof name);
            json_find_string((char *)param, "contentVersion", version, sizeof version);
        }
        free(param);
    }
    if (!name[0]) title_display_name(info.title, name, sizeof name);
    if (!name[0]) snprintf(name, sizeof name, "%s", info.title);
    int has_icon = info.icon_size != 0;
    reply_raw(r, "OK");
    reply_str(r, "kind", !strcmp(info.folder, "addcont") ? "addon" : !strcmp(info.folder, "patch") ? "patch" : "app");
    reply_str(r, "platform", info.ps4 ? "ps4" : "ps5");
    reply_str(r, "title", info.title);
    if (!strcmp(info.folder, "addcont")) reply_str(r, "label", info.label);
    reply_str(r, "content_id", info.content_id);
    reply_str(r, "name", name);
    reply_str(r, "version", version);
    reply_int(r, "size", (long long)st.st_size);
    reply_int(r, "icon", has_icon ? 1 : 0);
    return 0;
}
