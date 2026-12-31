/* param.sfo của save, khối PS5PARAM được bảo vệ và dòng trong savedata.db.
 *
 * Chuyển từ ps5upload (payload/include/save_owner.h, https://github.com/phantomptr/ps5upload), GPL-3.0-or-later. Thay đổi: tên tệp nhận dạng,
 * thêm save_sfo_text, bỏ các hàm chỉ để chẩn đoán.
 * SPDX-License-Identifier: GPL-3.0-or-later
 *
 * Ghi chú gốc: */
/* Whose save it is (#809): a PS5 save's owner is data, not encryption. The image opens on any
 * console; the account and user it belongs to are in its param.sfo (ACCOUNT_ID, USER_ID), which
 * for most PS5 saves lives in a protected block in the image header and not in the file inside
 * the save, and the console lists a save from a row in the user's savedata.db.
 *
 * save_sfo_* (save_sfo.c) read and patch a param.sfo in memory: no console calls, host-tested.
 * save_param_*, save_owner_account and save_db_* (save_owner.c) are the console side. */
#ifndef PSVH_SAVE_OWNER_H
#define PSVH_SAVE_OWNER_H

#include <stddef.h>
#include <stdint.h>

/* The protected block is 0x8000 bytes: a 20-byte wrapper, then the param.sfo. */
#define SAVE_PARAM_BLOB_BYTES 0x8000u
#define SAVE_PARAM_HEAD_BYTES 20u
#define SAVE_SFO_MAX (SAVE_PARAM_BLOB_BYTES - SAVE_PARAM_HEAD_BYTES)

typedef struct {
    char title_id[16];
    char dir_name[40];
    char main_title[132];
    char sub_title[132];
    char detail[1028];
    uint64_t blocks;        /* SAVEDATA_BLOCKS */
    uint64_t system_blocks; /* SYSTEM_BLOCKS */
    uint64_t account_id;
    uint32_t user_id;
    uint32_t list_param; /* SAVEDATA_LIST_PARAM, else the first 4 bytes of PARAMS */
    int has_account;     /* an ACCOUNT_ID field of 8 bytes or more */
    int has_user;        /* a USER_ID field, or a PARAMS record holding one at +4 */
} save_sfo_info_t;

/* 1 when `buf` is a param.sfo whose index and every value lie inside `size`. */
int save_sfo_valid(const uint8_t *buf, size_t size);
/* Fills `out` from a valid param.sfo. 0, or -1 when it is not one. */
int save_sfo_info(const uint8_t *buf, size_t size, save_sfo_info_t *out);
/* Writes the owner into a valid param.sfo in place: ACCOUNT_ID, and the user id in USER_ID or
 * PARAMS+4 (whichever it has). 0; -1 not a param.sfo; -2 no ACCOUNT_ID field; -3 no user field. */
int save_sfo_set_owner(uint8_t *buf, size_t size, uint64_t account_id, uint32_t user_id);
/* The text of field `name` ("" when absent). 1 when it is there. */
int save_sfo_text(const uint8_t *buf, size_t size, const char *name, char *out, size_t cap);

/* The param.sfo in the protected block of the save image at `image`. Returns its size; 0 when
 * the image has none (its param.sfo is the file inside the save); -errno when no call answered.
 * `how` says which device and command answered, or what each refused with. */
int save_param_read(const char *image, uint8_t *sfo, uint32_t cap, char *how, size_t how_sz);
/* Writes `sfo` as the protected block and reads it back. 0, or -errno (-EIO: read back differs). */
int save_param_write(const char *image, const uint8_t *sfo, uint32_t size, char *how, size_t how_sz);

/* Usage of an open save, for its database row. */
typedef struct {
    uint64_t blocks;      /* capacity, in the save filesystem's blocks */
    uint64_t free_blocks; /* of those, unused */
    uint64_t size_kib;    /* the image file, in KiB */
} save_usage_t;

/* 0 when user `uid`'s savedata.db can be written now (nothing is changed), or -1 with `err` filled. PS4 saves
 * (`ps4`) have their own database with the same layout. */
int save_db_ready(uint32_t uid, int ps4, char *err, size_t err_sz);
/* Adds or updates the row of the save in user `uid`'s savedata.db. Returns 1 added, 2 updated,
 * or -1 with `err` filled. */
int save_db_upsert(uint32_t uid, int ps4, const save_sfo_info_t *info, const save_usage_t *usage, char *err,
                   size_t err_sz);
/* Removes the row of save `dir_name` of `title_id` from the user's savedata.db: the undo of a row
 * that was added. Rows removed (0 or 1), or -1. */
int save_db_forget(uint32_t uid, int ps4, const char *title_id, const char *dir_name);

/* Tên ghi trong danh sách save của máy: tên gặp nhiều nhất trong các save của một game. Dùng cho game không còn cài (không còn tên ở appmeta). Tên chung chung
 * mà nhiều game cùng dùng ("Dữ liệu đã lưu", "Settings"…) thì bỏ. */
typedef struct {
    char title[10];
    char label[132];
} save_label_t;
/* Cấp phát, người gọi giải phóng; số dòng ở *n. NULL khi không có gì. */
save_label_t *save_db_labels(uint32_t uid, int ps4, int *n);
#endif
