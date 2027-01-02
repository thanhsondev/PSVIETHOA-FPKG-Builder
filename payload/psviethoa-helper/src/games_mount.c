/* Nối thư mục game vào chỗ máy tìm game (/system_ex/app/<mã>) và gắn ảnh .exfat chỉ đọc.
 *
 * Cách nối bằng nullfs, thứ tự tham số của nmount, việc /system_ex chỉ đọc từ FW 13, và toàn bộ giao tiếp với /dev/lvdctl (số lệnh, bố cục cấu trúc, cờ) lấy
 * từ ps5upload (payload/src/register.c, runtime.c), GPL-3.0-or-later, đo trên máy thật. Khác bản gốc ở một điểm cố ý: ở đây không bao giờ có MNT_FORCE. Ép
 * gỡ thứ đang có người dùng lấy mất tệp dưới chân game đang chạy; gỡ không được thì báo bận và để nguyên.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "games.h"

#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/stat.h>
#include <sys/uio.h>
#include <unistd.h>

#ifdef PSVH_HOST
int host_lvd_attach(const char *image);
int host_lvd_detach(int unit);
#endif

/* ── Bảng gắn ───────────────────────────────────────────────────────────── */

/* Lớp trên cùng thuộc loại type (NULL: loại nào cũng được) đang gắn đúng ở path, theo bảng gắn của máy. */
static int layer_at(const char *path, const char *type, struct statfs *out) {
    struct statfs *all = NULL;
    int found = 0;
    for (int i = mounts_copy(&all) - 1; i >= 0 && !found; i--) {
        if (strcmp(all[i].f_mntonname, path) != 0 || (type && strcmp(all[i].f_fstypename, type) != 0)) continue;
        *out = all[i];
        found = 1;
    }
    free(all);
    return found;
}

/* Thứ đang gắn đúng ở path: 1 và thông tin, 0 khi không có gì. Nơi nó lấy từ đó đã mất (ổ rút ra, thư mục bị xoá) thì statfs hỏng mà mối nối vẫn còn, nên phải
 * xem cả bảng gắn. */
static int mount_at(const char *path, struct statfs *out) {
    if (statfs(path, out) == 0) return strcmp(out->f_mntonname, path) == 0;
    return layer_at(path, NULL, out);
}

/* Bảng gắn của PS5 cắt đường dẫn ở 87 byte (MNAMELEN = 88): tên dài tới đó thì chỉ so được phần đầu. */
static int same_source(const char *from, const char *source) {
    size_t n = strlen(from);
    return strncmp(from, source, n) == 0 && (source[n] == 0 || n >= 87);
}

static void bind_path(const char *title, char *out, size_t cap) { snprintf(out, cap, "/system_ex/app/%s", title); }

int bind_look(const char *title, char *from, size_t cap) {
    char dst[64];
    struct statfs sf;
    bind_path(title, dst, sizeof dst);
    if (cap) from[0] = 0;
    if (!mount_at(dst, &sf)) return BIND_NONE;
    /* ShadowMount+ chồng lớp backport (unionfs) lên trên mối nối: thư mục của người dùng nằm ở lớp dưới. */
    int folder = strcmp(sf.f_fstypename, "nullfs") == 0 || layer_at(dst, "nullfs", &sf);
    if (cap) snprintf(from, cap, "%s", sf.f_mntfromname);
    return folder ? BIND_FOLDER : BIND_OTHER;
}

static int bind_is_ours(const char *title, const char *source) {
    char from[MNAMELEN + 1];
    return bind_look(title, from, sizeof from) == BIND_FOLDER && same_source(from, source);
}

int bind_is_live(const char *title, const char *source) {
    char eboot[96];
    struct stat st;
    snprintf(eboot, sizeof eboot, "/system_ex/app/%s/eboot.bin", title);
    return bind_is_ours(title, source) && stat(eboot, &st) == 0 && S_ISREG(st.st_mode);
}

/* ── nmount ─────────────────────────────────────────────────────────────── */

typedef struct {
    struct iovec v[32];
    int n;
} options_t;

/* Tên và giá trị đều kèm byte NUL; value = NULL là cờ không có giá trị. */
static void option(options_t *o, const char *key, const char *value) {
    o->v[o->n].iov_base = (void *)(uintptr_t)key;
    o->v[o->n++].iov_len = strlen(key) + 1;
    o->v[o->n].iov_base = (void *)(uintptr_t)value;
    o->v[o->n++].iov_len = value ? strlen(value) + 1 : 0;
}

/* FW 13 gắn /system_ex chỉ đọc nên không tạo được điểm gắn: đổi sang ghi được bằng chính hệ tệp và thiết bị của nó. */
static int make_writable(const char *at) {
    struct statfs sf;
    options_t o = { .n = 0 };
    if (!mount_at(at, &sf)) return -1;
    option(&o, "fstype", sf.f_fstypename);
    option(&o, "fspath", at);
    option(&o, "from", sf.f_mntfromname);
    int rc = nmount(o.v, (unsigned)o.n, MNT_UPDATE);
    plog("games: %s made writable -> %d (%s)", at, rc, rc ? strerror(errno) : "ok");
    return rc;
}

/* Gỡ từng lớp mà mine(arg) còn nhận là của mình. Đang bận thì đợi tối đa 5 giây: máy còn giữ tệp một lúc sau khi game đóng. */
static int unmount_politely(const char *at, int (*mine)(const void *), const void *arg, char *why, size_t cap) {
    for (int i = 0; mine(arg); i++) {
        if (unmount(at, 0) == 0) continue;
        int e = errno;
        if (e != EBUSY || i >= 20) {
            snprintf(why, cap, "%s: %s", at, strerror(e));
            plog("games: unmount %s failed: %s", at, strerror(e));
            errno = e;
            return -1;
        }
        nap_ms(250);
    }
    return 0;
}

/* ── Thư mục ────────────────────────────────────────────────────────────── */

int bind_mount(const char *title, const char *source, int *made, char *why, size_t cap) {
    char dst[64], from[MNAMELEN + 1];
    options_t o = { .n = 0 };
    *made = 0;
    bind_path(title, dst, sizeof dst);
    if (mkdir("/system_ex/app", 0755) != 0 && errno != EEXIST && errno != EROFS) {
        snprintf(why, cap, "/system_ex/app: %s", strerror(errno));
        return -1;
    }
    int rc = mkdir(dst, 0755);
    if (rc != 0 && errno == EROFS && make_writable("/system_ex") == 0) rc = mkdir(dst, 0755);
    if (rc != 0 && errno != EEXIST) {
        snprintf(why, cap, "%s: %s", dst, strerror(errno));
        return -1;
    }
    *made = rc == 0;
    if (bind_look(title, from, sizeof from) != BIND_NONE) {
        snprintf(why, cap, "%s already holds %s", dst, from);
        return -1;
    }
    option(&o, "fstype", "nullfs");
    option(&o, "from", source);
    option(&o, "fspath", dst);
    rc = nmount(o.v, (unsigned)o.n, 0);
    plog("games: %s -> %s: %s", source, dst, rc ? strerror(errno) : "connected");
    if (rc != 0) {
        snprintf(why, cap, "%s: %s", dst, strerror(errno));
        return -1;
    }
    /* nmount có thể trả 0 mà bảng gắn không đổi, hoặc gắn xong mà không thấy tệp bên dưới. */
    if (!bind_is_live(title, source)) {
        char ignored[128];
        (void)bind_unmount(title, source, ignored, sizeof ignored);
        snprintf(why, cap, "%s does not show the game's files", dst);
        return -1;
    }
    return 0;
}

typedef struct {
    const char *title, *source;
} bind_t;

static int bind_mine(const void *arg) {
    const bind_t *b = arg;
    return bind_is_ours(b->title, b->source);
}

int bind_unmount(const char *title, const char *source, char *why, size_t cap) {
    char dst[64];
    bind_t b = { title, source };
    bind_path(title, dst, sizeof dst);
    if (cap) why[0] = 0;
    return unmount_politely(dst, bind_mine, &b, why, cap);
}

typedef struct {
    const char *title;
    int all;
} release_t;

static int release_mine(const void *arg) {
    const release_t *r = arg;
    int held = bind_look(r->title, NULL, 0);
    return held == BIND_FOLDER || (r->all && held == BIND_OTHER);
}

int bind_release(const char *title, int all, char *why, size_t cap) {
    char dst[64];
    release_t r = { title, all };
    bind_path(title, dst, sizeof dst);
    if (cap) why[0] = 0;
    return unmount_politely(dst, release_mine, &r, why, cap);
}

int bind_save(const char *title, bind_stack_t *s) {
    char dst[64];
    struct statfs *all = NULL;
    int n = mounts_copy(&all), layers = 0;
    bind_path(title, dst, sizeof dst);
    for (int i = 0; i < n && layers < BIND_LAYERS; i++) {
        int folder = strcmp(all[i].f_fstypename, "nullfs") == 0, over = strcmp(all[i].f_fstypename, "unionfs") == 0;
        if (strcmp(all[i].f_mntonname, dst) != 0 || (!folder && !over)) continue;
        if (s) {
            /* unionfs ghi thêm "<above>:" trước đường dẫn. */
            const char *from = all[i].f_mntfromname + (over && strncmp(all[i].f_mntfromname, "<above>:", 8) == 0 ? 8 : 0);
            snprintf(s->layer[layers].from, sizeof s->layer[layers].from, "%s", from);
            s->layer[layers].over = over;
            s->layer[layers].read_only = (all[i].f_flags & MNT_RDONLY) != 0;
        }
        layers++;
    }
    free(all);
    if (s) s->n = layers;
    return layers;
}

int bind_restore(const char *title, const bind_stack_t *s, char *why, size_t cap) {
    char dst[64];
    bind_path(title, dst, sizeof dst);
    if (cap) why[0] = 0;
    for (int i = bind_save(title, NULL); i < s->n; i++) {
        const bind_layer_t *l = &s->layer[i];
        options_t o = { .n = 0 };
        option(&o, "fstype", l->over ? "unionfs" : "nullfs");
        option(&o, "from", l->from);
        option(&o, "fspath", dst);
        if (l->over) {
            /* Như ShadowMount+ gắn lớp backport. */
            option(&o, "copymode", "transparent");
            option(&o, "noatime", NULL);
            option(&o, "fnodup", NULL);
        }
        int rc = nmount(o.v, (unsigned)o.n, l->read_only ? MNT_RDONLY : 0);
        plog("games: %s -> %s: %s", l->from, dst, rc ? strerror(errno) : "connected again");
        if (rc != 0) {
            snprintf(why, cap, "%s: %s", l->from, strerror(errno));
            return -1;
        }
    }
    return 0;
}

/* ── Ảnh đĩa .exfat ─────────────────────────────────────────────────────── */

/* Bố cục cố định của nhân PS5: không đổi thứ tự trường. */
typedef struct {
    uint16_t    source_type; /* 1 = tệp */
    uint16_t    flags;       /* 1 = không có bitmap */
    uint32_t    zero;
    const char *path;
    uint64_t    offset, size;
    const char *bitmap;
    uint64_t    bitmap_offset, bitmap_size;
} lvd_layer_t;
typedef struct {
    uint32_t     version;
    int32_t      unit;       /* vào: -1 = máy tự chọn; ra: số được cấp */
    uint32_t     sector, secondary;
    uint16_t     flags, image_type;
    uint32_t     layers;
    uint64_t     size;
    lvd_layer_t *layer;
} lvd_attach_t;
typedef struct {
    uint32_t zero;
    int32_t  unit;
    uint8_t  reserved[0x20];
} lvd_detach_t;
_Static_assert(sizeof(lvd_layer_t) == 0x38 && sizeof(lvd_attach_t) == 0x28 && sizeof(lvd_detach_t) == 0x28, "bo cuc lvdctl");

#define LVD_ATTACH        0xC0286D00UL
#define LVD_DETACH        0xC0286D01UL
#define LVD_EXFAT_RO      0x1Cu    /* chỉ đọc: game không ghi gì vào ảnh, và ảnh trên ổ không bao giờ bị sửa */
#define LVD_SINGLE        0x10000u
#define LVD_WAIT_MS       2000u

void image_point(const char *title, char *out, size_t cap) { snprintf(out, cap, GAME_IMAGE_BASE "/%s", title); }

/* Nút /dev/lvd<N> hiện ra (hoặc biến mất) chậm hơn câu trả lời của nhân một chút. */
static int wait_node(int unit, int there) {
    char node[32];
    struct stat st;
    snprintf(node, sizeof node, "/dev/lvd%d", unit);
    for (unsigned t = 0; (stat(node, &st) == 0) != there; t += 10) {
        if (t >= LVD_WAIT_MS) return -1;
        nap_ms(10);
    }
    return 0;
}

static int attach(const char *image, uint64_t size) {
#ifdef PSVH_HOST
    (void)size;
    return host_lvd_attach(image);
#else
    lvd_layer_t layer;
    lvd_attach_t a;
    memset(&layer, 0, sizeof layer);
    memset(&a, 0, sizeof a);
    layer.source_type = 1;
    layer.flags = 1;
    layer.path = image;
    layer.size = size;
    a.unit = -1;
    a.sector = 512;
    a.secondary = LVD_SINGLE;
    a.flags = LVD_EXFAT_RO;
    a.layers = 1;
    a.size = size;
    a.layer = &layer;
    int fd = open("/dev/lvdctl", O_RDWR);
    if (fd < 0) return -1;
    int rc = ioctl(fd, LVD_ATTACH, &a), e = errno;
    close(fd);
    /* Vài firmware trả 0 mà không cấp số nào. */
    errno = rc != 0 ? e : EINVAL;
    return rc == 0 && a.unit >= 0 ? a.unit : -1;
#endif
}

static void detach(int unit) {
#ifdef PSVH_HOST
    int rc = host_lvd_detach(unit);
#else
    lvd_detach_t d;
    memset(&d, 0, sizeof d);
    d.unit = unit;
    int fd = open("/dev/lvdctl", O_RDWR), rc = fd < 0 ? -1 : ioctl(fd, LVD_DETACH, &d);
    if (fd >= 0) close(fd);
#endif
    /* Không trả được thì ảnh chỉ bị giữ tới lần khởi động lại sau; không có gì hỏng. */
    plog("games: lvd%d released -> %d", unit, rc);
    if (rc == 0) (void)wait_node(unit, 0);
}

static int image_unit(const char *title) {
    char at[64];
    struct statfs sf;
    image_point(title, at, sizeof at);
    return mount_at(at, &sf) && strncmp(sf.f_mntfromname, "/dev/lvd", 8) == 0 && sf.f_mntfromname[8] >= '0' && sf.f_mntfromname[8] <= '9' ? atoi(sf.f_mntfromname + 8) : -1;
}

static int image_mine(const void *title) { return image_unit(title) >= 0; }

int image_mount(const char *title, const char *image, char *why, size_t cap) {
    char at[64], node[32], message[256] = "";
    struct stat st;
    struct statfs sf;
    image_point(title, at, sizeof at);
    /* Gắn sẵn từ trước (helper vừa nạp lại): dùng tiếp. Chỉ helper này gắn ở đây, và mỗi mã game một ảnh. */
    if (image_unit(title) >= 0) return 0;
    if (mount_at(at, &sf)) {
        snprintf(why, cap, "%s is taken by %s", at, sf.f_mntfromname);
        return -1;
    }
    /* Xem lại ngay trước khi giao cho nhân: tệp có thể đã bị thay hoặc bị cắt từ lần kiểm tra trước. */
    exfat_t x;
    if (exfat_open(&x, image, why, cap) != 0) return -1;
    exfat_close(&x);
    if (stat(image, &st) != 0 || ((void)mkdir(GAME_IMAGE_BASE, 0755), mkdir(at, 0755) != 0 && errno != EEXIST)) {
        snprintf(why, cap, "%s", strerror(errno));
        return -1;
    }
    int unit = attach(image, (uint64_t)st.st_size);
    if (unit < 0) {
        snprintf(why, cap, "lvd: %s", strerror(errno));
        rmdir(at);
        return -1;
    }
    snprintf(node, sizeof node, "/dev/lvd%d", unit);
    options_t o = { .n = 0 };
    option(&o, "fstype", "exfatfs");
    option(&o, "from", node);
    option(&o, "fspath", at);
    option(&o, "budgetid", "game");
    option(&o, "large", "yes");
    option(&o, "timezone", "static");
    option(&o, "ignoreacl", NULL);
    option(&o, "async", NULL);
    option(&o, "noatime", NULL);
    option(&o, "automounted", NULL);
    option(&o, "errmsg", "");
    o.v[o.n - 1].iov_base = message;
    o.v[o.n - 1].iov_len = sizeof message;
    int rc = wait_node(unit, 1) == 0 ? nmount(o.v, (unsigned)o.n, MNT_RDONLY) : (errno = ENXIO, -1), e = errno;
    plog("games: %s (lvd%d) -> %s: %s", image, unit, at, rc ? strerror(e) : "mounted");
    if (rc == 0 && image_unit(title) == unit) return 0;
    snprintf(why, cap, "%s", rc == 0 ? "the image did not appear" : message[0] ? message : strerror(e));
    if (rc == 0) {
        char ignored[128];
        (void)unmount_politely(at, image_mine, title, ignored, sizeof ignored);
    }
    detach(unit);
    rmdir(at);
    return -1;
}

int image_unmount(const char *title, char *why, size_t cap) {
    char at[64];
    int unit = image_unit(title);
    image_point(title, at, sizeof at);
    if (cap) why[0] = 0;
    if (unit >= 0) {
        if (unmount_politely(at, image_mine, title, why, cap) != 0) return -1;
        detach(unit);
    }
    rmdir(at);
    return 0;
}
