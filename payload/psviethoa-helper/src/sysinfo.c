/* Thông tin và điều khiển máy: nhiệt độ, quạt, ổ đĩa, tiến trình, game đang chạy, mở / đóng game, nguồn.
 *
 * Lời gọi, cỡ bộ đệm và các bẫy đo trên máy thật lấy từ ps5upload (payload/src/hw_info.c, fan_servo.c, runtime.c, register.c, proc_list.c),
 * GPL-3.0-or-later. Ký hiệu tuỳ chọn được tìm lúc chạy (dlsym): thiếu một ký hiệu lúc nạp thì bộ nạp của máy lặng lẽ bỏ cả ELF.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"

#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/stat.h>
#include <sys/sysctl.h>
#include <sys/time.h>
#include <time.h>
#include <unistd.h>
#ifndef PSVH_HOST
#include <sys/user.h>
#endif

#define SYMBOL(type, name) ((type)dlsym(RTLD_DEFAULT, name))

/* ── Tiến trình và game đang chạy ───────────────────────────────────────── */

typedef struct {
    int      pid;
    long     rss_pages;
    uint32_t app_id;
    char     title[16];
    char     name[24];
} process_t;

/* title_id nằm ở offset 16 (cấu trúc trong samples/ps của SDK đặt ở 20 và chỉ đọc được năm ký tự cuối). */
typedef struct {
    uint32_t app_id;
    uint64_t unknown;
    char     title_id[14];
    char     rest[0x3c];
} app_info_t;

#ifdef PSVH_HOST
int host_processes(process_t *out, int cap);
int host_mounts(struct statfs **out);
#endif

static int list_processes(process_t *out, int cap) {
#ifdef PSVH_HOST
    return host_processes(out, cap);
#else
    typedef int (*app_info_fn)(int, app_info_t *);
    app_info_fn app_info = SYMBOL(app_info_fn, "sceKernelGetAppInfo");
    if (!app_info) return -1; /* không có hàm này thì không biết game nào đang chạy */
    int mib[4] = { CTL_KERN, KERN_PROC, KERN_PROC_PROC, 0 };
    size_t size = 0;
    if (sysctl(mib, 4, NULL, &size, NULL, 0) != 0) return -1;
    size += size / 4 + 1024;
    uint8_t *buf = malloc(size);
    if (!buf || sysctl(mib, 4, buf, &size, NULL, 0) != 0) {
        free(buf);
        return -1;
    }
    int n = 0;
    for (uint8_t *p = buf; p + 600 < buf + size && n < cap;) {
        int record = *(int *)p;
        if (record <= 0) break;
        process_t *q = &out[n];
        memset(q, 0, sizeof *q);
        q->pid = *(int *)(p + 72);
        q->rss_pages = *(long *)(p + 264);
        memcpy(q->name, p + 447, 19);
        app_info_t info;
        memset(&info, 0, sizeof info);
        if (app_info(q->pid, &info) == 0) {
            q->app_id = info.app_id;
            memcpy(q->title, info.title_id, sizeof info.title_id);
            q->title[sizeof info.title_id] = 0;
        }
        n++;
        p += record;
    }
    free(buf);
    return n;
#endif
}

static int is_game(const process_t *p) { return p->app_id && valid_title_id(p->title) && strncmp(p->title, "NPXS", 4) != 0; }

static int running_pid;

#ifndef PSVH_HOST
static int process_started_at(int pid, uint64_t *since) {
    int mib[4] = { CTL_KERN, KERN_PROC, KERN_PROC_PID, pid };
    struct kinfo_proc proc;
    size_t size = sizeof proc;
    if (sysctl(mib, 4, &proc, &size, NULL, 0) != 0 || size < sizeof proc) return -1;
    struct timeval now;
    if (gettimeofday(&now, NULL) != 0) return -1;
    uint64_t started = (uint64_t)proc.ki_start.tv_sec * 1000u + (uint64_t)proc.ki_start.tv_usec / 1000u;
    uint64_t current = (uint64_t)now.tv_sec * 1000u + (uint64_t)now.tv_usec / 1000u;
    if (started > current) return -1;
    uint64_t elapsed = current - started;
    if (elapsed > (uint64_t)(uptime_seconds() * 1000.0) + 60000u) return -1;
    uint64_t now_mono = mono_ms();
    if (elapsed > now_mono) return -1;
    *since = now_mono - elapsed;
    return 0;
}
#endif

/* Ứng dụng chiếm màn hình lớn theo hệ thống, 0 khi không có hoặc firmware không cho biết. */
static uint32_t big_app(void) {
    typedef int (*get_fn)(void);
    get_fn get = SYMBOL(get_fn, "sceSystemServiceGetAppIdOfRunningBigApp");
    int id = get ? get() : 0;
    return id > 0 ? (uint32_t)id : 0;
}

/* Game (không phải ứng dụng hệ thống NPXS…) đang chạy, kể cả khi đang tạm dừng ở nền. Có nhiều ứng dụng cùng chạy thì lấy ứng dụng hệ thống coi là game. */
int running_title(char title[16], uint32_t *app_id) {
    process_t *list = calloc(600, sizeof *list);
    const process_t *best = NULL;
    title[0] = 0;
    if (app_id) *app_id = 0;
    int n = list ? list_processes(list, 600) : -1;
    uint32_t big = n > 0 ? big_app() : 0;
    for (int i = 0; i < n; i++)
        if (is_game(&list[i]) && (!best || (list[i].app_id == big && best->app_id != big))) best = &list[i];
    if (best) {
        memcpy(title, best->title, 16);
        if (app_id) *app_id = best->app_id;
        __atomic_store_n(&running_pid, best->pid, __ATOMIC_RELEASE);
    } else {
        __atomic_store_n(&running_pid, 0, __ATOMIC_RELEASE);
    }
    free(list);
    return n < 0 ? -1 : best != NULL;
}

int title_is_running(const char *title) {
    process_t *list = calloc(600, sizeof *list);
    int n = list ? list_processes(list, 600) : -1, found = 0;
    for (int i = 0; i < n && !found; i++) found = is_game(&list[i]) && strcmp(list[i].title, title) == 0;
    free(list);
    return n < 0 ? -1 : found;
}

/* PROCESSES */
int cmd_processes(reply_t *r) {
    process_t *list = calloc(600, sizeof *list);
    int n = list ? list_processes(list, 600) : -1;
    if (n < 0) {
        free(list);
        return reply_fail(r, "sysctl", "%s", strerror(errno));
    }
    long page = getpagesize();
    reply_raw(r, "OK");
    for (int i = 0; i < n; i++) {
        reply_raw(r, "\nPROCESS");
        reply_int(r, "pid", list[i].pid);
        reply_str(r, "name", list[i].name);
        reply_str(r, "title", list[i].title);
        reply_int(r, "memory", (long long)list[i].rss_pages * page);
        reply_int(r, "self", list[i].pid == getpid());
    }
    free(list);
    return 0;
}

/* ── INFO ───────────────────────────────────────────────────────────────── */

/* Quạt: GET 0xC01C8F08 và SET 0xC01C8F07 chuyển đúng 28 byte, byte 5 là nhiệt độ đích (°C). Bộ đệm nhỏ hơn làm tràn ngăn xếp; không bao giờ SET một bộ
 * đệm toàn số 0 vì các byte còn lại là cả cấu hình quạt. */
#define FAN_GET    0xC01C8F08UL
#define FAN_SET    0xC01C8F07UL
#define FAN_DUTY   0xC0148F02UL
#define FAN_BYTES  28
#define FAN_TARGET 5
#define FAN_MIN    45
#define FAN_MAX    80

static int fan_ioctl(unsigned long request, uint8_t *buf) {
#ifdef PSVH_HOST
    static uint8_t profile[64] = { 0, 0, 0, 0, 0, 69 };
    if (request == FAN_GET) memcpy(buf, profile, FAN_BYTES);
    else if (request == FAN_SET) memcpy(profile, buf, FAN_BYTES);
    else buf[2] = 0x48, buf[3] = 1;
    return 0;
#else
    int fd = open("/dev/icc_fan", O_RDONLY);
    if (fd < 0) return -1;
    int rc = ioctl(fd, request, buf);
    int e = errno;
    close(fd);
    errno = e;
    return rc < 0 ? -1 : 0;
#endif
}

/* Nhiệt độ đích do Sony đặt cho máy này: giá trị để trả về mặc định, và trần cho giá trị người dùng đặt. Lưu cùng giá trị cuối do chính helper đặt, vì sau khi
 * helper nạp lại, giá trị đang có trong máy có thể là của lần đặt trước. Tệp: "<mặc định> <của mình>". */
#define FAN_FILE PSVH_DATA "/fan"
static pthread_mutex_t fan_lock = PTHREAD_MUTEX_INITIALIZER;
static int fan_stock, fan_ours;

static void fan_save(void) {
    char text[32];
    int fd = open(FAN_FILE, O_WRONLY | O_CREAT | O_TRUNC, 0644);
    if (fd < 0) return;
    int n = snprintf(text, sizeof text, "%d %d\n", fan_stock, fan_ours);
    if (write(fd, text, (size_t)n) != n) plog("fan: the default could not be kept");
    close(fd);
}

static int fan_default(void) {
    static int loaded;
    pthread_mutex_lock(&fan_lock);
    if (!loaded) {
        char text[32];
        loaded = 1;
        if (read_small_file(FAN_FILE, text, sizeof text) <= 0 || sscanf(text, "%d %d", &fan_stock, &fan_ours) != 2 || fan_stock < 0 || fan_stock > 110) fan_stock = fan_ours = 0;
    }
    if (!fan_stock && !rest_quiet()) {
        uint8_t buf[256];
        memset(buf, 0, sizeof buf);
        if (fan_ioctl(FAN_GET, buf) == 0 && buf[FAN_TARGET] >= FAN_MIN && buf[FAN_TARGET] <= 110 && buf[FAN_TARGET] != fan_ours) {
            fan_stock = buf[FAN_TARGET];
            fan_save();
        }
    }
    int c = fan_stock;
    pthread_mutex_unlock(&fan_lock);
    return c;
}

static void model_name(char *out, size_t cap) {
    typedef int (*name_fn)(char *);
    static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
    static char cached[64];
    static int asked;
    pthread_mutex_lock(&lock);
    if (!asked) {
        name_fn get = SYMBOL(name_fn, "sceKernelGetHwModelName");
        char *buf = calloc(1, 1024);
        asked = 1;
        if (get && buf && get(buf) == 0) snprintf(cached, sizeof cached, "%.60s", buf);
        free(buf);
    }
    snprintf(out, cap, "%s", cached);
    pthread_mutex_unlock(&lock);
}

static int sensor(const char *name, int with_id) {
    typedef int (*plain_fn)(int *);
    typedef int (*channel_fn)(int, int *);
    void *fn = dlsym(RTLD_DEFAULT, name);
    int value = 0;
    if (!fn) return 0;
    int rc = with_id ? ((channel_fn)fn)(0, &value) : ((plain_fn)fn)(&value);
    return rc == 0 && value > 0 && value <= 150 ? value : 0;
}

static uint64_t sensors_read_at; /* 0 = đọc lại ở lần hỏi kế tiếp */
static uint64_t running_since_ms;

/* INFO: gọi mỗi vài giây khi trang Máy PS5 đang mở. Kết quả cảm biến được giữ 1 giây để nhiều cửa sổ hỏi cùng lúc không dồn lời gọi. */
int cmd_info(reply_t *r) {
    static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
    static int cpu, soc, duty, target;
    char fw[16], model[64], title[16];
    uint32_t app = 0;
    pthread_mutex_lock(&lock);
    uint64_t read_at = __atomic_load_n(&sensors_read_at, __ATOMIC_ACQUIRE);
    /* Bộ điều khiển quạt đang bị tắt hoặc vừa bật lại quanh chế độ nghỉ: không đụng vào, trả số cũ. */
    if ((!read_at || mono_ms() - read_at > 1000) && !rest_quiet()) {
        uint8_t buf[256];
        cpu = sensor("sceKernelGetCpuTemperature", 0);
        soc = sensor("sceKernelGetSocSensorTemperature", 1);
        memset(buf, 0, sizeof buf);
        target = fan_ioctl(FAN_GET, buf) == 0 ? buf[FAN_TARGET] : 0;
        memset(buf, 0, sizeof buf);
        duty = fan_ioctl(FAN_DUTY, buf) == 0 ? (buf[2] | buf[3] << 8) * 100 / 1024 : -1;
        __atomic_store_n(&sensors_read_at, mono_ms(), __ATOMIC_RELEASE);
    }
    int c = cpu, s = soc, d = duty, t = target;
    pthread_mutex_unlock(&lock);
    firmware_text(fw, sizeof fw);
    model_name(model, sizeof model);
    running_title(title, &app);
    reply_raw(r, "OK");
    reply_str(r, "fw", fw);
    reply_str(r, "model", model);
    reply_int(r, "uptime", (long long)uptime_seconds());
    if (c) reply_int(r, "cpu_temp", c);
    if (s) reply_int(r, "soc_temp", s);
    if (d >= 0) reply_int(r, "fan", d > 100 ? 100 : d);
    if (t) reply_int(r, "fan_target", t);
    int own = fan_default();
    if (own) reply_int(r, "fan_default", own);
    reply_str(r, "running", title);
    if (title[0]) {
        char name[256];
        title_display_name(title, name, sizeof name);
        reply_str(r, "running_name", name);
        int pid = __atomic_load_n(&running_pid, __ATOMIC_ACQUIRE);
        static int seen_pid;
        if (pid != seen_pid) {
            seen_pid = pid;
#ifndef PSVH_HOST
            uint64_t since = 0;
            if (pid > 0 && process_started_at(pid, &since) == 0) __atomic_store_n(&running_since_ms, since, __ATOMIC_RELEASE);
            else __atomic_store_n(&running_since_ms, 0, __ATOMIC_RELEASE);
#else
            __atomic_store_n(&running_since_ms, 0, __ATOMIC_RELEASE);
#endif
        }
        uint64_t since = __atomic_load_n(&running_since_ms, __ATOMIC_ACQUIRE);
        if (since && mono_ms() >= since) reply_int(r, "running_for", (long long)((mono_ms() - since) / 1000));
    }
    reply_int(r, "installing", install_inflight(NULL) ? 1 : 0);
    reply_int(r, "dumping", dump_running());
    return 0;
}

/* FAN <°C | default>: đặt nhiệt độ đích. Máy tự trả về mặc định mỗi khi mở / thoát game và khi thức dậy. */
int cmd_fan(int argc, char **argv, reply_t *r) {
    int own = fan_default();
    int back_to_default = argc > 1 && strcmp(argv[1], "default") == 0;
    long asked = 0;
    if (!back_to_default && (argc < 2 || !parse_int(argv[1], FAN_MIN, FAN_MAX, &asked) || (own && asked > own)))
        return reply_fail(r, "bad_value", "%d to %d", FAN_MIN, own && own < FAN_MAX ? own : FAN_MAX);
    int c = back_to_default ? own : (int)asked;
    uint8_t cur[256], back[256];
    if (!own) return reply_fail(r, "unsupported", "the fan profile could not be read");
    if (rest_quiet()) return reply_fail(r, "waking", "the console is just waking up; try again in a minute");
    memset(cur, 0, sizeof cur);
    if (fan_ioctl(FAN_GET, cur) != 0 || cur[FAN_TARGET] == 0) return reply_fail(r, "unsupported", "the fan profile could not be read");
    cur[FAN_TARGET] = (uint8_t)c;
    memcpy(back, cur, sizeof back);
    if (fan_ioctl(FAN_SET, back) != 0) return reply_fail(r, "refused", "%s", strerror(errno));
    memset(back, 0, sizeof back);
    if (fan_ioctl(FAN_GET, back) != 0 || back[FAN_TARGET] != c) return reply_fail(r, "not_applied", "the console kept %d", back[FAN_TARGET]);
    pthread_mutex_lock(&fan_lock);
    fan_ours = back_to_default ? 0 : c;
    fan_save();
    pthread_mutex_unlock(&fan_lock);
    __atomic_store_n(&sensors_read_at, 0, __ATOMIC_RELEASE);
    plog("fan: target %d", c);
    reply_raw(r, "OK");
    reply_int(r, "fan_target", c);
    return 0;
}

/* ── Ổ đĩa ──────────────────────────────────────────────────────────────── */

/* MNT_NOWAIT: MNT_WAIT có thể treo vì một ổ hỏng. getmntinfo trả về bộ đệm tĩnh nên phải có khoá. */
int mounts_copy(struct statfs **out) {
#ifdef PSVH_HOST
    return host_mounts(out);
#else
    static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
    struct statfs *live = NULL;
    *out = NULL;
    pthread_mutex_lock(&lock);
    int n = getmntinfo(&live, MNT_NOWAIT);
    if (n > 0 && (*out = malloc((size_t)n * sizeof **out)) != NULL) memcpy(*out, live, (size_t)n * sizeof **out);
    else n = 0;
    pthread_mutex_unlock(&lock);
    return n;
#endif
}

/* VOLUMES: bộ nhớ trong, M.2 / USB mở rộng (/mnt/ext0, /mnt/ext1) và ổ USB thường (/mnt/usb0…). */
int cmd_volumes(reply_t *r) {
    struct statfs *m = NULL;
    int n = mounts_copy(&m), user = 0;
    reply_raw(r, "OK");
    for (int i = 0; i < n; i++) user |= strcmp(m[i].f_mntonname, "/user") == 0;
    for (int i = 0; i < n; i++) {
        const char *at = m[i].f_mntonname, *from = m[i].f_mntfromname, *kind = NULL;
        if (strcmp(at, user ? "/user" : "/data") == 0) kind = "internal";
        else if (strncmp(at, "/mnt/ext", 8) == 0 && at[8] >= '0' && at[8] <= '9' && !at[9]) kind = strncmp(from, "/dev/nvme", 9) == 0 ? "m2" : "extended";
        else if (strncmp(at, "/mnt/usb", 8) == 0 && at[8] >= '0' && at[8] <= '9' && !at[9]) kind = "usb";
        if (!kind || m[i].f_blocks == 0 || (strcmp(kind, "internal") != 0 && strncmp(from, "/dev/", 5) != 0)) continue;
        long long unit = (long long)m[i].f_bsize, avail = (long long)m[i].f_bavail;
        reply_raw(r, "\nVOLUME");
        reply_str(r, "path", at);
        reply_str(r, "kind", kind);
        reply_str(r, "device", from);
        reply_str(r, "fs", m[i].f_fstypename);
        reply_int(r, "total", (long long)m[i].f_blocks * unit);
        reply_int(r, "free", avail > 0 ? avail * unit : 0);
    }
    free(m);
    return 0;
}

/* ── DU: dung lượng một thư mục ─────────────────────────────────────────── */

typedef struct {
    long long bytes, files, dirs;
    uint64_t  until;
    int       partial;
    dev_t     dev;
} usage_t;

static void measure(const char *path, int depth, usage_t *u) {
    if (depth > 24 || mono_ms() > u->until) {
        u->partial = 1;
        return;
    }
    DIR *d = opendir(path);
    if (!d) return;
    struct dirent *e;
    /* Cấp trên heap: thư mục lồng nhau sâu thì khung ngăn xếp phải nhỏ. */
    char *child = malloc(1200);
    while (child && (e = readdir(d)) != NULL) {
        struct stat st;
        if (!strcmp(e->d_name, ".") || !strcmp(e->d_name, "..")) continue;
        if (snprintf(child, 1200, "%s/%s", path, e->d_name) >= 1200 || lstat(child, &st) != 0) continue;
        if (S_ISDIR(st.st_mode)) {
            u->dirs++;
            if (st.st_dev == u->dev) measure(child, depth + 1, u);
        } else if (S_ISREG(st.st_mode)) {
            u->files++;
            u->bytes += st.st_size;
        }
    }
    free(child);
    closedir(d);
}

/* DU <đường dẫn>: tối đa 20 giây, không đi theo liên kết và không sang ổ khác. */
int cmd_du(int argc, char **argv, reply_t *r) {
    struct stat st;
    usage_t u;
    if (argc < 2 || argv[1][0] != '/' || stat(argv[1], &st) != 0) return reply_fail(r, "bad_path", "%s", argc > 1 ? strerror(errno) : "DU <path>");
    memset(&u, 0, sizeof u);
    u.until = mono_ms() + 20000;
    u.dev = st.st_dev;
    if (S_ISDIR(st.st_mode)) measure(argv[1], 0, &u);
    else {
        u.bytes = st.st_size;
        u.files = 1;
    }
    reply_raw(r, "OK");
    reply_int(r, "bytes", u.bytes);
    reply_int(r, "files", u.files);
    reply_int(r, "dirs", u.dirs);
    reply_int(r, "partial", u.partial);
    return 0;
}

/* ── Mở / đóng game ─────────────────────────────────────────────────────── */

typedef struct {
    uint32_t size;
    uint32_t user_id;
    uint32_t app_opt;
    uint64_t crash_report;
    uint32_t check_flag;
} launch_ctx_t;

/* LAUNCH <PPSA12345> */
int cmd_launch(int argc, char **argv, reply_t *r) {
    typedef int (*launch_fn)(const char *, char **, launch_ctx_t *);
    typedef int (*void_fn)(void);
    if (argc < 2 || !valid_title_id(argv[1])) return reply_fail(r, "bad_title", "LAUNCH <title id>");
    launch_fn launch = SYMBOL(launch_fn, "sceSystemServiceLaunchApp");
    void_fn lnc_init = SYMBOL(void_fn, "sceLncUtilInitialize");
    if (!launch) return reply_fail(r, "unsupported", "sceSystemServiceLaunchApp is missing");
    if (sony_enter(5000) != 0) return reply_fail(r, "busy", "a package is being handed to the console");
    uint32_t user = front_user();
    if (!user) {
        sony_leave_now();
        return reply_fail(r, "no_user", "nobody is signed in on the console");
    }
    launch_ctx_t ctx;
    char *none[1] = { NULL };
    memset(&ctx, 0, sizeof ctx);
    ctx.size = sizeof ctx;
    ctx.user_id = user;
    if (lnc_init) lnc_init();
    int before = title_is_running(argv[1]);
    int rc = launch(argv[1], none, &ctx);
    /* Giữ khoá tới khi game hiện trong danh sách tiến trình: UNINSTALL và SAVE_* kiểm tra "game đang chạy" không được lọt vào đúng khoảng này. */
    int tries = rc >= 0 ? 50 : 30;
    for (int i = 0; i < tries && title_is_running(argv[1]) == 0; i++) nap_ms(100);
    /* Ngay sau khi máy cài xong một bản update, lời gọi này có lúc trả lỗi mà game vẫn mở (đo được 0x816b000d trên FW 10.20): tin danh sách tiến trình
     * hơn mã trả về. Game đã chạy từ trước thì lỗi vẫn là lỗi. */
    int opened = rc < 0 && before == 0 && title_is_running(argv[1]) > 0;
    sony_leave();
    plog("launch: %s -> 0x%08x%s", argv[1], (unsigned)rc, opened ? ", running all the same" : "");
    if (opened) {
        char title[16];
        uint32_t app = 0;
        (void)running_title(title, &app);
        reply_raw(r, "OK");
        reply_int(r, "app_id", app);
        return 0;
    }
    /* Từ 0 trở lên là mã ứng dụng mới; chỉ số âm mới là lỗi. */
    if (rc < 0) {
        reply_fail(r, "sony", "sceSystemServiceLaunchApp 0x%08x", (unsigned)rc);
        reply_hex(r, "code", (unsigned)rc, 8);
        return -1;
    }
    reply_raw(r, "OK");
    reply_int(r, "app_id", rc);
    return 0;
}

/* CLOSE: đóng game đang chạy, đợi tối đa 15 giây cho nó biến mất. */
int cmd_close_game(reply_t *r) {
    typedef int (*kill_fn)(int, int, int, int);
    char title[16];
    uint32_t app = 0;
    int running = running_title(title, &app);
    if (running < 0) return reply_fail(r, "sysctl", "the running programs could not be read");
    if (!running) {
        __atomic_store_n(&running_since_ms, 0, __ATOMIC_RELEASE);
        reply_raw(r, "OK");
        reply_int(r, "was_running", 0);
        return 0;
    }
    kill_fn kill_app = SYMBOL(kill_fn, "sceSystemServiceKillApp");
    if (!kill_app) return reply_fail(r, "unsupported", "sceSystemServiceKillApp is missing");
    if (sony_enter(5000) != 0) return reply_fail(r, "busy", "a package is being handed to the console");
    int rc = kill_app((int)app, -1, 0, 0);
    sony_leave();
    plog("close: %s (%u) -> 0x%08x", title, (unsigned)app, (unsigned)rc);
    int gone = 0;
    for (int i = 0; i < 60 && !(gone = title_is_running(title) == 0); i++) nap_ms(250);
    if (!gone) return reply_fail(r, "still_running", "%s 0x%08x", title, (unsigned)rc);
    reply_raw(r, "OK");
    reply_int(r, "was_running", 1);
    reply_str(r, "title", title);
    return 0;
}

/* ── Nguồn ──────────────────────────────────────────────────────────────── */

static void *power_worker(void *arg) {
    typedef int (*int_fn)(int);
    typedef int (*void_fn)(void);
    int what = (int)(intptr_t)arg;
    nap_ms(500); /* để câu trả lời kịp về máy tính */
    sync();
    if (sony_enter(5000) != 0) return NULL;
    if (what == 'r') {
        void_fn reboot_now = SYMBOL(void_fn, "sceSystemServiceRequestReboot");
        if (reboot_now) reboot_now();
    } else if (what == 'o') {
        /* RequestPowerOff làm theo cài đặt của nút nguồn và thường chỉ vào chế độ nghỉ. */
        int_fn off = SYMBOL(int_fn, "sceSystemStateMgrTurnOff");
        void_fn off2 = SYMBOL(void_fn, "sceSystemServiceRequestPowerOff");
        if (off) off(0);
        else if (off2) off2();
    } else {
        void_fn rest = SYMBOL(void_fn, "sceSystemStateMgrEnterStandby");
        if (rest) rest();
    }
    sony_leave();
    return NULL;
}

/* POWER restart|off|rest */
int cmd_power(int argc, char **argv, reply_t *r) {
    const char *what = argc > 1 ? argv[1] : "";
    int how = !strcmp(what, "restart") ? 'r' : !strcmp(what, "off") ? 'o' : !strcmp(what, "rest") ? 's' : 0;
    pthread_t t;
    if (!how) return reply_fail(r, "bad_request", "POWER restart|off|rest");
    if (install_inflight(NULL)) return reply_fail(r, "busy", "a package is being handed to the console");
    if (saves_busy()) return reply_fail(r, "save_open", "a save is still open");
    rest_note(90);
    if (start_thread(&t, power_worker, (void *)(intptr_t)how) != 0) return reply_fail(r, "thread", "%s", strerror(errno));
    plog("power: %s", what);
    reply_raw(r, "OK");
    return 0;
}
