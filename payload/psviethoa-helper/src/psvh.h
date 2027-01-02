/* PSVIETHOA Helper — payload duy nhất của PSVIETHOA FPKG Builder chạy trên PS5.
 *
 * Copyright (C) 2026 PSVIETHOA — Nguyễn Thanh Sơn & Ngô Phi Phương
 * SPDX-License-Identifier: GPL-3.0-or-later
 *
 * Chương trình này là phần mềm tự do: bạn được phân phối lại và/hoặc sửa đổi theo GNU GPL phiên bản 3 (hoặc mới hơn, tuỳ bạn), xem tệp
 * LICENSE. KHÔNG KÈM BẢO HÀNH NÀO. */
#ifndef PSVH_H
#define PSVH_H

#include <stddef.h>
#include <stdint.h>
#include <pthread.h>

#if defined(__has_include)
#if __has_include("psvh_build.h")
#include "psvh_build.h"
#endif
#endif

/* Phiên bản và số hiệu giao thức: khớp HelperPayload.Version / Protocol trong Core/Ps5/HelperPayload.cs (test so hai bên). */
#ifndef PSVH_VERSION
#define PSVH_VERSION  "1.0.0"
#endif
#ifndef PSVH_BUILD
#define PSVH_BUILD    "00000000"
#endif
#define PSVH_PROTOCOL 1
/* Dấu nhận dạng nằm nguyên văn trong ELF để ứng dụng và test đọc phiên bản mà không phải chạy tệp. */
#define PSVH_BANNER   "PSVIETHOA-HELPER/" PSVH_VERSION "+" PSVH_BUILD ";"

#define PSVH_CONTROL_PORT 9145
#define PSVH_FTP_PORT     9146
#define PSVH_PAGE_PORT    9144

/* Thư mục con riêng: /data/psviethoa có thể đã chứa tệp của các công cụ PSVIETHOA khác. */
#define PSVH_HOME "/data/psviethoa"
#define PSVH_DATA PSVH_HOME "/helper"

/* Danh tính (authid) dùng trong tiến trình. SAVE_TOOL là danh tính thường trực: công cụ save của máy.
 * SYSTEM là cổng của BGFT cho lệnh cài từ http://. SHELLCORE chỉ dùng khi firmware < 11 từ chối SYSTEM (0x80B22404). */
#define AUTHID_SAVE_TOOL 0x4800000000000010ULL
#define AUTHID_SYSTEM    0x4801000000000013ULL
#define AUTHID_SHELLCORE 0x3800000000000010ULL

/* ── util.c ─────────────────────────────────────────────────────────────── */

/* Câu trả lời đang dựng: các cặp khoá=giá trị cách nhau bằng TAB, mỗi bản ghi một dòng. */
typedef struct {
    char  *buf;
    size_t len;
    size_t cap;
    int    oom;
} reply_t;

void reply_init(reply_t *r);
void reply_free(reply_t *r);
void reply_reset(reply_t *r);
/* Thêm chữ nguyên văn (không mã hoá). */
void reply_raw(reply_t *r, const char *fmt, ...) __attribute__((format(printf, 2, 3)));
/* Thêm "\tkey=value"; value được mã hoá phần trăm các ký tự '%', TAB, CR, LF và byte điều khiển. */
void reply_str(reply_t *r, const char *key, const char *value);
void reply_int(reply_t *r, const char *key, long long value);
void reply_hex(reply_t *r, const char *key, unsigned long long value, int digits);
/* Xoá mọi thứ đã dựng rồi ghi "ERR\terror=<code>\tdetail=<text>". Luôn trả về -1 để viết "return reply_fail(...)". */
int  reply_fail(reply_t *r, const char *code, const char *fmt, ...) __attribute__((format(printf, 3, 4)));

/* Giải mã phần trăm tại chỗ. */
void percent_decode(char *s);

/* Đọc số nghiêm ngặt: trọn chuỗi phải là số, không dấu cách, không "0x", không ký tự thừa. 1 khi đọc được. */
int  parse_hex(const char *text, int digits, uint64_t *value);
int  parse_int(const char *text, long min, long max, long *value);

/* Máy sắp vào chế độ nghỉ, sắp tắt, hoặc vừa thức dậy: những việc không ai chờ mà đụng tới phần cứng (đọc quạt) thì hoãn lại. Không có tín hiệu chính thức
 * nào cho biết điều này; dấu hiệu là lỗi 163 của kết nối, đồng hồ nhảy cóc, và chính lệnh POWER của helper (ps5upload, power_phase.h). */
void rest_note(unsigned seconds);
void rest_tick(void);
int  rest_quiet(void);

uint64_t mono_ms(void);
void     nap_ms(unsigned ms);
double   uptime_seconds(void);

/* Ghi nhật ký (stderr → PSVH_DATA/helper.log). */
void plog(const char *fmt, ...) __attribute__((format(printf, 1, 2)));
/* Thông báo ở góc màn hình PS5. */
void toast(const char *fmt, ...) __attribute__((format(printf, 1, 2)));

/* Mở luồng tách rời với ngăn xếp 512 KiB: mặc định của máy chỉ 64 KiB, không đủ cho SQLite và thư viện Sony. */
int  start_thread(pthread_t *t, void *(*fn)(void *), void *arg);

/* Đặt tên luồng đang chạy (danh sách tiến trình của máy hiện tên này). */
void name_thread(const char *name);

/* PPSA12345 / CUSA12345: 4 chữ + 5 số. */
int  valid_title_id(const char *id);
int  mounted_on(const char *path);
/* Đọc trọn một tệp nhỏ (tối đa cap - 1 byte, luôn có NUL ở cuối). Trả về số byte, -1 khi không đọc được. */
int  read_small_file(const char *path, char *buf, size_t cap);
/* Chuỗi ở khoá "key" ngoài cùng hoặc lồng bên trong của một JSON; 1 khi tìm thấy. Đủ cho param.json, không phải bộ đọc JSON đầy đủ. */
int  json_find_string(const char *json, const char *key, char *out, size_t cap);

/* ── creds.c ────────────────────────────────────────────────────────────── */

/* Mọi lệnh gọi thư viện Sony đi qua khoá này: danh tính (authid) là của cả tiến trình nên hai lệnh cần danh tính khác nhau không được
 * chồng lên nhau. Ai đang cài gói thì giữ khoá suốt lượt gọi (có thể nhiều phút với gói lớn). */
extern pthread_mutex_t sony_lock;

/* Lấy khoá Sony: 0 khi được, -1 khi chờ quá wait_ms mà một gói đang được giao cho máy (khoá bị giữ nhiều phút), hoặc quá 12 giây với việc khác: mọi lần chờ
 * đều ngắn hơn thời gian ứng dụng chờ câu trả lời. sony_leave nghỉ một nhịp rồi mới nhả:
 * các lệnh Sony gọi dồn sát nhau từng làm treo và sập máy (ps5upload, sony_api_lock.h). */
int  sony_enter(unsigned wait_ms);
void sony_leave(void);
/* Nhả ngay, cho các lệnh hỏi nhẹ (tên người dùng, registry): chúng cũng không được chạy chồng lên nhau, nhưng không cần nghỉ. */
void sony_leave_now(void);

/* cheats_mem.c. Chỉ cho trình xử lý tín hiệu chết: luồng vừa chết có thể đang giữ khoá của ống đọc ghi nhân. */
void kernel_pipe_break(void);

int creds_escalate(void);
int creds_set_authid(uint64_t authid);
int firmware_major(void);
/* "10.20" */
void firmware_text(char *out, size_t cap);

/* ── titles.c ───────────────────────────────────────────────────────────── */

/* Tên game trong /user/appmeta/<id> (param.json của PS5, param.sfo của PS4), "" khi không có. */
void title_display_name(const char *title, char *out, size_t cap);
/* contentVersion đang cài (PS5), 1 khi biết. */
int  title_version(const char *title, char *out, size_t cap);
/* Danh sách game của máy (app.db) có game này không: 1 có, 0 không, -1 không đọc được. */
int  title_in_database(const char *title);

/* Lượt cài mới nhất của một game (nhãn rỗng) hoặc của một DLC trong danh sách tải xuống của máy. 1 khi có và đọc được. */
typedef struct {
    long long task;    /* số lượt của máy */
    int       loaded;  /* đã nhận đủ dữ liệu */
    int       closed;  /* máy đã đóng xong hẳn lượt cài */
    uint32_t  error;   /* mã lỗi của Sony, 0 khi không có */
} install_record_t;
int  install_record(const char *title, const char *label, install_record_t *out);
long long install_open(const char *title);
/* Tên game trong một param.json, theo ngôn ngữ mặc định của nó. */
int  json_title_name(const char *json, char *out, size_t cap);
/* TITLES: mọi game máy đang có. */
int  cmd_titles(reply_t *r);
/* Mọi mã game và ứng dụng của máy, trừ của Sony (cấp phát, người gọi giải phóng). */
char (*titles_all(int *count))[10];
/* Ô chỉ mở một trang web (Payload Manager, trang của chính helper…), không phải game. */
int  title_opens_web_page(const char *title);
/* "fake" (FPKG), "retail" (bản gốc), "" khi gói không cho biết (gói PS4). */
const char *package_made(const char *path);
/* Người dùng đang đăng nhập ở phía trước, 0 khi không có ai. */
uint32_t front_user(void);

/* ── install.c ──────────────────────────────────────────────────────────── */

void install_start_init(void);
/* 1 sẵn sàng, 0 đang khởi tạo, -1 lỗi (mã ở *rc). */
int  install_state(uint32_t *rc);
/* Lượt cài đang chờ Sony trả lời bắt đầu từ lúc nào (mono_ms), 0 = không có; hạn chót ở *ceiling_ms. */
uint64_t install_inflight(uint64_t *ceiling_ms);
/* Bắt đầu (hạn chót) và kết thúc (0) một lệnh Sony có thể không bao giờ trả về: quá hạn thì watchdog kết thúc helper. Gọi khi đang giữ sony_lock. */
void install_watch(unsigned ceiling_ms);
/* Đợi trình cài sẵn sàng rồi giao một URL cho nó, không kiểm tra URL trỏ đi đâu. wait_s là thời gian tối đa máy tính chờ. 0 khi Sony nhận. */
int  install_submit(const char *url, const char *name, const char *icon, long wait_s, reply_t *r);
/* Gói đã cài mang đúng content_id: 1 và đường dẫn. folder = "app", "patch" hoặc "addcont" (khi đó cần nhãn). */
int  install_find(const char *folder, const char *title, const char *label, const char *content_id, char *path, size_t cap);
int  cmd_install(int argc, char **argv, const char *peer, reply_t *r);
int  cmd_title(int argc, char **argv, reply_t *r);
int  cmd_uninstall(int argc, char **argv, reply_t *r);

/* ── local_install.c: cài gói đã nằm trên máy ───────────────────────────── */

int  cmd_local_install(int argc, char **argv, reply_t *r);
int  cmd_local_status(int argc, char **argv, reply_t *r);
int  cmd_local_cancel(int argc, char **argv, reply_t *r);
/* Trình cài vừa đọc một gói do helper này phục vụ trong 10 phút gần đây: dừng helper lúc này là làm hỏng lượt cài. */
int  local_install_busy(void);

/* ── accounts.c / saves.c / save_owner.c / save_sfo.c ───────────────────────────────── */

int  cmd_users(reply_t *r);
int  cmd_account(int argc, char **argv, reply_t *r);
int  cmd_saves(int argc, char **argv, reply_t *r);
int  cmd_save_open(int argc, char **argv, reply_t *r);
int  cmd_save_close(int argc, char **argv, reply_t *r);
int  cmd_save_status(reply_t *r);
int  cmd_save_owner(int argc, char **argv, reply_t *r);
int  cmd_save_put(int argc, char **argv, reply_t *r);
/* Đang có save mở hoặc đang ghi (chờ tối đa 3 giây để biết; không biết thì coi là bận). */
int  saves_busy(void);
/* Đợi việc đang làm với save xong rồi giữ luôn khoá: gọi ngay trước khi tiến trình kết thúc. */
void saves_quiesce(unsigned wait_ms);
/* Lúc helper khởi động: dọn bản xem còn sót, giữ lại bản sửa chưa ghi của lượt trước. */
void saves_start(void);

/* ── remoteplay.c ───────────────────────────────────────────────────────── */

int  cmd_remoteplay(int argc, char **argv, reply_t *r);
/* Bỏ mã PIN còn dùng được trước khi helper dừng. */
void remoteplay_stop(void);

/* ── signin.c ───────────────────────────────────────────────────────────── */

int  cmd_signin(int argc, char **argv, reply_t *r);

/* ── dump.c ─────────────────────────────────────────────────────────────── */

/* Gọi một lần lúc khởi động, trước khi có luồng nào khác. */
void dump_start(void);
/* Mọi lệnh DUMP_*. */
int  cmd_dump(int argc, char **argv, reply_t *r);
/* Một game đang được chép ra thư mục. */
int  dump_running(void);
/* Dừng lượt đang chép và đợi nó. */
void dump_quiesce(unsigned wait_ms);
/* Ngay trước khi tiến trình kết thúc: bảng phân trang của nhân trở lại như cũ và không bị đổi nữa. */
void dump_before_exit(void);
/* 1 khi nhân của firmware này giải được tệp chạy mà không sập máy. */
int  dump_can_decrypt(void);

/* ── sysinfo.c ──────────────────────────────────────────────────────────── */

/* Game đang chạy (kể cả tạm dừng ở nền), để hiện cho người dùng. 1 khi có, 0 khi không, -1 khi không đọc được danh sách tiến trình. */
int  running_title(char title[16], uint32_t *app_id);
/* Đúng game này có đang chạy không, dò cả danh sách: một ứng dụng nghe nhạc hay xem phim có thể chạy cùng lúc với game. 1 / 0, -1 khi không biết — nơi nào sắp
 * ghi hay gỡ thì coi "không biết" như đang chạy. */
int  title_is_running(const char *title);
/* Bản sao bảng gắn của máy (người gọi giải phóng), lớp gắn sau nằm sau. Trả về số dòng. */
struct statfs;
int  mounts_copy(struct statfs **out);
int  cmd_info(reply_t *r);
int  cmd_volumes(reply_t *r);
int  cmd_du(int argc, char **argv, reply_t *r);
int  cmd_processes(reply_t *r);
int  cmd_launch(int argc, char **argv, reply_t *r);
int  cmd_close_game(reply_t *r);
int  cmd_power(int argc, char **argv, reply_t *r);
int  cmd_fan(int argc, char **argv, reply_t *r);
int  cmd_pkg_info(int argc, char **argv, reply_t *r);

typedef struct {
    char content_id[40];
    char title[10];
    char label[20];
    char folder[8];
    uint32_t type;
    uint32_t flags;
    uint64_t cnt_at;
    uint32_t entry_count;
    uint32_t entry_table;
    uint64_t icon_at;
    uint64_t icon_size;
    uint64_t param_at;           /* param.json (PS5) hoặc param.sfo (PS4), 0 khi không có hay bị mã hoá */
    uint64_t param_size;
    int ps4;
} psvh_package_info_t;

int read_package(int fd, uint64_t size, psvh_package_info_t *info);

/* ── cleanup.c ──────────────────────────────────────────────────────────── */

int  cmd_junk(reply_t *r);
int  cmd_junk_delete(int argc, char **argv, reply_t *r);

/* ── files.c / files_jobs.c / files_xfer.c ──────────────────────────────── */

void files_init(void);
void files_shutdown(void);
int  files_try_stream_command(int fd, char *line, const uint8_t *extra, size_t extra_len);
int  files_dispatch(int argc, char **argv, reply_t *r);

/* ── cheats.c ───────────────────────────────────────────────────────────── */

/* Mọi lệnh CHEATS và CHEAT_*. */
int  cmd_cheats(int argc, char **argv, reply_t *r);
void cheats_start(void);
/* Helper sắp dừng theo lệnh: không để lại dấu "chết giữa chừng" cho lần chạy sau. */
void cheats_stop(void);

/* ── Dịch vụ kèm theo ───────────────────────────────────────────────────── */

/* ftpsrv (John Törnblom) phục vụ ở PSVH_FTP_PORT. */
void ftp_start(int port);

/* ── page.c / tile.c ───────────────────────────────────────────────────── */
void psvh_run_command(char *line, const char *peer, reply_t *r, int *stop, int from_page);
void page_start(void);
void page_stop(void);
int page_status(reply_t *r);
int page_set_option(const char *what, const char *value, reply_t *r);
int page_tile_setting(void);
void page_auto_disable_tile(void);
int page_append_log(const char *text, reply_t *r);
int page_payload_run(const char *path, reply_t *r);
void tile_start(void);
unsigned tile_request(int enabled, uint16_t page_port);
void tile_state(int *busy, int *failed, char *state, size_t state_cap, char *error, size_t error_cap);
int tile_wanted(void);
void tile_user_deleted(void);

/* Cổng trang có thể đổi khi chạy mô phỏng nhiều helper trên cùng máy. */
int psvh_page_port(void);

/* Dùng chung khoá Sony và danh tính đã đo trong games.c cho ô PSVIETHOA. */
uint32_t games_register_title(const char *id);
uint32_t games_unregister_title(const char *id);

/* STOP từ trang phải dừng toàn bộ helper sau khi đã trả lời HTTP. */
void psvh_request_stop(void);

#endif
