/* Cài gói: đưa URL cho trình cài của Sony (sceAppInstUtilInstallByPackage), máy tự tải gói từ máy tính bằng HTTP Range rồi cài.
 *
 * Bố cục cấu trúc, thứ tự gọi và các bẫy ghi dưới đây lấy từ ps5upload (payload/installer, đo trên FW 5.10–13.60) và PS5 Dump Forge
 * (ps5/installer.c), cả hai GPL-3.0-or-later.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "games.h"

#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/stat.h>
#include <unistd.h>

/* Sáu con trỏ là bố cục ai cũng công bố, nhưng Sony còn đọc 8 byte ngay sau icon_url: khác 0 thì lệnh cài thường rẽ sang đường bản vá và bị
 * từ chối 0x80B2116F. Cả cấu trúc phải được xoá về 0 trước khi điền. */
typedef struct {
    const char *uri;
    const char *ex_uri;
    const char *playgo_scenario_id;
    const char *content_id;
    const char *content_name;
    const char *icon_url;
    uint64_t    after_icon_url;
    uint64_t    reserved[7];
} appinst_meta_t;
_Static_assert(sizeof(appinst_meta_t) == 0x70, "MetaInfo phai du 0x70 byte");

typedef struct {
    char content_id[0x30];
    int  content_type;
    int  content_platform;
} appinst_pkg_t;

typedef struct {
    char languages[30][8];
    char scenario_ids[64][3];
    char content_ids[64][0x30];
    unsigned char unknown[6480];
} appinst_playgo_t;

int sceAppInstUtilInitialize(void);
int sceAppInstUtilInstallByPackage(appinst_meta_t *, appinst_pkg_t *, appinst_playgo_t *);

#define SONY_URL_MAX         127u         /* 127 byte nhận, 128 bị từ chối (đo trên FW 5.10) */
#define SONY_NAME_MAX        127u
#define SONY_ERR_PARAM       0x80A30003u
#define SONY_ERR_PREFLIGHT   0x80B22404u  /* FW < 11: chưa tải byte nào, cần danh tính ShellCore */
#define INSTALL_CEILING_MS   (16u * 60u * 1000u)
#define INSTALL_CEILING_MAX  (4u * 60u * 60u * 1000u)

enum { INIT_NONE, INIT_RUNNING, INIT_OK, INIT_FAILED };
static pthread_mutex_t init_lock = PTHREAD_MUTEX_INITIALIZER;
static int      init_phase = INIT_NONE;
static uint32_t init_rc;

static uint64_t inflight_since;
static uint64_t inflight_ceiling;

uint64_t install_inflight(uint64_t *ceiling_ms) {
    if (ceiling_ms) *ceiling_ms = __atomic_load_n(&inflight_ceiling, __ATOMIC_ACQUIRE);
    return __atomic_load_n(&inflight_since, __ATOMIC_ACQUIRE);
}

void install_watch(unsigned ceiling_ms) {
    if (ceiling_ms) __atomic_store_n(&inflight_ceiling, ceiling_ms, __ATOMIC_RELEASE);
    __atomic_store_n(&inflight_since, ceiling_ms ? mono_ms() : 0, __ATOMIC_RELEASE);
}

/* ── Khởi tạo libSceAppInstUtil ─────────────────────────────────────────── */

static void *init_worker(void *arg) {
    (void)arg;
    name_thread("psvh-init");
    /* Máy vừa bật (dưới 2 phút): dịch vụ cài của hệ thống có thể chưa lên. */
    if (uptime_seconds() < 120.0) nap_ms(20000);
    pthread_mutex_lock(&sony_lock);
    /* Lệnh này có thể không bao giờ trả về: đặt hạn để watchdog kết thúc tiến trình thay vì giữ khoá Sony mãi (ứng dụng nạp lại helper ở lượt sau). */
    __atomic_store_n(&inflight_ceiling, 2u * 60u * 1000u, __ATOMIC_RELEASE);
    __atomic_store_n(&inflight_since, mono_ms(), __ATOMIC_RELEASE);
    creds_set_authid(AUTHID_SYSTEM);
    int rc = sceAppInstUtilInitialize();
    creds_set_authid(AUTHID_SAVE_TOOL);
    __atomic_store_n(&inflight_since, 0, __ATOMIC_RELEASE);
    pthread_mutex_unlock(&sony_lock);
    plog("install: sceAppInstUtilInitialize -> 0x%08x", (unsigned)rc);
    pthread_mutex_lock(&init_lock);
    init_rc = (uint32_t)rc;
    init_phase = rc == 0 ? INIT_OK : INIT_FAILED;
    pthread_mutex_unlock(&init_lock);
    return NULL;
}

/* Chạy trên luồng riêng vì lệnh khởi tạo có thể đứng; lần lỗi thì lần cài sau thử lại, đang chạy dở thì không mở thêm lượt thứ hai. */
void install_start_init(void) {
    pthread_mutex_lock(&init_lock);
    if (init_phase == INIT_NONE || init_phase == INIT_FAILED) {
        pthread_t t;
        init_phase = INIT_RUNNING;
        if (start_thread(&t, init_worker, NULL) != 0) init_phase = INIT_FAILED;
    }
    pthread_mutex_unlock(&init_lock);
}

int install_state(uint32_t *rc) {
    pthread_mutex_lock(&init_lock);
    int phase = init_phase;
    if (rc) *rc = init_rc;
    pthread_mutex_unlock(&init_lock);
    return phase == INIT_OK ? 1 : phase == INIT_FAILED ? -1 : 0;
}

/* ── INSTALL ────────────────────────────────────────────────────────────── */

/* Chỉ nhận http://<địa chỉ của chính máy đang ra lệnh>[:cổng]/…: thiết bị khác trong mạng không thể bảo PS5 cài thứ gì ở nơi khác. */
static int url_host_is(const char *url, const char *peer) {
    if (strncmp(url, "http://", 7) != 0) return 0;
    const char *host = url + 7;
    size_t n = strcspn(host, ":/");
    if (n == 0 || n != strlen(peer) || memcmp(host, peer, n) != 0) return 0;
    const char *p = host + n;
    if (*p == ':') {
        size_t digits = strspn(p + 1, "0123456789");
        if (digits == 0 || digits > 5) return 0;
        p += 1 + digits;
    }
    return *p == '/';
}

static uint32_t call_install(const char *url, const char *name, const char *icon) {
    /* Tĩnh: khối PlayGo gần 10 KiB không đặt trên ngăn xếp, và Sony có thể còn đọc các chuỗi này sau khi hàm trả về. Chỉ dùng khi giữ sony_lock. */
    static char s_url[SONY_URL_MAX + 1], s_name[SONY_NAME_MAX + 1], s_icon[SONY_URL_MAX + 1];
    static appinst_meta_t meta;
    static appinst_pkg_t pkg;
    static appinst_playgo_t playgo;
    snprintf(s_url, sizeof s_url, "%s", url);
    snprintf(s_name, sizeof s_name, "%s", name);
    snprintf(s_icon, sizeof s_icon, "%s", icon);
    memset(&meta, 0, sizeof meta);
    memset(&pkg, 0, sizeof pkg);
    memset(&playgo, 0, sizeof playgo);
    meta.uri = s_url;
    meta.ex_uri = "";
    meta.playgo_scenario_id = "";
    meta.content_id = "";
    meta.content_name = s_name;
    meta.icon_url = s_icon;
    uint32_t rc = (uint32_t)sceAppInstUtilInstallByPackage(&meta, &pkg, &playgo);
    plog("install: %s icon=%s -> 0x%08x", s_url, s_icon[0] ? "yes" : "no", rc);
    return rc;
}

/* INSTALL <url> <tên> <url ảnh bìa> <số giây máy tính chờ> */
int cmd_install(int argc, char **argv, const char *peer, reply_t *r) {
    const char *url = argc > 1 ? argv[1] : "";
    const char *name = argc > 2 ? argv[2] : "";
    const char *icon = argc > 3 ? argv[3] : "";
    long wait_s = 0;
    if (argc > 4 && argv[4][0] && !parse_int(argv[4], 0, 86400, &wait_s)) return reply_fail(r, "bad_request", "INSTALL <url> <name> <icon url> <wait s>");
    if (!url_host_is(url, peer) || strlen(url) > SONY_URL_MAX)
        return reply_fail(r, "bad_url", "the package URL must be http://%s/… and at most %u bytes", peer, SONY_URL_MAX);
    if (icon[0] && (!url_host_is(icon, peer) || strlen(icon) > SONY_URL_MAX)) icon = "";
    if (strlen(name) > SONY_NAME_MAX) return reply_fail(r, "bad_name", "the name is longer than %u bytes", SONY_NAME_MAX);
    return install_submit(url, name, icon, wait_s, r);
}

/* Bản cập nhật tới khi máy chưa đóng xong lượt cài game gốc thì máy huỷ luôn lượt đó: bản cập nhật bị từ chối (0x80B21141), còn game không mở được và không cập
 * nhật được nữa cho tới khi bị gỡ (dựng lại được trên firmware 10.20; tệp gói đã nằm đủ trên ổ khoảng một giây trước lúc máy đóng). Nên đợi lượt trước xong, tối
 * đa 30 giây; một lượt bỏ dở không có lỗi trong danh sách chỉ làm chậm đúng một lần. */
static void wait_for_turn(const char *url) {
    static long long abandoned;
    const char *file = strrchr(url, '/');
    char title[10] = "";
    long long task = 0;
    if (file && strlen(file) >= 37) snprintf(title, sizeof title, "%.9s", file + 8);
    for (int i = 0; i < 120 && (task = install_open(title)) != 0 && task != __atomic_load_n(&abandoned, __ATOMIC_ACQUIRE); i++) nap_ms(250);
    if (task) __atomic_store_n(&abandoned, task, __ATOMIC_RELEASE);
}

int install_submit(const char *url, const char *name, const char *icon, long wait_s, reply_t *r) {
    /* Khởi tạo thường xong từ lúc helper lên; đợi tối đa 45 giây (máy vừa bật). */
    uint32_t irc = 0;
    if (install_state(&irc) < 0) install_start_init();
    for (int i = 0; i < 180 && install_state(&irc) == 0; i++) nap_ms(250);
    if (install_state(&irc) != 1) return reply_fail(r, "not_ready", "sceAppInstUtilInitialize 0x%08x", irc);

    wait_for_turn(url);
    /* Một lệnh ngắn (mở save, gỡ game) thì đợi; lượt cài khác thì báo bận. */
    if (sony_enter(2000) != 0) return reply_fail(r, "busy", "another package is being handed to the console");

    uint64_t ceiling = ((uint64_t)wait_s + 60u) * 1000u;
    if (ceiling < INSTALL_CEILING_MS) ceiling = INSTALL_CEILING_MS;
    if (ceiling > INSTALL_CEILING_MAX) ceiling = INSTALL_CEILING_MAX;
    __atomic_store_n(&inflight_ceiling, ceiling, __ATOMIC_RELEASE);
    __atomic_store_n(&inflight_since, mono_ms(), __ATOMIC_RELEASE);

    creds_set_authid(AUTHID_SYSTEM);
    uint32_t rc = call_install(url, name, icon);
    if (rc == SONY_ERR_PREFLIGHT && creds_set_authid(AUTHID_SHELLCORE) == 0) {
        plog("install: again as ShellCore");
        rc = call_install(url, name, icon);
    }
    /* Tên hoặc ảnh bìa không bao giờ được làm hỏng một lượt cài. */
    if (rc == SONY_ERR_PARAM && (icon[0] || name[0])) rc = call_install(url, "", "");
    creds_set_authid(AUTHID_SAVE_TOOL);

    __atomic_store_n(&inflight_since, 0, __ATOMIC_RELEASE);
    sony_leave();

    if (rc != 0) {
        reply_fail(r, "sony", "sceAppInstUtilInstallByPackage 0x%08x", rc);
        reply_hex(r, "code", rc, 8);
        return -1;
    }
    reply_raw(r, "OK");
    return 0;
}

/* ── TITLE: máy đang có gì của một game ─────────────────────────────────── */

/* Các nơi trình cài đặt game: bộ nhớ trong, ổ mở rộng USB, M.2. */
static const char *const install_roots[] = { "", "/mnt/ext0", "/mnt/ext1" };

/* Content ID trong header gói đã cài: CNT ở đầu tệp, hoặc theo con trỏ của FIH / LIH. */
static void pkg_content_id(const char *path, char out[40]) {
    unsigned char head[0x64];
    out[0] = 0;
    int fd = open(path, O_RDONLY);
    if (fd < 0) return;
    off_t at = 0;
    for (int step = 0; step < 2; step++) {
        if (pread(fd, head, sizeof head, at) != (ssize_t)sizeof head) break;
        if (memcmp(head, "\x7F" "CNT", 4) == 0) {
            int ok = 1;
            for (int i = 0; i < 36; i++) ok &= head[0x40 + i] > 0x20 && head[0x40 + i] < 0x7f;
            if (ok) {
                memcpy(out, head + 0x40, 36);
                out[36] = 0;
            }
            break;
        }
        size_t field = memcmp(head, "\x7F" "FIH", 4) == 0 ? 0x58 : memcmp(head, "\x7F" "LIH", 4) == 0 ? 0x30 : 0;
        if (!field) break;
        uint64_t next;
        memcpy(&next, head + field, 8);
        if (next == 0 || next > (uint64_t)1 << 50) break;
        at = (off_t)next;
    }
    close(fd);
}

int install_find(const char *folder, const char *title, const char *label, const char *content_id, char *path, size_t cap) {
    const char *file = strcmp(folder, "app") == 0 ? "app.pkg" : strcmp(folder, "patch") == 0 ? "patch.pkg" : "ac.pkg";
    int addon = strcmp(folder, "addcont") == 0;
    for (size_t i = 0; i < sizeof install_roots / sizeof install_roots[0]; i++) {
        char id[40];
        snprintf(path, cap, "%s/user/%s/%s/%s%s%s", install_roots[i], folder, title, addon ? label : "", addon ? "/" : "", file);
        pkg_content_id(path, id);
        if (strcmp(id, content_id) == 0) return 1;
    }
    path[0] = 0;
    return 0;
}

static void report_package(reply_t *r, const char *kind, const char *path) {
    struct stat st;
    char id[40], key[24];
    if (stat(path, &st) != 0 || !S_ISREG(st.st_mode)) return;
    pkg_content_id(path, id);
    reply_int(r, kind, (long long)st.st_size);
    snprintf(key, sizeof key, "%s_id", kind);
    reply_str(r, key, id);
    snprintf(key, sizeof key, "%s_path", kind);
    reply_str(r, key, path);
}

/* TITLE <PPSA12345> [nhãn DLC 16 ký tự] */
int cmd_title(int argc, char **argv, reply_t *r) {
    const char *id = argc > 1 ? argv[1] : "";
    const char *label = argc > 2 ? argv[2] : "";
    if (!valid_title_id(id)) return reply_fail(r, "bad_title", "not a title id");
    if (strchr(label, '/') || strchr(label, '.')) return reply_fail(r, "bad_label", "not a content label");
    reply_raw(r, "OK");
    for (size_t i = 0; i < sizeof install_roots / sizeof install_roots[0]; i++) {
        char path[256];
        snprintf(path, sizeof path, "%s/user/app/%s/app.pkg", install_roots[i], id);
        report_package(r, "base", path);
        snprintf(path, sizeof path, "%s/user/patch/%s/patch.pkg", install_roots[i], id);
        report_package(r, "patch", path);
        if (label[0]) {
            snprintf(path, sizeof path, "%s/user/addcont/%s/%s/ac.pkg", install_roots[i], id, label);
            report_package(r, "addon", path);
        }
    }
    char source[GAME_PATH_MAX], text[256];
    if (games_source(id, source, sizeof source) != GAME_FROM_NONE) {
        reply_str(r, "folder", source);
        reply_int(r, "folder_held", games_held(id));
    }
    title_display_name(id, text, sizeof text);
    reply_str(r, "name", text);
    if (title_version(id, text, sizeof text)) reply_str(r, "version", text);
    install_record_t rec;
    if (install_record(id, label, &rec)) {
        reply_int(r, "task", rec.task);
        reply_int(r, "task_closed", rec.closed);
        if (rec.error) reply_hex(r, "task_error", rec.error, 8);
    }
    return 0;
}

/* ── UNINSTALL ──────────────────────────────────────────────────────────── */

static int title_folder_exists(const char *kind, const char *id, const char *label) {
    for (size_t i = 0; i < sizeof install_roots / sizeof install_roots[0]; i++) {
        char path[256];
        struct stat st;
        snprintf(path, sizeof path, "%s/user/%s/%s%s%s", install_roots[i], kind, id, label[0] ? "/" : "", label);
        if (stat(path, &st) == 0) return 1;
    }
    return 0;
}

/* UNINSTALL app|patch|addon <PPSA12345> [nhãn DLC]: để trình cài của Sony gỡ, không bao giờ tự xoá thư mục. */
int cmd_uninstall(int argc, char **argv, reply_t *r) {
    typedef int (*app_fn)(const char *, int *, int *);
    typedef int (*patch_fn)(const char *);
    typedef int (*addon_fn)(const char *, const char *);
    const char *what = argc > 1 ? argv[1] : "", *id = argc > 2 ? argv[2] : "", *label = argc > 3 ? argv[3] : "";
    int app = strcmp(what, "app") == 0, patch = strcmp(what, "patch") == 0, addon = strcmp(what, "addon") == 0;
    if (!app && !patch && !addon) return reply_fail(r, "bad_request", "UNINSTALL app|patch|addon <title> [label]");
    if (!valid_title_id(id) || strncmp(id, "NPXS", 4) == 0) return reply_fail(r, "bad_title", "not a game");
    if (addon && (!label[0] || strlen(label) > 40 || strchr(label, '/') || label[0] == '.')) return reply_fail(r, "bad_label", "the add-on label is missing");
    if (app) {
        /* Game từ thư mục: phải gỡ mối nối trước, không thì trình cài xoá luôn thư mục của người dùng qua mối nối đó. */
        char source[GAME_PATH_MAX];
        int from = games_source(id, source, sizeof source);
        if (from == GAME_FROM_FOLDER || from == GAME_FROM_IMAGE) {
            if (games_will_return(id, r)) return -1;
            char *remove_it[] = { argv[0], argv[2] };
            int rc = cmd_game_remove(2, remove_it, r);
            /* Đã cài đè từ gói mà sổ chưa kịp bỏ game này ra: phần của mình đã gỡ, giờ mới tới bản cài. */
            if (rc != 0 || !game_package(id, source, sizeof source)) return rc;
            reply_reset(r);
        }
    }
    const char *folder = app ? "app" : patch ? "patch" : "addcont";
    if (!title_folder_exists(folder, id, addon ? label : "")) return reply_fail(r, "not_installed", "%s has nothing of that kind installed", id);
    void *fn = dlsym(RTLD_DEFAULT, app ? "sceAppInstUtilAppUnInstall" : patch ? "sceAppInstUtilAppUnInstallPat" : "sceAppInstUtilAppUnInstallAddcont");
    if (!fn) return reply_fail(r, "unsupported", "this firmware does not offer the call");
    uint32_t irc = 0;
    if (install_state(&irc) != 1) return reply_fail(r, "not_ready", "sceAppInstUtilInitialize 0x%08x", irc);
    if (sony_enter(5000) != 0) return reply_fail(r, "busy", "a package is being handed to the console");
    /* Hỏi khi đã giữ khoá: lệnh LAUNCH đang dở cũng giữ khoá này tới khi game hiện ra. */
    if (title_is_running(id) != 0) {
        sony_leave();
        return reply_fail(r, "running", "%s is running; close it first", id);
    }
    bind_stack_t *held = NULL;
    if (app && games_release(id, &held, r) != 0) {
        sony_leave();
        return -1;
    }
    /* Chốt cuối: còn một mối nối tới thư mục của người dùng thì tuyệt đối không gọi Sony. */
    if (app && bind_look(id, NULL, 0) == BIND_FOLDER) {
        if (held) games_hold_again(id, held);
        free(held);
        sony_leave();
        return reply_fail(r, "game_in_use", "a folder is still connected");
    }
    __atomic_store_n(&inflight_ceiling, 3u * 60u * 1000u, __ATOMIC_RELEASE);
    __atomic_store_n(&inflight_since, mono_ms(), __ATOMIC_RELEASE);
    creds_set_authid(AUTHID_SHELLCORE);
    int rc = app ? ((app_fn)fn)(id, NULL, NULL) : patch ? ((patch_fn)fn)(id) : ((addon_fn)fn)(id, label);
    creds_set_authid(AUTHID_SAVE_TOOL);
    if (rc != 0 && held) games_hold_again(id, held);
    free(held);
    __atomic_store_n(&inflight_since, 0, __ATOMIC_RELEASE);
    sony_leave();
    plog("uninstall: %s %s %s -> 0x%08x", what, id, label, (unsigned)rc);
    if (rc != 0) {
        reply_fail(r, "sony", "0x%08x", (unsigned)rc);
        reply_hex(r, "code", (unsigned)rc, 8);
        return -1;
    }
    /* Mã 0 không chứng minh được gì (FW 13.60 trả 0 cả cho game chưa từng cài): chờ thư mục biến mất. */
    int gone = 0;
    for (int i = 0; i < 80 && !(gone = !title_folder_exists(folder, id, addon ? label : "")); i++) nap_ms(250);
    reply_raw(r, "OK");
    reply_int(r, "gone", gone);
    return 0;
}
