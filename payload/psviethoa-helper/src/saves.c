/* Quản lý save: liệt kê theo người dùng, mở một save (gắn ảnh PFS đã giải mã), ghi lại, đổi chủ, đặt ảnh save khôi phục vào chỗ.
 *
 * Cách mở save, cách giữ an toàn dữ liệu (bản sao, ghi lại qua tệp tạm rồi đổi tên, không bao giờ xoá bản sửa chưa ghi được) và đổi chủ save chuyển từ
 * ps5upload (payload/src/runtime.c, file_compare.c; GPL-3.0-or-later), nơi cách mở save học từ garlic-savemgr của earthonion.
 *
 * Save PS5: /user/home/<uid>/savedata_prospero/<PPSA…>/sdimg_<tên>, khoá niêm phong nằm trong ảnh ở 0x800.
 * Save PS4: /user/home/<uid>/savedata/<CUSA…>/sdimg_<tên>, khoá nằm ở <tên>.bin bên cạnh.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"
#include "accounts.h"
#include "save_owner.h"

#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

#define COPY_DIR    PSVH_DATA "/save_open"   /* bản sao đang mở để sửa, và *.unsaved: bản sửa chưa ghi lại được */
#define VIEW_DIR    PSVH_DATA "/save_view"   /* bản sao chỉ để xem hoặc để đổi chủ: luôn xoá được */
#define MOUNT_POINT PSVH_DATA "/save_mount"
#define INBOX_DIR   PSVH_DATA "/inbox"
#define SFO_IN_SAVE MOUNT_POINT "/sce_sys/param.sfo"
#define TMP_TAIL    ".psvh-tmp"
#define OLD_TAIL    ".psvh-old"              /* bản cũ trong lúc thay cặp ảnh + khoá của save PS4 */
#define WORK_FILE   PSVH_DATA "/owner_work"  /* bản làm việc khi đổi chủ */
#define WORK_KEY    PSVH_DATA "/owner_work.bin"
#define UNDO_FILE   PSVH_DATA "/owner_undo"  /* save nguyên trạng trước khi đổi chủ */
#define JOURNAL     PSVH_DATA "/owner_save"  /* đường dẫn save thật, chỉ có trong lúc save thật đang được thay */

typedef struct {
    uint8_t reserved;
    char *budgetid;
} mount_opt_t;
typedef struct {
    uint8_t dummy;
} umount_opt_t;
int sceFsInitMountSaveDataOpt(mount_opt_t *);
int sceFsMountSaveData(mount_opt_t *, const char *image, const char *mount_point, uint8_t *key);
int sceFsInitUmountSaveDataOpt(umount_opt_t *);
int sceFsUmountSaveData(umount_opt_t *, const char *mount_point, int handle, int ignore);

/* Dấu nội dung 128 bit của một tệp. Thời gian sửa chỉ chính xác tới giây và ảnh PFS có cỡ cố định, nên game lưu trong cùng một giây với lúc mở save thì
 * thời gian và cỡ không đổi; chỉ so nội dung mới biết. Không dùng cho mục đích mật mã. */
typedef struct {
    uint64_t a, b;
} print_t;

/* Trạng thái save đang mở. Mỗi lúc một save. Thứ tự khoá: save_lock trước, sony_lock sau. */
static pthread_mutex_t save_lock = PTHREAD_MUTEX_INITIALIZER;
static struct {
    int    mounted;        /* đã mở (kể cả đã tháo mà chưa ghi lại được) */
    int    unmounted;      /* đã tháo, việc ghi lại còn nợ */
    int    ps4;
    int    read_only;
    int    failures;       /* số lần ghi lại hỏng */
    char   image[1024];    /* ảnh thật */
    char   copy[1024];     /* bản sao đang gắn */
    char   copy_key[1024]; /* PS4: bản sao <tên>.bin */
    char   title[16];      /* game của save, "" khi ảnh ở inbox */
    print_t image_print;   /* nội dung ảnh thật lúc sao ra: chỉ đúng ảnh đó mới được thay khi đóng */
} g;

static int lock_saves(unsigned wait_ms) {
    uint64_t until = mono_ms() + wait_ms;
    while (pthread_mutex_trylock(&save_lock) != 0) {
        if (mono_ms() > until) return -1;
        nap_ms(50);
    }
    return 0;
}

int saves_busy(void) {
    if (lock_saves(3000) != 0) return 1;
    int busy = g.mounted;
    pthread_mutex_unlock(&save_lock);
    return busy;
}

void saves_quiesce(unsigned wait_ms) {
    if (lock_saves(wait_ms) != 0) plog("save: a save was still being written");
}

/* ── Tệp ────────────────────────────────────────────────────────────────── */

static ssize_t read_full(int fd, char *buf, size_t n) {
    size_t got = 0;
    while (got < n) {
        ssize_t r = read(fd, buf + got, n - got);
        if (r < 0 && errno == EINTR) continue;
        if (r < 0) return -1;
        if (r == 0) break;
        got += (size_t)r;
    }
    return (ssize_t)got;
}

static void print_add(print_t *p, const char *buf, size_t n) {
    for (; n > 0; buf += 8, n -= n < 8 ? n : 8) {
        uint64_t w = 0;
        memcpy(&w, buf, n < 8 ? n : 8);
        p->a = (p->a ^ w) * 0x9E3779B97F4A7C15ULL;
        p->a ^= p->a >> 32;
        p->b = (p->b + w) * 0xC2B2AE3D27D4EB4FULL;
        p->b = p->b << 31 | p->b >> 33;
    }
}

#define COPY_CHUNK (256u * 1024u)

/* Sao tệp và (khi print khác NULL) lấy dấu nội dung của bản nguồn trong cùng một lượt đọc. */
static int copy_file(const char *from, const char *to, print_t *print) {
    int in = open(from, O_RDONLY);
    if (in < 0) return -1;
    int out = open(to, O_WRONLY | O_CREAT | O_TRUNC, 0644);
    /* Bộ đệm trên heap: bộ đệm lớn trên ngăn xếp của luồng phụ từng làm treo máy (ps5upload). */
    char *buf = malloc(COPY_CHUNK);
    int rc = out >= 0 && buf ? 0 : -1;
    ssize_t n = 0;
    size_t unsynced = 0;
    if (print) memset(print, 0, sizeof *print);
    while (rc == 0 && (n = read_full(in, buf, COPY_CHUNK)) > 0) {
        if (print) print_add(print, buf, (size_t)n);
        for (ssize_t at = 0; at < n;) {
            ssize_t w = write(out, buf + at, (size_t)(n - at));
            if (w <= 0) {
                rc = -1;
                break;
            }
            at += w;
        }
        /* Đẩy xuống đĩa đều đặn: một lượt chép lớn không flush từng làm sập nhân của máy (ps5upload). */
        if (rc == 0 && (unsynced += (size_t)n) >= 32u * 1024 * 1024) {
            fsync(out);
            unsynced = 0;
        }
    }
    if (n < 0) rc = -1;
    if (out >= 0 && fsync(out) != 0) rc = -1;
    int e = errno;
    free(buf);
    close(in);
    if (out >= 0) close(out);
    errno = e;
    return rc;
}

static int same_print(const print_t *a, const print_t *b) { return a->a == b->a && a->b == b->b; }

static int file_print(const char *path, print_t *print) {
    int fd = open(path, O_RDONLY);
    char *buf = fd >= 0 ? malloc(COPY_CHUNK) : NULL;
    ssize_t n = -1;
    memset(print, 0, sizeof *print);
    while (buf && (n = read_full(fd, buf, COPY_CHUNK)) > 0) print_add(print, buf, (size_t)n);
    free(buf);
    if (fd >= 0) close(fd);
    return n == 0 ? 0 : -1;
}

/* Giữ lại một bản sao có thể chứa sửa đổi dưới tên <tệp>.unsaved chưa ai dùng. */
static int keep_aside(const char *path, char *kept, size_t cap) {
    for (int i = 1; i <= 99; i++) {
        struct stat st;
        int n = i == 1 ? snprintf(kept, cap, "%s.unsaved", path) : snprintf(kept, cap, "%s.%d.unsaved", path, i);
        if (n < 0 || (size_t)n >= cap) break;
        if (lstat(kept, &st) == 0) continue;
        if (rename(path, kept) == 0) return 0;
        break;
    }
    snprintf(kept, cap, "%s", path);
    return -1;
}

static void sync_folder_of(const char *path) {
    char dir[1100];
    snprintf(dir, sizeof dir, "%.*s", (int)(strrchr(path, '/') - path), path);
    int fd = open(dir, O_RDONLY);
    if (fd < 0) return;
    fsync(fd);
    close(fd);
}

/* Thay tệp thật mà không có lúc nào nó dở dang, qua hai bước. Bước một: ghi trọn nội dung mới ra tệp tạm cùng thư mục, đủ quyền, đã xuống đĩa. */
static int stage_file(const char *from, const char *to, mode_t new_mode, char *tmp, size_t cap) {
    struct stat st;
    if (snprintf(tmp, cap, "%s" TMP_TAIL, to) >= (int)cap) {
        errno = ENAMETOOLONG;
        return -1;
    }
    if (copy_file(from, tmp, NULL) != 0) {
        int e = errno;
        unlink(tmp);
        errno = e;
        return -1;
    }
    /* Giữ chủ sở hữu và quyền của tệp cũ; tệp mới thì theo thư mục chứa nó. */
    int existed = stat(to, &st) == 0;
    if (!existed) {
        char dir[1024];
        snprintf(dir, sizeof dir, "%.*s", (int)(strrchr(to, '/') - to), to);
        if (stat(dir, &st) != 0) memset(&st, 0, sizeof st);
    }
    int fd = open(tmp, O_WRONLY);
    if (fd >= 0) {
        if (fchown(fd, st.st_uid, st.st_gid) != 0) plog("save: owner of %s kept as root (%s)", to, strerror(errno));
        fchmod(fd, existed ? st.st_mode & 07777 : new_mode);
        fsync(fd);
        close(fd);
    }
    return 0;
}

typedef enum {
    PLACED = 0,
    PLACE_FAILED = -1,
    PLACE_CHANGED = -2, /* tệp thật không còn đúng là bản lúc bắt đầu */
    PLACE_RUNNING = -3, /* game đang chạy: nó giữ tệp cũ, và tiến trình chơi tiếp theo sẽ mất */
    PLACE_BUSY = -4,
} place_t;

/* Lần kiểm tra cuối cùng, ngay trước khi thay: phải giữ khoá Sony (LAUNCH của helper cũng cần khoá này). Người chơi còn có thể mở game bằng tay cầm, nên khoảng
 * giữa câu hỏi này và lệnh đổi tên phải ngắn nhất có thể: so nội dung trước, hỏi game sau cùng. */
static place_t clear_to_place(const char *to, const char *title, const print_t *expected) {
    print_t now;
    if (expected && (file_print(to, &now) != 0 || !same_print(&now, expected))) return PLACE_CHANGED;
    return title[0] && title_is_running(title) != 0 ? PLACE_RUNNING : PLACED;
}

/* Bước hai: đưa tệp tạm vào chỗ. title: game của save, "" khi không cần hỏi; expected: nội dung tệp thật phải còn đúng như vậy, NULL khi thay bất kể. Không thay
 * được thì tệp tạm bị xoá và tệp thật còn nguyên. */
static place_t place_file(const char *tmp, const char *to, const char *title, const print_t *expected) {
    if (sony_enter(8000) != 0) {
        unlink(tmp);
        return PLACE_BUSY;
    }
    place_t rc = clear_to_place(to, title, expected);
    if (rc == PLACED && rename(tmp, to) != 0) rc = PLACE_FAILED;
    int e = errno;
    sony_leave_now();
    if (rc == PLACED) sync_folder_of(to);
    else unlink(tmp);
    errno = e;
    return rc;
}

static int place_failed(place_t rc, const char *to, reply_t *r) {
    switch (rc) {
        case PLACE_CHANGED: return reply_fail(r, "save_changed", "the save changed on the console meanwhile; nothing was written");
        case PLACE_RUNNING: return reply_fail(r, "running", "the game was started meanwhile; nothing was written");
        case PLACE_BUSY: return reply_fail(r, "busy", "a package is being handed to the console");
        default: return reply_fail(r, "save_write_failed", "%s: %s", to, strerror(errno));
    }
}

static int exists(const char *path) {
    struct stat st;
    return lstat(path, &st) == 0;
}

/* Ảnh và khoá .bin của một save PS4 luôn phải đi cùng nhau. Bản cũ của cả hai đứng sang *.psvh-old trong lúc thay; lượt thay bị đứt giữa chừng thì lần sau dọn
 * theo quy tắc: đủ cả hai tệp mới thì bỏ bản cũ, thiếu một thì trả cả hai bản cũ về. */
static void settle_pair(const char *image, const char *key) {
    char old_image[1100], old_key[1100];
    snprintf(old_image, sizeof old_image, "%s" OLD_TAIL, image);
    snprintf(old_key, sizeof old_key, "%s" OLD_TAIL, key);
    int oi = exists(old_image), ok = exists(old_key);
    if (!oi && !ok) return;
    if ((oi && !exists(image)) || (ok && !exists(key))) {
        plog("save: an interrupted restore of %s was undone", image);
        if (oi) rename(old_image, image);
        if (ok) rename(old_key, key);
    } else {
        unlink(old_image);
        unlink(old_key);
    }
}

static place_t place_pair(const char *tmp_image, const char *image, const char *tmp_key, const char *key, const char *title) {
    char old_image[1100], old_key[1100];
    snprintf(old_image, sizeof old_image, "%s" OLD_TAIL, image);
    snprintf(old_key, sizeof old_key, "%s" OLD_TAIL, key);
    place_t rc = PLACE_BUSY;
    if (sony_enter(8000) == 0) {
        rc = clear_to_place(image, title, NULL);
        if (rc == PLACED && ((exists(image) && rename(image, old_image) != 0) || (exists(key) && rename(key, old_key) != 0) || rename(tmp_key, key) != 0 ||
                             rename(tmp_image, image) != 0)) rc = PLACE_FAILED;
        sony_leave_now();
    }
    int e = errno;
    if (rc != PLACED) {
        unlink(tmp_image);
        unlink(tmp_key);
    }
    sync_folder_of(image);
    settle_pair(image, key);
    errno = e;
    return rc;
}

/* ── Đường dẫn save ─────────────────────────────────────────────────────── */

typedef struct {
    uint32_t uid;
    int      ps4;
    char     title[16];
    char     file[256];
} save_path_t;

/* /user/home/<8 hex>/savedata_prospero|savedata/<TITLE>/<tệp>. */
static int parse_save_path(const char *path, save_path_t *out) {
    memset(out, 0, sizeof *out);
    if (strncmp(path, "/user/home/", 11) != 0) return 0;
    const char *p = path + 11;
    for (int i = 0; i < 8; i++) {
        char c = p[i];
        uint32_t d;
        if (c >= '0' && c <= '9') d = (uint32_t)(c - '0');
        else if (c >= 'a' && c <= 'f') d = (uint32_t)(c - 'a') + 10u;
        else return 0;
        out->uid = out->uid << 4 | d;
    }
    p += 8;
    if (strncmp(p, "/savedata_prospero/", 19) == 0) p += 19;
    else if (strncmp(p, "/savedata/", 10) == 0) {
        p += 10;
        out->ps4 = 1;
    } else return 0;
    const char *slash = strchr(p, '/');
    if (!slash || slash - p != 9) return 0;
    memcpy(out->title, p, 9);
    const char *file = slash + 1;
    size_t n = strlen(file);
    if (!valid_title_id(out->title) || n == 0 || n >= sizeof out->file || strchr(file, '/') || file[0] == '.') return 0;
    memcpy(out->file, file, n + 1);
    return out->uid != 0;
}

static int in_inbox(const char *path) {
    const char *name = strncmp(path, INBOX_DIR "/", sizeof INBOX_DIR) == 0 ? path + sizeof INBOX_DIR : NULL;
    return name && name[0] && name[0] != '.' && !strchr(name, '/') && strlen(name) < 200;
}

static int has_tail(const char *name, const char *tail) {
    size_t n = strlen(name), t = strlen(tail);
    return n > t && strcmp(name + n - t, tail) == 0;
}

static int is_save_image(const char *file) {
    return strncmp(file, "sdimg_", 6) == 0 && strncmp(file, "sdimg_sce_bu_", 13) != 0 && !has_tail(file, TMP_TAIL) && !has_tail(file, OLD_TAIL);
}

/* 1 = ảnh save PS4, 2 = PS5 (byte đầu của ảnh), 0 = không phải ảnh save. Cỡ của tệp ở *size. */
static int image_kind(const char *path, off_t *size) {
    struct stat st;
    uint8_t first = 0;
    int fd = open(path, O_RDONLY | O_NONBLOCK);
    int ok = fd >= 0 && fstat(fd, &st) == 0 && S_ISREG(st.st_mode) && st.st_size >= 0x860 && pread(fd, &first, 1, 0) == 1;
    int e = errno;
    if (fd >= 0) close(fd);
    if (size) *size = ok ? st.st_size : 0;
    errno = ok || e ? e : EINVAL;
    return ok && (first == 1 || first == 2) ? first : 0;
}

/* "…/sdimg_X" → "…/X.bin", khoá của ảnh save PS4. */
static void key_of(const char *image, char *out, size_t cap) {
    const char *name = strrchr(image, '/') + 1;
    snprintf(out, cap, "%.*s%s.bin", (int)(name - image), image, strncmp(name, "sdimg_", 6) == 0 ? name + 6 : name);
}

/* ── Mở / đóng ──────────────────────────────────────────────────────────── */

/* Khoá đã mở niêm phong: /dev/pfsmgr làm đúng việc giao diện của máy làm. */
static int unseal_key(const char *image, const char *key_path, int ps4, uint8_t out[32], int *why) {
#ifdef PSVH_HOST
    (void)image; (void)key_path; (void)ps4; (void)why;
    memset(out, 0, 32);
    return 0;
#else
    /* ioctl ghi quá 0x60 byte đầu vào (khoá ở 0x60..0x80): cấp dư trên heap. */
    uint8_t *data = calloc(1, 0x100);
    if (!data) return -1;
    int step = 0;
    int fd = open(ps4 ? key_path : image, O_RDONLY);
    if (fd < 0) step = -2;
    else {
        ssize_t n = ps4 ? read(fd, data, 0x60) : pread(fd, data, 0x60, 0x800);
        if (n != 0x60) {
            step = -3;
            errno = EIO;
        }
    }
    *why = errno;
    if (fd >= 0) close(fd);
    if (step == 0) {
        int dev = open("/dev/pfsmgr", O_RDWR);
        if (dev < 0) step = -4;
        else if (ioctl(dev, 0xc0845302, data) < 0) step = -5;
        *why = errno;
        if (dev >= 0) close(dev);
    }
    if (step == 0) memcpy(out, data + 0x60, 32);
    memset(data, 0, 0x100);
    free(data);
    return step;
#endif
}

static void clear_state(void) { memset(&g, 0, sizeof g); }

static int raw_unmount(int *err) {
    umount_opt_t opt;
    memset(&opt, 0, sizeof opt);
    if (sony_enter(10000) != 0) {
        *err = EBUSY;
        return -1;
    }
    sceFsInitUmountSaveDataOpt(&opt);
    errno = 0;
    int rc = sceFsUmountSaveData(&opt, MOUNT_POINT, 0, 0);
    *err = errno;
    sony_leave();
    sync();
    return rc;
}

/* Kết quả đóng save. */
typedef enum {
    CLOSED_OK = 0,
    CLOSE_STILL_MOUNTED = -1, /* chưa tháo được, chưa đụng tới gì */
    CLOSE_WRITE_FAILED = -2,  /* đã tháo, ghi lại hỏng: giữ bản sửa để lần đóng sau thử lại */
    CLOSE_KEPT = -3,          /* hỏng hai lần: đóng hẳn, bản sửa giữ ở <tên>.unsaved */
    CLOSE_CHANGED = -4,       /* save thật đổi trong lúc mở (game vừa lưu): không ghi đè, giữ bản sửa */
    CLOSE_RUNNING = -5,       /* game của save đang chạy: save thật chưa bị đụng tới, đóng game rồi đóng lại save thì ghi được */
    CLOSE_BUSY = -6,          /* một gói đang được giao cho máy: thử lại sau */
} close_result_t;

/* Game đang chạy giữ save của nó trong bộ nhớ và ghi lại bất cứ lúc nào: không bao giờ thay save của game đang chạy. */
static int title_running(const char *title) { return title[0] && title_is_running(title) != 0; }

static close_result_t close_save(int *written, char *kept, size_t cap) {
    *written = 0;
    kept[0] = 0;
    if (!g.mounted) return CLOSED_OK;
    if (!g.read_only && title_running(g.title)) return CLOSE_RUNNING;
    if (!g.unmounted) {
        int e = 0;
        /* EINVAL / ENOENT: không còn gắn (máy khởi động lại, hoặc ai đó đã tháo). */
        if (raw_unmount(&e) < 0 && e != EINVAL && e != ENOENT) return CLOSE_STILL_MOUNTED;
        g.unmounted = 1;
        /* Thư mục trống còn lại vẫn nhận tệp tải lên qua FTP: một lượt tải lên trễ sẽ được báo là xong mà không vào save. Không còn thư mục thì nó bị từ chối. */
        if (rmdir(MOUNT_POINT) != 0 && errno != ENOENT) plog("save: files were left in the mount folder (%s)", strerror(errno));
    }
    if (g.read_only) {
        unlink(g.copy);
        if (g.copy_key[0]) unlink(g.copy_key);
        clear_state();
        return CLOSED_OK;
    }
    /* Có sửa hay không chỉ quyết theo nội dung: thời gian của bản sao đổi cả khi không ai sửa gì. */
    print_t now;
    int edited = file_print(g.copy, &now) != 0 || !same_print(&now, &g.image_print);
    close_result_t result = CLOSED_OK;
    if (!edited) {
        unlink(g.copy);
    } else {
        char tmp[1100];
        place_t rc = stage_file(g.copy, g.image, 0600, tmp, sizeof tmp) == 0 ? place_file(tmp, g.image, g.title, &g.image_print) : PLACE_FAILED;
        if (rc == PLACE_RUNNING) return CLOSE_RUNNING;
        if (rc == PLACE_BUSY) return CLOSE_BUSY;
        if (rc == PLACED) {
            *written = 1;
            unlink(g.copy);
        } else if (rc == PLACE_CHANGED) {
            keep_aside(g.copy, kept, cap);
            result = CLOSE_CHANGED;
        } else {
            plog("save: write back to %s failed: %s", g.image, strerror(errno));
            if (++g.failures < 2) return CLOSE_WRITE_FAILED;
            keep_aside(g.copy, kept, cap);
            result = CLOSE_KEPT;
        }
    }
    if (g.copy_key[0]) unlink(g.copy_key);
    sync();
    clear_state();
    return result;
}

static int mount_point_busy(void) {
    struct stat a, b;
    if (mounted_on(MOUNT_POINT)) return 1;
    return stat(MOUNT_POINT, &a) == 0 && stat(PSVH_DATA, &b) == 0 && a.st_dev != b.st_dev;
}

/* Bản sao của lượt trước: bản để xem thì xoá, bản mở để sửa thì giữ dưới tên .unsaved vì có thể chứa sửa đổi. */
static void sweep_copies(void) {
    static const char *const dirs[] = { VIEW_DIR, COPY_DIR };
    for (int i = 0; i < 2; i++) {
        DIR *d = opendir(dirs[i]);
        struct dirent *de;
        while (d && (de = readdir(d)) != NULL) {
            char path[1024], kept[1060];
            struct stat st;
            if (de->d_name[0] == '.' || has_tail(de->d_name, ".unsaved")) continue;
            snprintf(path, sizeof path, "%s/%s", dirs[i], de->d_name);
            if (lstat(path, &st) != 0 || !S_ISREG(st.st_mode)) continue;
            if (i == 0 || (has_tail(de->d_name, ".bin") && st.st_size <= 4096)) unlink(path);
            else if (keep_aside(path, kept, sizeof kept) == 0) plog("save: edits of an earlier run kept as %s", kept);
        }
        if (d) closedir(d);
    }
}

/* Helper trước bị thay hoặc bị tắt khi còn save đang mở: tháo ra rồi dọn bản sao của nó. */
static int release_orphan(void) {
    int e = 0;
    int rc = raw_unmount(&e);
    if ((rc < 0 && e != EINVAL && e != ENOENT) || mount_point_busy()) return -1;
    sweep_copies();
    plog("save: closed a save left open by an earlier helper");
    return 0;
}

/* Lượt đổi chủ trước bị đứt đúng lúc đang thay save thật: chưa chắc máy đã ghi nhận chủ mới, nên trả save cũ về. Save thật đã khác cả hai bản (game vừa lưu) thì
 * giữ nó, và để bản cũ sang bên. */
static void recover_owner_change(void) {
    char image[1024], tmp[1100], kept[1060];
    print_t now, work, undo;
    save_path_t where;
    if (read_small_file(JOURNAL, image, sizeof image) > 0 && parse_save_path(image, &where) && file_print(UNDO_FILE, &undo) == 0) {
        if (file_print(image, &now) == 0 && file_print(WORK_FILE, &work) == 0 && same_print(&now, &work)) {
            int rc = stage_file(UNDO_FILE, image, 0600, tmp, sizeof tmp) == 0 && rename(tmp, image) == 0;
            plog("save: an interrupted change of owner of %s was %s", image, rc ? "undone" : "NOT undone");
            if (!rc) keep_aside(UNDO_FILE, kept, sizeof kept);
        } else if (!same_print(&now, &undo)) {
            mkdir(COPY_DIR, 0777);
            snprintf(tmp, sizeof tmp, COPY_DIR "/%08x-%s-%.200s.unsaved", (unsigned)where.uid, where.title, where.file);
            rename(UNDO_FILE, tmp);
        }
    }
    unlink(JOURNAL);
    unlink(WORK_FILE);
    unlink(WORK_KEY);
    unlink(UNDO_FILE);
}

void saves_start(void) {
    recover_owner_change();
    /* Còn gắn từ lượt trước thì lần mở save kế tiếp lo (release_orphan): lúc này chưa chắc gọi được Sony. */
    if (!mount_point_busy()) sweep_copies();
}

static int close_failed(close_result_t rc, const char *kept, reply_t *r) {
    switch (rc) {
        case CLOSE_STILL_MOUNTED: return reply_fail(r, "save_in_use", "the open save could not be closed; is the game running?");
        case CLOSE_WRITE_FAILED: return reply_fail(r, "save_write_failed", "the edits could not be written over the save; close it again to retry");
        case CLOSE_KEPT: return reply_fail(r, "save_write_failed", "the edits could not be written twice; they are kept as %s", kept);
        case CLOSE_RUNNING: return reply_fail(r, "running", "the game is running; close it, then close the save");
        case CLOSE_BUSY: return reply_fail(r, "busy", "a package is being handed to the console; close the save again afterwards");
        case CLOSE_CHANGED: return reply_fail(r, "save_changed", "the save changed on the console meanwhile; the edits are kept as %s", kept);
        default: return 0;
    }
}

/* sceFsMountSaveData nói chuyện với một dịch vụ của máy qua ống: SIGPIPE bị bỏ qua thì nó báo EPIPE thay vì chạy xong. Trả SIGPIPE về mặc định và chỉ luồng này
 * bỏ chặn; mọi luồng khác vẫn chặn nên không chết vì một kết nối vừa đóng. Gọi khi đang giữ khoá Sony. */
static int mount_image(const char *image, uint8_t *key, int *err) {
    mount_opt_t opt;
    sigset_t pipe_only;
    memset(&opt, 0, sizeof opt);
    sceFsInitMountSaveDataOpt(&opt);
    opt.budgetid = "system";
    sigemptyset(&pipe_only);
    sigaddset(&pipe_only, SIGPIPE);
    signal(SIGPIPE, SIG_DFL);
    pthread_sigmask(SIG_UNBLOCK, &pipe_only, NULL);
    errno = 0;
    int rc = sceFsMountSaveData(&opt, image, MOUNT_POINT, key);
    *err = errno;
    pthread_sigmask(SIG_BLOCK, &pipe_only, NULL);
    signal(SIGPIPE, SIG_IGN);
    return rc;
}

/* Gắn một BẢN SAO của ảnh: gắn thẳng trong /user/home bị EPIPE, và bản sao cũng giữ save thật nguyên vẹn nếu máy tắt giữa chừng. */
static int open_save(const char *image, int read_only, reply_t *r) {
    save_path_t where;
    const char *name = strrchr(image, '/');
    name = name ? name + 1 : image;
    int on_console = parse_save_path(image, &where) && is_save_image(where.file);
    if (!on_console && !in_inbox(image) && strcmp(image, WORK_FILE) != 0) return reply_fail(r, "bad_path", "not a save image: %s", image);

    int e, kind = image_kind(image, NULL);
    if (!kind) return reply_fail(r, "save_missing", "%s: %s", image, strerror(errno));
    int ps4 = kind == 1;

    if (mount_point_busy() && release_orphan() != 0)
        return reply_fail(r, "mount_busy", "a save opened earlier is still mounted; restart the console to close it");

    int scratch = read_only || strcmp(image, WORK_FILE) == 0; /* bản sao không bao giờ cần giữ lại */
    const char *dir = scratch ? VIEW_DIR : COPY_DIR;
    mkdir(dir, 0777);
    mkdir(MOUNT_POINT, 0777);
    /* Tên bản sao cho biết save của ai và của game nào: bản sửa phải giữ lại (*.unsaved) còn nằm đó tới khi người dùng quyết định. */
    char copy[1024], copy_key[1024] = "", kept[1060], owner[24] = "";
    if (on_console) snprintf(owner, sizeof owner, "%08x-%s-", (unsigned)where.uid, where.title);
    snprintf(copy, sizeof copy, "%s/%s%s", dir, owner, name);
    struct stat left;
    if (!scratch && lstat(copy, &left) == 0 && S_ISREG(left.st_mode) && keep_aside(copy, kept, sizeof kept) != 0)
        return reply_fail(r, "copy_failed", "an earlier copy with edits is in the way: %s", copy);
    print_t print;
    if (copy_file(image, copy, &print) != 0) {
        e = errno;
        unlink(copy);
        return reply_fail(r, "copy_failed", "%s", strerror(e));
    }
    chmod(copy, 0755);
    if (ps4) {
        char key[1100];
        key_of(image, key, sizeof key);
        snprintf(copy_key, sizeof copy_key, "%s/%s%s", dir, owner, strrchr(key, '/') + 1);
        if (copy_file(key, copy_key, NULL) != 0) {
            unlink(copy);
            unlink(copy_key);
            return reply_fail(r, "key_missing", "%s has no %s beside it", name, strrchr(key, '/') + 1);
        }
    }

    uint8_t key[32];
    int why = 0, rc = -1, step = -9;
    if (sony_enter(10000) == 0) { /* mở niêm phong khoá cũng dựa vào danh tính của tiến trình, nên nằm trong khoá */
        step = unseal_key(copy, copy_key, ps4, key, &why);
        if (step == 0) rc = mount_image(copy, key, &e);
        sony_leave();
        memset(key, 0, sizeof key);
    }
    if (step != 0 || rc < 0) {
        unlink(copy);
        if (copy_key[0]) unlink(copy_key);
        rmdir(MOUNT_POINT);
        plog("save: open %s failed (step %d, 0x%x)", image, step, (unsigned)rc);
        if (step == -9) return reply_fail(r, "busy", "a package is being handed to the console");
        if (step != 0) return reply_fail(r, "key_refused", "step %d: %s", step, strerror(why));
        return reply_fail(r, "mount_failed", "0x%x: %s", (unsigned)rc, strerror(e));
    }
    plog("save: open %s", image);

    clear_state();
    g.mounted = 1;
    g.ps4 = ps4;
    g.read_only = read_only;
    g.image_print = print;
    if (on_console) memcpy(g.title, where.title, sizeof g.title);
    snprintf(g.image, sizeof g.image, "%s", image);
    snprintf(g.copy, sizeof g.copy, "%s", copy);
    snprintf(g.copy_key, sizeof g.copy_key, "%s", copy_key);
    return 0;
}

static void report_open(reply_t *r) {
    int open_now = g.mounted && !g.unmounted;
    reply_int(r, "open", open_now);
    if (!g.mounted) return;
    /* Đã tháo nhưng chưa ghi lại được: SAVE_CLOSE thử ghi lại, SAVE_CLOSE discard thì bỏ bản sửa. */
    if (!open_now) reply_int(r, "pending", 1);
    reply_str(r, "image", g.image);
    reply_str(r, "mount", MOUNT_POINT);
    reply_str(r, "kind", g.ps4 ? "ps4" : "ps5");
    reply_int(r, "read_only", g.read_only);
}

/* SAVE_OPEN <ảnh> ro|rw */
int cmd_save_open(int argc, char **argv, reply_t *r) {
    if (argc < 3 || (strcmp(argv[2], "ro") != 0 && strcmp(argv[2], "rw") != 0)) return reply_fail(r, "bad_request", "SAVE_OPEN <image> ro|rw");
    int read_only = strcmp(argv[2], "ro") == 0;
    if (install_inflight(NULL)) return reply_fail(r, "busy", "a package is being handed to the console");
    save_path_t where;
    if (!read_only && parse_save_path(argv[1], &where) && title_running(where.title))
        return reply_fail(r, "running", "%s is running; close it before editing its save", where.title);
    pthread_mutex_lock(&save_lock);
    int rc = 0;
    /* Đã mở đúng save này: mở để sửa luôn thắng, lần mở chỉ đọc không được làm mất việc ghi lại. Đang mở để xem mà cần sửa thì mở lại từ đầu. */
    if (!g.mounted || g.unmounted || strcmp(g.image, argv[1]) != 0 || (g.read_only && !read_only)) {
        if (g.mounted) {
            int written = 0;
            char kept[1100];
            rc = close_failed(close_save(&written, kept, sizeof kept), kept, r);
        }
        if (rc == 0) rc = open_save(argv[1], read_only, r);
    }
    if (rc == 0) {
        reply_raw(r, "OK");
        report_open(r);
    }
    pthread_mutex_unlock(&save_lock);
    return rc;
}

/* SAVE_CLOSE [discard]: discard bỏ mọi sửa đổi và không ghi gì vào save thật. */
int cmd_save_close(int argc, char **argv, reply_t *r) {
    pthread_mutex_lock(&save_lock);
    int was = g.mounted, written = 0, drop = argc > 1 && strcmp(argv[1], "discard") == 0, read_only = g.read_only;
    char kept[1100];
    if (drop) g.read_only = 1;
    int rc = close_failed(close_save(&written, kept, sizeof kept), kept, r);
    if (rc != 0 && g.mounted) g.read_only = read_only; /* chưa đóng được: người dùng có thể sửa tiếp rồi đóng thường */
    if (rc == 0) {
        reply_raw(r, "OK");
        reply_int(r, "was_open", was);
        reply_int(r, "written", written);
    }
    pthread_mutex_unlock(&save_lock);
    return rc;
}

int cmd_save_status(reply_t *r) {
    /* Mở hoặc ghi lại một save lớn mất cả phút: báo bận thay vì để ứng dụng chờ tới hết hạn. */
    if (lock_saves(3000) != 0) return reply_fail(r, "save_busy", "a save is being opened or written");
    reply_raw(r, "OK");
    report_open(r);
    pthread_mutex_unlock(&save_lock);
    return 0;
}

/* ── SAVES: danh sách ───────────────────────────────────────────────────── */

/* sweep: không có lượt ghi save nào đang chạy, nên tệp tạm còn trong thư mục save là của một lượt đứt giữa chừng (mất điện, tắt helper): xoá luôn. */
static int list_root(uint32_t uid, int ps4, int sweep, reply_t *r) {
    char root[128];
    int count = 0, labels_n = 0;
    snprintf(root, sizeof root, "/user/home/%08x/%s", (unsigned)uid, ps4 ? "savedata" : "savedata_prospero");
    DIR *titles = opendir(root);
    if (!titles) return 0;
    save_label_t *labels = save_db_labels(uid, ps4, &labels_n);
    struct dirent *t;
    while ((t = readdir(titles)) != NULL) {
        if (!valid_title_id(t->d_name)) continue;
        char dir[400];
        snprintf(dir, sizeof dir, "%s/%s", root, t->d_name);
        DIR *files = opendir(dir);
        if (!files) continue;
        long long total = 0;
        time_t newest = 0; /* thời gian của phần mới nhất: game ghi đè tại chỗ không đổi thời gian của thư mục */
        char icon[300] = "";
        reply_t parts;
        int images = 0, icon_plain = 0;
        reply_init(&parts);
        struct dirent *f;
        while ((f = readdir(files)) != NULL) {
            char path[700];
            struct stat st;
            int image = is_save_image(f->d_name);
            size_t n = strlen(f->d_name);
            if (has_tail(f->d_name, OLD_TAIL)) {
                /* X.bin.psvh-old hoặc sdimg_X.psvh-old: dọn cả cặp, rồi đọc lại thư mục từ đầu vì tên tệp vừa đổi. */
                if (!sweep) continue;
                char stem[256], image_path[700], key_path[700];
                snprintf(stem, sizeof stem, "%.*s", (int)(n - strlen(OLD_TAIL)), f->d_name);
                if (has_tail(stem, ".bin")) stem[strlen(stem) - 4] = 0;
                const char *x = strncmp(stem, "sdimg_", 6) == 0 ? stem + 6 : stem;
                snprintf(image_path, sizeof image_path, "%s/sdimg_%s", dir, x);
                snprintf(key_path, sizeof key_path, "%s/%s.bin", dir, x);
                settle_pair(image_path, key_path);
                rewinddir(files);
                total = 0;
                newest = 0;
                images = 0;
                reply_reset(&parts);
                continue;
            }
            if (has_tail(f->d_name, TMP_TAIL)) {
                snprintf(path, sizeof path, "%s/%s", dir, f->d_name);
                if (sweep && unlink(path) == 0) plog("save: removed the unfinished %s", path);
                continue;
            }
            int key = ps4 && n > 4 && strcmp(f->d_name + n - 4, ".bin") == 0;
            if (!image && !key) continue;
            snprintf(path, sizeof path, "%s/%s", dir, f->d_name);
            if (stat(path, &st) != 0 || !S_ISREG(st.st_mode)) continue;
            total += st.st_size;
            if (st.st_mtime > newest) newest = st.st_mtime;
            if (!image) continue;
            images++;
            /* Máy giữ ảnh của từng save ở <savedata>_meta, kể cả khi game đã gỡ. Ảnh của phần game tự đặt tên được ưu tiên hơn vùng nhớ chung sce_sdmemory. */
            int plain = strncmp(f->d_name + 6, "sce_", 4) != 0;
            if (n < 100 && (!icon[0] || (plain && !icon_plain))) {
                char png[300];
                snprintf(png, sizeof png, "/user/home/%08x/%s_meta/user/%s/%s_icon0.png", (unsigned)uid, ps4 ? "savedata" : "savedata_prospero", t->d_name, f->d_name + 6);
                if (stat(png, &st) == 0 && S_ISREG(st.st_mode)) {
                    memcpy(icon, png, sizeof icon);
                    icon_plain = plain;
                }
            }
            reply_raw(&parts, "%s%s", images > 1 ? "|" : "", f->d_name + 6);
        }
        closedir(files);
        if (!images) {
            reply_free(&parts);
            continue;
        }
        char name[256];
        title_display_name(t->d_name, name, sizeof name);
        reply_raw(r, "\nSAVE");
        reply_hex(r, "uid", uid, 8);
        reply_str(r, "kind", ps4 ? "ps4" : "ps5");
        reply_str(r, "title", t->d_name);
        reply_str(r, "name", name);
        reply_str(r, "path", dir);
        reply_int(r, "size", total);
        reply_int(r, "mtime", (long long)newest);
        reply_int(r, "count", images);
        reply_str(r, "parts", parts.buf);
        reply_free(&parts);
        for (int i = 0; i < labels_n; i++)
            if (strcmp(labels[i].title, t->d_name) == 0) reply_str(r, "label", labels[i].label);
        if (icon[0]) reply_str(r, "icon", icon);
        count++;
    }
    closedir(titles);
    free(labels);
    return count;
}

/* SAVES [uid 8 hex] */
int cmd_saves(int argc, char **argv, reply_t *r) {
    uint64_t only = 0;
    if (argc > 1 && argv[1][0] && !parse_hex(argv[1], 8, &only)) return reply_fail(r, "no_user", "a user id is 8 hex digits");
    uint32_t users[32];
    int n = local_users(users, 32);
    int sweep = pthread_mutex_trylock(&save_lock) == 0;
    reply_raw(r, "OK");
    for (int i = 0; i < n; i++) {
        if (only && users[i] != only) continue;
        list_root(users[i], 0, sweep, r);
        list_root(users[i], 1, sweep, r);
    }
    if (sweep) pthread_mutex_unlock(&save_lock);
    return 0;
}

/* ── SAVE_PUT: đặt ảnh save khôi phục vào chỗ ───────────────────────────── */

/* Tệp trong inbox đúng cỡ người gửi nói không. Máy chủ FTP coi kết nối bị đứt là hết tệp và vẫn báo xong, nên một lượt tải lên cụt chỉ lộ ra ở cỡ. */
static int upload_whole(const char *path, const char *size) {
    struct stat st;
    long want = 0;
    return in_inbox(path) && parse_int(size, 1, 1L << 40, &want) && lstat(path, &st) == 0 && S_ISREG(st.st_mode) && st.st_size == want;
}

/* SAVE_PUT <ảnh trong inbox> <ảnh save> <số byte> [<khoá trong inbox> <khoá .bin> <số byte>]
 * Tệp tải lên được đặt ở inbox trước, nên một lượt truyền đứt không bao giờ đụng tới save thật. Save PS4 phải kèm khoá: hai tệp được thay cùng nhau. */
int cmd_save_put(int argc, char **argv, reply_t *r) {
    save_path_t where;
    if (argc < 4 || !in_inbox(argv[1]) || !parse_save_path(argv[2], &where) || !is_save_image(where.file))
        return reply_fail(r, "bad_path", "SAVE_PUT <inbox image> <save image> <bytes> [<inbox key> <save key> <bytes>]");
    const char *image = argv[2];
    char key[1100], dir[256], home[64], tmp_image[1100], tmp_key[1100];
    struct stat st;
    key_of(image, key, sizeof key);
    if (where.ps4 ? argc < 7 || strcmp(argv[5], key) != 0 || !in_inbox(argv[4]) : argc > 4) return reply_fail(r, "key_missing", "a PS4 save goes together with its .bin key");
    if (!upload_whole(argv[1], argv[3]) || (where.ps4 && !upload_whole(argv[4], argv[6]))) return reply_fail(r, "cut_upload", "the uploaded file is not complete");
    if (image_kind(argv[1], NULL) != (where.ps4 ? 1 : 2) || (where.ps4 && (stat(argv[4], &st) != 0 || st.st_size < 0x60 || st.st_size > 4096)))
        return reply_fail(r, "not_a_save", "the uploaded file is not a %s save image", where.ps4 ? "PS4" : "PS5");
    snprintf(home, sizeof home, "/user/home/%08x", (unsigned)where.uid);
    if (stat(home, &st) != 0) return reply_fail(r, "no_user", "user %08x is not on this console", (unsigned)where.uid);
    int rc = 0;
    pthread_mutex_lock(&save_lock);
    snprintf(dir, sizeof dir, "%s/%s", home, where.ps4 ? "savedata" : "savedata_prospero");
    mkdir(dir, 0700); /* quyền như máy tự tạo */
    snprintf(dir, sizeof dir, "%s/%s/%s", home, where.ps4 ? "savedata" : "savedata_prospero", where.title);
    if (g.mounted && (strcmp(g.image, image) == 0 || strcmp(g.image, argv[1]) == 0)) {
        rc = reply_fail(r, "save_open", "that save is open; close it first");
    } else if (title_running(where.title)) {
        rc = reply_fail(r, "running", "%s is running; close it first", where.title);
    } else if (stat(dir, &st) != 0 && mkdir(dir, 0700) != 0) {
        rc = reply_fail(r, "no_folder", "%s: %s", dir, strerror(errno));
    } else if (stage_file(argv[1], image, 0600, tmp_image, sizeof tmp_image) != 0) {
        rc = reply_fail(r, "write_failed", "%s: %s", image, strerror(errno));
    } else if (where.ps4 && stage_file(argv[4], key, 0600, tmp_key, sizeof tmp_key) != 0) {
        rc = reply_fail(r, "write_failed", "%s: %s", key, strerror(errno));
        unlink(tmp_image);
    } else {
        settle_pair(image, key);
        place_t placed = where.ps4 ? place_pair(tmp_image, image, tmp_key, key, where.title) : place_file(tmp_image, image, where.title, NULL);
        if (placed != PLACED) {
            rc = place_failed(placed, image, r);
        } else {
            unlink(argv[1]);
            if (where.ps4) unlink(argv[4]);
            sync();
            reply_raw(r, "OK");
        }
    }
    pthread_mutex_unlock(&save_lock);
    return rc;
}

/* ── SAVE_OWNER ─────────────────────────────────────────────────────────── */

/* PARAMS + 8: 32 byte là dấu của MÁY: giống nhau ở mọi save PS5 lẫn PS4 của mọi người dùng trên cùng một máy (đo trên FW 10.20). Save mang từ máy khác tới thì có
 * dấu của máy kia; bản garlic của PSVIETHOA STUDIO (Ngô Phi Phương) cho thấy phải thay cả giá trị này thì máy mới nhận. */
#define USER_MARK_AT  8u
#define USER_MARK_LEN 32u

static uint8_t *params_mark(uint8_t *sfo, size_t size) {
    uint32_t keys, data, count;
    if (!save_sfo_valid(sfo, size)) return NULL;
    memcpy(&keys, sfo + 8, 4);
    memcpy(&data, sfo + 12, 4);
    memcpy(&count, sfo + 16, 4);
    for (uint32_t i = 0; i < count; i++) {
        const uint8_t *e = sfo + 20 + i * 16;
        uint16_t k;
        uint32_t len, at;
        memcpy(&k, e, 2);
        memcpy(&len, e + 4, 4);
        memcpy(&at, e + 12, 4);
        if (strcmp((const char *)sfo + keys + k, "PARAMS") == 0) return len >= USER_MARK_AT + USER_MARK_LEN ? sfo + data + at + USER_MARK_AT : NULL;
    }
    return NULL;
}

static int nonzero(const uint8_t *p, size_t n) {
    for (size_t i = 0; i < n; i++)
        if (p[i]) return 1;
    return 0;
}

/* Dấu của máy, đọc từ khối được bảo vệ của các save PS5 đã có. Gọi khi đang giữ khoá Sony. Nhớ lại cho các lần sau. */
static uint8_t machine_mark[USER_MARK_LEN];
static int machine_mark_known;

static int find_mark(const char *skip) {
    uint32_t users[32];
    int looked = 0, people = local_users(users, 32);
    uint8_t *sfo = malloc(SAVE_SFO_MAX);
    for (int u = 0; sfo && !machine_mark_known && u < people; u++) {
        char root[96];
        snprintf(root, sizeof root, "/user/home/%08x/savedata_prospero", (unsigned)users[u]);
        DIR *titles = opendir(root);
        struct dirent *t;
        while (titles && !machine_mark_known && looked < 60 && (t = readdir(titles)) != NULL) {
            char dir[400];
            if (!valid_title_id(t->d_name)) continue;
            snprintf(dir, sizeof dir, "%s/%s", root, t->d_name);
            DIR *files = opendir(dir);
            struct dirent *f;
            while (files && !machine_mark_known && looked < 60 && (f = readdir(files)) != NULL) {
                char path[700];
                save_sfo_info_t info;
                if (!is_save_image(f->d_name)) continue;
                snprintf(path, sizeof path, "%s/%s", dir, f->d_name);
                if (strcmp(path, skip) == 0) continue;
                looked++;
                int n = save_param_read(path, sfo, SAVE_SFO_MAX, NULL, 0);
                /* Save ghi đúng tên chủ của thư mục mới chắc là do chính máy này tạo ra. */
                if (n <= 0 || save_sfo_info(sfo, (size_t)n, &info) != 0 || info.user_id != users[u]) continue;
                uint8_t *mark = params_mark(sfo, (size_t)n);
                if (!mark || !nonzero(mark, USER_MARK_LEN)) continue;
                memcpy(machine_mark, mark, USER_MARK_LEN);
                machine_mark_known = 1;
            }
            if (files) closedir(files);
        }
        if (titles) closedir(titles);
    }
    free(sfo);
    return machine_mark_known;
}

static int patch_owner(uint8_t *sfo, size_t size, uint64_t account, uint32_t uid, const uint8_t *mark) {
    int rc = save_sfo_set_owner(sfo, size, account, uid);
    if (rc == 0 && mark) {
        uint8_t *at = params_mark(sfo, size);
        if (at) memcpy(at, mark, USER_MARK_LEN);
    }
    return rc;
}

/* param.sfo nằm trong save đang mở. Cỡ của nó; 0 khi là chỗ giữ chỗ toàn số 0 (bản thật ở khối được bảo vệ); -1 khi không có hoặc không hợp lệ. */
static int read_inner_sfo(uint8_t *buf, size_t cap) {
    int fd = open(SFO_IN_SAVE, O_RDONLY);
    if (fd < 0) return -1;
    ssize_t n = read(fd, buf, cap);
    close(fd);
    if (n <= 0) return -1;
    if (save_sfo_valid(buf, (size_t)n)) return (int)n;
    for (ssize_t i = 0; i < n; i++)
        if (buf[i]) return -1;
    return 0;
}

static int write_inner_sfo(const uint8_t *buf, size_t n) {
    int fd = open(SFO_IN_SAVE, O_WRONLY);
    if (fd < 0) return -1;
    int ok = pwrite(fd, buf, n, 0) == (ssize_t)n && fsync(fd) == 0;
    if (close(fd) != 0) ok = 0;
    return ok ? 0 : -1;
}

static void report_owner(reply_t *r, const save_sfo_info_t *info, const char *source) {
    reply_str(r, "source", source);
    reply_str(r, "title", info->title_id);
    reply_str(r, "dir", info->dir_name);
    reply_str(r, "main_title", info->main_title);
    reply_str(r, "sub_title", info->sub_title);
    reply_hex(r, "account", info->account_id, 16);
    reply_hex(r, "user", info->user_id, 8);
}

/* Ảnh của save trong phần quản lý save của máy do máy tạo lúc game lưu, nên save vừa đặt vào chỗ thì chưa có. Đọc từ trong save đang mở. */
#define ICON_MAX (4u << 20)
static uint8_t *read_icon(size_t *n) {
    struct stat st;
    uint8_t *png = NULL;
    int fd = open(MOUNT_POINT "/sce_sys/icon0.png", O_RDONLY);
    *n = 0;
    if (fd < 0) return NULL;
    if (fstat(fd, &st) == 0 && st.st_size > 0 && st.st_size <= (off_t)ICON_MAX && (png = malloc((size_t)st.st_size)) != NULL) {
        if (read_full(fd, (char *)png, (size_t)st.st_size) == st.st_size) *n = (size_t)st.st_size;
    }
    close(fd);
    return png;
}

static void put_icon(const save_path_t *where, const uint8_t *png, size_t n) {
    const char *meta = where->ps4 ? "savedata_meta" : "savedata_prospero_meta";
    char path[400];
    snprintf(path, sizeof path, "/user/home/%08x/%s", (unsigned)where->uid, meta);
    mkdir(path, 0700);
    snprintf(path, sizeof path, "/user/home/%08x/%s/user", (unsigned)where->uid, meta);
    mkdir(path, 0700);
    snprintf(path, sizeof path, "/user/home/%08x/%s/user/%s", (unsigned)where->uid, meta, where->title);
    mkdir(path, 0700);
    snprintf(path, sizeof path, "/user/home/%08x/%s/user/%s/%.200s_icon0.png", (unsigned)where->uid, meta, where->title, where->file + 6);
    int fd = open(path, O_WRONLY | O_CREAT | O_EXCL, 0600);
    if (fd < 0) return; /* đã có ảnh, hoặc không ghi được: không ảnh hưởng gì tới save */
    int ok = write(fd, png, n) == (ssize_t)n;
    close(fd);
    if (!ok) unlink(path);
}

/* Không save nào có khối đọc được từ ngoài (tuỳ firmware): mở vài save nhỏ của máy để lấy dấu từ param.sfo bên trong. */
static void learn_mark_by_opening(const char *skip, uint8_t *sfo) {
    uint32_t users[32];
    int tries = 0, people = local_users(users, 32);
    for (int u = 0; u < people && !machine_mark_known; u++) {
        char root[96];
        snprintf(root, sizeof root, "/user/home/%08x/savedata_prospero", (unsigned)users[u]);
        DIR *titles = opendir(root);
        struct dirent *t;
        while (titles && !machine_mark_known && tries < 3 && (t = readdir(titles)) != NULL) {
            char dir[400];
            if (!valid_title_id(t->d_name)) continue;
            snprintf(dir, sizeof dir, "%s/%s", root, t->d_name);
            DIR *files = opendir(dir);
            struct dirent *f;
            while (files && !machine_mark_known && tries < 3 && (f = readdir(files)) != NULL) {
                char path[700], kept[1100];
                struct stat st;
                save_sfo_info_t info;
                reply_t quiet;
                int written = 0;
                if (!is_save_image(f->d_name)) continue;
                snprintf(path, sizeof path, "%s/%s", dir, f->d_name);
                if (strcmp(path, skip) == 0 || stat(path, &st) != 0 || st.st_size > 32 << 20) continue;
                tries++;
                reply_init(&quiet);
                if (open_save(path, 1, &quiet) == 0) {
                    int n = read_inner_sfo(sfo, SAVE_SFO_MAX);
                    uint8_t *mark = n > 0 && save_sfo_info(sfo, (size_t)n, &info) == 0 && info.user_id == users[u] ? params_mark(sfo, (size_t)n) : NULL;
                    if (mark && nonzero(mark, USER_MARK_LEN)) {
                        memcpy(machine_mark, mark, USER_MARK_LEN);
                        machine_mark_known = 1;
                    }
                    close_save(&written, kept, sizeof kept);
                }
                reply_free(&quiet);
            }
            if (files) closedir(files);
        }
        if (titles) closedir(titles);
    }
}

/* Save thật đã thay xong mà bước cuối hỏng: trả lại đúng như cũ. Không trả được thì bản cũ được giữ lại dưới tên *.unsaved, không bao giờ bị xoá. */
static int put_back(const char *image, const save_path_t *where, const char *why, reply_t *r) {
    char tmp[1100], aside[1100];
    if (stage_file(UNDO_FILE, image, 0600, tmp, sizeof tmp) == 0 && place_file(tmp, image, "", NULL) == PLACED) return reply_fail(r, "database", "%s", why);
    mkdir(COPY_DIR, 0777);
    snprintf(aside, sizeof aside, COPY_DIR "/%08x-%s-%.200s.unsaved", (unsigned)where->uid, where->title, where->file);
    if (rename(UNDO_FILE, aside) != 0) snprintf(aside, sizeof aside, "%s", UNDO_FILE);
    return reply_fail(r, "put_back_failed", "%s; the save as it was is kept as %s", why, aside);
}

/* SAVE_OWNER info <ảnh>
 * SAVE_OWNER set <ảnh> [tài khoản 16 hex] [uid 8 hex]: ảnh nằm trong thư mục của người dùng nào thì thành của người đó; hai tham số cuối chỉ cần khi ảnh ở
 *   inbox hoặc muốn gán cho tài khoản khác. Save PS4 trong inbox phải có tệp khoá "<tên>.bin" nằm cạnh.
 * SAVE_OWNER forget <ảnh>: bỏ dòng của save khỏi savedata.db (hoàn tác một save vừa thêm rồi bỏ). */
int cmd_save_owner(int argc, char **argv, reply_t *r) {
    if (argc < 3) return reply_fail(r, "bad_request", "SAVE_OWNER info|set|forget <image>");
    const char *op = argv[1], *image = argv[2];
    int set = strcmp(op, "set") == 0;
    save_path_t where;
    int on_console = parse_save_path(image, &where);
    if (on_console ? !is_save_image(where.file) : !in_inbox(image)) return reply_fail(r, "bad_path", "not a save image: %s", image);
    if (install_inflight(NULL)) return reply_fail(r, "busy", "a package is being handed to the console");

    if (strcmp(op, "forget") == 0) {
        if (!on_console) return reply_fail(r, "bad_path", "not a save on the console");
        int rows = save_db_forget(where.uid, where.ps4, where.title, where.file + 6);
        if (rows < 0) return reply_fail(r, "database", "the save database could not be changed");
        reply_raw(r, "OK");
        reply_int(r, "rows", rows);
        return 0;
    }
    if (!set && strcmp(op, "info") != 0) return reply_fail(r, "bad_request", "info, set or forget");

    uint64_t uid64 = on_console ? where.uid : 0, account = 0;
    int account_given = argc > 3 && argv[3][0];
    if (argc > 4 && argv[4][0] && !parse_hex(argv[4], 8, &uid64)) return reply_fail(r, "no_user", "a user id is 8 hex digits");
    if (account_given && !parse_hex(argv[3], 16, &account)) return reply_fail(r, "bad_account", "an account id is 16 hex digits");
    uint32_t uid = (uint32_t)uid64;
    if (set && uid == 0) return reply_fail(r, "no_user", "the user id is missing");
    if (set && on_console && uid != where.uid) return reply_fail(r, "wrong_user", "the save is in the folder of user %08x", (unsigned)where.uid);

    uint8_t *block = malloc(SAVE_SFO_MAX), *inner = malloc(SAVE_SFO_MAX);
    if (!block || !inner) {
        free(block);
        free(inner);
        return reply_fail(r, "memory", "out of memory");
    }
    /* Đổi chủ gồm ba bước (tệp trong save, khối được bảo vệ, danh sách của máy). Hai bước đầu làm trên WORK_FILE; save thật chỉ được thay một lần, khi cả hai
     * đã xong, và được trả lại từ UNDO_FILE nếu bước cuối hỏng hay helper bị tắt đúng lúc đó (recover_owner_change). */
    const char *target = set ? WORK_FILE : image;
    char how[400] = "", text[400] = "", tmp[1100], key[1100];
    print_t before;
    uint8_t *png = NULL;
    size_t png_n = 0;
    off_t size = 0;
    int rc = 0;
    pthread_mutex_lock(&save_lock);
    do {
        if (g.mounted) {
            rc = reply_fail(r, "save_open", "a save is open; close it first");
            break;
        }
        if (set && on_console && title_running(where.title)) {
            rc = reply_fail(r, "running", "%s is running; close it first", where.title);
            break;
        }
        int kind = image_kind(image, &size), ps4 = kind == 1;
        if (!kind || (on_console && ps4 != where.ps4)) {
            rc = reply_fail(r, "save_missing", "%s: %s", image, kind ? "wrong folder for this kind of save" : strerror(errno));
            break;
        }
        /* Đọc khối được bảo vệ, dấu của máy và mã tài khoản đều dựa vào danh tính của tiến trình. */
        if (sony_enter(5000) != 0) {
            rc = reply_fail(r, "busy", "a package is being handed to the console");
            break;
        }
        int block_n = ps4 ? 0 : save_param_read(image, block, SAVE_SFO_MAX, how, sizeof how);
        int why_account = set && !account_given ? user_account(uid, &account) : 0;
        int have_mark = set && find_mark(image);
        sony_leave_now();
        if (why_account != 0) {
            /* Người dùng chưa kích hoạt thì đọc được và là 0; save của chính họ cũng mang mã 0 (đo trên FW 10.20). */
            rc = reply_fail(r, "no_account", "the account of user %08x could not be read", (unsigned)uid);
            break;
        }
        /* Bị từ chối đọc không có nghĩa là không có khối: đổi mỗi tệp bên trong thì save sẽ có hai chủ. Chỉ firmware không có thiết bị này mới được bỏ qua. */
        if (set && block_n < 0 && block_n != -ENOENT) {
            rc = reply_fail(r, "block_failed", "%d: %s", block_n, how);
            break;
        }
        save_sfo_info_t info;
        memset(&info, 0, sizeof info);
        if (!set && block_n > 0 && save_sfo_info(block, (size_t)block_n, &info) == 0) {
            reply_raw(r, "OK");
            report_owner(r, &info, "block");
            break;
        }
        if (set && on_console && save_db_ready(where.uid, ps4, text, sizeof text) != 0) {
            rc = reply_fail(r, "database", "%s", text);
            break;
        }
        if (set && !have_mark) {
            learn_mark_by_opening(image, inner);
            have_mark = machine_mark_known;
        }
        key_of(image, key, sizeof key);
        if (set && (copy_file(image, UNDO_FILE, &before) != 0 || copy_file(UNDO_FILE, WORK_FILE, NULL) != 0 || (ps4 && copy_file(key, WORK_KEY, NULL) != 0))) {
            rc = reply_fail(r, ps4 && errno == ENOENT ? "key_missing" : "copy_failed", "%s", strerror(errno));
            break;
        }
        if ((rc = open_save(target, !set, r)) != 0) break;
        int inner_n = read_inner_sfo(inner, SAVE_SFO_MAX);
        const uint8_t *real = block_n > 0 ? block : inner;
        int real_n = block_n > 0 ? block_n : inner_n;
        int have = real_n > 0 && save_sfo_info(real, (size_t)real_n, &info) == 0;
        save_usage_t usage = { info.blocks, 0, ((uint64_t)size + 1023u) / 1024u };
        struct statfs fs;
        if (have && statfs(MOUNT_POINT, &fs) == 0 && fs.f_bsize > 0 && fs.f_blocks > 0) {
            if (!usage.blocks) usage.blocks = (uint64_t)fs.f_blocks;
            usage.free_blocks = (uint64_t)fs.f_bfree <= usage.blocks ? (uint64_t)fs.f_bfree : 0;
        }
        const char *why = NULL;
        if (!have || (set && (!info.has_account || !info.has_user))) why = "no_owner_fields";
        /* Danh sách của máy ghi save theo tên bên trong; tệp mang tên khác thì sẽ sửa nhầm dòng của một save khác. */
        else if (set && on_console && strcmp(info.dir_name, where.file + 6) != 0) why = "name_mismatch";
        else if (set && inner_n > 0 && patch_owner(inner, (size_t)inner_n, account, uid, have_mark ? machine_mark : NULL) == 0 &&
                 write_inner_sfo(inner, (size_t)inner_n) != 0) why = "write_failed";
        else if (set && on_console) png = read_icon(&png_n);
        if (why) g.read_only = 1;
        int written = 0;
        char kept[1100];
        if ((rc = close_failed(close_save(&written, kept, sizeof kept), kept, r)) != 0) {
            if (g.mounted) g.read_only = 1; /* bản làm việc không bao giờ cần ghi lại: lần đóng sau chỉ việc xoá nó */
            break;
        }
        if (why) {
            rc = reply_fail(r, why, "%s", how);
            break;
        }
        if (!set) {
            reply_raw(r, "OK");
            report_owner(r, &info, "file");
            break;
        }
        if (block_n > 0) {
            int w = -EBUSY;
            if (sony_enter(8000) == 0) {
                w = patch_owner(block, (size_t)block_n, account, uid, have_mark ? machine_mark : NULL) == 0
                        ? save_param_write(WORK_FILE, block, (uint32_t)block_n, text, sizeof text) : -EINVAL;
                sony_leave();
            }
            if (w != 0) {
                rc = reply_fail(r, "block_failed", "%d: %s", w, text);
                break;
            }
        }
        if (stage_file(WORK_FILE, image, 0600, tmp, sizeof tmp) != 0) {
            rc = reply_fail(r, "save_write_failed", "%s", strerror(errno));
            break;
        }
        int journal = on_console ? open(JOURNAL, O_WRONLY | O_CREAT | O_TRUNC, 0644) : -1;
        if (journal >= 0) {
            if (write(journal, image, strlen(image)) < 0) plog("save: no journal (%s)", strerror(errno));
            fsync(journal);
            close(journal);
        }
        place_t placed = place_file(tmp, image, on_console ? where.title : "", &before);
        if (placed != PLACED) {
            rc = place_failed(placed, image, r);
            break;
        }
        info.account_id = account;
        info.user_id = uid;
        int row = 0;
        if (on_console && (row = save_db_upsert(where.uid, ps4, &info, &usage, text, sizeof text)) < 0) {
            /* Bên trong đã đổi chủ nhưng máy chưa liệt kê: người dùng không mở được save này. */
            rc = put_back(image, &where, text, r);
            break;
        }
        unlink(JOURNAL);
        if (png_n) put_icon(&where, png, png_n);
        plog("save: %s now belongs to %08x (mark %s)", image, (unsigned)uid, have_mark ? "set" : "kept");
        reply_raw(r, "OK");
        report_owner(r, &info, block_n > 0 ? "block" : "file");
        reply_int(r, "mark", have_mark);
        reply_str(r, "database", row == 1 ? "added" : row == 2 ? "updated" : "none");
    } while (0);
    if (set) {
        unlink(JOURNAL);
        unlink(WORK_FILE);
        unlink(WORK_KEY);
        unlink(UNDO_FILE);
        sync();
    }
    pthread_mutex_unlock(&save_lock);
    free(png);
    free(block);
    free(inner);
    return rc;
}
