/* Game chạy từ thư mục hoặc ảnh đĩa .exfat đã có trên máy, không đóng gói. Dùng chung giữa games.c (lệnh, sổ ghi), games_mount.c (nối và gỡ), games_check.c
 * (xem trước khi làm) và games_exfat.c (đọc ảnh đĩa mà không gắn).
 *
 * Copyright (C) 2026 PSVIETHOA — Nguyễn Thanh Sơn & Ngô Phi Phương
 * SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_GAMES_H
#define PSVH_GAMES_H

#include "psvh.h"

#include <stdint.h>
#include <string.h>
#include <sys/types.h>

#define GAME_PATH_MAX   1024
#define GAME_IMAGE_BASE "/mnt/psviethoa" /* nơi gắn ảnh đĩa; /mnt nằm trong RAM nên tự mất khi máy khởi động lại */

/* Cắt phần kế tiếp tới ký tự at (như strsep). Không dùng strsep: thêm một ký hiệu mà firmware nào đó thiếu thì bộ nạp của máy lặng lẽ bỏ cả ELF. */
static inline char *next_part(char **rest, char at) {
    char *part = *rest;
    if (!part) return NULL;
    char *end = strchr(part, at);
    if (end) *end = 0;
    *rest = end ? end + 1 : NULL;
    return part;
}

/* ── games_mount.c ──────────────────────────────────────────────────────── */

enum { BIND_NONE, BIND_FOLDER, BIND_OTHER };

/* Có gì đang gắn đúng ở /system_ex/app/<mã>: thư mục (nullfs, kèm nơi nó lấy từ đó; cũng nhận ra khi có lớp khác chồng lên trên) hay thứ khác (gói đã cài, do
 * Sony gắn). */
int  bind_look(const char *title, char *from, size_t cap);
/* Thư mục ở đó có đúng là nối từ source và đọc được không. */
int  bind_is_live(const char *title, const char *source);
/* Nối source vào /system_ex/app/<mã>. Không bao giờ chồng lên thứ đang gắn sẵn. 0 / -1 với lý do ở why; *made = 1 khi phải tạo thư mục điểm gắn. */
int  bind_mount(const char *title, const char *source, int *made, char *why, size_t cap);
/* Gỡ mối nối của mình (nullfs lấy từ source). Không bao giờ ép: đang có ai dùng thì trả -1 và mối nối còn nguyên. */
int  bind_unmount(const char *title, const char *source, char *why, size_t cap);

/* Gỡ mối nối ở chỗ của game, của công cụ nào cũng vậy, cùng các lớp chồng lên nó (backport của ShadowMount+). all: gỡ cả lớp không phải thư mục; không thì để
 * nguyên thứ Sony gắn cho bản cài ở dưới. Cũng không bao giờ ép. */
int  bind_release(const char *title, int all, char *why, size_t cap);

/* Các lớp của một chỗ nối, dưới trước trên sau, để dựng lại y như cũ. */
#define BIND_LAYERS 4
typedef struct {
    char from[GAME_PATH_MAX];
    int  over;      /* unionfs, chồng lên lớp dưới */
    int  read_only;
} bind_layer_t;
typedef struct {
    int n;
    bind_layer_t layer[BIND_LAYERS];
} bind_stack_t;
/* Số lớp đang có; s khác NULL thì ghi lại chúng. */
int  bind_save(const char *title, bind_stack_t *s);
/* Gắn lại những lớp của s mà giờ không còn. */
int  bind_restore(const char *title, const bind_stack_t *s, char *why, size_t cap);

/* Gắn ảnh .exfat chỉ đọc ở GAME_IMAGE_BASE/<mã>. */
void image_point(const char *title, char *out, size_t cap);
int  image_mount(const char *title, const char *image, char *why, size_t cap);
int  image_unmount(const char *title, char *why, size_t cap);

/* ── games_exfat.c ──────────────────────────────────────────────────────── */

typedef struct {
    int      fd;
    uint64_t fat_at, heap_at;     /* byte tính từ đầu tệp */
    uint32_t clusters, root;
    uint32_t cluster_size;
} exfat_t;

typedef struct {
    uint32_t first;
    uint64_t size;
    int      folder;
    int      contiguous;
} exfat_entry_t;

/* 0 = mở được; -1 = ảnh hỏng hoặc bị cụt; -2 = kiểu ảnh máy không gắn được theo cách này. */
int  exfat_open(exfat_t *x, const char *path, char *why, size_t cap);
void exfat_close(exfat_t *x);
/* "sce_sys/param.json": 1 thấy, 0 không, -1 ảnh hỏng. */
int  exfat_find(exfat_t *x, const char *path, exfat_entry_t *out);
/* Tối đa cap - 1 byte, luôn có NUL ở cuối. Trả về số byte, -1 khi hỏng. */
int  exfat_read(exfat_t *x, const exfat_entry_t *e, char *buf, size_t cap);

/* ── games_check.c ──────────────────────────────────────────────────────── */

typedef struct {
    char code[20];
    char detail[GAME_PATH_MAX];
    int  blocks;
} game_problem_t;

typedef struct {
    char path[GAME_PATH_MAX]; /* đã chuẩn hoá, đã theo liên kết */
    int  image;
    char id[10];
    char name[256];
    char version[32];
    char required[8];         /* "10.00" */
    game_problem_t problems[12];
    int  problem_count;
} game_probe_t;

typedef struct {
    char name[24];      /* "" khi máy không có công cụ gắn nào khác */
    int  running;
    int  unknown;       /* không đọc được danh sách tiến trình nên không biết có công cụ nào đang chạy */
    int  watches;       /* mục đang xét nằm trong một thư mục nó theo dõi */
    char folders[2048]; /* cách nhau bằng '|' */
} mount_tool_t;

/* Xem một thư mục hoặc ảnh đĩa: chỉ đọc. 0 = đã có câu trả lời (kể cả khi có vấn đề), -1 = không xem được, lỗi đã ghi vào r. */
int  game_examine(const char *asked, game_probe_t *p, reply_t *r);
/* Vấn đề đến từ chính máy: đã cài, đang chạy, công cụ khác. own_source là nơi game đã được thêm từ đó ("" khi chưa). */
void game_examine_console(game_probe_t *p, const char *own_source, const mount_tool_t *tool);
void game_problem(game_probe_t *p, const char *code, int blocks, const char *detail);
void mount_tool_find(const char *path, mount_tool_t *t);
/* Gói gốc của game nằm ở đâu: 1 và đường dẫn, 0 khi không có. */
int  game_package(const char *title, char *path, size_t cap);
/* Lệnh đăng ký game từ thư mục có trên firmware này không. */
int  game_register_available(void);

/* ── games.c ────────────────────────────────────────────────────────────── */

/* Lúc helper lên: hoàn tác việc bỏ dở của lượt trước, nối lại các game của mình, rồi mỗi phút xem lại (ổ USB có thể lên sau). */
void games_start(void);
/* Đợi việc đang làm xong rồi giữ luôn khoá: gọi ngay trước khi tiến trình kết thúc. */
void games_quiesce(unsigned wait_ms);

enum { GAME_FROM_NONE, GAME_FROM_FOLDER, GAME_FROM_IMAGE, GAME_FROM_TOOL };
/* Game này đang chạy từ thư mục / ảnh đĩa nào: của mình, hoặc do công cụ khác gắn. */
int  games_source(const char *title, char *path, size_t cap);
/* Game này do mình thêm, hoặc đang có thư mục nối vào: cài gói đè lên thì hỏng cả hai. Ô cũ của ShadowMount+ mà không còn gì nối thì không tính. */
int  games_held(const char *title);
/* Một công cụ gắn đang chạy và sẽ đưa game này trở lại chừng nào tệp của nó còn đó: 1, và lỗi game_tool đã ghi vào r. */
int  games_will_return(const char *title, reply_t *r);
/* Trước khi để Sony gỡ một game: gỡ mối nối tới thư mục của người dùng, hoặc từ chối khi công cụ gắn còn có thể nối lại. Đang giữ sony_lock, game không chạy.
 * *held (người gọi giải phóng): những lớp vừa gỡ, để games_hold_again dựng lại khi Sony không chịu gỡ game; NULL khi không có gì phải gỡ. */
int  games_release(const char *title, bind_stack_t **held, reply_t *r);
void games_hold_again(const char *title, const bind_stack_t *held);

int  cmd_game_check(int argc, char **argv, reply_t *r);
int  cmd_game_place(int argc, char **argv, reply_t *r);
int  cmd_game_add(int argc, char **argv, reply_t *r);
int  cmd_game_connect(int argc, char **argv, reply_t *r);
int  cmd_game_remove(int argc, char **argv, reply_t *r);
int  cmd_game_source(int argc, char **argv, reply_t *r);
int  cmd_games(reply_t *r);

#endif
