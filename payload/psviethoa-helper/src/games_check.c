/* Xem trước một thư mục hoặc ảnh đĩa game: là game nào, có đủ tệp không, máy có đang giữ game đó theo cách khác không. Chỉ đọc.
 *
 * Quy tắc "không bao giờ đụng vào game do máy tự cài", cách nhận ra ShadowMount+, Kraken Mount và HyperHEN, và cách chúng chọn thư mục theo dõi lấy từ
 * ps5upload (payload/include/install_guard.h, folder_rebind.h; engine play_app_install.rs), GPL-3.0-or-later.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "games.h"
#include "files.h"

#include <arpa/inet.h>
#include <ctype.h>
#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <netinet/in.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <unistd.h>

#define PARAM_MAX (1u << 20)

void game_problem(game_probe_t *p, const char *code, int blocks, const char *detail) {
    if (p->problem_count >= (int)(sizeof p->problems / sizeof p->problems[0])) return;
    game_problem_t *q = &p->problems[p->problem_count++];
    snprintf(q->code, sizeof q->code, "%s", code);
    snprintf(q->detail, sizeof q->detail, "%s", detail);
    q->blocks = blocks;
}

static int is_file(const char *path) {
    struct stat st;
    return stat(path, &st) == 0 && S_ISREG(st.st_mode) && st.st_size > 0;
}

static int is_folder(const char *path) {
    struct stat st;
    return stat(path, &st) == 0 && S_ISDIR(st.st_mode);
}

static int under(const char *path, const char *root) {
    size_t n = strlen(root);
    return strncmp(path, root, n) == 0 && (path[n] == 0 || path[n] == '/' || root[n - 1] == '/');
}

static int on_usb(const char *path) { return strncmp(path, "/mnt/usb", 8) == 0; }

static int ends_with(const char *name, const char *tail) {
    size_t n = strlen(name), t = strlen(tail);
    return n > t && strcasecmp(name + n - t, tail) == 0;
}

/* ── param.json ─────────────────────────────────────────────────────────── */

static int bcd(unsigned v) { return (int)((v >> 4) * 10 + (v & 15)); }

/* "0x1200000000000000" → 1200 (12.00), 0 khi không ghi. */
static int required_firmware(const char *json, char out[8]) {
    char text[32];
    out[0] = 0;
    if (!json_find_string(json, "requiredSystemSoftwareVersion", text, sizeof text)) return 0;
    unsigned long long v = strtoull(text, NULL, 16);
    int major = bcd((unsigned)(v >> 56) & 0xff), minor = bcd((unsigned)(v >> 48) & 0xff);
    if (major < 1 || major > 99) return 0;
    snprintf(out, 8, "%d.%02d", major, minor % 100);
    return major * 100 + minor % 100;
}

static void read_param(game_probe_t *p, const char *json) {
    char text[64], fw[16];
    int major = 0, minor = 0;
    if (!json_find_string(json, "titleId", text, sizeof text)) json_find_string(json, "title_id", text, sizeof text);
    if (!valid_title_id(text) || strncmp(text, "NPXS", 4) == 0) {
        game_problem(p, "game_param", 1, text);
        return;
    }
    snprintf(p->id, sizeof p->id, "%s", text);
    json_title_name(json, p->name, sizeof p->name);
    json_find_string(json, "contentVersion", p->version, sizeof p->version);
    if (strncmp(p->id, "CUSA", 4) == 0) game_problem(p, "game_ps4", 1, p->id);
    int needs = required_firmware(json, p->required);
    firmware_text(fw, sizeof fw);
    if (sscanf(fw, "%d.%d", &major, &minor) == 2 && needs > major * 100 + minor) game_problem(p, "game_firmware", 0, p->required);
    if (json_find_string(json, "applicationDrmType", text, sizeof text) && strcmp(text, "standard") != 0) game_problem(p, "game_drm", 0, text);
}

/* ── Thư mục ────────────────────────────────────────────────────────────── */

/* Người dùng hay chọn thư mục bọc ngoài: tìm game ở ngay cấp dưới. */
static int find_inside(const char *folder, char *out, size_t cap) {
    DIR *d = opendir(folder);
    struct dirent *e;
    char *path = malloc(GAME_PATH_MAX + 320);
    int found = 0;
    while (d && path && !found && (e = readdir(d)) != NULL) {
        if (e->d_name[0] == '.') continue;
        snprintf(path, GAME_PATH_MAX + 320, "%s/%s/sce_sys/param.json", folder, e->d_name);
        if (is_file(path)) found = snprintf(out, cap, "%s/%s", folder, e->d_name) < (int)cap;
    }
    if (d) closedir(d);
    free(path);
    return found;
}

static void examine_folder(game_probe_t *p, char *json) {
    char path[GAME_PATH_MAX + 32], inside[GAME_PATH_MAX];
    snprintf(path, sizeof path, "%s/sce_sys/param.json", p->path);
    int n = read_small_file(path, json, PARAM_MAX);
    if (n < 0) {
        snprintf(path, sizeof path, "%s/sce_sys/param.sfo", p->path);
        if (is_file(path)) game_problem(p, "game_ps4", 1, "param.sfo");
        else if (find_inside(p->path, inside, sizeof inside)) game_problem(p, "game_inside", 1, inside);
        else if (snprintf(path, sizeof path, "%s/eboot.bin", p->path), is_file(path)) game_problem(p, "game_file", 1, "sce_sys/param.json");
        else game_problem(p, "game_none", 1, p->path);
        return;
    }
    read_param(p, json);
    snprintf(path, sizeof path, "%s/eboot.bin", p->path);
    struct stat st;
    if (!is_file(path)) game_problem(p, "game_file", 1, "eboot.bin");
    /* Máy chạy game dưới người dùng khác. Tệp chép từ macOS / Linux thường giữ quyền 644, và game như vậy không mở được. */
    else if (stat(path, &st) == 0 && (st.st_mode & 05) != 05) {
        char mode[8];
        snprintf(mode, sizeof mode, "%03o", (unsigned)st.st_mode & 0777u);
        game_problem(p, "game_mode", 0, mode);
    }
    snprintf(path, sizeof path, "%s/sce_sys/icon0.png", p->path);
    if (!is_file(path)) game_problem(p, "game_file", 0, "sce_sys/icon0.png");
    if (on_usb(p->path)) game_problem(p, "game_usb", 0, p->path);
}

/* ── Ảnh đĩa ────────────────────────────────────────────────────────────── */

static void examine_image(game_probe_t *p, char *json) {
    static const char *const others[] = { ".ffpkg", ".ffpfs", ".ffpfsc" };
    char why[128] = "";
    exfat_t x;
    exfat_entry_t e;
    p->image = 1;
    if (!ends_with(p->path, ".exfat")) {
        int known = 0;
        for (size_t i = 0; i < sizeof others / sizeof others[0]; i++) known |= ends_with(p->path, others[i]);
        game_problem(p, known ? "image_format" : "game_none", 1, known ? strrchr(p->path, '.') : p->path);
        return;
    }
    int rc = exfat_open(&x, p->path, why, sizeof why);
    if (rc != 0) {
        game_problem(p, rc == -2 ? "image_format" : "image_damaged", 1, why);
        return;
    }
    rc = exfat_find(&x, "sce_sys/param.json", &e);
    int n = rc == 1 && !e.folder ? exfat_read(&x, &e, json, PARAM_MAX) : -1;
    if (rc < 0 || (rc == 1 && n < 0)) game_problem(p, "image_damaged", 1, "sce_sys/param.json");
    else if (rc == 0) game_problem(p, "game_none", 1, p->path);
    else {
        read_param(p, json);
        rc = exfat_find(&x, "eboot.bin", &e);
        if (rc != 1 || e.folder || e.size == 0) game_problem(p, rc < 0 ? "image_damaged" : "game_file", 1, "eboot.bin");
        rc = exfat_find(&x, "sce_sys/icon0.png", &e);
        if (rc != 1) game_problem(p, "game_file", 0, "sce_sys/icon0.png");
    }
    exfat_close(&x);
    /* Ảnh nằm trên ổ có thể rút ra bất kỳ lúc nào (chế độ nghỉ cũng cắt điện cổng USB) thì thiết bị LVD mất tệp bên dưới; chưa ai đo nhân xử lý việc đó ra sao. */
    if (on_usb(p->path)) game_problem(p, "image_usb", 1, p->path);
}

int game_examine(const char *asked, game_probe_t *p, reply_t *r) {
    char norm[GAME_PATH_MAX], *real = malloc(GAME_PATH_MAX * 4), *json = malloc(PARAM_MAX);
    struct stat st;
    int rc = -1;
    memset(p, 0, sizeof *p);
    if (!real || !json) reply_fail(r, "memory", "out of memory");
    else if (files_normalize_path(asked, norm, sizeof norm) != 0) reply_fail(r, "bad_path", "%s", asked);
    else if (stat(norm, &st) != 0) reply_fail(r, errno == ENOENT || errno == ENOTDIR ? "missing" : files_errno_code(errno), "%s: %s", norm, strerror(errno));
    /* Đường dẫn thật: liên kết đổi đích về sau không được kéo theo mối nối, và quy tắc nơi cấm phải xét đúng nơi tệp nằm. */
    else if (!realpath(norm, real) || strlen(real) >= sizeof p->path) reply_fail(r, "bad_path", "%s: %s", norm, strerror(errno));
    else {
        static const char *const private_places[] = { "/user/app", "/user/appmeta", "/user/patch", "/user/addcont", "/user/bgft", "/user/home", "/mnt/shadowmnt", GAME_IMAGE_BASE };
        int forbidden = files_is_system_path(real) || files_is_helper_protected(real);
        for (size_t i = 0; i < sizeof private_places / sizeof private_places[0]; i++) forbidden |= under(real, private_places[i]);
        /* /data và /user/data là một nơi; các công cụ khác và người dùng đều gọi nó là /data. */
        struct stat alias;
        size_t skip = strncmp(real, "/user/data/", 11) == 0 && stat(real + 5, &alias) == 0 && alias.st_ino == st.st_ino && alias.st_dev == st.st_dev ? 5 : 0;
        snprintf(p->path, sizeof p->path, "%s", real + skip);
        p->image = S_ISREG(st.st_mode);
        if (forbidden) game_problem(p, "game_place", 1, real);
        else if (S_ISDIR(st.st_mode)) examine_folder(p, json);
        else if (p->image) examine_image(p, json);
        else game_problem(p, "game_none", 1, real);
        rc = 0;
    }
    free(real);
    free(json);
    return rc;
}

/* ── Máy đang giữ game này thế nào ──────────────────────────────────────── */

int game_package(const char *title, char *path, size_t cap) {
    static const char *const roots[] = { "", "/mnt/ext0", "/mnt/ext1" };
    for (size_t i = 0; i < sizeof roots / sizeof roots[0]; i++) {
        struct stat st;
        snprintf(path, cap, "%s/user/app/%s/app.pkg", roots[i], title);
        if (stat(path, &st) == 0) return 1;
    }
    path[0] = 0;
    return 0;
}

int game_register_available(void) { return dlsym(RTLD_DEFAULT, "sceAppInstUtilAppInstallTitleDir") || dlsym(RTLD_DEFAULT, "sceAppInstUtilAppInstallAll"); }

void game_examine_console(game_probe_t *p, const char *own_source, const mount_tool_t *tool) {
    char path[GAME_PATH_MAX];
    int known, served = 0;
    if (!p->id[0]) return;
    if (own_source[0]) {
        game_problem(p, "game_added", 1, own_source);
        return;
    }
    if (game_package(p->id, path, sizeof path)) game_problem(p, "game_installed", 1, path);
    else if (games_source(p->id, path, sizeof path) != GAME_FROM_NONE) {
        char text[GAME_PATH_MAX];
        snprintf(text, sizeof text, "%s%s%.900s%s", tool->name, tool->name[0] ? " (" : "", path, tool->name[0] ? ")" : "");
        game_problem(p, "game_tool", 1, text);
        served = 1;
    }
    else if ((known = title_in_database(p->id)) != 0) {
        /* Còn trong danh sách mà không thấy gói: cài trên ổ đang rút ra. Không đọc được danh sách thì không dám đoán là chưa cài. */
        if (known > 0) game_problem(p, "game_installed", 1, "");
        else game_problem(p, "game_unknown", 1, "app.db");
    }
    if (tool->running && !served) game_problem(p, "game_tool", 1, tool->name);
    if (title_is_running(p->id) != 0) game_problem(p, "running", 1, p->id);
    if (!game_register_available()) game_problem(p, "unsupported", 1, "sceAppInstUtilAppInstallTitleDir");
}

/* ── ShadowMount+, Kraken Mount, HyperHEN ───────────────────────────────── */

#define SHADOW_HOME "/data/shadowmount"
#define KRAKEN_HOME "/data/krakenmount"

/* Kraken Mount mở cổng này; loader có thể đặt tên tiến trình của nó là "payload.elf" nên không chỉ dựa vào tên. */
static int kraken_port_held(void) {
    int port = 8097, held = 0;
#ifdef PSVH_HOST
    if (getenv("PSVH_KRAKEN_PORT")) port = atoi(getenv("PSVH_KRAKEN_PORT"));
#endif
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    struct sockaddr_in at;
    memset(&at, 0, sizeof at);
    at.sin_family = AF_INET;
    at.sin_port = htons((uint16_t)port);
    at.sin_addr.s_addr = htonl(INADDR_ANY);
    if (fd >= 0) {
        held = bind(fd, (struct sockaddr *)&at, sizeof at) != 0 && errno == EADDRINUSE;
        close(fd);
    }
    return held;
}

/* Tiến trình nào của máy mang tên này (không phân biệt hoa thường, khớp một phần). */
static int process_like(const char *list, const char *part) {
    size_t n = strlen(part);
    for (const char *p = list; p && (p = strstr(p, "\tname=")) != NULL; p++) {
        const char *name = p + 6;
        size_t len = strcspn(name, "\t\n");
        for (size_t i = 0; i + n <= len; i++)
            if (strncasecmp(name + i, part, n) == 0) return 1;
    }
    return 0;
}

static void add_folder(mount_tool_t *t, const char *folder, const char *path, int depth) {
    size_t used = strlen(t->folders), n = strlen(folder);
    while (n > 1 && folder[n - 1] == '/') n--;
    if (n == 0 || folder[0] != '/') return;
    if (used + n + 2 < sizeof t->folders) snprintf(t->folders + used, sizeof t->folders - used, "%s%.*s", used ? "|" : "", (int)n, folder);
    if (!path || strncmp(path, folder, n) != 0 || path[n] != '/') return;
    int below = 0;
    for (const char *c = path + n; *c; c++) below += *c == '/';
    if (below <= depth) t->watches = 1;
}

/* Khi cấu hình không ghi thư mục nào: homebrew và etaHEN/games trên bộ nhớ trong và mọi ổ, cùng gốc của các ổ rời. Chỉ nêu ổ đang có. */
static void default_folders(mount_tool_t *t, const char *path, int depth) {
    char at[64];
    add_folder(t, "/data/homebrew", path, depth);
    add_folder(t, "/data/etaHEN/games", path, depth);
    for (int i = 0; i < 10; i++) {
        char drive[16];
        snprintf(drive, sizeof drive, i < 2 ? "/mnt/ext%d" : "/mnt/usb%d", i < 2 ? i : i - 2);
        if (!mounted_on(drive)) continue;
        snprintf(at, sizeof at, "%s/homebrew", drive);
        add_folder(t, at, path, depth);
        snprintf(at, sizeof at, "%s/etaHEN/games", drive);
        add_folder(t, at, path, depth);
        add_folder(t, drive, path, depth);
    }
}

static char *trim(char *s) {
    static const char junk[] = " \t\r[]\"'";
    while (*s && strchr(junk, *s)) s++;
    size_t n = strlen(s);
    while (n && strchr(junk, s[n - 1])) s[--n] = 0;
    return s;
}

/* Dòng "scanpath = ..." của cả hai công cụ (Kraken Mount cho phép nhiều đường dẫn trong một dòng), và độ sâu quét của ShadowMount+. */
static void read_folders(mount_tool_t *t, const char *config, const char *path) {
    char *text = malloc(64 * 1024), *line, *rest = text;
    int depth = 1, any = 0;
    if (text && read_small_file(config, text, 64 * 1024) > 0) {
        for (int pass = 0; pass < 2; pass++) {
            char *copy = strdup(text);
            for (rest = copy; rest && (line = next_part(&rest, '\n')) != NULL;) {
                line[strcspn(line, "#;")] = 0;
                char *value = strchr(line, '=');
                if (!value) continue;
                *value++ = 0;
                char *key = trim(line);
                if (pass == 0 && strcasecmp(key, "scan_depth") == 0 && atoi(trim(value)) == 2) depth = 2;
                else if (pass == 0 && strcasecmp(key, "recursive_scan") == 0) {
                    value = trim(value);
                    if (!strcmp(value, "1") || !strcasecmp(value, "true") || !strcasecmp(value, "yes") || !strcasecmp(value, "on") || !strcasecmp(value, "ro")) depth = 2;
                } else if (pass == 1 && strcasecmp(key, "scanpath") == 0) {
                    for (char *one; (one = next_part(&value, ',')) != NULL;) {
                        one = trim(one);
                        if (*one == '/') add_folder(t, one, path, depth), any = 1;
                    }
                }
            }
            free(copy);
        }
    }
    free(text);
    if (!any) default_folders(t, path, depth);
}

void mount_tool_find(const char *path, mount_tool_t *t) {
    reply_t list;
    struct stat st;
    memset(t, 0, sizeof *t);
    reply_init(&list);
    cmd_processes(&list);
    const char *names = list.buf && !list.oom ? list.buf : "";
    t->unknown = strncmp(names, "OK", 2) != 0;
    int kraken_here = is_folder(KRAKEN_HOME), kraken_port = kraken_here && kraken_port_held();
    int shadow = process_like(names, "shadowmountplus"), kraken = process_like(names, "krakenmount") || process_like(names, "kraken-mount") || process_like(names, "kraken_mount") || kraken_port;
    int hyper = process_like(names, "hyperhen_mount") || process_like(names, "hyperhen_automount") || stat("/system_tmp/hyperhen/ready/automount", &st) == 0;
    reply_free(&list);
    t->running = shadow || kraken || hyper;
    if (shadow || (!t->running && is_folder(SHADOW_HOME))) {
        snprintf(t->name, sizeof t->name, "ShadowMount+");
        read_folders(t, SHADOW_HOME "/config.ini", path);
    } else if (kraken || (!t->running && kraken_here)) {
        snprintf(t->name, sizeof t->name, "Kraken Mount");
        read_folders(t, KRAKEN_HOME "/config.toml", path);
    } else if (hyper) {
        snprintf(t->name, sizeof t->name, "HyperHEN");
        read_folders(t, SHADOW_HOME "/config.ini", path);
    }
}
