/* Tiện ích chung: dựng câu trả lời, đồng hồ, nhật ký, thông báo, đọc JSON đơn giản.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"

#include <ctype.h>
#include <errno.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <time.h>
#include <unistd.h>

/* ── Câu trả lời ────────────────────────────────────────────────────────── */

void reply_init(reply_t *r) { memset(r, 0, sizeof *r); }

void reply_free(reply_t *r) {
    free(r->buf);
    memset(r, 0, sizeof *r);
}

void reply_reset(reply_t *r) {
    r->len = 0;
    r->oom = 0;
    if (r->buf) r->buf[0] = 0;
}

static int reply_room(reply_t *r, size_t more) {
    if (r->oom) return -1;
    if (r->len + more + 1 <= r->cap) return 0;
    size_t cap = r->cap ? r->cap : 1024;
    while (cap < r->len + more + 1) cap *= 2;
    char *grown = realloc(r->buf, cap);
    if (!grown) {
        r->oom = 1;
        return -1;
    }
    r->buf = grown;
    r->cap = cap;
    return 0;
}

void reply_raw(reply_t *r, const char *fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(NULL, 0, fmt, ap);
    va_end(ap);
    if (n < 0 || reply_room(r, (size_t)n) != 0) return;
    va_start(ap, fmt);
    vsnprintf(r->buf + r->len, r->cap - r->len, fmt, ap);
    va_end(ap);
    r->len += (size_t)n;
}

/* Độ dài ký tự UTF-8 nhiều byte hợp lệ ở đầu s (2–4), 0 khi không hợp lệ. */
static size_t utf8_run(const char *s) {
    const unsigned char *p = (const unsigned char *)s;
    size_t n = p[0] >= 0xC2 && p[0] <= 0xDF ? 2 : (p[0] & 0xF0) == 0xE0 ? 3 : p[0] >= 0xF0 && p[0] <= 0xF4 ? 4 : 0;
    for (size_t i = 1; i < n; i++)
        if ((p[i] & 0xC0) != 0x80) return 0;
    if ((p[0] == 0xE0 && p[1] < 0xA0) || (p[0] == 0xED && p[1] > 0x9F) || (p[0] == 0xF0 && p[1] < 0x90) || (p[0] == 0xF4 && p[1] > 0x8F)) return 0;
    return n;
}

void reply_str(reply_t *r, const char *key, const char *value) {
    static const char hex[] = "0123456789ABCDEF";
    reply_raw(r, "\t%s=", key);
    if (!value) return;
    size_t n = strlen(value), valid = 0;
    if (reply_room(r, n * 3) != 0) return;
    char *out = r->buf + r->len;
    for (size_t i = 0; i < n; i++) {
        unsigned char c = (unsigned char)value[i];
        /* Byte không thuộc một ký tự UTF-8 hợp lệ cũng được mã hoá: tên tệp lạ không được làm hỏng cả câu trả lời. */
        if (c >= 0x80 && i >= valid) valid = i + utf8_run(value + i);
        if (c < 0x20 || c == '%' || c == 0x7f || (c >= 0x80 && i >= valid)) {
            *out++ = '%';
            *out++ = hex[c >> 4];
            *out++ = hex[c & 15];
        } else {
            *out++ = (char)c;
        }
    }
    *out = 0;
    r->len = (size_t)(out - r->buf);
}

void reply_int(reply_t *r, const char *key, long long value) { reply_raw(r, "\t%s=%lld", key, value); }

void reply_hex(reply_t *r, const char *key, unsigned long long value, int digits) {
    reply_raw(r, "\t%s=%0*llx", key, digits, value);
}

int reply_fail(reply_t *r, const char *code, const char *fmt, ...) {
    char text[1024];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(text, sizeof text, fmt, ap);
    va_end(ap);
    reply_reset(r);
    reply_raw(r, "ERR");
    reply_str(r, "error", code);
    reply_str(r, "detail", text);
    return -1;
}

static int hex_digit(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

void percent_decode(char *s) {
    char *out = s;
    while (*s) {
        int hi, lo;
        if (s[0] == '%' && (hi = hex_digit(s[1])) >= 0 && (lo = hex_digit(s[2])) >= 0) {
            *out++ = (char)(hi << 4 | lo);
            s += 3;
        } else {
            *out++ = *s++;
        }
    }
    *out = 0;
}

int parse_hex(const char *text, int digits, uint64_t *value) {
    uint64_t v = 0;
    int n = 0;
    for (; text[n]; n++) {
        int d = hex_digit(text[n]);
        if (d < 0 || n >= digits) return 0;
        v = v << 4 | (uint64_t)d;
    }
    if (n != digits) return 0;
    *value = v;
    return 1;
}

int parse_int(const char *text, long min, long max, long *value) {
    long v = 0;
    if (!text[0]) return 0;
    for (const char *p = text; *p; p++) {
        if (*p < '0' || *p > '9' || v > max / 10) return 0;
        v = v * 10 + (*p - '0');
    }
    if (v < min || v > max) return 0;
    *value = v;
    return 1;
}

/* ── Đồng hồ ────────────────────────────────────────────────────────────── */

uint64_t mono_ms(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    uint64_t ms = (uint64_t)ts.tv_sec * 1000u + (uint64_t)ts.tv_nsec / 1000000u;
    return ms ? ms : 1;
}

void nap_ms(unsigned ms) {
    struct timespec ts = { (time_t)(ms / 1000u), (long)(ms % 1000u) * 1000000L };
    nanosleep(&ts, NULL);
}

double uptime_seconds(void) {
    struct timespec ts;
#ifdef CLOCK_UPTIME
    clock_gettime(CLOCK_UPTIME, &ts);
#else
    clock_gettime(CLOCK_MONOTONIC, &ts);
#endif
    return (double)ts.tv_sec + (double)ts.tv_nsec / 1e9;
}

static uint64_t quiet_until;

void rest_note(unsigned seconds) {
    uint64_t until = mono_ms() + seconds * 1000ull;
    if (until > __atomic_load_n(&quiet_until, __ATOMIC_ACQUIRE)) __atomic_store_n(&quiet_until, until, __ATOMIC_RELEASE);
}

/* Vòng nhận kết nối gọi mỗi 1/4 giây. Trong lúc nghỉ, tiến trình đứng im: đồng hồ đơn điệu dừng (hoặc nhảy một đoạn dài) còn giờ thật chạy tiếp. */
void rest_tick(void) {
    static uint64_t last_mono;
    static time_t last_wall;
    uint64_t now = mono_ms();
    time_t wall = time(NULL);
    if (last_mono) {
        long long mono_s = (long long)(now - last_mono) / 1000, wall_s = (long long)(wall - last_wall);
        if (mono_s > 60 || wall_s - mono_s > 10) {
            plog("helper: the console was asleep; hardware reads wait a minute");
            rest_note(60);
        }
    }
    last_mono = now;
    last_wall = wall;
}

int rest_quiet(void) { return mono_ms() < __atomic_load_n(&quiet_until, __ATOMIC_ACQUIRE); }

/* ── Nhật ký, thông báo ─────────────────────────────────────────────────── */

void plog(const char *fmt, ...) {
    char line[1600];
    char stamp[32];
    time_t now = time(NULL);
    struct tm tmv;
    localtime_r(&now, &tmv);
    strftime(stamp, sizeof stamp, "%H:%M:%S", &tmv);
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(line, sizeof line, fmt, ap);
    va_end(ap);
    fprintf(stderr, "%s %s\n", stamp, line);
}

typedef struct {
    char unused[45];
    char message[3075];
} notification_t;
int sceKernelSendNotificationRequest(int, notification_t *, size_t, int);

void toast(const char *fmt, ...) {
    notification_t *n = calloc(1, sizeof *n);
    if (!n) return;
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(n->message, sizeof n->message, fmt, ap);
    va_end(ap);
    sceKernelSendNotificationRequest(0, n, sizeof *n, 0);
    free(n);
}

int start_thread(pthread_t *t, void *(*fn)(void *), void *arg) {
    pthread_attr_t attr;
    pthread_attr_init(&attr);
    pthread_attr_setstacksize(&attr, 512 * 1024);
    int rc = pthread_create(t, &attr, fn, arg);
    pthread_attr_destroy(&attr);
    if (rc == 0) pthread_detach(*t);
    else errno = rc;
    return rc == 0 ? 0 : -1;
}

void name_thread(const char *name) {
#if defined(SYS_thr_set_name) && !defined(PSVH_HOST)
    (void)syscall(SYS_thr_set_name, -1, name);
#else
    (void)name;
#endif
}

/* ── Đường dẫn, JSON ────────────────────────────────────────────────────── */

int valid_title_id(const char *id) {
    if (!id || strlen(id) != 9) return 0;
    for (int i = 0; i < 4; i++)
        if (!isupper((unsigned char)id[i])) return 0;
    for (int i = 4; i < 9; i++)
        if (!isdigit((unsigned char)id[i])) return 0;
    return 1;
}

/* statfs trả lời cho hệ tệp CHỨA đường dẫn, nên đường dẫn là điểm gắn chỉ khi điểm gắn của hệ tệp ấy chính là nó. */
int mounted_on(const char *path) {
#ifdef PSVH_HOST
    return host_is_mounted(path);
#endif
    struct statfs sb;
    if (!path || !path[0] || statfs(path, &sb) != 0) return 0;
    return strcmp(sb.f_mntonname, path) == 0;
}

int safe_rename(const char *from, const char *to);
int safe_rename(const char *from, const char *to) {
    char dir[1100];
    struct stat a, b;
    const char *slash = strrchr(to, '/');
    if (!slash || (size_t)(slash - to) >= sizeof dir) {
        errno = EINVAL;
        return -1;
    }
    snprintf(dir, sizeof dir, "%.*s", slash == to ? 1 : (int)(slash - to), to);
    if (lstat(from, &a) != 0 || stat(dir, &b) != 0) return -1;
    if (a.st_dev != b.st_dev) {
        errno = EXDEV;
        return -1;
    }
    return rename(from, to);
}

int read_small_file(const char *path, char *buf, size_t cap) {
    int fd = open(path, O_RDONLY | O_NONBLOCK);
    if (fd < 0) return -1;
    size_t got = 0;
    while (got + 1 < cap) {
        ssize_t n = read(fd, buf + got, cap - 1 - got);
        if (n < 0 && errno == EINTR) continue;
        if (n < 0) {
            close(fd);
            return -1;
        }
        if (n == 0) break;
        got += (size_t)n;
    }
    close(fd);
    buf[got] = 0;
    return (int)got;
}

static size_t put_utf8(unsigned cp, char *out, size_t cap) {
    if (cp < 0x80 && cap >= 1) {
        out[0] = (char)cp;
        return 1;
    }
    if (cp < 0x800 && cap >= 2) {
        out[0] = (char)(0xC0 | cp >> 6);
        out[1] = (char)(0x80 | (cp & 0x3F));
        return 2;
    }
    if (cp < 0x10000 && cap >= 3) {
        out[0] = (char)(0xE0 | cp >> 12);
        out[1] = (char)(0x80 | (cp >> 6 & 0x3F));
        out[2] = (char)(0x80 | (cp & 0x3F));
        return 3;
    }
    if (cp < 0x110000 && cap >= 4) {
        out[0] = (char)(0xF0 | cp >> 18);
        out[1] = (char)(0x80 | (cp >> 12 & 0x3F));
        out[2] = (char)(0x80 | (cp >> 6 & 0x3F));
        out[3] = (char)(0x80 | (cp & 0x3F));
        return 4;
    }
    return 0;
}

static int read_u4(const char *p, unsigned *out) {
    unsigned v = 0;
    for (int i = 0; i < 4; i++) {
        int d = hex_digit(p[i]);
        if (d < 0) return -1;
        v = v << 4 | (unsigned)d;
    }
    *out = v;
    return 0;
}

int json_find_string(const char *json, const char *key, char *out, size_t cap) {
    if (!json || !key || !out || cap == 0) return 0;
    out[0] = 0;
    size_t kl = strlen(key);
    for (const char *p = json; (p = strchr(p, '"')) != NULL;) {
        const char *name = ++p;
        while (*p && *p != '"') p += (*p == '\\' && p[1]) ? 2 : 1;
        if (!*p) return 0;
        size_t nl = (size_t)(p - name);
        p++;
        const char *q = p;
        while (isspace((unsigned char)*q)) q++;
        if (*q != ':' || nl != kl || memcmp(name, key, kl) != 0) continue;
        q++;
        while (isspace((unsigned char)*q)) q++;
        if (*q != '"') continue;
        q++;
        size_t n = 0;
        while (*q && *q != '"') {
            if (*q == '\\' && q[1]) {
                q++;
                unsigned cp = 0, low = 0;
                char one[4];
                size_t w = 1;
                switch (*q) {
                    case 'n': one[0] = ' '; break;
                    case 't': one[0] = ' '; break;
                    case 'r': case 'b': case 'f': w = 0; break;
                    case 'u':
                        if (read_u4(q + 1, &cp) != 0) return 0;
                        q += 4;
                        if (cp >= 0xD800 && cp < 0xDC00 && q[1] == '\\' && q[2] == 'u' && read_u4(q + 3, &low) == 0 && low >= 0xDC00 && low < 0xE000) {
                            cp = 0x10000u + ((cp - 0xD800u) << 10) + (low - 0xDC00u);
                            q += 6;
                        }
                        w = put_utf8(cp, one, sizeof one);
                        break;
                    default: one[0] = *q; break;
                }
                q++;
                if (n + w >= cap) break;
                memcpy(out + n, one, w);
                n += w;
            } else {
                if (n + 1 >= cap) break;
                out[n++] = *q++;
            }
        }
        out[n] = 0;
        return 1;
    }
    return 0;
}
