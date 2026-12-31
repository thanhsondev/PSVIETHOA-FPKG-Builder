/* Tệp cheat trên máy: tìm trong các thư mục mà mọi người đã có, đọc bốn định dạng JSON, SHN, MC4 và XML, so phiên bản.
 *
 * Bộ đọc chuyển từ ps5upload (payload/src/cheats.c), bản ấy từ elf-arsenal; khoá MC4 là hằng số công khai của định dạng, lấy từ OnionHEN qua ps5upload.
 * GPL-3.0-or-later. Nội dung tệp là dữ liệu của người lạ: mọi độ dài đều được kiểm tra, tệp có chỗ ghi sai thì cheat đó bị đánh dấu hỏng chứ không áp dụng một phần.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "cheats.h"
#include "../third_party/ps5upload-cheats/include/appinfo_version.h"
#include "../third_party/ps5upload-cheats/include/atomic_file.h"
#include "../third_party/ps5upload-cheats/include/cheats_json.h"
#include "../third_party/ps5upload-cheats/include/cheats_xml_attr.h"
#include "../third_party/ps5upload-cheats/include/xml_encoding.h"
#include "../third_party/tiny-aes-c/aes.h"

#include <ctype.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/stat.h>
#include <unistd.h>

#include "sqlite3.h"

#define MAX_CHEATS 512    /* cheat trong một tệp */
#define MAX_PLACES 32768  /* vị trí trong một tệp */
#define MAX_FILES  20000

/* ── Tên tệp ────────────────────────────────────────────────────────────── */

static const char *const FORMATS[] = { "", "json", "shn", "mc4", "xml" };

const char *cheat_format_name(int format) { return format >= CHEAT_JSON && format <= CHEAT_XML ? FORMATS[format] : ""; }

int cheat_name_format(const char *file) {
    const char *dot = strrchr(file, '.');
    for (int i = CHEAT_JSON; dot && i <= CHEAT_XML; i++)
        if (strcasecmp(dot + 1, FORMATS[i]) == 0) return i;
    return 0;
}

int cheat_name_title(const char *file, char title[16]) {
    size_t n = 0;
    for (; n < 9 && file[n]; n++) title[n] = (char)toupper((unsigned char)file[n]);
    title[n] = 0;
    if (valid_title_id(title) && (file[9] == '_' || file[9] == '.')) return 1;
    title[0] = 0;
    return 0;
}

/* "PPSA01628_1.026.000_2.json" → "1.026.000": đoạn ngay sau mã game, chỉ gồm số và ít nhất một dấu chấm. */
void cheat_name_version(const char *file, char *out, size_t cap) {
    const char *v = strlen(file) > 10 && file[9] == '_' ? file + 10 : "";
    size_t n = strspn(v, "0123456789.");
    while (n > 0 && v[n - 1] == '.') n--;
    out[0] = 0;
    if (n == 0 || n >= cap || !memchr(v, '.', n) || (v[n] != '_' && v[n] != '.')) return;
    memcpy(out, v, n);
    out[n] = 0;
}

/* ── Chữ ────────────────────────────────────────────────────────────────── */

/* UTF-8 hợp lệ ở s: số byte, 0 khi không. */
static int utf8_len(const unsigned char *s) {
    int n = s[0] < 0x80 ? 1 : s[0] >= 0xC2 && s[0] < 0xE0 ? 2 : (s[0] & 0xF0) == 0xE0 ? 3 : s[0] >= 0xF0 && s[0] < 0xF5 ? 4 : 0;
    for (int i = 1; i < n; i++)
        if ((s[i] & 0xC0) != 0x80) return 0;
    return n;
}

/* Làm sạch chữ để hiện: thực thể XML thành ký tự, byte Latin-1 (tệp cũ) thành UTF-8, ký tự điều khiển thành dấu cách, bỏ khoảng trắng hai đầu. */
void cheat_tidy(char *text, size_t cap) {
    static const struct { const char *name; char c; } named[] = { { "lt;", '<' }, { "gt;", '>' }, { "quot;", '"' }, { "apos;", '\'' }, { "amp;", '&' } };
    char *copy = strdup(text);
    if (!copy) return;
    size_t o = 0;
    const char *s = copy;
    while (isspace((unsigned char)*s)) s++;
    while (*s && o + 5 < cap) {
        unsigned long code = 0;
        if (*s == '&') {
            const char *end = NULL;
            for (size_t i = 0; i < sizeof named / sizeof named[0] && !end; i++)
                if (strncmp(s + 1, named[i].name, strlen(named[i].name)) == 0) {
                    code = (unsigned char)named[i].c;
                    end = s + 1 + strlen(named[i].name);
                }
            if (!end && s[1] == '#' && isxdigit((unsigned char)s[s[2] == 'x' ? 3 : 2])) {
                char *stop;
                code = s[2] == 'x' ? strtoul(s + 3, &stop, 16) : strtoul(s + 2, &stop, 10);
                if (*stop == ';' && code > 0 && code < 0x110000 && (code < 0xD800 || code > 0xDFFF)) end = stop + 1;
            }
            if (end) {
                s = end;
                o = code < 0x20 ? (text[o] = ' ', o + 1) : cj_put_cp(text, o, cap, code);
                continue;
            }
        }
        int n = utf8_len((const unsigned char *)s);
        if (n == 0 && (unsigned char)*s >= 0xC2 && strlen(s) < 4) {
            /* Chữ bị cắt giữa một ký tự ở cuối bộ đệm: bỏ phần dở, đừng hiểu nhầm là Latin-1. */
            size_t tail = strlen(s), more = 0;
            while (more + 1 < tail && ((unsigned char)s[more + 1] & 0xC0) == 0x80) more++;
            if (more + 1 == tail && (more > 0 || o + 8 > cap)) break;
        }
        if (n == 0) {
            o = cj_put_cp(text, o, cap, (unsigned char)*s++);
        } else if (n == 1 && (unsigned char)*s < 0x20) {
            text[o++] = ' ';
            s++;
        } else {
            memcpy(text + o, s, (size_t)n);
            o += (size_t)n;
            s += n;
        }
    }
    while (o > 0 && text[o - 1] == ' ') o--;
    text[o] = 0;
    free(copy);
}

/* Phiên bản chỉ gồm số và dấu chấm; thứ khác thì coi như không ghi. */
static void plain_version(char *v) {
    size_t n = strlen(v);
    while (n > 0 && isspace((unsigned char)v[n - 1])) v[--n] = 0;
    if (strspn(v, "0123456789.") != n || !strpbrk(v, "0123456789")) v[0] = 0;
}

/* ── Dựng cheat ─────────────────────────────────────────────────────────── */

void cheat_unload(cheat_file_t *f) {
    for (int i = 0; i < f->n; i++) free(f->cheats[i].places);
    free(f->cheats);
    free(f->data);
    memset(f, 0, sizeof *f);
}

static cheat_t *add_cheat(cheat_file_t *f) {
    if (f->n >= MAX_CHEATS) return NULL;
    if (f->n == f->cap) {
        int cap = f->cap ? f->cap * 2 : 16;
        cheat_t *grown = realloc(f->cheats, (size_t)cap * sizeof *grown);
        if (!grown) return NULL;
        f->cheats = grown;
        f->cap = cap;
    }
    cheat_t *c = &f->cheats[f->n++];
    memset(c, 0, sizeof *c);
    return c;
}

static void spoil(cheat_t *c, const char *kind, int place) {
    if (!c->bad[0]) snprintf(c->bad, sizeof c->bad, "%s|%d", kind, place);
}

/* Thêm một vị trí; on / off là chữ hex dài bao nhiêu cũng được. */
static void add_place(cheat_file_t *f, cheat_t *c, const char *offset, const char *on, const char *off, int section, int absolute) {
    int nth = c->n + 1;
    uint64_t at = 0;
    if (f->places >= MAX_PLACES) {
        spoil(c, "many", f->places);
        return;
    }
    if (cheat_parse_offset(offset, &at) != 0) {
        spoil(c, "offset", nth);
        return;
    }
    size_t room = strlen(on) / 2 + strlen(off) / 2 + 4;
    if (f->used + room > f->room) {
        size_t cap = (f->used + room) * 2;
        uint8_t *grown = realloc(f->data, cap);
        if (!grown) {
            spoil(c, "memory", nth);
            return;
        }
        f->data = grown;
        f->room = cap;
    }
    int len = cheat_parse_hex(on, f->data + f->used, (int)(strlen(on) / 2 + 1));
    int back = len > 0 ? cheat_parse_hex(off, f->data + f->used + len, (int)(strlen(off) / 2 + 1)) : -1;
    if (len <= 0 || back <= 0) {
        spoil(c, "bytes", nth);
        return;
    }
    if (len != back) {
        spoil(c, "length", nth);
        return;
    }
    if (c->n == c->cap) {
        int cap = c->cap ? c->cap * 2 : 8;
        place_t *grown = realloc(c->places, (size_t)cap * sizeof *grown);
        if (!grown) {
            spoil(c, "memory", nth);
            return;
        }
        c->places = grown;
        c->cap = cap;
    }
    place_t *p = &c->places[c->n++];
    p->offset = at;
    p->section = section;
    p->absolute = absolute;
    p->len = len;
    p->at = f->used;
    f->places++;
    f->used += (size_t)len * 2;
}

/* ── JSON ───────────────────────────────────────────────────────────────── */

/* Dấu '}' đóng đối tượng mở ở p, không tính ngoặc nằm trong chuỗi. */
static const char *object_end(const char *p) {
    int depth = 0, quoted = 0;
    for (; *p; p++) {
        if (quoted) {
            if (*p == '\\' && p[1]) p++;
            else if (*p == '"') quoted = 0;
        } else if (*p == '"') quoted = 1;
        else if (*p == '{') depth++;
        else if (*p == '}' && --depth == 0) return p;
    }
    return NULL;
}

static int json_int(const char *json, const char *key) {
    size_t n = strlen(key);
    for (const char *p = json; (p = strstr(p, key)) != NULL; p += n) {
        const char *q = p + n;
        if (p == json || p[-1] != '"' || *q != '"') continue;
        for (q++; *q == ' ' || *q == '\t' || *q == ':' || *q == '"'; q++) {}
        return atoi(q);
    }
    return 0;
}

/* Phần tử kế tiếp của mảng: bản sao riêng của "{...}", NULL khi hết mảng. *p dời qua phần tử. */
static char *next_object(const char **p) {
    const char *from = *p, *end;
    while (*from && *from != '{' && *from != ']') from++;
    if (*from != '{' || (end = object_end(from)) == NULL) return NULL;
    size_t n = (size_t)(end + 1 - from);
    char *copy = malloc(n + 1);
    if (!copy) return NULL;
    memcpy(copy, from, n);
    copy[n] = 0;
    *p = end + 1;
    return copy;
}

static const char *array_of(const char *json, const char *key) {
    const char *p = strstr(json, key);
    p = p ? strchr(p, '[') : NULL;
    return p ? p + 1 : NULL;
}

static void parse_json_place(cheat_file_t *f, cheat_t *c, const char *json) {
    size_t n = strlen(json) + 1;
    char offset[40], *on = malloc(n), *off = malloc(n);
    if (on && off) {
        cj_str(json, "offset", offset, sizeof offset);
        cj_str(json, "on", on, n);
        cj_str(json, "off", off, n);
        add_place(f, c, offset, on, off, cj_loc_module(json, json_int(json, "section")), cj_bool_before(json, NULL, "absolute") == 1);
    } else {
        spoil(c, "memory", c->n + 1);
    }
    free(on);
    free(off);
}

static int parse_json(const char *json, cheat_file_t *f) {
    char id[32], *one;
    cj_top_str(json, "id", id, sizeof id);
    if (valid_title_id(id)) snprintf(f->title, sizeof f->title, "%s", id);
    cj_top_str(json, "name", f->game, sizeof f->game);
    cj_top_str(json, "version", f->version, sizeof f->version);
    /* Có khoá này mà không ghi rõ false thì coi là khoá phiên bản. */
    f->lock = cj_top_value(json, "_version_lock") != NULL && cj_top_bool(json, "_version_lock") != 0;
    const char *credits = array_of(json, "\"credits\"");
    while (credits && (*credits == ' ' || *credits == '\t' || *credits == '\r' || *credits == '\n')) credits++;
    if (credits && *credits == '"') cj_decode(credits + 1, f->author, sizeof f->author);
    const char *mods = array_of(json, "\"mods\"");
    if (!mods) return -1;
    while ((one = next_object(&mods)) != NULL) {
        cheat_t *c = add_cheat(f);
        char type[16];
        if (!c) {
            free(one);
            break;
        }
        cj_str(one, "name", c->name, sizeof c->name);
        cj_str(one, "hint", c->hint, sizeof c->hint);
        cj_str(one, "type", type, sizeof type);
        cj_str(one, "module_name", c->module, sizeof c->module);
        if (cj_module_is_exe(c->module)) c->module[0] = 0;
        c->button = strcmp(type, "button") == 0;
        c->silent = cj_bool_before(one, NULL, "_silent") == 1;
        const char *memory = array_of(one, "\"memory\"");
        char *place;
        while (memory && (place = next_object(&memory)) != NULL) {
            parse_json_place(f, c, place);
            free(place);
        }
        free(one);
    }
    return 0;
}

/* ── SHN và MC4 (cùng một XML) ──────────────────────────────────────────── */

/* Riêng thẻ mở [from, to), cắt ở cap: thuộc tính không bao giờ lấy nhầm của thẻ sau. */
static void open_tag(const char *from, const char *to, char *out, size_t cap) {
    size_t n = to > from ? (size_t)(to - from) : 0;
    if (n >= cap) n = cap - 1;
    memcpy(out, from, n);
    out[n] = 0;
}

static const char *find_tag(const char *from, const char *name, const char **end) {
    size_t n = strlen(name);
    for (const char *p = from; (p = strstr(p, name)) != NULL; p += n) {
        char next = p[n];
        const char *close = strchr(p, '>');
        if (!close) return NULL;
        /* "<Cheat" không được nhận "<Cheatline". */
        if (next != ' ' && next != '\t' && next != '\r' && next != '\n' && next != '/' && next != '>') continue;
        *end = close + 1;
        return p;
    }
    return NULL;
}

/* Giá trị của một dòng: thuộc tính trước, thẻ con sau. Chuỗi cấp phát, "" khi không có, NULL khi hết bộ nhớ. */
static char *line_value(const char *line, const char *name) {
    size_t cap = strlen(line) + 1;
    char *out = malloc(cap);
    if (out && (cheats_xml_attr(line, name, out, cap) != 0 || !out[0])) cheats_xml_text(line, name, out, cap);
    return out;
}

static void parse_shn_line(cheat_file_t *f, cheat_t *c, const char *from, const char *to) {
    size_t n = (size_t)(to - from);
    char *line = malloc(n + 1);
    if (!line) {
        spoil(c, "memory", c->n + 1);
        return;
    }
    memcpy(line, from, n);
    line[n] = 0;
    char *offset = line_value(line, "Offset"), *on = line_value(line, "ValueOn"), *off = line_value(line, "ValueOff");
    char *absolute = line_value(line, "Absolute"), *section = line_value(line, "Section");
    if (!offset || !on || !off || !absolute || !section) spoil(c, "memory", c->n + 1);
    else if (offset[0]) add_place(f, c, offset, on, off, atoi(section), absolute[0] == 't' || absolute[0] == 'T' || absolute[0] == '1');
    free(offset);
    free(on);
    free(off);
    free(absolute);
    free(section);
    free(line);
}

static int parse_shn(const char *xml, cheat_file_t *f) {
    char tag[2048];
    const char *end, *p = find_tag(xml, "<Trainer", &end);
    if (p) {
        char id[32];
        open_tag(p, end, tag, sizeof tag);
        if (cheats_xml_attr(tag, "Game", f->game, sizeof f->game) != 0) cheats_xml_attr(tag, "GameName", f->game, sizeof f->game);
        cheats_xml_attr(tag, "Version", f->version, sizeof f->version);
        cheats_xml_attr(tag, "Moder", f->author, sizeof f->author);
        if (cheats_xml_attr(tag, "Cusa", id, sizeof id) == 0 && valid_title_id(id)) snprintf(f->title, sizeof f->title, "%s", id);
    }
    int any = p != NULL;
    for (p = xml; (p = find_tag(p, "<Cheat", &end)) != NULL;) {
        const char *body_end, *after = cheats_xml_element_end(p, end, "</Cheat>", &body_end);
        cheat_t *c = after ? add_cheat(f) : NULL;
        if (!c) break;
        any = 1;
        open_tag(p, end, tag, sizeof tag);
        if (cheats_xml_attr(tag, "Text", c->name, sizeof c->name) != 0 || !c->name[0]) cheats_xml_attr(tag, "CheatName", c->name, sizeof c->name);
        if (!c->name[0]) cheats_xml_attr(tag, "Name", c->name, sizeof c->name);
        cheats_xml_attr(tag, "Description", c->hint, sizeof c->hint);
        const char *line_end;
        for (const char *line = end; (line = find_tag(line, "<Cheatline", &line_end)) != NULL && line < body_end;) {
            const char *inner, *next = cheats_xml_element_end(line, line_end, "</Cheatline>", &inner);
            if (!next || next > body_end) next = line_end;
            parse_shn_line(f, c, line, next);
            line = next;
        }
        p = after;
        if (!c->name[0] && !c->n) f->n--; /* thẻ rỗng: không phải cheat */
    }
    return any ? 0 : -1;
}

/* Tệp MC4 là base64 của AES-256-CBC. Khoá và IV là hằng số của định dạng, không phải bí mật của máy nào. */
static const uint8_t MC4_KEY[] = "304c6528f659c766110239a51cl5dd9c";
static const uint8_t MC4_IV[] = "u@}kzW2u[u(8DWar";

static int base64_value(char c) {
    if (c >= 'A' && c <= 'Z') return c - 'A';
    if (c >= 'a' && c <= 'z') return c - 'a' + 26;
    if (c >= '0' && c <= '9') return c - '0' + 52;
    return c == '+' ? 62 : c == '/' ? 63 : -1;
}

static int parse_mc4(const char *text, size_t n, cheat_file_t *f) {
    uint8_t *raw = malloc(n / 4 * 3 + 20);
    size_t len = 0;
    unsigned bits = 0, held = 0;
    if (!raw) return -1;
    for (size_t i = 0; i < n && text[i] != '='; i++) {
        int v = base64_value(text[i]);
        if (isspace((unsigned char)text[i])) continue;
        if (v < 0) {
            free(raw);
            return -1;
        }
        bits = bits << 6 | (unsigned)v;
        held += 6;
        if (held >= 8) {
            held -= 8;
            raw[len++] = (uint8_t)(bits >> held);
        }
    }
    if (len == 0 || len % AES_BLOCKLEN != 0) {
        free(raw);
        return -1;
    }
    struct AES_ctx aes;
    AES_init_ctx_iv(&aes, MC4_KEY, MC4_IV);
    AES_CBC_decrypt_buffer(&aes, raw, len);
    raw[len] = 0;
    size_t wide = 0;
    char *xml = xml_to_utf8((char *)raw, len, &wide), *use = xml ? xml : (char *)raw;
    /* Bản rõ thật là XML đã thoát ký tự ("&lt;Trainer Game=\&quot;…"). */
    xml_unescape_entities(use, xml ? wide : len);
    int rc = parse_shn(use, f);
    free(xml);
    free(raw);
    return rc;
}

/* ── XML (PS-Game-Patch) ────────────────────────────────────────────────── */

static int parse_xml(char *xml, cheat_file_t *f) {
    gp_strip_comments(xml);
    int n = gp_count(xml);
    gp_meta_t *m = malloc(sizeof *m);
    if (!m || n <= 0) {
        free(m);
        return -1;
    }
    const char *end, *id = find_tag(xml, "<ID", &end);
    char title[32] = "";
    if (id && cheats_xml_text(id, "ID", title, sizeof title) == 0 && valid_title_id(title)) snprintf(f->title, sizeof f->title, "%s", title);
    for (int i = 0; i < n; i++) {
        if (gp_meta(xml, i, m) != 0) continue;
        cheat_t *c = add_cheat(f);
        if (!c) break;
        if (!f->game[0]) snprintf(f->game, sizeof f->game, "%s", m->title);
        snprintf(c->name, sizeof c->name, "%s", m->name[0] ? m->name : "Patch");
        snprintf(c->hint, sizeof c->hint, "%s", m->note);
        snprintf(c->author, sizeof c->author, "%.63s", m->author);
        /* Bản vá XML không ghi byte gốc nên phiên bản là thứ duy nhất bảo vệ game: không ghi rõ thì không dùng. */
        c->any_version = gp_version_ok(m->app_ver, "", "");
        if (!c->any_version) snprintf(c->version, sizeof c->version, "%s", m->app_ver);
        plain_version(c->version);
        if (!c->any_version && !c->version[0]) spoil(c, "version", 0);
        c->xml = 1;
        c->entry = i;
    }
    free(m);
    return 0;
}

/* ── Đọc tệp ────────────────────────────────────────────────────────────── */

static void finish(cheat_file_t *f) {
    const char *file = strrchr(f->path, '/');
    file = file ? file + 1 : f->path;
    cheat_tidy(f->game, sizeof f->game);
    cheat_tidy(f->author, sizeof f->author);
    plain_version(f->version);
    for (int i = 0; i < f->n; i++) {
        cheat_t *c = &f->cheats[i];
        cheat_tidy(c->name, sizeof c->name);
        cheat_tidy(c->hint, sizeof c->hint);
        cheat_tidy(c->author, sizeof c->author);
        if (!c->xml && !c->n) spoil(c, "empty", 0);
        int same = 0;
        for (int k = 0; k < i; k++) same += strcmp(f->cheats[k].name, c->name) == 0;
        uint64_t h = 1469598103934665603ull;
        for (const char *p = file; *p; p++) h = (h ^ (uint8_t)tolower((unsigned char)*p)) * 1099511628211ull;
        h = (h ^ '\n') * 1099511628211ull;
        for (const char *p = c->name; *p; p++) h = (h ^ (uint8_t)*p) * 1099511628211ull;
        h = (h ^ (uint64_t)same ^ 0x100) * 1099511628211ull;
        c->key = h ? h : 1;
    }
}

/* Cả tệp, có NUL ở cuối; NULL khi không đọc được, trống hoặc quá lớn. */
static char *read_whole(const char *path, size_t *size) {
    struct stat st;
    int fd = open(path, O_RDONLY | O_NONBLOCK);
    if (fd < 0) return NULL;
    char *buf = fstat(fd, &st) == 0 && S_ISREG(st.st_mode) && st.st_size > 0 && st.st_size <= CHEAT_FILE_MAX ? malloc((size_t)st.st_size + 1) : NULL;
    size_t got = 0;
    for (ssize_t n; buf && got < (size_t)st.st_size && (n = read(fd, buf + got, (size_t)st.st_size - got)) > 0;) got += (size_t)n;
    close(fd);
    if (!buf || got == 0) {
        free(buf);
        return NULL;
    }
    buf[got] = 0;
    *size = got;
    return buf;
}

char *cheat_xml_text(const char *path) {
    size_t n = 0, wide = 0;
    char *buf = read_whole(path, &n), *text = buf ? xml_to_utf8(buf, n, &wide) : NULL;
    if (text) {
        free(buf);
        buf = text;
    }
    if (buf) gp_strip_comments(buf);
    return buf;
}

int cheat_load(const char *path, int format, cheat_file_t *f) {
    size_t got = 0;
    memset(f, 0, sizeof *f);
    char *buf = read_whole(path, &got);
    if (!buf) return -1;
    const char *file = strrchr(path, '/');
    snprintf(f->path, sizeof f->path, "%s", path);
    f->format = format ? format : cheat_name_format(path);
    f->ours = strncmp(path, CHEATS_DIR "/", sizeof CHEATS_DIR) == 0;
    cheat_name_version(file ? file + 1 : path, f->name_version, sizeof f->name_version);
    int rc;
    if (f->format == CHEAT_MC4) {
        rc = parse_mc4(buf, got, f);
    } else {
        /* Công cụ trên Windows hay lưu XML dạng UTF-16. */
        size_t wide = 0;
        char *text = xml_to_utf8(buf, got, &wide), *use = text ? text : buf;
        rc = f->format == CHEAT_JSON ? parse_json(use, f) : f->format == CHEAT_SHN ? parse_shn(use, f) : f->format == CHEAT_XML ? parse_xml(use, f) : -1;
        free(text);
    }
    free(buf);
    if (rc != 0) {
        cheat_unload(f);
        return -1;
    }
    finish(f);
    return 0;
}

/* ── Các thư mục ────────────────────────────────────────────────────────── */

/* Thư mục của ta đứng đầu: tệp cùng tên ở nhiều nơi chỉ hiện một lần, bản của ta được dùng. Các thư mục khác thuộc công cụ khác nên chỉ đọc. */
static const char *const ROOTS[] = { CHEATS_DIR, "/data/etaHEN/cheats", "/data/GoldHEN/cheats", "/data/ps5upload/cheats" };
static const char *const PATCHES[] = { "/data/GoldHEN/patches/xml", "/data/cheatrunner/patches/xml_prospero", "/data/cheatrunner/patches/xml", "/data/elf-arsenal/patches/xml" };

typedef struct {
    cheat_path_t *v;
    int           n, cap, cut;
} paths_t;

/* only: chỉ nhận định dạng này (0 = mọi định dạng). Bộ sưu tập của GoldHEN để kèm tệp mô tả "….mc4.xml" không có dòng cheat nào trong thư mục mc4. */
static void scan(paths_t *all, const char *dir, const char *title, int only) {
    DIR *d = opendir(dir);
    struct dirent *e;
    while (d && (e = readdir(d)) != NULL) {
        char id[16];
        int format = e->d_name[0] == '.' ? 0 : cheat_name_format(e->d_name);
        if (!format || (only && format != only) || (format == CHEAT_XML && strcasestr(e->d_name, ".mc4.") != NULL) || !cheat_name_title(e->d_name, id) || (title && strcmp(id, title) != 0)) continue;
        if (all->n >= MAX_FILES) {
            all->cut = 1;
            break;
        }
        if (all->n == all->cap) {
            int cap = all->cap ? all->cap * 2 : 64;
            cheat_path_t *grown = realloc(all->v, (size_t)cap * sizeof *grown);
            if (!grown) {
                all->cut = 1;
                break;
            }
            all->v = grown;
            all->cap = cap;
        }
        cheat_path_t *p = &all->v[all->n];
        if (snprintf(p->path, sizeof p->path, "%s/%s", dir, e->d_name) >= (int)sizeof p->path) continue;
        p->format = format;
        p->ours = strncmp(dir, CHEATS_DIR, strlen(CHEATS_DIR)) == 0;
        memcpy(p->title, id, sizeof p->title);
        all->n++;
    }
    if (d) closedir(d);
}

static const char *file_of(const cheat_path_t *p) { return strrchr(p->path, '/') + 1; }

/* Theo game, rồi tên tệp; tên trùng thì giữ thứ tự quét (chỉ số nằm trong format khi sắp). */
static int by_name(const void *a, const void *b) {
    const cheat_path_t *x = a, *y = b;
    int c = strcmp(x->title, y->title);
    if (c == 0) c = strcasecmp(file_of(x), file_of(y));
    return c ? c : (x->format >> 8) - (y->format >> 8);
}

int cheat_paths(const char *title, cheat_path_t **out, int *cut) {
    paths_t all = { NULL, 0, 0, 0 };
    char dir[128];
    for (size_t r = 0; r < sizeof ROOTS / sizeof ROOTS[0]; r++) {
        scan(&all, ROOTS[r], title, 0);
        for (int i = CHEAT_JSON; i <= CHEAT_XML; i++) {
            snprintf(dir, sizeof dir, "%s/%s", ROOTS[r], FORMATS[i]);
            scan(&all, dir, title, i);
        }
    }
    for (size_t r = 0; r < sizeof PATCHES / sizeof PATCHES[0]; r++) scan(&all, PATCHES[r], title, CHEAT_XML);
    for (int i = 0; i < all.n; i++) all.v[i].format |= i << 8;
    if (all.n > 1) qsort(all.v, (size_t)all.n, sizeof *all.v, by_name);
    int n = 0;
    for (int i = 0; i < all.n; i++) {
        if (n > 0 && strcmp(all.v[n - 1].title, all.v[i].title) == 0 && strcasecmp(file_of(&all.v[n - 1]), file_of(&all.v[i])) == 0) continue;
        if (n != i) all.v[n] = all.v[i];
        all.v[n++].format &= 0xff;
    }
    *out = all.v;
    if (cut) *cut = all.cut;
    return n;
}

/* ── Tóm tắt có nhớ đệm ─────────────────────────────────────────────────── */

typedef struct entry {
    struct entry *next;
    uint64_t      key;
    int64_t       mtime, size;
    int           n;           /* -1: tệp hỏng */
    char          version[32];
    char          game[96];
} entry_t;

int cheat_summary(const cheat_path_t *p, char *game, size_t game_cap, char *version, size_t version_cap) {
    static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
    static entry_t *table[4096];
    struct stat st;
    uint64_t key = 1469598103934665603ull;
    game[0] = version[0] = 0;
    if (stat(p->path, &st) != 0) return -1;
    for (const char *s = p->path; *s; s++) key = (key ^ (uint8_t)*s) * 1099511628211ull;
    pthread_mutex_lock(&lock);
    entry_t *e = table[key & 4095];
    while (e && e->key != key) e = e->next;
    if (!e || e->mtime != (int64_t)st.st_mtime || e->size != (int64_t)st.st_size) {
        cheat_file_t f;
        if (!e && (e = calloc(1, sizeof *e)) != NULL) {
            e->key = key;
            e->next = table[key & 4095];
            table[key & 4095] = e;
        }
        if (e) {
            int ok = cheat_load(p->path, p->format, &f) == 0;
            e->mtime = (int64_t)st.st_mtime;
            e->size = (int64_t)st.st_size;
            e->n = ok ? f.n : -1;
            snprintf(e->game, sizeof e->game, "%.95s", ok ? f.game : "");
            snprintf(e->version, sizeof e->version, "%s", ok ? (f.name_version[0] ? f.name_version : f.version) : "");
            /* Cắt tên không được rơi vào giữa một ký tự. */
            cheat_tidy(e->game, sizeof e->game);
            if (ok) cheat_unload(&f);
        }
    }
    int n = e ? e->n : -1;
    if (e) {
        snprintf(game, game_cap, "%s", e->game);
        snprintf(version, version_cap, "%s", e->version);
    }
    pthread_mutex_unlock(&lock);
    return n;
}

/* ── Phiên bản ──────────────────────────────────────────────────────────── */

/* appinfo.db của máy: CONTENT_VERSION (PS5), VERSION và APP_VER (PS4; bản cập nhật nâng VERSION còn APP_VER giữ số của bản gốc). Không có thì đọc appmeta. */
void installed_version(const char *title, char *out, size_t cap) {
    char found[3][32] = { "", "", "" };
    static const char *const keys[3] = { "CONTENT_VERSION", "VERSION", "APP_VER" };
    sqlite3 *db = NULL;
    sqlite3_stmt *st = NULL;
    if (sqlite3_open_v2("/system_data/priv/mms/appinfo.db", &db, SQLITE_OPEN_READONLY, NULL) == SQLITE_OK) {
        sqlite3_busy_timeout(db, 500);
        if (sqlite3_prepare_v2(db, "SELECT key, val FROM tbl_appinfo WHERE titleId = ?1 AND key IN ('CONTENT_VERSION','VERSION','APP_VER')", -1, &st, NULL) == SQLITE_OK) {
            sqlite3_bind_text(st, 1, title, -1, SQLITE_STATIC);
            while (sqlite3_step(st) == SQLITE_ROW) {
                const char *k = (const char *)sqlite3_column_text(st, 0), *v = (const char *)sqlite3_column_text(st, 1);
                for (int i = 0; i < 3 && k && v; i++)
                    if (strcmp(k, keys[i]) == 0) snprintf(found[i], sizeof found[i], "%s", v);
            }
        }
        sqlite3_finalize(st);
    }
    sqlite3_close(db);
    snprintf(out, cap, "%s", appinfo_version_pick(found[0], found[1], found[2]));
    if (!out[0]) title_version(title, out, cap);
}

int same_version(const char *a, const char *b) { return appinfo_version_cmp(a, b) == 0; }

int cheat_fits(const cheat_file_t *f, const cheat_t *c, const char *installed, const char **made) {
    int xml = c && c->xml;
    const char *named = f->name_version, *inside = f->version, *first = xml ? c->version : named[0] ? named : inside;
    if (made) *made = first;
    if (!first[0] || !installed[0]) return -1;
    if (same_version(first, installed)) return 1;
    /* Tên tệp và nội dung ghi hai số khác nhau: hợp một trong hai là đủ, byte gốc quyết định phần còn lại. */
    return !xml && inside[0] && same_version(inside, installed);
}

int cheat_refused(const cheat_file_t *f, const cheat_t *c, const char *installed, char *reason, size_t cap) {
    const char *made;
    int fits = cheat_fits(f, c, installed, &made);
    if (c->bad[0]) snprintf(reason, cap, "bad_cheat|%s", c->bad);
    else if (fits == 0) snprintf(reason, cap, "wrong_version|%s|%s", made, installed);
    else if (fits < 0 && (f->lock || (c->xml && !c->any_version))) snprintf(reason, cap, "version_unknown|%s", made);
    else return 0;
    return 1;
}

int cheat_save_text(const char *path, const char *text) {
    char tmp[CHEAT_PATH + 8];
    mkdir(CHEATS_DIR, 0777);
    mkdir(CHEATS_STATE, 0777);
    snprintf(tmp, sizeof tmp, "%s.tmp", path);
    return atomic_file_write(path, tmp, text, strlen(text), STATE_FILE_MODE);
}
