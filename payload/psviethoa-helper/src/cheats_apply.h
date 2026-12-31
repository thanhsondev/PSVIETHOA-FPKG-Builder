/* Một cheat đang bật trong game và các thao tác lên nó (cheats_apply.c). Mọi hàm chỉ gọi khi đang giữ khoá của engine.
 * Chuyển từ ps5upload / elf-arsenal, xem cheats.h. SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_CHEATS_APPLY_H
#define PSVH_CHEATS_APPLY_H

#include "cheats.h"

/* Tiến trình được phép ghi vào: đúng pid VÀ đúng mã game. */
typedef struct {
    pid_t pid;
    char  title[16];
} target_t;

typedef struct {
    uint64_t      key;
    cheat_file_t *file;        /* dùng chung giữa các cheat cùng tệp; cheats.c giữ và giải phóng */
    cheat_t      *c;
    /* Bản vá XML: các dòng đã đọc, và những gì đã ghi (để trả lại). */
    gp_meta_t     meta;
    gp_line_t    *lines;
    int           line_count;
    char          lines_error[160];
    cheat_loc_t  *rec;
    int           rec_count;
    int           blind;
    module_t      home;
    /* Đã báo trên màn hình chưa. */
    int           told_on, told_bad;
    char          reason[CHEAT_REASON]; /* bật bằng tay mà còn phải đợi: đợi gì */
} slot_t;

typedef struct {
    int  wait;                 /* game chưa sẵn sàng: thử lại sau */
    int  scan;                 /* chờ vì chưa đọc hết module */
    char reason[CHEAT_REASON];
} result_t;

typedef struct {
    cheat_range_t *v;
    int            n, cap;
} ranges_t;

void why(result_t *r, const char *fmt, ...) __attribute__((format(printf, 2, 3)));

void slot_init(slot_t *s, cheat_file_t *file, cheat_t *c);
void slot_clear(slot_t *s);
/* CHEATS_OUT_*; again = 1 khi game vừa trả lại byte cũ. */
int  slot_on(const target_t *t, slot_t *s, int again, result_t *r);
/* 0 khi trong game không còn gì của cheat này. keep: chỗ mà các cheat khác đang bật cũng dùng. */
int  slot_off(const target_t *t, slot_t *s, const ranges_t *keep, result_t *r);
int  slot_check(const target_t *t, slot_t *s); /* CHEATS_VERIFY_* */
int  slot_ranges(const target_t *t, const slot_t *s, ranges_t *k);
int  range_add(ranges_t *k, intptr_t addr, int len);
/* Các chỗ cheat này thay mã của game (không kể phần mã thêm vào chỗ trống). */
int  slot_hooks(const target_t *t, const slot_t *s, ranges_t *hooks);
/* Byte của cheat đang nằm trong game dù ta không theo dõi nó (công cụ khác bật, hoặc helper vừa khởi động lại). -1 khi hết bộ nhớ. add nhận các chỗ của nó, trừ khi
 * nó sửa đúng những chỗ trong hooks: đó là cùng một cheat ở tệp khác, sẽ tắt theo. */
int  cheat_is_on(const target_t *t, const cheat_file_t *f, const cheat_t *c, const ranges_t *hooks, ranges_t *add);

/* cheats.c: gọi ngay trước lần ghi đầu tiên của một lượt áp dụng (bộ chống sập ghi dấu). */
void cheats_before_write(void);

#endif
