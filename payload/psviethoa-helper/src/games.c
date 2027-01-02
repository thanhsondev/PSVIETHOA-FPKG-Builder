/* Đưa một thư mục game (dump) hoặc ảnh .exfat lên màn hình chính mà không đóng gói, và giữ cho nó chơi được sau khi máy khởi động lại.
 *
 * Các bước theo ps5upload (payload/src/register.c, folder_rebind.c), GPL-3.0-or-later: chép sce_sys vào /user/app/<mã> và /user/appmeta/<mã>, nối thư mục vào
 * /system_ex/app/<mã>, ghi mount.lnk, rồi nhờ trình cài của Sony đăng ký. Mối nối nằm trong nhân nên mất khi máy khởi động lại, còn ô game thì ở lại.
 *
 * Phần thêm ở đây là sổ ghi: mỗi game một tệp trong PSVH_DATA/games, được ghi xuống đĩa TRƯỚC khi đụng vào máy. Hỏng ở bước nào, kể cả khi helper chết hay máy
 * mất điện, thì lượt sau đọc sổ và hoàn tác đúng những gì đã làm. Không có tên trong sổ thì không phải của mình và không bao giờ bị đụng tới.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "games.h"
#include "files.h"

#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/stat.h>
#include <unistd.h>

#define BOOK        PSVH_DATA "/games"
#define RESTORING   PSVH_DATA "/games_restoring" /* có tệp này lúc khởi động = lần nối lại trước đã làm máy hoặc helper chết */
#define REGISTERED  0x80990002u                  /* đã đăng ký từ trước, vẫn là thành công */
#define SONY_MS     (3u * 60u * 1000u)

/* Một khoá cho mọi thay đổi. Thứ tự: games_lock rồi mới tới sony_lock. */
static pthread_mutex_t games_lock = PTHREAD_MUTEX_INITIALIZER;

typedef struct {
    char id[10];
    char state[12];             /* adding | added | removing */
    char source[GAME_PATH_MAX]; /* thư mục hoặc tệp ảnh */
    int  image;
    int  asked;                 /* 1 = đã nhờ Sony đăng ký, có thể đã có ô game; 2 = Sony đã nhận */
    int  dropped;               /* Sony đã nhận lệnh bỏ ô game: từ đây không bao giờ được nối lại */
    int  made_meta, made_point; /* thư mục do mình tạo, gỡ thì xoá */
} game_t;

/* Danh tính của ps5upload khi nó gắn, nối và đăng ký (đo trên FW 5–13). Giữ đúng điều kiện đã đo thay vì thử dưới danh tính công cụ save của helper này. */
#define AUTHID_MOUNTER 0x4800000000000006ULL

/* Khoá Sony từ lúc hỏi "game có đang chạy không" tới khi xong: LAUNCH cũng cần khoá này nên không chen vào giữa được. */
static int console_enter(unsigned wait_ms, reply_t *r) {
    if (sony_enter(wait_ms) != 0) return r ? reply_fail(r, "busy", "a package is being handed to the console") : -1;
    creds_set_authid(AUTHID_MOUNTER);
    return 0;
}

static void console_leave(void) {
    creds_set_authid(AUTHID_SAVE_TOOL);
    sony_leave();
}

/* ── Sổ ghi ─────────────────────────────────────────────────────────────── */

static int book_save(const game_t *g) {
    char path[96], tmp[104], text[GAME_PATH_MAX + 160];
    snprintf(path, sizeof path, BOOK "/%s", g->id);
    snprintf(tmp, sizeof tmp, "%s.tmp", path);
    mkdir(BOOK, 0755);
    int n = snprintf(text, sizeof text, "state=%s\nimage=%d\nasked=%d\ndropped=%d\nmade_meta=%d\nmade_point=%d\nsource=%s\n", g->state, g->image, g->asked, g->dropped, g->made_meta, g->made_point,
                     g->source);
    int fd = open(tmp, O_WRONLY | O_CREAT | O_TRUNC, 0644);
    int ok = fd >= 0 && write(fd, text, (size_t)n) == n && files_fsync_fd(fd) == 0;
    if (fd >= 0) close(fd);
    if (ok && safe_rename(tmp, path) == 0) {
        files_fsync_parent(path);
        return 0;
    }
    plog("games: %s could not be written: %s", path, strerror(errno));
    unlink(tmp);
    return -1;
}

static int book_load(const char *id, game_t *g) {
    char path[96], text[GAME_PATH_MAX + 160], *rest = text, *line;
    memset(g, 0, sizeof *g);
    if (!valid_title_id(id)) return 0;
    snprintf(path, sizeof path, BOOK "/%s", id);
    if (read_small_file(path, text, sizeof text) <= 0) return 0;
    snprintf(g->id, sizeof g->id, "%s", id);
    /* source ở dòng cuối: mọi thứ sau nó là đường dẫn. */
    while ((line = next_part(&rest, '\n')) != NULL) {
        char *v = strchr(line, '=');
        if (!v) continue;
        *v++ = 0;
        if (!strcmp(line, "state")) snprintf(g->state, sizeof g->state, "%s", v);
        else if (!strcmp(line, "image")) g->image = atoi(v);
        else if (!strcmp(line, "asked")) g->asked = atoi(v);
        else if (!strcmp(line, "dropped")) g->dropped = atoi(v);
        else if (!strcmp(line, "made_meta")) g->made_meta = atoi(v);
        else if (!strcmp(line, "made_point")) g->made_point = atoi(v);
        else if (!strcmp(line, "source")) snprintf(g->source, sizeof g->source, "%s", v);
    }
    return g->source[0] == '/' && g->state[0];
}

static void book_forget(const char *id) {
    char path[96];
    snprintf(path, sizeof path, BOOK "/%s", id);
    if (unlink(path) == 0) files_fsync_parent(path);
}

/* Mọi mã trong sổ, tối đa cap. */
static int book_list(char (*ids)[10], int cap) {
    DIR *d = opendir(BOOK);
    struct dirent *e;
    int n = 0;
    while (d && n < cap && (e = readdir(d)) != NULL)
        if (valid_title_id(e->d_name)) snprintf(ids[n++], 10, "%s", e->d_name);
    if (d) closedir(d);
    return n;
}

/* ── Chép phần mô tả ────────────────────────────────────────────────────── */

static int hidden_junk(const char *name) { return strncmp(name, "._", 2) == 0 || strcmp(name, ".DS_Store") == 0; }

/* Chỉ những gì màn hình chính cần. */
static int is_meta(const char *name) {
    static const char *const tails[] = { ".png", ".dds", ".at9" };
    if (strcasecmp(name, "param.json") == 0) return 1;
    const char *dot = strrchr(name, '.');
    for (size_t i = 0; dot && i < sizeof tails / sizeof tails[0]; i++)
        if (strcasecmp(dot, tails[i]) == 0) return 1;
    return 0;
}

static int copy_file(const char *from, const char *to) {
    int in = open(from, O_RDONLY | O_NONBLOCK), out = -1, rc = -1;
    char *buf = malloc(64 * 1024);
    ssize_t n = -1;
    if (in >= 0 && buf) out = open(to, O_WRONLY | O_CREAT | O_TRUNC | O_NOFOLLOW, 0644);
    if (out >= 0) {
        while ((n = read(in, buf, 64 * 1024)) > 0) {
            ssize_t done = 0, w = 0;
            while (done < n && (w = write(out, buf + done, (size_t)(n - done))) > 0) done += w;
            if (done < n) {
                if (w == 0) errno = ENOSPC;
                break;
            }
        }
        rc = n == 0 ? 0 : -1;
    }
    int e = errno;
    if (out >= 0 && close(out) != 0 && rc == 0) rc = -1, e = errno;
    if (in >= 0) close(in);
    free(buf);
    errno = e;
    return rc;
}

/* Chép cây from sang to (to = NULL: chỉ đếm byte). Liên kết và thiết bị bị bỏ qua: sce_sys của một dump lạ có thể trỏ vào tệp hệ thống. */
static int copy_tree(const char *from, const char *to, int meta_only, int depth, long long *bytes) {
    DIR *d = depth < 12 ? opendir(from) : NULL;
    struct dirent *e;
    int rc = d ? 0 : -1;
    char *a = malloc(FILES_PATH_MAX * 2), *b = a ? a + FILES_PATH_MAX : NULL;
    if (!a) rc = -1;
    if (rc == 0 && to && mkdir(to, 0755) != 0 && errno != EEXIST) rc = -1;
    while (rc == 0 && (e = readdir(d)) != NULL) {
        struct stat st;
        if (!strcmp(e->d_name, ".") || !strcmp(e->d_name, "..") || hidden_junk(e->d_name)) continue;
        if (files_join(from, e->d_name, a, FILES_PATH_MAX) != 0 || (to && files_join(to, e->d_name, b, FILES_PATH_MAX) != 0)) {
            errno = ENAMETOOLONG;
            rc = -1;
        } else if (lstat(a, &st) != 0) {
            rc = -1;
        } else if (S_ISDIR(st.st_mode) && !meta_only) {
            rc = copy_tree(a, to ? b : NULL, 0, depth + 1, bytes);
        } else if (S_ISREG(st.st_mode) && (!meta_only || is_meta(e->d_name))) {
            *bytes += st.st_size;
            if (to) rc = copy_file(a, b);
        }
    }
    int err = errno;
    if (d) closedir(d);
    free(a);
    errno = err;
    return rc;
}

static void remove_tree(const char *path, int depth) {
    struct stat st;
    if (depth > 12 || lstat(path, &st) != 0) return;
    if (!S_ISDIR(st.st_mode)) {
        unlink(path);
        return;
    }
    DIR *d = opendir(path);
    struct dirent *e;
    char *child = malloc(FILES_PATH_MAX);
    while (d && child && (e = readdir(d)) != NULL)
        if (strcmp(e->d_name, ".") && strcmp(e->d_name, "..") && files_join(path, e->d_name, child, FILES_PATH_MAX) == 0) remove_tree(child, depth + 1);
    free(child);
    if (d) closedir(d);
    rmdir(path);
}

/* Nơi có các tệp của game: chính thư mục, hoặc điểm gắn của ảnh. */
static void content_folder(const game_t *g, char *out, size_t cap) {
    if (g->image) image_point(g->id, out, cap);
    else snprintf(out, cap, "%s", g->source);
}

static int stage(const game_t *g, reply_t *r) {
    char from[GAME_PATH_MAX + 32], app[64], meta[64], path[128], icon[GAME_PATH_MAX + 64];
    long long need = 0, ignored = 0;
    struct statfs sf;
    content_folder(g, from, sizeof from - 16);
    strcat(from, "/sce_sys");
    snprintf(app, sizeof app, "/user/app/%s", g->id);
    snprintf(meta, sizeof meta, "/user/appmeta/%s", g->id);
    if (copy_tree(from, NULL, 0, 0, &need) != 0) return reply_fail(r, "game_stage", "%s: %s", from, strerror(errno));
    if (statfs("/user", &sf) == 0 && (long long)sf.f_bavail * (long long)sf.f_bsize < need * 2 + (64ll << 20))
        return reply_fail(r, "no_space", "%lld bytes in /user", need * 2 + (64ll << 20));
    /* Còn sót từ một lần đăng ký cũ của công cụ khác: không có gói và máy không ghi nhận, nên chỉ là rác. Thay phần mô tả cho đúng game này. */
    snprintf(path, sizeof path, "%s/sce_sys", app);
    remove_tree(path, 0);
    snprintf(icon, sizeof icon, "%s/icon0.png", from);
    if ((mkdir(app, 0755) != 0 && errno != EEXIST) || copy_tree(from, path, 0, 0, &ignored) != 0 || (mkdir(meta, 0755) != 0 && errno != EEXIST) ||
        copy_tree(from, meta, 1, 0, &ignored) != 0)
        return reply_fail(r, errno == ENOSPC ? "no_space" : "game_stage", "%s: %s", g->id, strerror(errno));
    snprintf(path, sizeof path, "%s/icon0.png", app);
    (void)copy_file(icon, path);
    return 0;
}

/* mount.lnk là quy ước chung của ShadowMount+ và ps5upload: nhờ nó các công cụ đó biết ô này là game từ thư mục, không phải bản cài hỏng. */
static int write_link(const game_t *g) {
    char path[96], from[GAME_PATH_MAX];
    snprintf(path, sizeof path, "/user/app/%s/mount.lnk", g->id);
    content_folder(g, from, sizeof from);
    int fd = open(path, O_WRONLY | O_CREAT | O_TRUNC, 0644);
    ssize_t n = (ssize_t)strlen(from);
    int ok = fd >= 0 && write(fd, from, (size_t)n) == n;
    if (fd >= 0 && close(fd) != 0) ok = 0;
    return ok ? 0 : -1;
}

/* ── Trình cài của Sony ─────────────────────────────────────────────────── */

typedef int (*uninstall_fn)(const char *, int *, int *);

/* Cả hai hàm dưới gọi khi đang giữ sony_lock. */
static uint32_t sony_register(const char *id) {
    typedef int (*one_fn)(const char *, const char *, void *);
    typedef int (*all_fn)(void *);
    /* FW 13 bỏ lệnh đăng ký từng game; lệnh còn lại đăng ký mọi thứ đang nằm chờ trong /user/app. */
    one_fn one = (one_fn)dlsym(RTLD_DEFAULT, "sceAppInstUtilAppInstallTitleDir");
    all_fn all = (all_fn)dlsym(RTLD_DEFAULT, "sceAppInstUtilAppInstallAll");
    /* Hai danh tính sau là của lệnh cài và lệnh gỡ, phòng khi firmware đòi khác. */
    static const uint64_t identities[] = { AUTHID_MOUNTER, AUTHID_SYSTEM, AUTHID_SHELLCORE };
    uint32_t rc = 0xFFFFFFFFu;
    install_watch(SONY_MS);
    for (size_t i = 0; i < 3 && rc != 0 && rc != REGISTERED && (one || all); i++) {
        if (creds_set_authid(identities[i]) != 0) continue;
        if (i) nap_ms(200);
        rc = (uint32_t)(one ? one(id, "/user/app/", NULL) : all(NULL));
        plog("games: %s registered as %016llx -> 0x%08x", id, (unsigned long long)identities[i], rc);
    }
    creds_set_authid(AUTHID_MOUNTER);
    install_watch(0);
    return rc == REGISTERED ? 0 : rc;
}

/* Bỏ ô game. Tuyệt đối không gọi khi còn gì gắn ở /system_ex/app/<mã>: trình cài xoá những gì nó thấy ở đó, và qua mối nối thì đó là thư mục của người dùng. */
static uint32_t sony_unregister(const char *id) {
    uninstall_fn remove_app = (uninstall_fn)dlsym(RTLD_DEFAULT, "sceAppInstUtilAppUnInstall");
    char from[MNAMELEN + 1];
    if (!remove_app) return 0xFFFFFFFFu;
    if (bind_look(id, from, sizeof from) != BIND_NONE) {
        plog("games: %s is still connected to %s; not asking the installer", id, from);
        return 0xFFFFFFFEu;
    }
    install_watch(SONY_MS);
    creds_set_authid(AUTHID_SHELLCORE);
    uint32_t rc = (uint32_t)remove_app(id, NULL, NULL);
    /* Nơi chỉ có AppInstallAll (FW 13), một lần đăng ký để lại hai bản ghi: gỡ tiếp tới khi máy báo không còn gì. */
    if (rc == 0 && !dlsym(RTLD_DEFAULT, "sceAppInstUtilAppInstallTitleDir")) {
        for (int i = 0; i < 2; i++) {
            nap_ms(200);
            if (remove_app(id, NULL, NULL) != 0) break;
        }
    }
    creds_set_authid(AUTHID_MOUNTER);
    install_watch(0);
    plog("games: %s taken off the home screen -> 0x%08x", id, rc);
    return rc;
}

uint32_t games_register_title(const char *id) {
    if (console_enter(10000, NULL) != 0) return 0xFFFFFFFFu;
    uint32_t rc = sony_register(id);
    console_leave();
    return rc;
}

uint32_t games_unregister_title(const char *id) {
    if (console_enter(10000, NULL) != 0) return 0xFFFFFFFFu;
    uint32_t rc = sony_unregister(id);
    console_leave();
    return rc;
}

/* Đợi danh sách game của máy có (hoặc hết) game này. -1 khi không đọc được danh sách. */
static int wait_listed(const char *id, int want, unsigned ms) {
    int listed = title_in_database(id);
    for (uint64_t until = mono_ms() + ms; listed >= 0 && listed != want && mono_ms() < until; listed = title_in_database(id)) nap_ms(250);
    return listed;
}

/* ── Gỡ và hoàn tác ─────────────────────────────────────────────────────── */

/* Đưa máy về trước khi thêm. Đang giữ games_lock và sony_lock. Chạy lại được bao nhiêu lần cũng được; bước nào hỏng thì dừng, sổ còn nguyên để lần sau làm
 * tiếp. 0 = sạch và đã bỏ khỏi sổ. */
static int take_down(game_t *g, reply_t *r) {
    char from[GAME_PATH_MAX], path[128], why[256], pkg[GAME_PATH_MAX];
    content_folder(g, from, sizeof from);
    if (bind_unmount(g->id, from, why, sizeof why) != 0) return reply_fail(r, "game_in_use", "%s", why);
    /* Trong lúc đó người dùng đã cài game này từ gói: ô game và thư mục giờ là của bản cài, chỉ bỏ phần nối. */
    int packaged = game_package(g->id, pkg, sizeof pkg);
    if (!packaged && g->asked && title_in_database(g->id) != 0) {
        uint32_t rc = sony_unregister(g->id);
        if (rc == 0) {
            g->dropped = 1;
            (void)book_save(g);
        }
        int listed = wait_listed(g->id, 0, rc == 0 ? 20000 : 0);
        /* Danh sách không đọc được (-1): chỉ coi lời từ chối là thật khi trước đó Sony từng nhận đăng ký. */
        if (rc != 0 && (listed > 0 || (listed < 0 && g->asked == 2))) return reply_fail(r, "game_unregister", "0x%08x", rc);
        if (listed > 0) return reply_fail(r, "game_listed", "%s", g->id);
    }
    if (!packaged) {
        /* Chỉ xoá đúng những gì đã chép; thư mục còn thứ khác thì rmdir không xoá được nó. */
        static const char *const ours[] = { "sce_sys", "icon0.png", "mount.lnk" };
        for (size_t i = 0; i < sizeof ours / sizeof ours[0]; i++) {
            snprintf(path, sizeof path, "/user/app/%s/%s", g->id, ours[i]);
            remove_tree(path, 0);
        }
        snprintf(path, sizeof path, "/user/app/%s", g->id);
        rmdir(path);
        snprintf(path, sizeof path, "/user/appmeta/%s", g->id);
        if (g->made_meta) remove_tree(path, 0);
        snprintf(path, sizeof path, "/system_ex/app/%s", g->id);
        if (g->made_point) rmdir(path);
    } else {
        snprintf(path, sizeof path, "/user/app/%s/mount.lnk", g->id);
        unlink(path);
    }
    if (g->image && image_unmount(g->id, why, sizeof why) != 0) return reply_fail(r, "game_in_use", "%s", why);
    book_forget(g->id);
    return 0;
}

/* Hoàn tác giữa lúc thêm mà vẫn giữ nguyên lý do hỏng đang nằm trong r. */
static int undo(game_t *g) {
    reply_t ignored;
    reply_init(&ignored);
    snprintf(g->state, sizeof g->state, "removing");
    (void)book_save(g);
    int rc = take_down(g, &ignored);
    if (rc != 0) plog("games: %s could not be undone yet: %s", g->id, ignored.buf ? ignored.buf : "");
    reply_free(&ignored);
    return -1;
}

/* ── Nối ────────────────────────────────────────────────────────────────── */

static int source_ready(const game_t *g) {
    char path[GAME_PATH_MAX + 16];
    struct stat st;
    snprintf(path, sizeof path, "%s%s", g->source, g->image ? "" : "/eboot.bin");
    return stat(path, &st) == 0 && S_ISREG(st.st_mode);
}

/* Ổ USB có thể lên ở số khác sau khi cắm lại: tìm đúng đường dẫn đó trên các cổng còn lại, và chỉ nhận khi bên trong đúng là game này. */
static int follow_usb(game_t *g) {
    if (strncmp(g->source, "/mnt/usb", 8) != 0 || !g->source[8] || g->source[9] != '/') return 0;
    char asked = g->source[8];
    char *json = malloc(256 * 1024), id[16], path[GAME_PATH_MAX + 32];
    int found = 0;
    for (char c = '0'; json && c <= '7' && !found; c++) {
        g->source[8] = c;
        if (c == asked || !source_ready(g)) continue;
        snprintf(path, sizeof path, "%s/sce_sys/param.json", g->source);
        found = read_small_file(path, json, 256 * 1024) > 0 && json_find_string(json, "titleId", id, sizeof id) && strcmp(id, g->id) == 0;
        if (found) break;
    }
    free(json);
    if (!found) g->source[8] = asked;
    return found;
}

static void disconnect_game(const game_t *g) {
    char from[GAME_PATH_MAX], ignored[256];
    content_folder(g, from, sizeof from);
    if (bind_unmount(g->id, from, ignored, sizeof ignored) == 0 && g->image) (void)image_unmount(g->id, ignored, sizeof ignored);
}

/* Gắn ảnh (nếu là ảnh) rồi nối; hỏng thì không để lại gì đang gắn. Đang giữ games_lock và sony_lock. */
static int connect_game(game_t *g, char *why, size_t cap) {
    char from[GAME_PATH_MAX];
    int made = 0;
    content_folder(g, from, sizeof from);
    if (bind_is_live(g->id, from)) return 0;
    /* Mối nối cũ còn đó mà không đọc được nữa: ổ đã rút ra rồi cắm lại. */
    if (bind_unmount(g->id, from, why, cap) != 0) return -1;
    if (g->image && image_mount(g->id, g->source, why, cap) != 0) return -1;
    int rc = bind_mount(g->id, from, &made, why, cap);
    if (made) g->made_point = 1;
    if (rc != 0) disconnect_game(g);
    return rc;
}

/* ── Lệnh ───────────────────────────────────────────────────────────────── */

static int enter(reply_t *r) {
    for (int i = 0; pthread_mutex_trylock(&games_lock) != 0; i++) {
        if (i >= 300) return reply_fail(r, "game_busy", "another game folder is being changed");
        nap_ms(50);
    }
    return 0;
}

static void leave(void) { pthread_mutex_unlock(&games_lock); }

int games_held(const char *title) {
    game_t g;
    return book_load(title, &g) || bind_look(title, NULL, 0) == BIND_FOLDER;
}

/* Cùng một chỗ thì viết cùng một kiểu: không có // hay / ở cuối, và /user/data chính là /data. */
static void plain_path(char *path, size_t cap) {
    char norm[FILES_PATH_MAX];
    if (files_normalize_path(path, norm, sizeof norm) != 0) return;
    snprintf(path, cap, "%s", strncmp(norm, "/user/data/", 11) == 0 ? norm + 5 : norm);
}

/* Bảng gắn cắt đường dẫn ở 87 byte. Lấy phần thiếu từ mount.lnk của ShadowMount+, chỉ tin khi nó nói cùng một chỗ; không có tệp đó thì tìm cạnh đó thư mục duy
 * nhất có tên bắt đầu y như vậy và chính là thư mục đang nối (nullfs giữ nguyên số inode). 0 = chỉ biết phần đầu của đường dẫn. */
static int whole_path(const char *title, char *path, size_t cap) {
    char link[64], text[GAME_PATH_MAX], found[GAME_PATH_MAX] = "";
    struct stat here, st;
    if (strlen(path) < 87) return 1;
    snprintf(link, sizeof link, "/user/app/%s/mount.lnk", title);
    if (read_small_file(link, text, sizeof text) > 0) {
        text[strcspn(text, "\r\n")] = 0;
        if (strncmp(text, path, 87) == 0) {
            snprintf(path, cap, "%s", text);
            return 1;
        }
    }
    const char *slash = strrchr(path, '/');
    snprintf(link, sizeof link, "/system_ex/app/%s", title);
    if (!slash || slash == path || stat(link, &here) != 0) return 0;
    snprintf(text, sizeof text, "%.*s", (int)(slash - path), path);
    DIR *d = opendir(text);
    char *child = malloc(GAME_PATH_MAX);
    int hits = 0;
    for (struct dirent *e; d && child && (e = readdir(d)) != NULL;) {
        if (strncmp(e->d_name, slash + 1, strlen(slash + 1)) != 0 || files_join(text, e->d_name, child, GAME_PATH_MAX) != 0) continue;
        if (lstat(child, &st) != 0 || !S_ISDIR(st.st_mode) || st.st_ino != here.st_ino) continue;
        snprintf(found, sizeof found, "%s", child);
        hits++;
    }
    free(child);
    if (d) closedir(d);
    if (hits != 1) return 0;
    snprintf(path, cap, "%s", found);
    return 1;
}

int games_source(const char *title, char *path, size_t cap) {
    game_t g;
    char pkg[GAME_PATH_MAX], text[GAME_PATH_MAX];
    if (cap) path[0] = 0;
    if (book_load(title, &g)) {
        snprintf(path, cap, "%s", g.source);
        return g.image ? GAME_FROM_IMAGE : GAME_FROM_FOLDER;
    }
    if (bind_look(title, path, cap) == BIND_FOLDER) {
        (void)whole_path(title, path, cap);
        plain_path(path, cap);
        return GAME_FROM_TOOL;
    }
    if (cap) path[0] = 0;
    if (game_package(title, pkg, sizeof pkg)) return GAME_FROM_NONE;
    /* ShadowMount+ chỉ nối lúc mở game; ngoài lúc đó chỉ còn tệp mount.lnk của nó. */
    snprintf(pkg, sizeof pkg, "/user/app/%s/mount.lnk", title);
    if (read_small_file(pkg, text, sizeof text) <= 0) return GAME_FROM_NONE;
    text[strcspn(text, "\r\n")] = 0;
    plain_path(text, sizeof text);
    snprintf(path, cap, "%s", text);
    return GAME_FROM_TOOL;
}

static void reply_tool(const mount_tool_t *tool, reply_t *r) {
    if (!tool->name[0]) return;
    reply_str(r, "tool", tool->name);
    reply_int(r, "tool_running", tool->running);
    reply_int(r, "tool_watches", tool->watches);
    reply_str(r, "tool_folders", tool->folders);
}

/* GAME_CHECK <thư mục hoặc ảnh> */
int cmd_game_check(int argc, char **argv, reply_t *r) {
    game_probe_t *p = calloc(1, sizeof *p);
    mount_tool_t *tool = calloc(1, sizeof *tool);
    char fw[16];
    int rc = -1;
    if (!p || !tool) reply_fail(r, "memory", "out of memory");
    else if ((rc = game_examine(argc > 1 ? argv[1] : "", p, r)) == 0) {
        game_t g;
        mount_tool_find(p->path, tool);
        game_examine_console(p, book_load(p->id, &g) ? g.source : "", tool);
        firmware_text(fw, sizeof fw);
        reply_raw(r, "OK");
        reply_str(r, "path", p->path);
        reply_str(r, "source", p->image ? "image" : "folder");
        reply_str(r, "id", p->id);
        reply_str(r, "name", p->name);
        reply_str(r, "version", p->version);
        reply_str(r, "required", p->required);
        reply_str(r, "fw", fw);
        reply_tool(tool, r);
        for (int i = 0; i < p->problem_count; i++) {
            reply_raw(r, "\nPROBLEM");
            reply_str(r, "code", p->problems[i].code);
            reply_int(r, "blocks", p->problems[i].blocks);
            reply_str(r, "detail", p->problems[i].detail);
        }
    }
    free(p);
    free(tool);
    return rc;
}

/* GAME_PLACE <đường dẫn>: game đặt ở đó (chưa cần có) thì công cụ nào đưa lên màn hình chính. Không có trường tool: không có công cụ nào khác, GAME_ADD làm được. */
int cmd_game_place(int argc, char **argv, reply_t *r) {
    char path[GAME_PATH_MAX];
    mount_tool_t *tool = calloc(1, sizeof *tool);
    int rc = -1;
    if (!tool) reply_fail(r, "memory", "out of memory");
    else if (argc < 2 || argv[1][0] != '/' || strlen(argv[1]) >= sizeof path) reply_fail(r, "bad_path", "%.200s", argc > 1 ? argv[1] : "");
    else {
        snprintf(path, sizeof path, "%s", argv[1]);
        for (size_t n = strlen(path); n > 1 && path[n - 1] == '/';) path[--n] = 0;
        mount_tool_find(path, tool);
        reply_raw(r, "OK");
        reply_tool(tool, r);
        rc = 0;
    }
    free(tool);
    return rc;
}

static void describe(const game_t *g, const mount_tool_t *tool, reply_t *r) {
    char from[GAME_PATH_MAX], text[256];
    content_folder(g, from, sizeof from);
    int live = bind_is_live(g->id, from) && title_in_database(g->id) != 0;
    const char *state = live ? "ready" : tool->running || bind_look(g->id, text, sizeof text) == BIND_OTHER ? "tool" : source_ready(g) ? "disconnected" : "missing";
    reply_str(r, "id", g->id);
    title_display_name(g->id, text, sizeof text);
    reply_str(r, "name", text);
    if (title_version(g->id, text, sizeof text)) reply_str(r, "version", text);
    reply_str(r, "path", g->source);
    reply_str(r, "source", g->image ? "image" : "folder");
    reply_str(r, "state", state);
    if (strcmp(state, "tool") == 0) reply_str(r, "tool", tool->running ? tool->name : "PS5");
    reply_int(r, "running", title_is_running(g->id) == 1);
}

static int describe_one(const game_t *g, reply_t *r) {
    mount_tool_t *tool = calloc(1, sizeof *tool);
    if (!tool) return reply_fail(r, "memory", "out of memory");
    mount_tool_find(NULL, tool);
    reply_raw(r, "OK");
    describe(g, tool, r);
    free(tool);
    return 0;
}

/* Các bước đụng tới máy. Đang giữ cả hai khoá; hỏng thì mọi thứ đã làm được hoàn tác và r giữ lý do đầu tiên. */
static int add_steps(game_t *g, reply_t *r) {
    char why[256] = "";
    struct stat st;
    char path[64];
    snprintf(path, sizeof path, "/user/appmeta/%s", g->id);
    g->made_meta = stat(path, &st) != 0;
    snprintf(path, sizeof path, "/system_ex/app/%s", g->id);
    g->made_point = stat(path, &st) != 0;
    if (book_save(g) != 0) return reply_fail(r, "write_failed", "%s", strerror(errno));
    if (g->image && image_mount(g->id, g->source, why, sizeof why) != 0) {
        reply_fail(r, "image_refused", "%s", why);
        return undo(g);
    }
    if (stage(g, r) != 0) return undo(g);
    if (connect_game(g, why, sizeof why) != 0) {
        reply_fail(r, "game_connect", "%s", why);
        return undo(g);
    }
    if (write_link(g) != 0) {
        reply_fail(r, "write_failed", "mount.lnk: %s", strerror(errno));
        return undo(g);
    }
    g->asked = 1;
    if (book_save(g) != 0) {
        reply_fail(r, "write_failed", "%s", strerror(errno));
        return undo(g);
    }
    uint32_t rc = sony_register(g->id);
    if (rc != 0) {
        reply_fail(r, "game_register", "0x%08x", rc);
        return undo(g);
    }
    g->asked = 2;
    /* Mã 0 chưa chứng minh có ô game. Không đọc được danh sách (-1) thì tin lời Sony. */
    if (wait_listed(g->id, 1, 15000) == 0) {
        reply_fail(r, "game_register", "%s is not on the console's list", g->id);
        return undo(g);
    }
    snprintf(g->state, sizeof g->state, "added");
    if (book_save(g) != 0) {
        reply_fail(r, "write_failed", "%s", strerror(errno));
        return undo(g);
    }
    return 0;
}

static int refuse_first(const game_probe_t *p, reply_t *r) {
    for (int i = 0; i < p->problem_count; i++)
        if (p->problems[i].blocks) return reply_fail(r, p->problems[i].code, "%s", p->problems[i].detail);
    return 0;
}

static int need_installer(reply_t *r) {
    uint32_t rc = 0;
    if (install_state(&rc) < 0) install_start_init();
    for (int i = 0; i < 180 && install_state(&rc) == 0; i++) nap_ms(250);
    return install_state(&rc) == 1 ? 0 : reply_fail(r, "not_ready", "sceAppInstUtilInitialize 0x%08x", rc);
}

static int add_game(game_probe_t *p, mount_tool_t *tool, const char *asked, reply_t *r) {
    game_t g, old;
    if (game_examine(asked, p, r) != 0 || need_installer(r) != 0) return -1;
    if (p->id[0] && book_load(p->id, &old) && strcmp(old.source, p->path) == 0 && strcmp(old.state, "added") == 0) return describe_one(&old, r);
    if (console_enter(5000, r) != 0) return -1;
    mount_tool_find(p->path, tool);
    game_examine_console(p, book_load(p->id, &old) ? old.source : "", tool);
    int rc = refuse_first(p, r);
    if (rc == 0) {
        memset(&g, 0, sizeof g);
        snprintf(g.id, sizeof g.id, "%s", p->id);
        snprintf(g.source, sizeof g.source, "%s", p->path);
        snprintf(g.state, sizeof g.state, "adding");
        g.image = p->image;
        rc = strchr(g.source, '\n') ? reply_fail(r, "bad_path", "line break in the path") : add_steps(&g, r);
    }
    console_leave();
    return rc == 0 ? describe_one(&g, r) : rc;
}

/* GAME_ADD <thư mục hoặc ảnh> */
int cmd_game_add(int argc, char **argv, reply_t *r) {
    game_probe_t *p = calloc(1, sizeof *p);
    mount_tool_t *tool = calloc(1, sizeof *tool);
    int rc = -1;
    if (!p || !tool) reply_fail(r, "memory", "out of memory");
    else if (enter(r) == 0) {
        rc = add_game(p, tool, argc > 1 ? argv[1] : "", r);
        leave();
    }
    free(p);
    free(tool);
    return rc;
}

/* Nối lại một game trong sổ, và sửa những gì đã mất (ô game bị xoá trên máy, phần mô tả bị dọn). Đang giữ cả hai khoá. */
static int repair(game_t *g, reply_t *r) {
    char why[256] = "", path[GAME_PATH_MAX], from[GAME_PATH_MAX];
    struct stat st;
    mount_tool_t *tool;
    if (strcmp(g->state, "added") != 0) {
        /* Lượt thêm hoặc bỏ trước đó đứt giữa chừng: làm nốt việc hoàn tác, không đoán ý người dùng. */
        if (take_down(g, r) != 0) return -1;
        return reply_fail(r, "not_installed", "%s", g->id);
    }
    content_folder(g, from, sizeof from);
    int listed = title_in_database(g->id);
    if (bind_is_live(g->id, from) && listed != 0) return 0;
    if (game_package(g->id, path, sizeof path)) {
        if (take_down(g, r) == 0) reply_fail(r, "game_installed", "%s", path);
        return -1;
    }
    if (!(tool = calloc(1, sizeof *tool))) return reply_fail(r, "memory", "out of memory");
    mount_tool_find(NULL, tool);
    int busy = tool->running;
    if (busy) reply_fail(r, "game_tool", "%s", tool->name);
    free(tool);
    if (busy) return -1;
    if (!source_ready(g) && !follow_usb(g)) return reply_fail(r, "game_missing", "%s", g->source);
    if (connect_game(g, why, sizeof why) != 0) return reply_fail(r, "game_connect", "%s", why);
    snprintf(path, sizeof path, "/user/app/%s/sce_sys/param.json", g->id);
    uint32_t rc = 0;
    if ((stat(path, &st) != 0 && stage(g, r) != 0) || write_link(g) != 0) {
        if (!r->len) reply_fail(r, "write_failed", "%s", strerror(errno));
    } else if (listed == 0 && ((rc = sony_register(g->id)) != 0 || wait_listed(g->id, 1, 15000) == 0)) {
        reply_fail(r, "game_register", "0x%08x", rc);
    } else if (book_save(g) != 0) {
        reply_fail(r, "write_failed", "%s", strerror(errno));
    }
    if (r->len) disconnect_game(g);
    return r->len ? -1 : 0;
}

/* GAME_CONNECT <mã> */
int cmd_game_connect(int argc, char **argv, reply_t *r) {
    game_t g;
    if (enter(r) != 0) return -1;
    int rc = book_load(argc > 1 ? argv[1] : "", &g) ? need_installer(r) : reply_fail(r, "not_installed", "%s was not added here", argc > 1 ? argv[1] : "");
    if (rc == 0 && (rc = console_enter(5000, r)) == 0) {
        rc = repair(&g, r);
        console_leave();
        if (rc == 0) {
            unlink(RESTORING);
            rc = describe_one(&g, r);
        }
    }
    leave();
    return rc;
}

/* GAME_REMOVE <mã>: thư mục của người dùng không bao giờ bị xoá. */
int cmd_game_remove(int argc, char **argv, reply_t *r) {
    game_t g;
    if (enter(r) != 0) return -1;
    int rc = book_load(argc > 1 ? argv[1] : "", &g) ? need_installer(r) : reply_fail(r, "not_installed", "%s was not added here", argc > 1 ? argv[1] : "");
    if (rc == 0 && (rc = console_enter(5000, r)) == 0) {
        if (title_is_running(g.id) != 0) rc = reply_fail(r, "running", "%s is running; close it first", g.id);
        else {
            char was[12], why[256];
            snprintf(was, sizeof was, "%s", g.state);
            snprintf(g.state, sizeof g.state, "removing");
            if (book_save(&g) != 0) rc = reply_fail(r, "write_failed", "%s", strerror(errno));
            else if ((rc = take_down(&g, r)) != 0 && g.dropped && title_in_database(g.id) == 0) {
                /* Ô game đã đi; chỉ còn ảnh đĩa đang bị giữ. Sổ vẫn ghi "removing" nên lượt sau dọn nốt. */
                reply_reset(r);
                rc = 0;
            } else if (rc != 0 && strcmp(was, "added") == 0 && !g.dropped) {
                /* Bỏ không được: để game chơi được như trước thay vì một ô chết. */
                snprintf(g.state, sizeof g.state, "added");
                (void)book_save(&g);
                if (source_ready(&g) && connect_game(&g, why, sizeof why) != 0) plog("games: %s not connected again: %s", g.id, why);
            }
        }
        console_leave();
        if (rc == 0) {
            reply_raw(r, "OK");
            reply_int(r, "gone", 1);
        }
    }
    leave();
    return rc;
}

/* ── Xoá cả nguồn của game ──────────────────────────────────────────────── */

typedef struct {
    long long bytes, files;
    uint64_t  until;
    dev_t     dev;
    int       partial;
    char      inside[GAME_PATH_MAX];  /* một game khác nằm trong thư mục này */
} weight_t;

/* Cân một thư mục game, và tìm game khác nằm lồng bên trong: thư mục con nào có sce_sys với phần mô tả của riêng nó. */
static void weigh(const char *dir, int depth, weight_t *w) {
    if (depth > 24 || mono_ms() > w->until) {
        w->partial = 1;
        return;
    }
    DIR *d = opendir(dir);
    char *child = malloc(GAME_PATH_MAX + 32);
    for (struct dirent *e; d && child && (e = readdir(d)) != NULL;) {
        struct stat st, meta;
        if (!strcmp(e->d_name, ".") || !strcmp(e->d_name, "..") || files_join(dir, e->d_name, child, GAME_PATH_MAX) != 0 || lstat(child, &st) != 0) continue;
        if (S_ISREG(st.st_mode)) {
            w->files++;
            w->bytes += st.st_size;
        } else if (S_ISDIR(st.st_mode) && st.st_dev == w->dev) {
            size_t n = strlen(child);
            if (depth > 0 && !w->inside[0] && strcasecmp(e->d_name, "sce_sys") == 0) {
                snprintf(child + n, 32, "/param.json");
                int game = lstat(child, &meta) == 0;
                snprintf(child + n, 32, "/param.sfo");
                if (game || lstat(child, &meta) == 0) snprintf(w->inside, sizeof w->inside, "%s", dir);
                child[n] = 0;
            }
            weigh(child, depth + 1, w);
        }
    }
    free(child);
    if (d) closedir(d);
}

/* Một đường dẫn là đường dẫn kia hoặc chứa nó. Ổ exFAT không phân biệt chữ hoa chữ thường. */
static int holds(const char *outer, const char *inner) {
    size_t n = strlen(outer);
    return n > 1 && strncasecmp(outer, inner, n) == 0 && (inner[n] == 0 || inner[n] == '/');
}

/* ShadowMount+ gắn ảnh đĩa rồi mới nối; đường dẫn của chính tệp ảnh nằm ở mount_img.lnk. */
static int tool_image(const char *id, char *path, size_t cap) {
    char link[96], text[GAME_PATH_MAX];
    snprintf(link, sizeof link, "/user/app/%s/mount_img.lnk", id);
    if (read_small_file(link, text, sizeof text) <= 0 || text[0] != '/') return 0;
    text[strcspn(text, "\r\n")] = 0;
    plain_path(text, sizeof text);
    snprintf(path, cap, "%s", text);
    return 1;
}

/* Hai chỗ đè lên nhau. Đường dẫn dài bị bảng gắn cắt cụt thì giống nhau tới chỗ cắt là coi như cùng một chỗ. */
static int clashes(const char *path, const char *other) {
    return other[0] && (holds(path, other) || holds(other, path) || (strlen(other) == 87 && strncasecmp(path, other, 87) == 0));
}

/* Game này chạy từ chỗ đó, từ một chỗ bên trong nó, hoặc từ một tệp ảnh ở đó. */
static int runs_from(const char *id, const char *path) {
    char at[GAME_PATH_MAX];
    int from = games_source(id, at, sizeof at);
    if (from != GAME_FROM_NONE && clashes(path, at)) return 1;
    return from == GAME_FROM_TOOL && tool_image(id, at, sizeof at) && clashes(path, at);
}

/* Game khác dùng chung chỗ này. Danh sách của máy có thể thiếu một game đang được nối hoặc còn trong sổ của mình, nên xem cả hai nơi đó. */
static int used_by_other(const char *id, const char *path, char *who, size_t cap) {
    int n = 0, found = 0;
    char (*ids)[10] = titles_all(&n), (*book)[10] = calloc(256, sizeof *book);
    for (int i = 0; ids && i < n && !found; i++)
        if (strcmp(ids[i], id) != 0 && (found = runs_from(ids[i], path)) != 0) snprintf(who, cap, "%s", ids[i]);
    n = book ? book_list(book, 256) : 0;
    for (int i = 0; i < n && !found; i++)
        if (strcmp(book[i], id) != 0 && (found = runs_from(book[i], path)) != 0) snprintf(who, cap, "%s", book[i]);
    struct statfs *all = NULL;
    n = mounts_copy(&all);
    for (int i = 0; i < n && !found; i++) {
        const char *title = strncmp(all[i].f_mntonname, "/system_ex/app/", 15) == 0 ? all[i].f_mntonname + 15 : "";
        if (valid_title_id(title) && strcmp(title, id) != 0 && (found = runs_from(title, path)) != 0) snprintf(who, cap, "%s", title);
    }
    free(all);
    free(book);
    free(ids);
    return found;
}

/* Công cụ gắn đang chạy (hoặc không biết được) mà tệp game còn nguyên: nó có thể nối lại bất cứ lúc nào, kể cả giữa lúc Sony đang gỡ, rồi trình cài xoá luôn thư
 * mục của người dùng qua mối nối đó. Game do mình thêm thì chỉ khi nó nằm trong thư mục công cụ ấy theo dõi. */
static int tool_may_return(const char *id, int from, const char *path, int whole, const mount_tool_t *tool) {
    char at[GAME_PATH_MAX + 16];
    struct stat st;
    if (from == GAME_FROM_NONE || (!tool->running && !tool->unknown) || (from != GAME_FROM_TOOL && !tool->watches)) return 0;
    if (from == GAME_FROM_IMAGE) snprintf(at, sizeof at, "%s", path);
    else if (from == GAME_FROM_TOOL && tool_image(id, at, sizeof at)) return lstat(at, &st) == 0;
    else if (whole) snprintf(at, sizeof at, "%s/eboot.bin", path);
    else snprintf(at, sizeof at, "/system_ex/app/%s/eboot.bin", id);
    return lstat(at, &st) == 0;
}

int games_will_return(const char *id, reply_t *r) {
    char path[GAME_PATH_MAX];
    int from = games_source(id, path, sizeof path), whole = from != GAME_FROM_TOOL || whole_path(id, path, sizeof path), rc = 0;
    if (from == GAME_FROM_NONE) return 0;
    mount_tool_t *tool = calloc(1, sizeof *tool);
    if (!tool) return reply_fail(r, "memory", "out of memory"), 1;
    mount_tool_find(path, tool);
    if (tool_may_return(id, from, path, whole, tool)) {
        reply_fail(r, "game_tool", "%s", tool->name[0] ? tool->name : path);
        rc = 1;
    }
    free(tool);
    return rc;
}

int games_release(const char *id, bind_stack_t **held, reply_t *r) {
    char path[GAME_PATH_MAX], why[256], again[256];
    int look = bind_look(id, NULL, 0), from = games_source(id, path, sizeof path), rc = 0;
    *held = NULL;
    if (look == BIND_NONE && from == GAME_FROM_NONE) return 0;
    if (games_will_return(id, r)) return -1;
    int package = game_package(id, why, sizeof why);
    /* Không phải thư mục mà có gói: chỗ Sony tự gắn cho bản cài. */
    if (look == BIND_NONE || (look == BIND_OTHER && package)) return 0;
    bind_stack_t *s = calloc(1, sizeof *s);
    if (!s) return reply_fail(r, "memory", "out of memory");
    bind_save(id, s);
    /* Dựng lại được thì phải biết đủ đường dẫn: nửa đường dẫn có thể trùng tên một thư mục khác. */
    int whole = from == GAME_FROM_TOOL && whole_path(id, path, sizeof path);
    for (int i = 0; i < s->n; i++) {
        if (s->layer[i].over || strlen(s->layer[i].from) < 87) continue;
        if (whole) snprintf(s->layer[i].from, sizeof s->layer[i].from, "%s", path);
        else s->n = i;
    }
    creds_set_authid(AUTHID_MOUNTER);
    if (bind_release(id, !package, why, sizeof why) != 0) {
        rc = reply_fail(r, "game_in_use", "%s", why);
        if (bind_restore(id, s, again, sizeof again) != 0) plog("games: %s not connected again: %s", id, again);
    } else plog("games: %s let go of %s", id, path);
    creds_set_authid(AUTHID_SAVE_TOOL);
    if (rc == 0) *held = s;
    else free(s);
    return rc;
}

void games_hold_again(const char *id, const bind_stack_t *held) {
    char why[256];
    creds_set_authid(AUTHID_MOUNTER);
    if (bind_restore(id, held, why, sizeof why) != 0) plog("games: %s not connected again: %s", id, why);
    creds_set_authid(AUTHID_SAVE_TOOL);
}

/* GAME_SOURCE <mã>: game này đến từ đâu, và xoá cả thư mục hay tệp ảnh gốc của nó thì mất những gì. Không đổi gì trên máy. */
int cmd_game_source(int argc, char **argv, reply_t *r) {
    const char *id = argc > 1 ? argv[1] : "", *blocked = "";
    char path[GAME_PATH_MAX] = "", norm[FILES_PATH_MAX] = "", other[GAME_PATH_MAX] = "", pkg[GAME_PATH_MAX] = "";
    struct stat st;
    weight_t w;
    if (!valid_title_id(id)) return reply_fail(r, "bad_title", "GAME_SOURCE <title id>");
    memset(&w, 0, sizeof w);
    int from = games_source(id, path, sizeof path), package = game_package(id, pkg, sizeof pkg), connected = bind_look(id, NULL, 0) == BIND_FOLDER, held = 0;
    int whole = from != GAME_FROM_TOOL || !connected || whole_path(id, path, sizeof path), image = from == GAME_FROM_IMAGE;
    mount_tool_t *tool = from != GAME_FROM_NONE ? calloc(1, sizeof *tool) : NULL;
    if (tool) {
        mount_tool_find(path, tool);
        held = tool_may_return(id, from, path, whole, tool);
    }
    if (from == GAME_FROM_TOOL && tool_image(id, path, sizeof path)) image = whole = 1;
    /* Vừa có gói vừa có mối nối: cái người dùng thấy và sắp gỡ là bản cài, như ở TITLES. */
    int source = !package && from != GAME_FROM_NONE;
    if (source) {
        if (files_normalize_path(path, norm, sizeof norm) != 0 || lstat(norm, &st) != 0) blocked = "missing";
        else if (!whole || !files_can_destroy(norm, 0) || strncasecmp(norm, "/mnt/shadowmnt", 14) == 0 || !(image ? S_ISREG(st.st_mode) : S_ISDIR(st.st_mode))) blocked = "protected";
        else if (used_by_other(id, norm, other, sizeof other)) blocked = "shared";
        else if (image) {
            w.bytes = st.st_size;
            w.files = 1;
        } else {
            w.until = mono_ms() + 20000;
            w.dev = st.st_dev;
            weigh(norm, 0, &w);
            if (w.inside[0]) {
                blocked = "inside";
                snprintf(other, sizeof other, "%s", w.inside);
            }
        }
    }
    reply_raw(r, "OK");
    if (source) {
        reply_str(r, "origin", from == GAME_FROM_TOOL ? "tool" : image ? "image" : "folder");
        reply_str(r, "source", image ? "image" : "folder");
        reply_str(r, "path", path);
        reply_int(r, "bytes", w.bytes);
        reply_int(r, "files", w.files);
        reply_int(r, "partial", w.partial);
        reply_str(r, "blocked", blocked);
        reply_str(r, "other", other);
    } else {
        reply_str(r, "origin", package ? "package" : title_opens_web_page(id) ? "web" : "none");
        if (package && package_made(pkg)[0]) reply_str(r, "made", package_made(pkg));
        reply_str(r, "path", pkg);
    }
    reply_int(r, "running", title_is_running(id) != 0);
    if (tool && (from == GAME_FROM_TOOL || held)) {
        reply_str(r, "tool", tool->name);
        reply_int(r, "tool_running", tool->running);
        reply_int(r, "connected", connected);
        reply_int(r, "held", held);
    }
    free(tool);
    return 0;
}

/* GAMES: những game do mình thêm. */
int cmd_games(reply_t *r) {
    char (*ids)[10] = calloc(256, sizeof *ids);
    mount_tool_t *tool = calloc(1, sizeof *tool);
    int rc = -1;
    if (!ids || !tool) reply_fail(r, "memory", "out of memory");
    else {
        int n = book_list(ids, 256);
        if (n) mount_tool_find(NULL, tool);
        reply_raw(r, "OK");
        for (int i = 0; i < n; i++) {
            game_t g;
            if (!book_load(ids[i], &g)) continue;
            reply_raw(r, "\nGAME");
            describe(&g, tool, r);
        }
        rc = 0;
    }
    free(ids);
    free(tool);
    return rc;
}

/* ── Sau khi máy khởi động lại ──────────────────────────────────────────── */

static int restoring_note(const char *id) {
    int fd = open(RESTORING, O_WRONLY | O_CREAT | O_TRUNC, 0644);
    size_t n = strlen(id);
    int ok = fd >= 0 && write(fd, id, n) == (ssize_t)n && files_fsync_fd(fd) == 0;
    if (fd >= 0) close(fd);
    files_fsync_parent(RESTORING);
    return ok;
}

/* Một game trong lượt tự động: chỉ nối lại đúng những gì chắc chắn, còn lại để người dùng quyết định qua GAME_CONNECT. 1 = vừa nối, -1 = nối mà không
 * được, 0 = không có gì để làm. */
static int restore_one(const char *id) {
    int rc = 0;
    game_t g;
    char from[GAME_PATH_MAX], pkg[GAME_PATH_MAX], why[256] = "";
    if (!book_load(id, &g) || console_enter(1000, NULL) != 0) return 0;
    content_folder(&g, from, sizeof from);
    if (strcmp(g.state, "added") != 0) {
        if (title_is_running(id) == 0 && (!g.asked || install_state(NULL) == 1)) {
            plog("games: %s was left half %s; undoing", id, g.state);
            (void)undo(&g);
        }
    } else if (game_package(id, pkg, sizeof pkg)) {
        /* Người dùng đã cài game này từ gói: trả chỗ cho bản cài, bỏ khỏi sổ. */
        plog("games: %s is installed from %s now; letting go", id, pkg);
        if (title_is_running(id) == 0) (void)undo(&g);
    } else if (bind_look(id, why, sizeof why) == BIND_NONE && title_in_database(id) != 0 && (source_ready(&g) || follow_usb(&g)) && restoring_note(id)) {
        why[0] = 0;
        rc = connect_game(&g, why, sizeof why);
        if (rc == 0) (void)write_link(&g), (void)book_save(&g);
        unlink(RESTORING);
        plog("games: %s after a restart: %s", id, rc == 0 ? "connected again" : why);
        rc = rc == 0 ? 1 : -1;
    }
    console_leave();
    return rc;
}

static void *restore_worker(void *arg) {
    (void)arg;
    name_thread("psvh-games");
    char (*ids)[10] = calloc(256, sizeof *ids), last[16] = "";
    mount_tool_t *tool = calloc(1, sizeof *tool);
    struct stat st;
    /* Lần nối lại trước không kịp xoá dấu: máy hoặc helper đã chết đúng lúc đó. Không tự làm lại, kẻo mỗi lần bật máy lại sập; người dùng bấm nối thì mới thử. */
    int strikes = 0, blocked = read_small_file(RESTORING, last, sizeof last) >= 0;
    if (blocked) plog("games: reconnecting %s did not finish last time; waiting to be asked", last);
    unsigned every = 60000;
#ifdef PSVH_HOST
    if (getenv("PSVH_GAMES_MS")) every = (unsigned)atoi(getenv("PSVH_GAMES_MS"));
#endif
    for (int pass = 0;; pass++) {
        if (!ids || !tool) break;
        nap_ms(pass ? every : every / 20);
        if (rest_quiet()) continue;
        if (blocked && stat(RESTORING, &st) != 0) blocked = 0;
        int n = book_list(ids, 256);
        if (!n) continue;
        mount_tool_find(NULL, tool);
        /* Công cụ gắn khác có trên máy mà chưa chạy: jailbreak thường mở mọi thứ cùng lúc, nhường nó một phút đầu. */
        /* Ba lần liền không nối được thì thôi tới khi helper chạy lại. */
        int hold = blocked || strikes >= 3 || tool->running || tool->unknown || (pass == 0 && tool->name[0]);
        for (int i = 0; i < n; i++) {
            game_t g;
            /* Việc bỏ dở của chính mình thì luôn được dọn. */
            char pkg[GAME_PATH_MAX];
            if (hold && book_load(ids[i], &g) && strcmp(g.state, "added") == 0 && !game_package(ids[i], pkg, sizeof pkg)) continue;
            pthread_mutex_lock(&games_lock);
            int done = rest_quiet() ? 0 : restore_one(ids[i]);
            if (done) strikes = done < 0 ? strikes + 1 : 0;
            pthread_mutex_unlock(&games_lock);
        }
    }
    free(ids);
    free(tool);
    return NULL;
}

void games_start(void) {
    pthread_t t;
    if (start_thread(&t, restore_worker, NULL) != 0) plog("games: the restore thread did not start");
}

void games_quiesce(unsigned wait_ms) {
    for (uint64_t until = mono_ms() + wait_ms; pthread_mutex_trylock(&games_lock) != 0 && mono_ms() < until;) nap_ms(50);
}
