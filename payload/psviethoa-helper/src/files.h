/* Quản lý tệp trên PS5: lệnh duyệt thư mục, thao tác đơn lẻ, tác vụ nền và truyền luồng tốc độ cao trên cổng điều khiển.
 *
 * Tham khảo quy tắc đường dẫn, chống đổi tên khác ổ và vòng chép an toàn từ ps5upload
 * (payload/src/fs_jobs.c, mgmt_fs.c, path_policy.c, webui_files.c, include/cross_device.h), GPL-3.0-or-later.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_FILES_H
#define PSVH_FILES_H

#include "psvh.h"

#include <stddef.h>
#include <stdint.h>
#include <sys/stat.h>

#define FILES_PATH_MAX    1024u
#define FILES_MAX_DEPTH   64
#define FILES_FSYNC_EVERY (32u * 1024u * 1024u)
#define FILES_SOCK_BUF    (4 * 1024 * 1024)

/* Quyền chọn xử lý xung đột khi chép / di chuyển / tải lên. */
typedef enum {
    CONFLICT_SKIP = 0,
    CONFLICT_REPLACE = 1,
    CONFLICT_KEEP = 2,
} conflict_t;

/* ── Đường dẫn và an toàn hệ thống (files.c) ────────────────────────────── */

/* Chuẩn hoá đường dẫn tuyệt đối (gộp //, /./, bỏ / cuối, từ chối '..'). 0 = hợp lệ, -1 = sai. */
int  files_normalize_path(const char *in, char *out, size_t cap);
/* Đường dẫn gốc ổ hoặc thư mục đỉnh: /, /data, /user, /mnt, /mnt/usb0, /mnt/ext1... */
int  files_is_root(const char *norm);
/* Đường dẫn hệ thống không được phép xoá, đổi tên, di chuyển hoặc ghi đè. */
int  files_is_system_path(const char *norm);
/* Thư mục riêng của helper hoặc thư mục cha của nó: không được xoá/di chuyển. */
int  files_is_helper_protected(const char *norm);
/* Cho phép ghi tệp / tạo thư mục con tại norm (không phải hệ thống, không nằm trong mục bảo vệ). */
int  files_can_write(const char *norm);
/* Cho phép xoá / di chuyển / đổi tên nguồn norm (không phải gốc ổ, không phải điểm gắn, không phải hệ thống/helper). */
int  files_can_destroy(const char *norm, int allow_missing);
/* 1 nếu hệ tệp chứa path là exFAT / FAT (không có quyền Unix hay liên kết tượng trưng). */
int  files_is_exfat(const char *path);
/* Trả 1 nếu errno là lỗi "hệ tệp không hỗ trợ" trên exFAT/USB (chmod/symlink/utimes). */
int  files_exfat_ignorable(const char *path, int err);

/* "/a/b/c" -> "/a/b", "/a" -> "/". */
void files_parent_dir(const char *path, char *out, size_t cap);
/* Phần tên cuối sau '/' cuối cùng. */
const char *files_base_name(const char *path);
/* Ghép dir + "/" + name an toàn (xử lý dir == "/"). 0 = vừa bộ đệm. */
int  files_join(const char *dir, const char *name, char *out, size_t cap);
/* Tìm đường dẫn chưa tồn tại dạng "stem (2).ext" hoặc "dir (2)" trong dir. 0 = tìm thấy. */
int  files_unique_path(const char *dir, const char *name, int is_dir, char *out, size_t cap);

/* Đổi tên an toàn: kiểm tra cả nguồn, cha nguồn, cha đích và đích (nếu có) cùng một st_dev trước khi gọi safe_rename. */
int  files_safe_rename(const char *from, const char *to);
/* Kiểm tra dest có nằm bên trong hoặc trùng với src không (chống chép/di chuyển thư mục vào chính nó). */
int  files_is_same_or_inside(const char *src, const char *dest);

/* Mở luồng có thể pthread_join với ngăn xếp 512 KiB (khác start_thread tự detach). */
int  files_start_joinable(pthread_t *t, void *(*fn)(void *), void *arg);
/* Đặt SO_RCVBUF / SO_SNDBUF lớn nhất có thể tới FILES_SOCK_BUF (thử giảm dần nếu nhân giới hạn). */
void files_tune_socket(int fd, int opt);
/* Gửi toàn bộ dữ liệu trên socket, 0 = xong, -1 = lỗi mạng. */
int  files_send_all(int fd, const void *data, size_t len);
/* Đọc một dòng kết thúc bằng '\n' trên socket có bộ đệm đọc trước. Trả độ dài dòng (>= 0), -1 nếu đóng/lỗi/quá hạn. */
typedef struct {
    int     fd;
    uint8_t *buf;
    size_t  cap;
    size_t  pos;
    size_t  len;
    unsigned idle_ms;
} sock_reader_t;

void    sr_init(sock_reader_t *sr, int fd, uint8_t *buf, size_t cap, const uint8_t *extra, size_t extra_len, unsigned idle_ms);
ssize_t sr_read_line(sock_reader_t *sr, char *out, size_t cap);
ssize_t sr_read_chunk(sock_reader_t *sr, void *out, size_t want);
int     sr_read_exact(sock_reader_t *sr, void *out, size_t len);
int     sr_drain(sock_reader_t *sr, uint64_t len);

/* Bộ đệm gửi dòng có kiểm soát bộ nhớ (64 KiB). */
typedef struct {
    int    fd;
    char  *buf;
    size_t cap;
    size_t len;
    int    err;
} stream_out_t;

int  sout_init(stream_out_t *so, int fd, size_t cap);
void sout_free(stream_out_t *so);
int  sout_flush(stream_out_t *so);
void sout_raw(stream_out_t *so, const char *fmt, ...) __attribute__((format(printf, 2, 3)));
void sout_str(stream_out_t *so, const char *key, const char *val);
void sout_int(stream_out_t *so, const char *key, long long val);
void sout_entry_fields(stream_out_t *so, const char *full_path, const char *name, const struct stat *st, int include_path);
void files_reply_entry_fields(reply_t *r, const char *full_path, const char *name, const struct stat *st, int include_path);

/* Định dạng tên tệp tạm phần dở cho PUT: <dir>/.<name>.psvh-part.<size>.<mtime>. 0 = vừa bộ đệm. */
int  files_part_path(const char *target, uint64_t size, int64_t mtime, char *out, size_t cap);
/* Đặt cờ fsync an toàn (bỏ qua EINVAL/ENOTSUP trên hệ tệp không hỗ trợ). */
int  files_fsync_fd(int fd);
/* Đồng bộ siêu dữ liệu thư mục cha (hữu ích cho exFAT sau khi xoá tệp lớn/thư mục). */
void files_fsync_parent(const char *path);
/* Mã lỗi chuẩn hoá từ errno sang chuỗi ngắn cho giao thức. */
const char *files_errno_code(int err);
/* Đọc tham số xung đột skip|replace|keep. Trả -1 nếu sai. */
int  files_parse_conflict(const char *s, conflict_t *out);

/* ── Phân phối lệnh (gọi từ main.c) ─────────────────────────────────────── */

/* Khởi tạo hệ thống tác vụ tệp (an toàn nếu gọi nhiều lần). */
void files_init(void);
/* Huỷ mọi tác vụ tệp đang chạy khi helper nhận STOP. */
void files_shutdown(void);
/* Xử lý lệnh luồng trực tiếp trên socket (LIST, EXISTING, JOB_PATHS, PUT, PUT_BATCH, GET, GET_BATCH).
 * Trả 1 nếu đã nhận và xử lý trọn kết nối, 0 nếu là lệnh thường. */
int  files_try_stream_command(int fd, char *line, const uint8_t *extra, size_t extra_len);
/* Xử lý lệnh tệp thường trong run_command. Trả 1 nếu khớp lệnh, 0 nếu không. */
int  files_dispatch(int argc, char **argv, reply_t *r);

/* ── Điểm vào các mô-đun con ────────────────────────────────────────────── */

/* files_jobs.c */
void files_jobs_init(void);
void files_jobs_shutdown(void);
int  files_jobs_dispatch(int argc, char **argv, reply_t *r);
int  files_jobs_stream(int fd, const char *cmd, int argc, char **argv, const uint8_t *extra, size_t extra_len);

/* files_xfer.c */
int  files_xfer_stream(int fd, const char *cmd, int argc, char **argv, const uint8_t *extra, size_t extra_len);
int  cmd_put_clean(int argc, char **argv, reply_t *r);

/* Khai báo safe_rename trong util.c. */
int  safe_rename(const char *from, const char *to);

#endif
