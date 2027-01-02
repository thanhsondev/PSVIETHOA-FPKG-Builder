/* Tên và phiên bản game đọc từ thư mục mô tả của máy (appmeta). SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"
#include "games.h"
#include "save_owner.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <dirent.h>
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>

#include "sqlite3.h"

#define META_MAX (256u * 1024u)

/* Nội dung tệp mô tả (cấp phát, người gọi giải phóng), NULL khi không có. PS5 để ảnh và param.json của game PS5 trong /user/appmeta, còn param.sfo của game PS4
 * nằm trong /system_data/priv/appmeta (đo trên firmware 10.20: /user/appmeta của game PS4 chỉ có ảnh). Ô mở trang web của các công cụ homebrew chỉ có
 * /user/app/<mã>/sce_sys. */
static char *read_meta(const char *title, int ps4, int *size) {
    static const char *const places[] = { "/user/appmeta/%s/%s", "/system_data/priv/appmeta/%s/%s", "/user/app/%s/sce_sys/%s" };
    char path[160];
    char *buf = malloc(META_MAX);
    *size = -1;
    for (size_t i = 0; buf && i < sizeof places / sizeof places[0]; i++) {
        snprintf(path, sizeof path, places[i], title, ps4 ? "param.sfo" : "param.json");
        *size = read_small_file(path, buf, META_MAX);
        if (*size > 0) return buf;
    }
    free(buf);
    return NULL;
}

/* Tên theo ngôn ngữ mặc định: param.json xếp các ngôn ngữ theo chữ cái nên tên đầu tiên thường là tiếng Ả Rập. */
int json_title_name(const char *json, char *out, size_t cap) {
    char lang[16], quoted[24];
    const char *from = json;
    if (json_find_string(json, "defaultLanguage", lang, sizeof lang)) {
        snprintf(quoted, sizeof quoted, "\"%s\"", lang);
        for (const char *p = json; (p = strstr(p, quoted)) != NULL; p++) {
            const char *q = p + strlen(quoted);
            while (*q == ' ' || *q == '\t' || *q == '\r' || *q == '\n') q++;
            if (*q == ':') {
                from = p + strlen(quoted);
                break;
            }
        }
    }
    return json_find_string(from, "titleName", out, cap) || json_find_string(json, "titleName", out, cap);
}

void title_display_name(const char *title, char *out, size_t cap) {
    int n = 0, ps4 = strncmp(title, "CUSA", 4) == 0;
    out[0] = 0;
    char *buf = read_meta(title, ps4, &n);
    if (!buf && (buf = read_meta(title, !ps4, &n)) != NULL) ps4 = !ps4;
    if (!buf) return;
    if (ps4) {
        save_sfo_text((const uint8_t *)buf, (size_t)n, "TITLE", out, cap);
    } else {
        json_title_name(buf, out, cap);
    }
    free(buf);
}

int title_version(const char *title, char *out, size_t cap) {
    int n = 0;
    out[0] = 0;
    char *buf = read_meta(title, 0, &n);
    if (buf) json_find_string(buf, "contentVersion", out, cap);
    else if ((buf = read_meta(title, 1, &n)) != NULL) save_sfo_text((const uint8_t *)buf, (size_t)n, "APP_VER", out, cap);
    free(buf);
    return out[0] != 0;
}

/* Ô chỉ mở một trang web (Payload Manager, trang của chính helper…): không phải game. */
int title_opens_web_page(const char *title) {
    char uri[256] = "";
    int n = 0;
    char *buf = read_meta(title, 0, &n);
    if (buf) json_find_string(buf, "deeplinkUri", uri, sizeof uri);
    free(buf);
    return strncmp(uri, "http", 4) == 0;
}

/* Game hay ứng dụng khác. Homebrew và ô mở trang web mang mã tự đặt (BREW…, LAPY…). Ứng dụng xem phim, nghe nhạc thì mang mã PPSA / CUSA như game: PS5 ghi loại ở
 * applicationCategoryType (game là 0, ứng dụng từ 65536), PS4 ở CATEGORY (gd là game, gdO là game PS2, các chữ khác sau gd là ứng dụng). */
static int is_game(const char *title) {
    static const char key[] = "\"applicationCategoryType\"";
    int n = 0, game = 1;
    if (strncmp(title, "PPSA", 4) != 0 && strncmp(title, "CUSA", 4) != 0) return 0;
    char *buf = read_meta(title, 0, &n);
    if (buf) {
        const char *at = strstr(buf, key);
        if (at && (at = strchr(at, ':')) != NULL) {
            long kind = strtol(at + 1, NULL, 10);
            game = kind < 0x10000 || kind > 0xFFFFFF;
        }
    } else if ((buf = read_meta(title, 1, &n)) != NULL) {
        char kind[8] = "";
        save_sfo_text((const uint8_t *)buf, (size_t)n, "CATEGORY", kind, sizeof kind);
        game = strncmp(kind, "gd", 2) != 0 || !kind[2] || strcmp(kind, "gdO") == 0;
    }
    free(buf);
    return game;
}

/* Gói PS5 đã cài là gói giả (FPKG) hay bản gốc của Sony: byte 5 của phần đầu, 0 là gói ký để thử (đo bởi ps5upload). Gói PS4 không ghi điều này: chuỗi rỗng. */
const char *package_made(const char *path) {
    uint8_t head[8];
    int fd = open(path, O_RDONLY);
    int ok = fd >= 0 && read(fd, head, sizeof head) == (ssize_t)sizeof head && memcmp(head, "\x7f" "FIH", 4) == 0;
    if (fd >= 0) close(fd);
    return !ok ? "" : head[5] == 0 ? "fake" : "retail";
}

int title_in_database(const char *title) {
#ifdef PSVH_HOST
    if (getenv("PSVH_DB_UNREADABLE") || getenv("PSVH_DB_LOCKED")) return -1;
#endif
    sqlite3 *db = NULL;
    sqlite3_stmt *st = NULL;
    int found = -1;
    if (sqlite3_open_v2("/system_data/priv/mms/app.db", &db, SQLITE_OPEN_READONLY, NULL) == SQLITE_OK) {
        sqlite3_busy_timeout(db, 2000);
        if (sqlite3_prepare_v2(db, "SELECT 1 FROM tbl_contentinfo WHERE titleId = ?1 LIMIT 1", -1, &st, NULL) == SQLITE_OK) {
            sqlite3_bind_text(st, 1, title, -1, SQLITE_STATIC);
            int rc = sqlite3_step(st);
            found = rc == SQLITE_ROW ? 1 : rc == SQLITE_DONE ? 0 : -1;
        }
        sqlite3_finalize(st);
    }
    sqlite3_close(db);
    return found;
}

/* bgft.db, đo trên firmware 10.20: status 1007 đang tải, 1009 đủ dữ liệu và đang đóng lại, 1026 / 1036 xong. installed_time khác 0 đúng lúc máy đóng lượt cài,
 * khoảng một giây sau khi tệp gói đã nằm đủ trên ổ. */
int install_record(const char *title, const char *label, install_record_t *out) {
    sqlite3 *db = NULL;
    sqlite3_stmt *st = NULL;
    int found = 0;
    memset(out, 0, sizeof *out);
    if (sqlite3_open_v2("/system_data/priv/mms/bgft.db", &db, SQLITE_OPEN_READONLY, NULL) == SQLITE_OK) {
        sqlite3_busy_timeout(db, 1000);
        if (sqlite3_prepare_v2(db, "SELECT task_id, installed_time, transferred_total, length_total, error_code FROM tbl_downloads "
                                   "WHERE title_id = ?1 AND (?2 = '' OR substr(content_id, 21) = ?2) ORDER BY item_id DESC LIMIT 1", -1, &st, NULL) == SQLITE_OK) {
            sqlite3_bind_text(st, 1, title, -1, SQLITE_STATIC);
            sqlite3_bind_text(st, 2, label, -1, SQLITE_STATIC);
            if (sqlite3_step(st) == SQLITE_ROW) {
                const char *error = (const char *)sqlite3_column_text(st, 4);
                long long all = sqlite3_column_int64(st, 3);
                out->task = sqlite3_column_int64(st, 0);
                out->closed = sqlite3_column_int64(st, 1) != 0;
                out->loaded = all > 0 && sqlite3_column_int64(st, 2) >= all;
                out->error = error ? (uint32_t)strtoul(error, NULL, 0) : 0;
                found = 1;
            }
        }
        sqlite3_finalize(st);
    }
    sqlite3_close(db);
    return found;
}

/* Lượt cài mà gói sắp giao cho game này phải nhường: mọi lượt chưa đóng của chính game đó, và lượt của game khác mà máy đang nhập vào. 0 khi không có. Chỉ xem
 * vài lượt mới nhất; lượt đã báo lỗi thì thôi. Với bản update, transferred_total nhỏ hơn length_total trong suốt lúc nhập, nên phải xem cả status. */
long long install_open(const char *title) {
    sqlite3 *db = NULL;
    sqlite3_stmt *st = NULL;
    long long task = 0;
    if (sqlite3_open_v2("/system_data/priv/mms/bgft.db", &db, SQLITE_OPEN_READONLY, NULL) == SQLITE_OK) {
        sqlite3_busy_timeout(db, 1000);
        if (sqlite3_prepare_v2(db, "SELECT task_id FROM (SELECT * FROM tbl_downloads ORDER BY item_id DESC LIMIT 6) WHERE installed_time = 0 AND error_code = '0x00000000' "
                                   "AND (title_id = ?1 OR status = 1009 OR (length_total > 0 AND transferred_total >= length_total)) LIMIT 1", -1, &st, NULL) == SQLITE_OK) {
            sqlite3_bind_text(st, 1, title, -1, SQLITE_STATIC);
            if (sqlite3_step(st) == SQLITE_ROW) task = sqlite3_column_int64(st, 0);
        }
        sqlite3_finalize(st);
    }
    sqlite3_close(db);
    return task;
}

/* ── TITLES: mọi game máy đang có, và mỗi game đến từ đâu ───────────────── */

#define TITLES_MAX 2048

static void add_title(char (*ids)[10], int *n, const char *id) {
    if (!valid_title_id(id) || strncmp(id, "NPXS", 4) == 0 || *n >= TITLES_MAX) return;
    for (int i = 0; i < *n; i++)
        if (strcmp(ids[i], id) == 0) return;
    snprintf(ids[(*n)++], 10, "%s", id);
}

/* 1 khi đọc được danh sách của máy. */
static int titles_in_database(char (*ids)[10], int *n) {
    sqlite3 *db = NULL;
    sqlite3_stmt *st = NULL;
    int rc = -1;
    if (sqlite3_open_v2("/system_data/priv/mms/app.db", &db, SQLITE_OPEN_READONLY, NULL) == SQLITE_OK) {
        sqlite3_busy_timeout(db, 2000);
        if (sqlite3_prepare_v2(db, "SELECT DISTINCT titleId FROM tbl_contentinfo ORDER BY titleId", -1, &st, NULL) == SQLITE_OK)
            while ((rc = sqlite3_step(st)) == SQLITE_ROW) {
                const char *id = (const char *)sqlite3_column_text(st, 0);
                if (id) add_title(ids, n, id);
            }
        sqlite3_finalize(st);
    }
    sqlite3_close(db);
    return rc == SQLITE_DONE;
}

static long long file_size(const char *path) {
    struct stat st;
    return stat(path, &st) == 0 ? (long long)st.st_size : 0;
}

static const char *const roots[] = { "", "/mnt/ext0", "/mnt/ext1" };

/* Mọi mã game và ứng dụng của máy (cấp phát, người gọi giải phóng), NULL khi hết bộ nhớ. */
char (*titles_all(int *count))[10] {
    char (*ids)[10] = calloc(TITLES_MAX, sizeof *ids);
    int n = 0;
    *count = 0;
    if (!ids) return NULL;
    if (!titles_in_database(ids, &n)) {
        /* Danh sách của máy đang bị khoá hoặc đổi cấu trúc: còn các thư mục game. */
        for (size_t i = 0; i < sizeof roots / sizeof roots[0]; i++) {
            char path[64];
            snprintf(path, sizeof path, "%s/user/app", roots[i]);
            DIR *d = opendir(path);
            struct dirent *e;
            while (d && (e = readdir(d)) != NULL) add_title(ids, &n, e->d_name);
            if (d) closedir(d);
        }
    }
    *count = n;
    return ids;
}

int cmd_titles(reply_t *r) {
    int n = 0;
    char (*ids)[10] = titles_all(&n);
    if (!ids) return reply_fail(r, "memory", "out of memory");
    reply_raw(r, "OK");
    for (int i = 0; i < n; i++) {
        char path[GAME_PATH_MAX], patch[64], text[256];
        const char *origin = "package", *made = "";
        long long size = 0;
        if (game_package(ids[i], path, sizeof path)) {
            size = file_size(path);
            made = package_made(path);
            for (size_t k = 0; k < sizeof roots / sizeof roots[0]; k++) {
                snprintf(patch, sizeof patch, "%s/user/patch/%s/patch.pkg", roots[k], ids[i]);
                size += file_size(patch);
            }
        } else {
            int from = games_source(ids[i], path, sizeof path);
            origin = from == GAME_FROM_FOLDER ? "folder" : from == GAME_FROM_IMAGE ? "image" : from == GAME_FROM_TOOL ? "tool" : title_opens_web_page(ids[i]) ? "web" : "none";
        }
        reply_raw(r, "\nTITLE");
        reply_str(r, "id", ids[i]);
        title_display_name(ids[i], text, sizeof text);
        reply_str(r, "name", text);
        if (title_version(ids[i], text, sizeof text)) reply_str(r, "version", text);
        reply_str(r, "origin", origin);
        if (made[0]) reply_str(r, "made", made);
        reply_int(r, "game", is_game(ids[i]));
        reply_str(r, "path", path);
        reply_int(r, "size", size);
    }
    free(ids);
    return 0;
}
