/* Đăng nhập PSN giả cho một người dùng của máy: một số game và vài mục của PS5 chỉ mở khi tài khoản đã đăng nhập PSN. Không gửi gì tới Sony. PS5 dùng những gì vừa ghi sau khi
 * khởi động lại.
 *
 * Ba chỗ cùng nói rằng người này đã đăng nhập: 22 mục registry trong ô tài khoản của họ, config.dat (bản sao các mục đó trong thư mục của họ) và np/auth.dat (phiên đăng nhập, có chữ
 * ký). np-fake-signin của earthonion là nơi đầu tiên làm việc này; nó không ghi giấy phép nên không có gì của nó nằm trong kho này. Riêng auth.dat thì không tự tạo được nếu không có
 * khoá của Sony: ứng dụng lấy đúng tệp mẫu trong kho của tác giả khi người dùng bấm, so mã băm rồi đưa vào inbox.
 * Khác công cụ đó ở ba điểm, mỗi điểm từng gây lỗi cho người dùng của nó:
 *   - chỉ ghi ô của người được chọn. Nó ghi cả ô số 1, là của một người khác;
 *   - sửa đúng các trường cần thiết trong config.dat của máy (16 KB trên PS5). Nó ghi đè bằng mẫu 8 KB của PS4;
 *   - giữ bản sao của mọi thứ sắp đổi, đọc lại sau khi ghi, hỏng thì trả lại ngay, và trả lại được khi người dùng đổi ý. Đăng nhập thật thì không bao giờ đụng tới.
 *
 * Danh sách mục registry và cách sao lưu: ps5upload (payload/src/profile.c, phantomptr, GPL-3.0). Giá trị, chỗ của từng mục trong config.dat và việc giữ tệp của máy: tom-ps5-usbnet
 * (src/profile.c, wujiezero, GPL-3.0-or-later). Chỉ ghi ô của người được chọn, mục "tự đăng nhập" bị từ chối cũng không sao: PS5HomeScreenManager (src/sysredirect.c, lazyboy6791,
 * GPL-3.0).
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"
#include "accounts.h"
#include "files.h"
#include "../third_party/ftpsrv/sha256.h"

#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

typedef int (*get_int_fn)(int, int *);
typedef int (*set_int_fn)(int, int);
typedef int (*set_str_fn)(int, const void *, size_t);
int sceRegMgrGetStr(int key, char *out, size_t cap);

#define FAKE_DAY  "1983-04-12"
#define FAKE_HASH "c671869772769bf7c63617e7c1110e6acc48b4ff06af1eddcebf7372e6ffb7ed"
enum { ID = 1, ADDRESS, COUNTRY, LANGUAGE, LOCALE }; /* mục chữ theo từng người, từng máy; còn lại là chữ cố định */
/* Mục registry ở ô số 1 (ô thứ n cộng thêm (n - 1) * 65536), chỗ của nó trong config.dat, bề rộng đúng của mục chữ (0 = số nguyên), và giá trị khi đã đăng nhập. */
static const struct { int base, at, width, fill, number; const char *text; } ITEMS[] = {
    { 125830656, 0x0108, 65, ADDRESS, 0, NULL },   /* địa chỉ đăng nhập */
    { 125874188, 0x01AD, 17, ID, 0, NULL },        /* online ID */
    { 125874183, 0x0177, 17, 0, 0, "np" },         /* môi trường PSN */
    { 125874190, 0x01BE, 3, COUNTRY, 0, NULL },
    { 125874191, 0x01C1, 6, LANGUAGE, 0, NULL },
    { 125874192, 0x01C7, 36, LOCALE, 0, NULL },
    { 125874189, 0x1100, 65, ADDRESS, 0, NULL },   /* np id */
    { 125874193, 0x1141, 11, 0, 0, FAKE_DAY },     /* ngày sinh: mọi công cụ dùng ngày này, nên nó cũng là dấu của đăng nhập giả */
    { 125874195, 0x114C, 65, 0, 0, FAKE_HASH },
    { 125830144, 0x0048, 0, 0, 0, NULL },          /* tự đăng nhập: nhiều máy không cho đọc và ghi, thiếu nó vẫn được */
    { 125831424, 0x004C, 0, 0, 943, NULL },        /* thứ tự đăng nhập gần nhất */
    { 125831168, 0x0050, 0, 0, 6, NULL },          /* cờ đăng nhập */
    { 125832960, 0x005C, 0, 0, 2, NULL },          /* trạng thái người dùng */
    { 125874194, 0x01F4, 0, 0, 38, NULL },         /* tuổi */
    { 125874185, 0x01F8, 0, 0, 2, NULL },          /* loại tài khoản */
    { 125874186, 0x01FC, 0, 0, 0, NULL },          /* người lớn, khi ngoại tuyến */
    { 125830912, 0x00A4, 0, 0, -1537, NULL }, { 125831936, 0x00B4, 0, 0, 136, NULL }, { 125832704, 0x00D0, 0, 0, -1, NULL },
    { 125882625, 0x00D4, 0, 0, 2, NULL }, { 125854723, 0x00DC, 0, 0, 51, NULL }, { 125833216, 0x00F4, 0, 0, -1, NULL }, /* thông báo, bạn bè, phiên bản tạo */
};
#define ITEM_COUNT   (sizeof ITEMS / sizeof ITEMS[0])
#define ITEM_MAX     65
#define SLOT_KEY(slot, base) ((base) + ((slot) - 1) * 65536)
#define AUTO_LOGIN   125830144
#define ONLINE_ID    125874188
#define BIRTHDAY     125874193
#define HASH         125874195

#define KEEP_DIR     PSVH_DATA "/signin"
#define HALF         ".psvh"       /* đuôi của tệp đang ghi dở */
#define INBOX        PSVH_DATA "/inbox/"
#define FILE_MAX     (64 * 1024)
#define TEXT_MAX     (2 * 2 * FILE_MAX + 16 * 1024)
#define AUTH_SIZE    1200
/* Tệp phiên duy nhất đã được kiểm: np-fake-signin, commit dcc8b68, template/auth.dat. Tệp khác (kể cả tệp trong bản phát hành 1.5, ký bằng khoá trống) thì PS5 không nhận. */
#define SESSION_HASH "7c31d24af6aa7682325c091087fe78db75f1debed2fd15494a872e33b4b73ca8"
#define SESSION_KEPT PSVH_DATA "/signin/session.dat"
#define CONFIG_SIZE  (16 * 1024)   /* cỡ của PS5; chỉ dùng khi máy chưa có tệp */
#define CONFIG_LEAST (0x114C + 65) /* ngắn hơn thì không chứa đủ các trường */
#define CONFIG_NAME  0x04          /* tên người dùng, 17 byte */
#define CONFIG_ID    0x100         /* mã tài khoản, 8 byte */
#define HEADER       "psviethoa-signin 1\n"
#define END_SIZE     21            /* "end " + 16 số + xuống dòng */

static void *symbol(const char *name) { return dlsym(RTLD_DEFAULT, name); }

static int get_int(int key, int *value) {
    get_int_fn get = (get_int_fn)symbol("sceRegMgrGetInt");
    return get && get(key, value) >= 0;
}

/* out phải dài hơn width một byte: máy không tự kết thúc chuỗi khi nó đầy. */
static int get_str(int key, char *out, int width) {
    memset(out, 0, (size_t)width + 1);
    return sceRegMgrGetStr(key, out, (size_t)width) >= 0;
}

/* ── Chữ thập lục phân ──────────────────────────────────────────────────── */

static void add_hex(reply_t *b, const unsigned char *p, size_t n) {
    for (size_t i = 0; i < n; i++) reply_raw(b, "%02x", p[i]);
}

/* Số byte đọc được tới hết dòng; -1 khi có ký tự lạ hoặc quá dài. */
static long from_hex(const char *s, unsigned char *out, size_t cap) {
    size_t n = 0;
    for (; *s && *s != '\n'; s += 2, n++) {
        int v[2];
        for (int i = 0; i < 2; i++) {
            char c = s[i];
            v[i] = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
            if (v[i] < 0) return -1;
        }
        if (n >= cap) return -1;
        out[n] = (unsigned char)(v[0] << 4 | v[1]);
    }
    return (long)n;
}

/* ── Hai tệp của người dùng ─────────────────────────────────── */

static const char *const FILE_NAME[2] = { "np/auth.dat", "config.dat" };

static void user_file(uint32_t uid, int which, char *out, size_t cap) { snprintf(out, cap, "/system_data/priv/home/%08x/%s", (unsigned)uid, FILE_NAME[which]); }
static void kept_file(uint32_t uid, const char *ext, char *out, size_t cap) { snprintf(out, cap, KEEP_DIR "/%08x.%s", (unsigned)uid, ext); }

/* Trọn một tệp: số byte, -1 khi không có tệp, -2 khi có mà không đọc được hoặc lớn bất thường. */
static long read_whole(const char *path, unsigned char *buf, size_t cap) {
    struct stat st;
    int fd = open(path, O_RDONLY | O_NOFOLLOW | O_NONBLOCK); /* NONBLOCK: một ống FIFO trong inbox không được giữ khoá Sony mãi */
    if (fd < 0) return errno == ENOENT || errno == ENOTDIR ? -1 : -2;
    size_t total = 0;
    int ok = fstat(fd, &st) == 0 && S_ISREG(st.st_mode);
    while (ok && total < cap) {
        ssize_t n = read(fd, buf + total, cap - total);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) {
            ok = n == 0;
            break;
        }
        total += (size_t)n;
    }
    close(fd);
    return ok && total < cap ? (long)total : -2;
}

/* Thư mục của người dùng thì máy tạo sẵn; np/ chỉ có khi họ từng đăng nhập. */
static void make_folders(uint32_t uid) {
    char dir[96];
    snprintf(dir, sizeof dir, "/system_data/priv/home/%08x", (unsigned)uid);
    mkdir(dir, 0755);
    strcat(dir, "/np");
    mkdir(dir, 0755);
}

/* Ghi qua tệp tạm rồi đổi tên: mất điện giữa chừng thì tệp cũ còn nguyên. Giữ quyền và chủ của tệp đang có. */
static int write_whole(const char *path, const void *data, size_t n, mode_t mode) {
    char tmp[160];
    struct stat st;
    snprintf(tmp, sizeof tmp, "%s" HALF, path);
    int there = stat(path, &st) == 0, fd = open(tmp, O_WRONLY | O_CREAT | O_TRUNC | O_NOFOLLOW, mode);
    if (fd < 0) return -1;
    size_t done = 0;
    while (done < n) {
        ssize_t w = write(fd, (const char *)data + done, n - done);
        if (w < 0 && errno == EINTR) continue;
        if (w <= 0) break;
        done += (size_t)w;
    }
    int ok = done == n && fchmod(fd, there ? st.st_mode & 07777 : mode) == 0;
    if (ok && there) ok = fchown(fd, st.st_uid, st.st_gid) == 0;
    ok = ok && files_fsync_fd(fd) == 0;
    ok = close(fd) == 0 && ok;
    if (ok && safe_rename(tmp, path) == 0) {
        files_fsync_parent(path);
        return 0;
    }
    unlink(tmp);
    return -1;
}

/* ── Bản sao ────────────────────────────────────────────────────────────── */

/* Một ô tài khoản, mỗi mục một dòng: "i <ô> <mục> <đọc được> <số>" hoặc "s <ô> <mục> <đọc được> <hex>". */
static void add_rows(reply_t *b, int slot) {
    for (size_t i = 0; i < ITEM_COUNT; i++) {
        int key = SLOT_KEY(slot, ITEMS[i].base), v = 0;
        char text[ITEM_MAX + 1];
        if (ITEMS[i].width == 0) {
            int ok = get_int(key, &v);
            reply_raw(b, "i %d %d %d %d\n", slot, ITEMS[i].base, ok, ok ? v : 0);
        } else {
            int ok = get_str(key, text, ITEMS[i].width);
            reply_raw(b, "s %d %d %d ", slot, ITEMS[i].base, ok);
            add_hex(b, (const unsigned char *)text, (size_t)ITEMS[i].width);
            reply_raw(b, "\n");
        }
    }
}

/* FNV-1a 64 bit: nhận ra một bản sao bị cắt cụt, bị rỗng giữa chừng hay bị sửa. */
static unsigned long long sum_of(const char *p, size_t n) {
    unsigned long long h = 14695981039346656037ULL;
    while (n--) h = (h ^ (unsigned char)*p++) * 1099511628211ULL;
    return h;
}

/* Mọi thứ sắp bị ghi đè, lúc này. Dòng cuối là tổng kiểm của phần trên nó. */
static int snapshot(reply_t *b, uint32_t uid, int slot) {
    unsigned char *buf = malloc(FILE_MAX);
    int rc = buf ? 0 : -1;
    reply_raw(b, HEADER "uid %08x\nslot %d\n", (unsigned)uid, slot);
    add_rows(b, slot);
    for (int which = 0; rc == 0 && which < 2; which++) {
        char path[96];
        user_file(uid, which, path, sizeof path);
        long n = read_whole(path, buf, FILE_MAX);
        if (n == -2) rc = -1;
        reply_raw(b, "f %d %d ", which, n >= 0);
        if (n > 0) add_hex(b, buf, (size_t)n);
        reply_raw(b, "\n");
    }
    if (!b->oom) reply_raw(b, "end %016llx\n", sum_of(b->buf, b->len));
    free(buf);
    return rc == 0 && !b->oom ? 0 : -1;
}

/* Bản sao đã giữ của người này, NULL khi không có hoặc không còn nguyên (*broken = 1). Người gọi giải phóng. */
static char *kept_copy(uint32_t uid, int slot, int *broken) {
    char path[96], want[64];
    kept_file(uid, "bak", path, sizeof path);
    struct stat st;
    *broken = 0;
    if (stat(path, &st) != 0) return NULL;
    char *text = malloc(TEXT_MAX);
    int n = (text ? read_small_file(path, text, TEXT_MAX) : -1) - END_SIZE;
    snprintf(want, sizeof want, HEADER "uid %08x\nslot %d\n", (unsigned)uid, slot);
    if (n > 0 && strncmp(text, want, strlen(want)) == 0) {
        snprintf(want, sizeof want, "end %016llx\n", sum_of(text, (size_t)n));
        if (strcmp(text + n, want) == 0) return text;
    }
    *broken = 1;
    free(text);
    return NULL;
}

/* Đếm thứ không trả được, và nhớ thứ đầu tiên để nói cho người dùng. untouched: chưa bắt đầu, vì không ghi được dấu. */
typedef struct { int count; char first[48]; int untouched; } refused_t;

static void refuse(refused_t *no, const char *what, int rc) {
    if (no->count++) return;
    if (rc) snprintf(no->first, sizeof no->first, "%s: 0x%08x", what, (unsigned)rc);
    else snprintf(no->first, sizeof no->first, "%s", what);
}

static void refuse_item(refused_t *no, int key, int rc) {
    char name[16];
    snprintf(name, sizeof name, "%d", key);
    refuse(no, name, rc);
}

/* Trả một ô tài khoản về như trong bản sao. Mục ngày đó không đọc được (máy chưa từng đặt) mà giờ có giá trị thì về rỗng.
 * Hai thứ bị từ chối cũng không sao: mục đó, và "tự đăng nhập" (nhiều máy không cho helper ghi, còn PS5 thì tự đổi nó). */
static void put_rows(const char *text, int slot, refused_t *no) {
    set_int_fn set_int = (set_int_fn)symbol("sceRegMgrSetInt");
    set_str_fn set_str = (set_str_fn)symbol("sceRegMgrSetStr");
    for (const char *line = text; line && *line; line = strchr(line, '\n'), line = line ? line + 1 : NULL) {
        int row_slot = 0, base = 0, ok = 0, used = 0;
        if ((line[0] != 'i' && line[0] != 's') || sscanf(line + 1, " %d %d %d%n", &row_slot, &base, &ok, &used) < 3 || row_slot != slot) continue;
        size_t i = 0;
        while (i < ITEM_COUNT && ITEMS[i].base != base) i++; /* chỉ ghi những mục của bảng trên, dù tệp nói gì */
        if (i == ITEM_COUNT || (line[0] == 'i') != (ITEMS[i].width == 0)) continue;
        const char *value = line + 1 + used + 1;
        int key = SLOT_KEY(slot, base), v = 0, rc = -1;
        char old[ITEM_MAX + 1];
        if (ITEMS[i].width == 0) {
            int want = ok ? (int)strtol(value, NULL, 10) : 0, there = get_int(key, &v);
            if (there ? v == want : !ok) continue;
            if (set_int) rc = set_int(key, want);
        } else {
            unsigned char want[ITEM_MAX + 1] = {0};
            if (from_hex(value, want, (size_t)ITEMS[i].width) != ITEMS[i].width) continue;
            int there = get_str(key, old, ITEMS[i].width);
            if (there ? memcmp(old, want, (size_t)ITEMS[i].width) == 0 : !ok) continue;
            if (set_str) rc = set_str(key, want, (size_t)ITEMS[i].width);
        }
        if (rc != 0 && ok && base != AUTO_LOGIN) refuse_item(no, key, rc);
    }
}

/* config.dat còn chứa cài đặt của người dùng, có thể đã đổi từ ngày đăng nhập: chỉ trả các trường lượt đăng nhập đã ghi. Tệp hiện tại mất hay không còn dùng được thì trả cả tệp. */
static int put_config(const char *path, const unsigned char *kept, size_t n) {
    unsigned char *now = calloc(1, FILE_MAX);
    if (!now) return -1;
    long have = read_whole(path, now, FILE_MAX);
    int rc;
    if (have < CONFIG_LEAST || n < CONFIG_LEAST) rc = write_whole(path, kept, n, 0644);
    else {
        memcpy(now + CONFIG_ID, kept + CONFIG_ID, 8);
        for (size_t i = 0; i < ITEM_COUNT; i++) memcpy(now + ITEMS[i].at, kept + ITEMS[i].at, ITEMS[i].width ? (size_t)ITEMS[i].width : 4);
        rc = write_whole(path, now, (size_t)have, 0644);
    }
    free(now);
    return rc;
}

/* Trả hai tệp về như trong bản sao; tệp ngày đó chưa có thì xoá. */
static void put_files(const char *text, uint32_t uid, refused_t *no) {
    unsigned char *data = malloc(FILE_MAX);
    if (!data) refuse(no, "memory", 0);
    for (const char *line = text; data && line && *line; line = strchr(line, '\n'), line = line ? line + 1 : NULL) {
        int which = -1, there = 0, used = 0;
        if (line[0] != 'f' || sscanf(line + 1, " %d %d%n", &which, &there, &used) < 2 || which < 0 || which > 1) continue;
        char path[96], left[104];
        user_file(uid, which, path, sizeof path);
        snprintf(left, sizeof left, "%s" HALF, path); /* tệp tạm của một lần ghi bị mất điện */
        unlink(left);
        if (!there) {
            if (unlink(path) == 0) files_fsync_parent(path);
            else if (errno != ENOENT && errno != ENOTDIR) refuse(no, FILE_NAME[which], 0);
            continue;
        }
        make_folders(uid);
        long n = from_hex(line + 1 + used + 1, data, FILE_MAX);
        if (n < 0 || (which == 1 ? put_config(path, data, (size_t)n) : write_whole(path, data, (size_t)n, 0644)) != 0) refuse(no, FILE_NAME[which], 0);
    }
    free(data);
}

/* ── Dấu của lượt gần nhất ──────────────────────────────────────────────── */

/* what: "busy" đang ghi hoặc trả lại dở, "on" đã ghi xong, "undo" đã trả lại xong. Hai lượt sau chỉ có tác dụng khi máy khởi động lại.
 * live: PS5 đã khởi động cùng những gì từng ghi, tức là đang dùng chúng: trả lại xong thì còn phải khởi động lại lần nữa.
 * auth, id: tổng kiểm của auth.dat và online ID đã ghi, để sau này nhận ra chúng còn là của mình hay người dùng đã có tài khoản thật. */
typedef struct { char what[8]; int live; long long boot, uptime, run; unsigned long long auth; char id[17]; } mark_t;

/* Một lệnh SIGNIN: ai, ô nào, và những gì còn giữ từ lượt trước. */
typedef struct { uint32_t uid; int slot, damaged; char *copy; mark_t mark; } past_t;

/* Lượt chạy này của helper. */
static long long this_run(void) {
    static long long id;
    if (!id) id = (long long)time(NULL) * 65536 + getpid() % 65536;
    return id;
}

static long long boot_time(void) { return (long long)time(NULL) - (long long)uptime_seconds(); }

/* Cùng một lượt chạy của helper thì chưa: nó sống qua chế độ nghỉ, lúc mà giờ khởi động tính ra cũng lệch đi. Helper khác thì xem máy chạy ít lâu hơn lúc đó không, hoặc giờ khởi động có
 * lệch hơn một lần chỉnh đồng hồ không (khởi động lại rồi jailbreak lại luôn lâu hơn thế). */
static int restarted(const mark_t *m) {
    if (m->run == this_run()) return 0;
    long long off = boot_time() - m->boot;
    return (long long)uptime_seconds() + 5 < m->uptime || off > 20 || off < -20;
}

static int is(const mark_t *m, const char *what) { return strcmp(m->what, what) == 0; }

static void mark_read(uint32_t uid, mark_t *m) {
    char path[96], text[192];
    memset(m, 0, sizeof *m);
    kept_file(uid, "run", path, sizeof path);
    if (read_small_file(path, text, sizeof text) <= 0 || sscanf(text, "%7s %d %lld %lld %lld %llx %16s", m->what, &m->live, &m->boot, &m->uptime, &m->run, &m->auth, m->id) != 7) memset(m, 0, sizeof *m);
}

/* Dấu trong bộ nhớ chỉ đổi khi dấu trên đĩa đã đổi. */
static int mark_set(past_t *p, const char *what) {
    char path[96], text[192];
    mark_t m = p->mark;
    if (m.what[0] && restarted(&m)) m.live = !is(&m, "undo");
    snprintf(m.what, sizeof m.what, "%s", what);
    m.boot = boot_time();
    m.uptime = (long long)uptime_seconds();
    m.run = this_run();
    if (!m.id[0]) strcpy(m.id, "-");
    kept_file(p->uid, "run", path, sizeof path);
    int n = snprintf(text, sizeof text, "%s %d %lld %lld %lld %llx %s\n", m.what, m.live, m.boot, m.uptime, m.run, m.auth, m.id);
    if (write_whole(path, text, (size_t)n, 0600) != 0) return -1;
    p->mark = m;
    return 0;
}

static void mark_clear(past_t *p) {
    char path[96];
    kept_file(p->uid, "run", path, sizeof path);
    if (unlink(path) == 0) files_fsync_parent(path);
    memset(&p->mark, 0, sizeof p->mark);
}

/* ── Trên máy lúc này ───────────────────────────────────────────────────── */

static int online_id(const past_t *p, char *id) { return get_str(SLOT_KEY(p->slot, ONLINE_ID), id, 17); }

static int signed_in(const past_t *p) {
    char path[96], id[ITEM_MAX + 1];
    struct stat st;
    user_file(p->uid, 0, path, sizeof path);
    return stat(path, &st) == 0 && st.st_size > 0 && online_id(p, id) && id[0];
}

/* Ngày sinh và mã băm của tệp mẫu: mọi công cụ đăng nhập giả ghi cùng hai giá trị này, tài khoản thật thì không bao giờ có cả hai. */
static int is_fake(const past_t *p) {
    char day[ITEM_MAX + 1], hash[ITEM_MAX + 1];
    return get_str(SLOT_KEY(p->slot, BIRTHDAY), day, 11) && strcmp(day, FAKE_DAY) == 0 && get_str(SLOT_KEY(p->slot, HASH), hash, 65) && strcmp(hash, FAKE_HASH) == 0;
}

/* Ô này mang một tài khoản PSN thật (đang đăng nhập hay đã đăng xuất). Chỉ hỏi khi không còn bản sao nào. */
static int real_account(const past_t *p) {
    char id[ITEM_MAX + 1];
    return online_id(p, id) && id[0] && !is_fake(p);
}

/* Tổng kiểm của auth.dat; 0 khi không có. */
static unsigned long long auth_sum(const past_t *p, unsigned char *buf, long *size) {
    char path[96];
    user_file(p->uid, 0, path, sizeof path);
    *size = read_whole(path, buf, FILE_MAX);
    return *size > 0 ? sum_of((const char *)buf, (size_t)*size) : 0;
}

static int copy_has(const char *copy, const char *row, const unsigned char *value, size_t n) {
    reply_t b;
    reply_init(&b);
    reply_raw(&b, "\n%s", row);
    add_hex(&b, value, n);
    reply_raw(&b, "\n");
    int has = b.oom || strstr(copy, b.buf) != NULL;
    reply_free(&b);
    return has;
}

/* Mục chữ này đang mang một giá trị lạ: không phải cái đã ghi, cũng không phải cái trong bản sao. Rỗng thì không tính: máy có thể tự xoá khi bỏ lượt đăng nhập giả. */
static int is_foreign(const past_t *p, int base, int width, const char *ours) {
    char now[ITEM_MAX + 1], row[48];
    snprintf(row, sizeof row, "s %d %d 1 ", p->slot, base);
    return get_str(SLOT_KEY(p->slot, base), now, width) && now[0] && strcmp(now, ours) != 0 && !copy_has(p->copy, row, (const unsigned char *)now, (size_t)width);
}

/* Từ ngày đó người này đã có tài khoản PSN thật. Xét cả ngày sinh và mã băm, vì online ID thật có thể trùng với tên trên máy, và đăng xuất rồi thì không còn auth.dat để so. */
static int became_real(const past_t *p) {
    long n = 0;
    if (is_foreign(p, ONLINE_ID, 17, p->mark.id) || is_foreign(p, BIRTHDAY, 11, FAKE_DAY) || is_foreign(p, HASH, 65, FAKE_HASH)) return 1;
    unsigned char *auth = malloc(FILE_MAX);
    if (!auth) return 0;
    unsigned long long sum = auth_sum(p, auth, &n);
    int real = n == -2 || (n > 0 && sum != p->mark.auth && !copy_has(p->copy, "f 0 1 ", auth, (size_t)n));
    free(auth);
    return real;
}

/* ── Lịch sử ────────────────────────────────────────────────────────────── */

/* Cất bản sao không còn dùng sang tên khác: vẫn tìm lại được bằng tay, nhưng không lệnh nào dùng tới nữa. */
static void put_away(past_t *p, const char *ext) {
    char from[96], to[96];
    kept_file(p->uid, "bak", from, sizeof from);
    kept_file(p->uid, ext, to, sizeof to);
    if (safe_rename(from, to) != 0) unlink(from);
    files_fsync_parent(from);
    free(p->copy);
    p->copy = NULL;
}

/* Đọc những gì còn giữ, và bỏ những gì không còn đúng. Sau hàm này, còn bản sao nghĩa là những gì đang có trên máy vẫn là của lượt đăng nhập giả ấy, và trả lại được. */
static void recall(past_t *p) {
    mark_read(p->uid, &p->mark);
    p->copy = kept_copy(p->uid, p->slot, &p->damaged);
    if (p->copy && is(&p->mark, "undo")) put_away(p, "done"); /* mất điện ngay trước khi cất */
    if (p->copy && !p->mark.what[0]) {
        if (!is_fake(p)) put_away(p, "old"); /* mất điện trước khi đổi thứ đầu tiên, hoặc ngay trước khi cất */
        else { /* chỉ dấu bị mất: những gì đang có là của mình */
            long n;
            unsigned char *auth = malloc(FILE_MAX);
            p->mark.auth = auth ? auth_sum(p, auth, &n) : 0;
            free(auth);
            char id[ITEM_MAX + 1];
            if (online_id(p, id)) snprintf(p->mark.id, sizeof p->mark.id, "%.16s", id);
        }
    }
    if (p->copy && became_real(p)) {
        plog("signin: %08x in slot %d: has a PSN account of its own now, the kept copy is set aside", (unsigned)p->uid, p->slot);
        put_away(p, "old");
    }
    if (!p->copy && p->mark.what[0] && !is(&p->mark, "undo")) {
        if (is(&p->mark, "busy")) plog("signin: %08x in slot %d: cut off, and there is no copy to put back", (unsigned)p->uid, p->slot);
        mark_clear(p);
    }
}

/* Trả lại mọi thứ như trong bản sao. Dấu "busy" đứng đó tới khi xong hẳn, và bản sao chỉ được cất đi sau cùng: mất điện giữa chừng hay máy từ chối một mục thì lần hỏi sau làm tiếp.
 * Không ghi được dấu thì không bắt đầu. */
static void put_back(past_t *p, refused_t *no) {
    memset(no, 0, sizeof *no);
    if (!is(&p->mark, "busy") && mark_set(p, "busy") != 0) {
        refuse(no, "the disk of the PS5", 0);
        no->untouched = 1;
        return;
    }
    put_rows(p->copy, p->slot, no);
    put_files(p->copy, p->uid, no);
    plog("signin: %08x in slot %d: put back%s%s", (unsigned)p->uid, p->slot, no->count ? " except for " : "", no->first);
    if (no->count) return;
    if (restarted(&p->mark)) p->mark.live = 1; /* máy đã khởi động cùng những gì ghi dở */
    if (!p->mark.live || mark_set(p, "undo") != 0) mark_clear(p);
    put_away(p, "done");
}

/* none: chưa đăng nhập. restart: đã ghi hoặc đã trả lại, chờ khởi động lại. on: đang đăng nhập giả. real: đăng nhập thật. lost: đã khởi động lại mà máy không giữ. partly: máy chưa cho trả lại
 * hết. */
static int reply_state(past_t *p, reply_t *r) {
    int in = signed_in(p), again = p->mark.what[0] && restarted(&p->mark);
    const char *state = p->copy && is(&p->mark, "busy") ? "partly" : in && !p->copy && !is_fake(p) ? "real" : p->mark.what[0] && !again ? "restart" : in ? "on" : p->copy ? "lost" : "none";
    reply_raw(r, "OK");
    reply_str(r, "state", state);
    reply_hex(r, "uid", p->uid, 8);
    reply_int(r, "backup", p->copy != NULL);
    reply_int(r, "linked", !in && !p->copy && real_account(p));
    if (strcmp(state, "restart") == 0) reply_int(r, "undone", is(&p->mark, "undo"));
    if (is(&p->mark, "undo") && again) mark_clear(p);
    return 0;
}

/* ── Ghi ────────────────────────────────────────────────────────────────── */

/* Nước, ngôn ngữ, vùng theo số ngôn ngữ hệ thống của Sony (0 = tiếng Nhật ... 29 = tiếng Indonesia). */
static const char REGION[][12] = { "jp ja ja-JP", "us en en-US", "fr fr fr-FR", "es es es-ES", "de de de-DE", "it it it-IT", "nl nl nl-NL", "pt pt pt-PT", "ru ru ru-RU", "kr ko ko-KR",
    "tw zh zh-TW", "cn zh zh-CN", "fi fi fi-FI", "se sv sv-SE", "dk da da-DK", "no no no-NO", "pl pl pl-PL", "br pt pt-BR", "gb en en-GB", "tr tr tr-TR", "mx es es-MX", "sa ar ar-SA",
    "ca fr fr-CA", "cz cs cs-CZ", "hu hu hu-HU", "gr el el-GR", "ro ro ro-RO", "th th th-TH", "vn vi vi-VN", "id id id-ID" };

typedef struct { char name[17], id[17], address[65], country[3], language[6], locale[36]; } who_t;

static void who_is(const char *name, who_t *w) {
    typedef int (*param_fn)(int, int *);
    param_fn param = (param_fn)symbol("sceSystemServiceParamGetInt");
    int language = 1;
    if (!param || param(1, &language) != 0 || language < 0 || language >= (int)(sizeof REGION / sizeof REGION[0])) language = 1;
    memset(w, 0, sizeof *w);
    snprintf(w->name, sizeof w->name, "%.16s", name);
    /* Online ID chỉ có chữ, số, gạch nối và gạch dưới, từ 3 tới 16 ký tự; tên trên máy thường đã vậy. */
    size_t n = 0;
    for (; w->name[n]; n++) {
        char c = w->name[n];
        w->id[n] = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' ? c : '_';
    }
    while (n < 3) w->id[n++] = '_';
    sscanf(REGION[language], "%2s %5s %35s", w->country, w->language, w->locale);
    snprintf(w->address, sizeof w->address, "%s@a8.%s.np.playstation.net", w->id, w->country);
}

static const char *text_of(size_t i, const who_t *w) {
    switch (ITEMS[i].fill) {
        case ID: return w->id;
        case ADDRESS: return w->address;
        case COUNTRY: return w->country;
        case LANGUAGE: return w->language;
        case LOCALE: return w->locale;
        default: return ITEMS[i].text;
    }
}

static void put32(unsigned char *p, int v) { for (int i = 0; i < 4; i++) p[i] = (unsigned char)((unsigned)v >> (8 * i)); }

static void put_text(unsigned char *p, const char *text, int width) {
    memset(p, 0, (size_t)width);
    for (int i = 0; i < width - 1 && text[i]; i++) p[i] = (unsigned char)text[i];
}

/* config.dat của máy với đúng các trường của lượt đăng nhập; phần còn lại là cài đặt của người dùng và giữ nguyên từng byte. */
static int write_config(uint32_t uid, uint64_t account, const who_t *w) {
    char path[96];
    unsigned char *c = calloc(1, FILE_MAX);
    if (!c) return -1;
    user_file(uid, 1, path, sizeof path);
    long n = read_whole(path, c, FILE_MAX);
    if (n < CONFIG_LEAST) {
        if (n == -2) { free(c); return -1; }
        memset(c, 0, FILE_MAX);
        n = CONFIG_SIZE;
        put32(c, (int)uid);
        put_text(c + CONFIG_NAME, w->name, 17);
    }
    for (int i = 0; i < 8; i++) c[CONFIG_ID + i] = (unsigned char)(account >> (8 * i));
    for (size_t i = 0; i < ITEM_COUNT; i++) {
        if (ITEMS[i].width) put_text(c + ITEMS[i].at, text_of(i, w), ITEMS[i].width);
        else put32(c + ITEMS[i].at, ITEMS[i].number);
    }
    int rc = write_whole(path, c, (size_t)n, 0644);
    free(c);
    return rc;
}

/* Ghi 22 mục rồi đọc lại. */
static void write_rows(int slot, const who_t *w, refused_t *no) {
    set_int_fn set_int = (set_int_fn)symbol("sceRegMgrSetInt");
    set_str_fn set_str = (set_str_fn)symbol("sceRegMgrSetStr");
    for (size_t i = 0; i < ITEM_COUNT; i++) {
        int key = SLOT_KEY(slot, ITEMS[i].base), rc = -1, same = 0, width = ITEMS[i].width;
        if (width) {
            unsigned char want[ITEM_MAX + 1] = {0};
            char now[ITEM_MAX + 1];
            put_text(want, text_of(i, w), width);
            if (set_str) rc = set_str(key, want, (size_t)width);
            same = get_str(key, now, width) && strcmp(now, (const char *)want) == 0;
        } else {
            int now = 0;
            if (set_int) rc = set_int(key, ITEMS[i].number);
            same = get_int(key, &now) && now == ITEMS[i].number;
        }
        if (!same && ITEMS[i].base != AUTO_LOGIN) refuse_item(no, key, rc);
    }
}

static int not_put_back(const refused_t *no, reply_t *r) {
    return no->untouched ? reply_fail(r, "signin_backup", "nothing was changed: the note about it could not be written") : reply_fail(r, "signin_partly", "%s", no->first);
}

static int is_the_session(const unsigned char *auth) {
    const char *want = SESSION_HASH;
    unsigned char hash[SHA256_BLOCK_SIZE];
    char hex[2 * SHA256_BLOCK_SIZE + 1];
    SHA256_CTX c;
#ifdef PSVH_HOST
    if (getenv("PSVH_SESSION_HASH")) want = getenv("PSVH_SESSION_HASH"); /* bài kiểm tra dùng một tệp bịa ra: tệp thật không có giấy phép nên không nằm trong kho */
#endif
    sha256_init(&c);
    sha256_update(&c, auth, AUTH_SIZE);
    sha256_final(&c, hash);
    for (size_t i = 0; i < sizeof hash; i++) snprintf(hex + 2 * i, 3, "%02x", hash[i]);
    return strcmp(hex, want) == 0;
}

static int sign_in(past_t *p, const char *name, const char *session, reply_t *r) {
    char path[96], id[ITEM_MAX + 1];
    unsigned char auth[AUTH_SIZE + 1];
    uint64_t account = 0;
    who_t w;
    refused_t no = {0}, stuck = {0};
    if (slot_account(p->slot, &account) != 0 || !account) return reply_fail(r, "signin_no_account", "this user has no account id");
    /* Không kèm tệp thì dùng tệp đã giữ từ lần trước: trang trên TV không phải lúc nào cũng lên mạng được. */
    long have = read_whole(*session ? session : SESSION_KEPT, auth, sizeof auth);
    if (!*session && have == -1) return reply_fail(r, "signin_no_session", "no session file is kept yet");
    if (have != AUTH_SIZE || !is_the_session(auth)) return reply_fail(r, "signin_file", "this is not the session file");
    if (!online_id(p, id)) return reply_fail(r, "signin_backup", "the account of this user cannot be read");
    if (signed_in(p) && !p->copy) return reply_fail(r, "signin_already", is_fake(p) ? "signed in by another tool" : "signed in to PSN for real");
    /* Làm lại: trả về như ban đầu đã, rồi bắt đầu từ đó. Bản sao luôn là lúc chưa đăng nhập giả. */
    if (p->copy) put_back(p, &no);
    if (no.count) return not_put_back(&no, r);
    kept_file(p->uid, "bak", path, sizeof path);
    mkdir(KEEP_DIR, 0700);
    if (*session) write_whole(SESSION_KEPT, auth, AUTH_SIZE, 0600);
    if (p->damaged) put_away(p, "old");
    reply_t b;
    reply_init(&b);
    if (snapshot(&b, p->uid, p->slot) == 0 && write_whole(path, b.buf, b.len, 0600) == 0) p->copy = kept_copy(p->uid, p->slot, &p->damaged);
    reply_free(&b);
    who_is(name, &w);
    p->mark.auth = sum_of((const char *)auth, AUTH_SIZE);
    snprintf(p->mark.id, sizeof p->mark.id, "%s", w.id);
    if (!p->copy || mark_set(p, "busy") != 0) {
        unlink(path);
        return reply_fail(r, "signin_backup", "the present state could not be kept");
    }
    make_folders(p->uid);
    user_file(p->uid, 0, path, sizeof path);
    if (write_whole(path, auth, AUTH_SIZE, 0644) != 0) refuse(&no, FILE_NAME[0], 0);
    else if (write_config(p->uid, account, &w) != 0) refuse(&no, FILE_NAME[1], 0);
    else write_rows(p->slot, &w, &no);
    if (!no.count && mark_set(p, "on") != 0) refuse(&no, "the disk of the PS5", 0);
    plog("signin: %08x in slot %d: %s%s", (unsigned)p->uid, p->slot, no.count ? "refused at " : "written, waits for a restart", no.first);
    if (!no.count) return 0;
    put_back(p, &stuck);
    return reply_fail(r, stuck.count ? "signin_partly" : "signin_failed", "%s", stuck.count ? stuck.first : no.first);
}

static int undo(past_t *p, reply_t *r) {
    refused_t no;
    if (!p->copy) return real_account(p) ? reply_fail(r, "signin_already", "this user has a real PSN account") : reply_fail(r, "signin_no_backup", p->damaged ? "the kept copy is damaged" : "no copy is kept for this user");
    put_back(p, &no);
    return no.count ? not_put_back(&no, r) : 0;
}

/* Ô tài khoản của người này, theo mã người dùng ghi trong ô. Máy không cho đọc mã thì theo tên, như lúc kích hoạt. 0: không có. -1: hai người trùng tên nên không biết ô nào của ai. */
static int find_slot(uint32_t uid, const char *name) {
    int slot = slot_by_id(uid);
    if (slot) return slot;
    slot = user_slot(uid);
    return slot < 1 ? 0 : name_is_shared(name) ? -1 : slot;
}

/* SIGNIN <uid> [on [auth.dat trong inbox] | undo] */
int cmd_signin(int argc, char **argv, reply_t *r) {
    uint64_t uid = 0;
    const char *what = argc > 2 ? argv[2] : "", *session = argc > 3 ? argv[3] : "";
    int on = strcmp(what, "on") == 0, back = strcmp(what, "undo") == 0, rc = -1;
    if (argc < 2 || (*what && !on && !back)) return reply_fail(r, "bad_request", "SIGNIN <uid> [on [path]|undo]");
    if (*session && (strncmp(session, INBOX, strlen(INBOX)) != 0 || strchr(session + strlen(INBOX), '/'))) return reply_fail(r, "bad_request", "the session file has to be in the inbox");
    if (!parse_hex(argv[1], 8, &uid) || !uid) reply_fail(r, "no_user", "a user id is 8 hex digits");
    else if (!symbol("sceRegMgrGetInt") || !symbol("sceRegMgrSetInt") || !symbol("sceRegMgrSetStr")) reply_fail(r, "unsupported", "this firmware does not offer the registry calls");
    else if (sony_enter(8000) != 0) reply_fail(r, "busy", "a package is being handed to the console");
    else {
        past_t p = { .uid = (uint32_t)uid };
        refused_t no;
        char name[64] = "";
        p.slot = user_name(p.uid, name, sizeof name) == 0 ? find_slot(p.uid, name) : 0;
        if (p.slot < 1) reply_fail(r, p.slot ? "same_name" : "no_user", "%s", p.slot ? name : "this user has no account slot");
        else {
            recall(&p);
            if (p.copy && is(&p.mark, "busy") && !*what) put_back(&p, &no); /* lần trước dừng giữa chừng: trả lại cho xong */
            rc = on ? sign_in(&p, name, session, r) : back ? undo(&p, r) : 0;
            if (rc == 0) rc = reply_state(&p, r);
        }
        free(p.copy);
        if (*what) sony_leave();
        else sony_leave_now(); /* chỉ hỏi: ứng dụng hỏi lần lượt từng người dùng */
    }
    if (*session) unlink(session); /* mỗi lệnh một tên tệp riêng */
    return rc;
}
