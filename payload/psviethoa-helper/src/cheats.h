/* Cheat cho game đang chạy: phần dùng chung giữa cheats_mem.c (bộ nhớ game), cheats_file.c (đọc tệp cheat) và cheats.c (bật / tắt, theo dõi, lệnh).
 *
 * Chuyển từ ps5upload (payload/src/cheats.c, phantomptr và những người đóng góp), bản ấy lại chuyển từ elf-arsenal (soniciso và những người đóng góp,
 * https://git.etawen.dev/soniciso/elf-arsenal). Cả hai GPL-3.0-or-later.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_CHEATS_H
#define PSVH_CHEATS_H

#include <stddef.h>
#include <stdint.h>
#include <sys/types.h>

#include "psvh.h"
#include "../third_party/ps5upload-cheats/include/cheats_plan.h"
#include "../third_party/ps5upload-cheats/include/cheats_session.h"
#include "../third_party/ps5upload-cheats/include/game_patch.h"

#define CHEATS_DIR   PSVH_DATA "/cheats"
#define CHEATS_STATE CHEATS_DIR "/state"
#define CHEAT_PATH   300
#define CHEAT_FILE_MAX (4 * 1024 * 1024)

/* Lý do gửi về ứng dụng: "mã|tham số|tham số" (ứng dụng dịch theo mã). Vừa chỗ cho reason của cheats_session. */
#define CHEAT_REASON CHEATS_SESSION_REASON_MAX

/* ── cheats_mem.c: mọi hàm dưới đây chỉ gọi khi đang giữ khoá của engine, trừ game_* ─────── */

/* Game đang chạy (ưu tiên tiến trình eboot.bin): pid > 0 và mã game, 0 khi không có. */
pid_t game_find(char title[16]);
/* Mã game của một tiến trình; 0 khi không phải game. */
int   game_title(pid_t pid, char title[16]);
/* Tiến trình còn sống và vẫn là đúng game này: hỏi trước MỖI lần ghi. */
int   game_is(pid_t pid, const char *title);
/* Pid của tiến trình hệ thống khởi chạy mọi ứng dụng, để nghe lúc game mở. */
pid_t syscore_pid(void);
/* Công cụ cheat khác đang chạy trên máy: "ps5upload", "cheatrunner", "elf-arsenal", "etahen"; NULL khi không có. */
const char *other_tool(void);

typedef struct {
    uint64_t handle, base, size;
    char     path[256];
} module_t;

/* Module đang nạp trong game theo handle, theo tên tệp, hoặc chứa địa chỉ. 1 thấy, 0 không, -1 không đọc được danh sách. */
int module_by_handle(pid_t pid, uint64_t handle, module_t *m);
int module_by_name(pid_t pid, const char *name, module_t *m);

void mem_begin(void);     /* đầu mỗi lượt: quên địa chỉ tiến trình đã nhớ */
int  mem_firmware(void);  /* 0x1020 = 10.20 */
/* Chỉ ghi được vào bộ nhớ của chính game: 1 được, 0 không (*reason), -1 chưa biết, thử lại sau. */
int  mem_ours(pid_t pid, uint64_t addr, size_t len, char *reason, size_t cap);
int  mem_read(pid_t pid, uint64_t addr, void *out, size_t len);
/* Ghi rồi đọc lại so sánh. 0 khi byte đã nằm đúng trong game. */
int  mem_write(pid_t pid, uint64_t addr, const void *data, size_t len);

/* Firmware 14 trở lên: trang mã chương trình chỉ đụng tới khi người dùng cho phép. mem_code_refused bật lên khi vừa có một trang bị từ chối. */
extern int mem_code_allowed;
extern int mem_code_refused;
/* Sắp đụng tới trang mã trên firmware 14 (cheats.c ghi dấu của bộ chống sập trước đó). */
void mem_code_touch(void);

/* ── cheats_file.c ──────────────────────────────────────────────────────── */

enum { CHEAT_JSON = 1, CHEAT_SHN, CHEAT_MC4, CHEAT_XML };

typedef struct {
    uint64_t offset;
    int      section;  /* > 0: tính từ module có handle này */
    int      absolute;
    int      len;
    size_t   at;       /* trong cheat_file_t.data: len byte bật rồi len byte gốc */
} place_t;

typedef struct {
    uint64_t key;      /* định danh bền: tên tệp + tên cheat + lần trùng thứ mấy */
    char     name[256];
    char     hint[256];
    char     module[128];
    char     author[64];
    char     version[32]; /* bản vá XML: phiên bản của riêng mục này */
    char     bad[24];     /* "loại|số thứ tự", khác rỗng: ghi sai định dạng, không bao giờ áp dụng (ứng dụng dịch theo loại) */
    int      button;
    int      silent;
    int      xml;         /* bản vá XML; entry là số thứ tự <Metadata> */
    int      any_version; /* AppVer "mask" / "all": không gắn với phiên bản nào */
    int      entry;
    int      n, cap;
    place_t *places;
} cheat_t;

typedef struct {
    char     path[CHEAT_PATH];
    int      format;
    int      ours;
    char     title[16];
    char     game[256];
    char     author[128];
    char     version[32];      /* ghi trong tệp */
    char     name_version[32]; /* ghi trong tên tệp */
    int      lock;             /* "_version_lock": chỉ dùng đúng phiên bản, không biết thì cũng không */
    cheat_t *cheats;
    int      n, cap;
    int      places;           /* tổng số vị trí của mọi cheat */
    uint8_t *data;
    size_t   used, room;
} cheat_file_t;

typedef struct {
    char path[CHEAT_PATH];
    int  format;
    int  ours;
    char title[16];
} cheat_path_t;

/* 1 PS-game id ở đầu tên tệp, viết hoa. */
int  cheat_name_title(const char *file, char title[16]);
int  cheat_name_format(const char *file);
const char *cheat_format_name(int format);
void cheat_name_version(const char *file, char *out, size_t cap);

/* Tệp cheat trên máy, của một game hoặc (title NULL) của mọi game. Tệp cùng tên ở nhiều thư mục chỉ lấy một: thư mục của ta trước. Trả về số tệp, mảng ở *out
 * do người gọi giải phóng; *cut = 1 khi quá nhiều. */
int  cheat_paths(const char *title, cheat_path_t **out, int *cut);

/* Đọc một tệp: 0, hoặc -1 khi hỏng. format 0 = theo tên. */
int  cheat_load(const char *path, int format, cheat_file_t *f);
void cheat_unload(cheat_file_t *f);
/* Nội dung một tệp XML dạng UTF-8, chú thích đã xoá trắng. Người gọi giải phóng; NULL khi không đọc được. */
char *cheat_xml_text(const char *path);

/* Tóm tắt có nhớ đệm (theo giờ sửa và cỡ tệp). -1 khi tệp hỏng. */
int  cheat_summary(const cheat_path_t *p, char *game, size_t game_cap, char *version, size_t version_cap);

/* Phiên bản đang cài; "" khi không biết. */
void installed_version(const char *title, char *out, size_t cap);
/* So từng số: "1.4" và "01.004.000" là một. */
int  same_version(const char *a, const char *b);
/* 1 hợp phiên bản đang cài, 0 không, -1 không đủ thông tin. made (có thể NULL) nhận phiên bản mà cheat dành cho. */
int  cheat_fits(const cheat_file_t *f, const cheat_t *c, const char *installed, const char **made);
/* Cheat này không được bật dù game đang thế nào (ghi sai, sai phiên bản): 1 kèm lý do, 0 khi được. */
int  cheat_refused(const cheat_file_t *f, const cheat_t *c, const char *installed, char *reason, size_t cap);
/* Làm sạch chữ lấy từ tệp trước khi gửi đi: luôn thành UTF-8 đúng, thực thể XML thành ký tự. */
void cheat_tidy(char *text, size_t cap);

/* Thay cả tệp bằng nội dung mới, không bao giờ để dở. */
int  cheat_save_text(const char *path, const char *text);
int  safe_rename(const char *from, const char *to);

/* ── cheats.c ───────────────────────────────────────────────────────────── */

#ifdef PSVH_HOST
/* host/host_cheats.c: game giả trong thư mục của bản chạy trên máy tính. */
int   host_game(int *pid, char title[16]);
const char *host_other_process(int i);
int   host_module(int pid, int i, module_t *m);
int   host_translate(int pid, uint64_t va, uint64_t *len, int *code);
int   host_copy(int pid, uint64_t va, void *buf, size_t n, int write);
#endif

#endif
