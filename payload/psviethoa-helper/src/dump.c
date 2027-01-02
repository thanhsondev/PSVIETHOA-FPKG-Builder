/* DUMP_*: chép một game đã cài ra thành một thư mục, để giữ, để chạy từ ổ ngoài hoặc để đóng gói lại. Chỉ dành cho game của chính người dùng.
 *
 * Phần chép là mã của ps5upload (third_party/ps5upload-dump: PhantomPtr, dựa trên ps5-app-dumper của EchoStretch và slopmaster33 và ps5-self-pager của
 * idlesauce); tệp này nối nó với giao thức của helper: mỗi lúc một lượt, chạy trên một luồng riêng, người hỏi đọc tiến độ bằng DUMP_STATUS.
 *
 * Máy chỉ mở gói của một game ra ở /mnt/sandbox/pfsmnt khi game ấy đang chạy, nên game phải mở suốt lúc chép.
 *
 * Tệp chạy của game mua từ PlayStation Store bị mã hoá. Nhân của máy giải chúng khi nạp; ở đây cũng chính nó làm: trong đúng một lệnh mmap, bảng phân trang của
 * nhân trỏ "tệp thường" sang "tệp SELF". Chỗ này có thể làm sập máy, nên chỉ đụng tới khi thật có tệp mã hoá và firmware nằm trong danh sách đã chạy được. Từ
 * firmware 14.00 trang mã không đọc được bằng CPU nữa: đọc là sập ngay, vì vậy ở đó không bao giờ giải mã. Game cài từ FPKG mang chữ ký giả, không mã hoá, chép ra
 * là dùng được trên mọi firmware.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "files.h"

#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/stat.h>
#include <unistd.h>

#include "../third_party/ps5upload-dump/include/app_dump.h"
#include "../third_party/ps5upload-dump/include/app_dump_int.h"

extern int app_dump_fself_ps4;

#define MOUNTS       "/mnt/sandbox/pfsmnt"
#define STAGE        PSVH_DATA "/dump-stage"      /* bản gọn cho máy tính: chỉ những tệp phải làm ra trên PS5 */
#define AUTHID_SELF  0x4800000000000006ULL        /* danh tính mà ps5upload dùng khi giải tệp chạy */
#define MARK         "dump-incomplete.txt"

pthread_mutex_t kernel_rw_lock = PTHREAD_MUTEX_INITIALIZER;

enum { NONE, STARTING, COUNTING, RUNNING, DONE, FAILED, CANCELLED };
static const char *const k_state[] = { "none", "starting", "counting", "running", "done", "failed", "cancelled" };

typedef struct {
    int               id;
    app_dump_args_t   args;
    int               launch;
    int               state;
    int               cancel;
    char              phase[16];
    char              current[300];
    uint64_t          files, bytes, total_files, total_bytes;
    uint64_t          kept_bytes;                 /* đã có từ lượt trước, tính vào tiến độ ngay lúc bắt đầu */
    uint64_t          begun_ms, ended_ms;
    uint64_t          plain, locked;              /* tệp chạy không mã hoá / có mã hoá mà lượt này đã gặp */
    char              error[24], detail[256];
    app_dump_result_t *result;
} dump_job_t;

static pthread_mutex_t g_lock = PTHREAD_MUTEX_INITIALIZER;
static dump_job_t g_job;
static int g_running;
static app_dump_platform_t g_console;             /* bản gốc của app_dump_platform */

int dump_running(void) { return __atomic_load_n(&g_running, __ATOMIC_ACQUIRE); }

/* ── Nối với phần chép ──────────────────────────────────────────────────── */

static int on_cancelled(void *arg) {
    (void)arg;
    return __atomic_load_n(&g_job.cancel, __ATOMIC_ACQUIRE);
}

static void on_total(void *arg, uint64_t files, uint64_t bytes) {
    (void)arg;
    pthread_mutex_lock(&g_lock);
    g_job.total_files = files;
    g_job.total_bytes = bytes;
    g_job.state = RUNNING;
    snprintf(g_job.phase, sizeof g_job.phase, "copying");
    pthread_mutex_unlock(&g_lock);
}

static void on_add(void *arg, uint64_t files, uint64_t bytes) {
    (void)arg;
    pthread_mutex_lock(&g_lock);
    g_job.files += files;
    g_job.bytes += bytes;
    /* Tệp vừa chép báo từng khúc rồi mới báo "xong một tệp"; cả hai trong một lần gọi nghĩa là tệp đã nằm sẵn ở đó từ lượt trước. Lúc giải mã thì tệp nào cũng báo kiểu ấy. */
    if (files && bytes && strcmp(g_job.phase, "decrypting") != 0) g_job.kept_bytes += bytes;
    pthread_mutex_unlock(&g_lock);
}

/* Câu tiếng Anh của phần chép thành một từ mà ứng dụng dịch được; tên tệp hoặc tên DLC đứng riêng. */
static void on_note(void *arg, const char *what) {
    static const struct { const char *start, *phase; } steps[] = {
        { "counting", "counting" }, { "decrypting ", "decrypting" }, { "copying DLC ", "dlc" }, { "copying appmeta", "extras" }, { "copying", "copying" },
        { "extracting", "package" }, { "going on", "resuming" }, { "removing", "clearing" },
    };
    (void)arg;
    for (size_t i = 0; i < sizeof steps / sizeof steps[0]; i++) {
        size_t n = strlen(steps[i].start);
        if (strncmp(what, steps[i].start, n) != 0) continue;
        pthread_mutex_lock(&g_lock);
        snprintf(g_job.phase, sizeof g_job.phase, "%s", steps[i].phase);
        snprintf(g_job.current, sizeof g_job.current, "%s", steps[i].start[n - 1] == ' ' ? what + n : "");
        if (!strcmp(steps[i].phase, "counting")) g_job.state = COUNTING;
        pthread_mutex_unlock(&g_lock);
        if (strcmp(steps[i].phase, "decrypting") != 0) plog("dump: %s", what);
        return;
    }
    plog("dump: %s", what);
}

/* ── Tệp chạy ───────────────────────────────────────────────────────────── */

/* 0 không phải SELF, 1 SELF ký giả (không đoạn nào mã hoá), 2 SELF mã hoá, -1 SELF hỏng hoặc bị cụt. */
static int self_kind(int fd) {
    uint8_t head[32], row[32];
    uint32_t magic;
    int locked = 0;
    if (pread(fd, head, sizeof head, 0) != (ssize_t)sizeof head) return 0;
    memcpy(&magic, head, sizeof magic);
    if (magic != AD_SELF_ORBIS_MAGIC && magic != AD_SELF_PROSPERO_MAGIC) return 0;
    unsigned rows = head[24] | head[25] << 8;
    if (!rows || rows > 4096) return -1;
    for (unsigned i = 0; i < rows; i++) {
        if (pread(fd, row, sizeof row, (off_t)(sizeof head + i * sizeof row)) != (ssize_t)sizeof row) return -1;
        locked |= row[0] & 0x0A;                  /* bit 1: mã hoá, bit 3: nén */
    }
    /* Ngay sau bảng đoạn là phần đầu của ELF, luôn để ngỏ. */
    if (pread(fd, row, 4, (off_t)(sizeof head + rows * sizeof row)) != 4 || memcmp(row, "\177ELF", 4) != 0) return -1;
    return locked ? 2 : 1;
}

/* Danh tính là của cả tiến trình nên giữ khoá Sony trong lúc dùng. 0 khi lấy được. */
static int take_identity(void) {
    if (creds_set_authid(AUTHID_SELF) == 0) return 0;
    creds_set_authid(AUTHID_SAVE_TOOL);
    return -1;
}

/* Thay cho decrypt_self: chỉ tệp thật sự mã hoá mới tới bộ phân trang của nhân. Giải dưới danh tính mà ps5upload đã dùng trên máy thật; danh tính là của cả tiến
 * trình, nên giữ khoá Sony trong lúc đó. */
static int decrypt_self(int in_fd, int out_fd, int (*cancelled)(void *), void *arg) {
    int kind = self_kind(in_fd);
    if (kind == 0) return APP_DUMP_SELF_NOT_SELF;
    if (kind < 0) return APP_DUMP_SELF_FAILED;
    pthread_mutex_lock(&g_lock);
    if (kind == 1) g_job.plain++;
    else g_job.locked++;
    pthread_mutex_unlock(&g_lock);
    if (kind == 1) return APP_DUMP_SELF_NOT_SELF;
    if (!g_console.decrypt_supported || !g_console.decrypt_supported()) return APP_DUMP_SELF_UNSUPPORTED;
    while (sony_enter(1000) != 0)
        if (cancelled && cancelled(arg)) return APP_DUMP_SELF_CANCELLED;
    int rc = APP_DUMP_SELF_FAILED;
    if (take_identity() == 0) {
        rc = g_console.decrypt_self(in_fd, out_fd, cancelled, arg);
        creds_set_authid(AUTHID_SAVE_TOOL);
    }
    sony_leave_now();
    return rc;
}

static int always(void) { return 1; }

/* Helper chết đúng lúc bảng của nhân đang bị đổi thì mọi chương trình mở tệp sau đó hỏng theo: trả lại trước khi tiến trình kết thúc. Không phát lại tín hiệu: trên
 * 13.60 làm vậy treo tiến trình mãi (ps5upload #417). Chỉ gọi những hàm dùng được trong trình xử lý tín hiệu. */
static void on_fatal(int sig) {
    static const char msg[] = "helper: a fatal signal; exiting\n";
    kernel_pipe_break();
    app_dump_pager_emergency_restore(0);
    (void)!write(2, msg, sizeof msg - 1);
    _exit(128 + sig);
}

/* Trước khi tiến trình kết thúc: giữ khoá mãi, không lượt đổi bảng nào bắt đầu được nữa. */
void dump_before_exit(void) { app_dump_pager_emergency_restore(0); }

/* Lúc helper khởi động, trước mọi luồng khác: máy chủ FTP cũng giải tệp chạy, không chỉ lệnh dump. */
void dump_start(void) {
    static const int signals[] = { SIGSEGV, SIGBUS, SIGILL, SIGFPE, SIGABRT };
    struct sigaction sa;
    g_console = app_dump_platform;
    app_dump_platform.decrypt_supported = always;
    app_dump_platform.decrypt_self = decrypt_self;
    memset(&sa, 0, sizeof sa);
    sa.sa_handler = on_fatal;
    sigemptyset(&sa.sa_mask);
    for (size_t i = 0; i < sizeof signals / sizeof signals[0]; i++) sigaction(signals[i], &sa, NULL);
}

/* 1 khi firmware này giải được tệp chạy. */
int dump_can_decrypt(void) { return g_console.decrypt_supported && g_console.decrypt_supported(); }

/* ── Một lượt ───────────────────────────────────────────────────────────── */

static int is_dir(const char *path) {
    struct stat st;
    return stat(path, &st) == 0 && S_ISDIR(st.st_mode);
}

static int is_open(const char *title) {
    char path[96];
    snprintf(path, sizeof path, MOUNTS "/%s-app0", title);
    return is_dir(path);
}

static void set_error(const char *code, const char *detail) {
    pthread_mutex_lock(&g_lock);
    snprintf(g_job.error, sizeof g_job.error, "%s", code);
    snprintf(g_job.detail, sizeof g_job.detail, "%s", detail);
    pthread_mutex_unlock(&g_lock);
}

static unsigned wait_scale(void) {
#ifdef PSVH_HOST
    return getenv("PSVH_DUMP_FAST") ? 20 : 1;
#endif
    return 1;
}

/* Ngủ từng nhịp để lệnh dừng tới ngay. 0 khi hết giờ, -1 khi bị dừng. */
static int pause_ms(unsigned ms) {
    for (uint64_t until = mono_ms() + ms / wait_scale(); mono_ms() < until;) {
        if (on_cancelled(NULL)) return -1;
        nap_ms(100);
    }
    return on_cancelled(NULL) ? -1 : 0;
}

/* Mở game rồi đợi máy gắn dữ liệu của nó. Có lúc lần mở đầu bị bỏ qua (máy vừa cài xong gì đó): sau 45 giây gọi lại một lần. */
static int open_game(const char *title) {
    for (int tries = 0; tries < 2; tries++) {
        reply_t r;
        char *argv[] = { (char *)"LAUNCH", (char *)title };
        reply_init(&r);
        int rc = cmd_launch(2, argv, &r);
        if (rc != 0) {
            /* Mã lỗi của LAUNCH đi tiếp nguyên vẹn: ứng dụng đã có câu cho từng mã. */
            char code[24] = "launch", why[200] = "";
            const char *at = r.buf ? strstr(r.buf, "\terror=") : NULL, *more = r.buf ? strstr(r.buf, "\tdetail=") : NULL;
            if (at) snprintf(code, sizeof code, "%.*s", (int)strcspn(at + 7, "\t\n"), at + 7);
            if (more) snprintf(why, sizeof why, "%.*s", (int)strcspn(more + 8, "\t\n"), more + 8);
            percent_decode(why);
            set_error(code, why);
            reply_free(&r);
            return -1;
        }
        reply_free(&r);
        for (int i = 0; i < (tries ? 75 : 45); i++) {
            if (is_open(title)) {
                if (pause_ms(15000) != 0) return -2;        /* để game tải xong màn đầu, tránh tranh ổ đĩa lúc nó đọc nhiều nhất */
                if (is_open(title)) return 0;
                set_error("game_closed", title);
                return -1;
            }
            if (pause_ms(1000) != 0) return -2;
            if (i > 10 && title_is_running(title) == 0) break;  /* mở rồi tự đóng */
        }
    }
    set_error("not_running", "the game did not open");
    return -1;
}

/* Xoá cây tạm của chính helper. */
static void clear_tree(const char *path, int depth) {
    struct stat st;
    if (depth > FILES_MAX_DEPTH || lstat(path, &st) != 0) return;
    if (!S_ISDIR(st.st_mode)) {
        unlink(path);
        return;
    }
    DIR *d = opendir(path);
    char *child = malloc(FILES_PATH_MAX);
    for (struct dirent *e; d && child && (e = readdir(d)) != NULL;)
        if (strcmp(e->d_name, ".") && strcmp(e->d_name, "..") && files_join(path, e->d_name, child, FILES_PATH_MAX) == 0) clear_tree(child, depth + 1);
    free(child);
    if (d) closedir(d);
    rmdir(path);
}

/* Bỏ các thư mục không chứa gì: phần chép dựng sẵn decrypted/… trước khi biết tệp có mã hoá không. */
static void drop_empty(const char *path, int depth) {
    struct stat st;
    DIR *d = depth < FILES_MAX_DEPTH && lstat(path, &st) == 0 && S_ISDIR(st.st_mode) ? opendir(path) : NULL;
    char *child = d ? malloc(FILES_PATH_MAX) : NULL;
    for (struct dirent *e; child && (e = readdir(d)) != NULL;)
        if (strcmp(e->d_name, ".") && strcmp(e->d_name, "..") && files_join(path, e->d_name, child, FILES_PATH_MAX) == 0) drop_empty(child, depth + 1);
    free(child);
    if (d) {
        closedir(d);
        rmdir(path);
    }
}

/* Hai tệp ghi chú của một bản dump đã xong không nằm trong thư mục game: đóng gói cả thư mục thì chúng theo vào gói. Danh sách tệp thiếu sang cạnh nó, dump-info.json
 * bỏ. Bản gọn cho máy tính thì danh sách ở nguyên chỗ cũ, máy tính đọc nó ở đó. Bản còn dở thì không đụng tới. */
static void tidy(const char *out, int lite) {
    char from[APP_DUMP_PATH_MAX + 64], to[APP_DUMP_PATH_MAX + 64];
    struct stat st;
    snprintf(from, sizeof from, "%s/" MARK, out);
    if (lstat(out, &st) != 0 || lstat(from, &st) == 0) return;
    snprintf(from, sizeof from, "%s/dump-info.json", out);
    unlink(from);
    snprintf(from, sizeof from, "%s/decrypted", out);
    drop_empty(from, 0);
    if (lite) return;
    snprintf(from, sizeof from, "%s/dump-missing.txt", out);
    snprintf(to, sizeof to, "%s-missing.txt", out);
    if (lstat(from, &st) != 0) return;
    unlink(to);
    if (safe_rename(from, to) != 0) plog("dump: %s stays in the folder: %s", from, strerror(errno));
}

/* Lý do của phần chép thành mã lỗi của giao thức. */
static void fail_with(int rc, const app_dump_result_t *res, const char *title) {
    const char *why = res->cause, *colon = strchr(why, ':');
    const char *rest = colon ? colon + 1 + (colon[1] == ' ') : "";
    if (rc == APP_DUMP_E_NO_SPACE) set_error("no_space", rest);
    else if (rc == APP_DUMP_E_EXISTS) set_error("exists", res->path);
    else if (rc == APP_DUMP_E_NOT_RUNNING || !is_open(title)) set_error(rc == APP_DUMP_E_NOT_RUNNING ? "not_running" : "game_closed", rest);
    else if (!strcmp(why, "dump_lite_ps5_only")) set_error("ps5_only", "");
    else set_error("io", rest[0] ? rest : why);
}

static void *worker(void *arg) {
    app_dump_hooks_t hooks = { NULL, on_cancelled, on_total, on_add, on_note };
    app_dump_result_t *res = arg;
    name_thread("psvh-dump");
    int rc = is_open(g_job.args.title_id) ? 0 : g_job.launch ? open_game(g_job.args.title_id) : -3;
    if (rc == -3) set_error("not_running", "");
    if (rc == 0) {
        if (g_job.args.lite) clear_tree(STAGE, 0);
        app_dump_fself_ps4 = app_dump_is_ps4(g_job.args.title_id);
        rc = app_dump_run(&g_job.args, &hooks, res);
        /* Dừng ở một DLC thì game và các DLC trước nó vẫn là những thư mục đã xong. */
        char dlc[APP_DUMP_PATH_MAX + 128];
        if (rc != APP_DUMP_E_EXISTS && res->path[0]) tidy(res->path, g_job.args.lite);
        for (unsigned i = 0; i < res->dlc_count; i++) {
            snprintf(dlc, sizeof dlc, "%s/%s", g_job.args.dest, res->dlc[i]);
            tidy(dlc, g_job.args.lite);
        }
        if (rc == APP_DUMP_E_CANCELLED) rc = -2;
        else if (rc != APP_DUMP_OK) fail_with(rc, res, g_job.args.title_id);
    }
    pthread_mutex_lock(&g_lock);
    g_job.ended_ms = mono_ms();
    g_job.state = rc == 0 ? DONE : rc == -2 ? CANCELLED : FAILED;
    g_job.current[0] = 0;
    if (rc == 0) {
        /* Lúc chạy, tệp chạy được đếm hai lần (chép rồi giải mã). Xong thì nói con số thật. */
        g_job.files = g_job.total_files = res->files;
        g_job.bytes = g_job.total_bytes = res->bytes;
    }
    plog("dump: %s %s, %llu files, %llu MB in %llu s, decrypted %llu, not decrypted %llu, fake-signed %llu, missing %llu%s%s %s", g_job.args.title_id,
         k_state[g_job.state], (unsigned long long)res->files, (unsigned long long)(res->bytes >> 20), (unsigned long long)((g_job.ended_ms - g_job.begun_ms) / 1000),
         (unsigned long long)res->decrypted, (unsigned long long)res->decrypt_failed, (unsigned long long)g_job.plain, (unsigned long long)res->missing,
         g_job.error[0] ? ": " : "", g_job.error, g_job.detail);
    __atomic_store_n(&g_running, 0, __ATOMIC_RELEASE);
    pthread_mutex_unlock(&g_lock);
    return NULL;
}

/* Bảo lượt đang chạy dừng rồi đợi nó: gọi khi helper sắp kết thúc. */
void dump_quiesce(unsigned wait_ms) {
    __atomic_store_n(&g_job.cancel, 1, __ATOMIC_RELEASE);
    for (uint64_t until = mono_ms() + wait_ms; dump_running() && mono_ms() < until;) nap_ms(50);
}

/* ── Lệnh ───────────────────────────────────────────────────────────────── */

/* Ổ chứa một đường dẫn đang cắm không. /mnt/usb0 và /mnt/ext1 vẫn là thư mục khi không có ổ: ghi vào đó là ghi vào bộ nhớ trong. */
static int drive_there(const char *path) {
    char drive[64];
    if (strncasecmp(path, "/mnt/", 5) != 0) return 1;
    const char *end = strchr(path + 5, '/');
    size_t n = end ? (size_t)(end - path) : strlen(path);
    if (n >= sizeof drive) return 0;
    memcpy(drive, path, n);
    drive[n] = 0;
    return mounted_on(drive);
}

/* Chỗ ghi: trong các ổ người dùng được ghi, không phải nơi máy hay công cụ gắn game. */
static int good_place(const char *in, char *out, size_t cap, reply_t *r) {
    /* Chừa chỗ cho tên thư mục dump và các tệp bên trong nó. */
    if (files_normalize_path(in, out, cap) != 0 || strlen(out) > APP_DUMP_PATH_MAX / 2) return reply_fail(r, "bad_path", "%.200s", in);
    if (!files_can_write(out) || files_is_root(out) || strncasecmp(out, "/mnt/shadowmnt", 14) == 0) return reply_fail(r, "protected", "%s", out);
    if (!drive_there(out)) return reply_fail(r, "no_drive", "%s", out);
    return 0;
}

/* Cỡ các gói (*.pkg) nằm ngay trong một thư mục, hoặc trong từng thư mục con của nó (DLC). */
static uint64_t package_bytes(const char *dir, int below) {
    uint64_t sum = 0;
    DIR *d = opendir(dir);
    char *child = malloc(FILES_PATH_MAX);
    for (struct dirent *e; d && child && (e = readdir(d)) != NULL;) {
        struct stat st;
        size_t n = strlen(e->d_name);
        if (e->d_name[0] == '.' || files_join(dir, e->d_name, child, FILES_PATH_MAX) != 0 || stat(child, &st) != 0) continue;
        if (S_ISDIR(st.st_mode)) sum += below ? package_bytes(child, 0) : 0;
        else if (!below && n > 4 && !strcasecmp(e->d_name + n - 4, ".pkg")) sum += (uint64_t)st.st_size;
    }
    free(child);
    if (d) closedir(d);
    return sum;
}

static uint64_t installed_bytes(const char *title, const char *folder, int below) {
    static const char *const roots[] = { "/user", "/mnt/ext0/user", "/mnt/ext1/user" };
    uint64_t sum = 0;
    for (size_t i = 0; i < sizeof roots / sizeof roots[0]; i++) {
        char dir[96];
        snprintf(dir, sizeof dir, "%s/%s/%s", roots[i], folder, title);
        sum += package_bytes(dir, below);
    }
    return sum;
}

/* Chỗ còn trống ở ổ sẽ chứa path (thư mục có thể chưa có). -1 khi không đo được. */
static long long free_bytes(const char *path) {
    char dir[FILES_PATH_MAX];
    struct statfs sf;
    snprintf(dir, sizeof dir, "%s", path);
    while (statfs(dir, &sf) != 0) {
        char *slash = strrchr(dir, '/');
        if (!slash || slash == dir) return -1;
        *slash = 0;
    }
    return (int64_t)sf.f_bavail <= 0 ? 0 : (long long)sf.f_bavail * (long long)sf.f_bsize;
}

/* DUMP_CHECK <mã game> [thư mục]: mọi điều cần biết trước khi bắt đầu, không đổi gì trên máy. */
static int cmd_check(int argc, char **argv, reply_t *r) {
    char dest[FILES_PATH_MAX], fw[16], other[16];
    uint32_t app = 0;
    if (argc < 2 || !valid_title_id(argv[1])) return reply_fail(r, "bad_title", "DUMP_CHECK <title id> [folder]");
    const char *title = argv[1];
    dest[0] = 0;
    if (argc > 2 && good_place(argv[2], dest, sizeof dest, r) != 0) return -1;
    firmware_text(fw, sizeof fw);
    int running = running_title(other, &app), open = is_open(title);
    reply_raw(r, "OK");
    reply_str(r, "fw", fw);
    reply_int(r, "decrypt", dump_can_decrypt());
    reply_int(r, "open", open);
    reply_str(r, "running", running > 0 ? other : "");
    reply_int(r, "app", (long long)installed_bytes(title, "app", 0));
    reply_int(r, "patch", (long long)installed_bytes(title, "patch", 0));
    reply_int(r, "addcont", (long long)installed_bytes(title, "addcont", 1));
    if (dest[0]) {
        char path[FILES_PATH_MAX + 32], mark[FILES_PATH_MAX + 64];
        struct stat st;
        app_dump_args_t a;
        memset(&a, 0, sizeof a);
        snprintf(a.title_id, sizeof a.title_id, "%s", title);
        snprintf(a.dest, sizeof a.dest, "%s", dest);
        if (app_dump_out_path(&a, path, sizeof path) != 0) path[0] = 0;
        snprintf(mark, sizeof mark, "%s/" MARK, path);
        reply_str(r, "path", path);
        reply_int(r, "free", free_bytes(dest));
        reply_str(r, "found", lstat(path, &st) != 0 ? "none" : lstat(mark, &st) == 0 ? "unfinished" : "done");
    }
    return 0;
}

/* DUMP_START <mã game> <thư mục> <tuỳ chọn>: tuỳ chọn cách nhau bằng dấu phẩy: launch, dlc, decrypt, fself, lite; "-" khi không có. */
static int cmd_start(int argc, char **argv, reply_t *r) {
    static const char *const words[] = { "launch", "dlc", "decrypt", "fself", "lite" };
    app_dump_args_t a;
    int on[5] = { 0 }, launch;
    memset(&a, 0, sizeof a);
    if (argc < 4 || !valid_title_id(argv[1])) return reply_fail(r, "bad_title", "DUMP_START <title id> <folder> <options>");
    for (char *p = argv[3], *next; p && *p; p = next) {
        next = strchr(p, ',');
        if (next) *next++ = 0;
        int known = !strcmp(p, "-");
        for (int i = 0; i < 5; i++)
            if (!strcmp(p, words[i])) known = on[i] = 1;
        if (!known) return reply_fail(r, "bad_option", "%.40s", p);
    }
    launch = on[0];
    a.dlc = on[1];
    a.decrypt = on[2] || on[3];
    a.fself = on[3];
    a.lite = on[4];
    snprintf(a.title_id, sizeof a.title_id, "%s", argv[1]);
    if (a.lite) snprintf(a.dest, sizeof a.dest, "%s", STAGE);
    else if (good_place(argv[2], a.dest, sizeof a.dest, r) != 0) return -1;
    if (a.lite && app_dump_is_ps4(a.title_id)) return reply_fail(r, "ps5_only", "a PS4 game has to be unpacked on the console");
    if (!is_open(a.title_id)) {
        char other[16];
        uint32_t app = 0;
        if (!installed_bytes(a.title_id, "app", 0)) return reply_fail(r, "no_package", "%s is not installed from a package", a.title_id);
        if (!launch) return reply_fail(r, "not_running", "%s", a.title_id);
        int n = running_title(other, &app);
        if (n > 0 && strcmp(other, a.title_id) != 0) return reply_fail(r, "other_running", "%s", other);
    }
    /* Không giải được thì cũng không có bản ELF nào để ký giả: đừng đòi chỗ trống cho nó. Vẫn để decrypt: nhờ vậy mới biết game có tệp nào mã hoá. */
    if (!dump_can_decrypt()) a.fself = 0;
    app_dump_result_t *res = calloc(1, sizeof *res);
    if (!res) return reply_fail(r, "memory", "out of memory");
    pthread_mutex_lock(&g_lock);
    if (g_running) {
        char busy[16];
        snprintf(busy, sizeof busy, "%s", g_job.args.title_id);
        pthread_mutex_unlock(&g_lock);
        free(res);
        return reply_fail(r, "dump_busy", "%s", busy);
    }
    static int count;
    free(g_job.result);
    memset(&g_job, 0, sizeof g_job);
    g_job.id = ++count;
    g_job.args = a;
    g_job.launch = launch;
    g_job.state = STARTING;
    snprintf(g_job.phase, sizeof g_job.phase, "starting");
    g_job.begun_ms = mono_ms();
    g_job.result = res;
    __atomic_store_n(&g_running, 1, __ATOMIC_RELEASE);
    pthread_t t;
    int started = start_thread(&t, worker, res);
    if (started != 0) {
        __atomic_store_n(&g_running, 0, __ATOMIC_RELEASE);
        g_job.state = NONE;
    }
    int id = g_job.id;
    pthread_mutex_unlock(&g_lock);
    if (started != 0) return reply_fail(r, "memory", "no thread");
    plog("dump: %s -> %s%s%s%s%s%s", a.title_id, a.dest, launch ? " launch" : "", a.dlc ? " dlc" : "", a.decrypt ? " decrypt" : "", a.fself ? " fself" : "", a.lite ? " lite" : "");
    char path[FILES_PATH_MAX + 32];
    if (app_dump_out_path(&a, path, sizeof path) != 0) path[0] = 0;
    reply_raw(r, "OK");
    reply_int(r, "id", id);
    reply_str(r, "path", path);
    return 0;
}

static int cmd_status(reply_t *r) {
    pthread_mutex_lock(&g_lock);
    const dump_job_t *j = &g_job;
    const app_dump_result_t *res = j->result;
    int over = j->state >= DONE;
    reply_raw(r, "OK");
    reply_str(r, "state", k_state[j->state]);
    if (j->state != NONE) {
        uint64_t end = j->ended_ms ? j->ended_ms : mono_ms();
        reply_int(r, "id", j->id);
        reply_str(r, "title", j->args.title_id);
        reply_str(r, "phase", j->phase);
        reply_str(r, "current", j->current);
        reply_int(r, "files", (long long)j->files);
        reply_int(r, "total_files", (long long)j->total_files);
        reply_int(r, "bytes", (long long)j->bytes);
        reply_int(r, "total_bytes", (long long)j->total_bytes);
        reply_int(r, "kept_bytes", (long long)j->kept_bytes);
        reply_int(r, "elapsed", (long long)((end - j->begun_ms) / 1000));
        reply_int(r, "lite", j->args.lite);
        reply_str(r, "folder", j->args.dest);
        reply_int(r, "plain", (long long)j->plain);
        reply_int(r, "locked", (long long)j->locked);
    }
    /* Kết quả chỉ đọc khi luồng chép đã xong: trước đó nó đang ghi vào đây. */
    if (over && !dump_running()) {
        reply_str(r, "path", res->path);
        reply_int(r, "decrypted", (long long)res->decrypted);
        reply_int(r, "decrypt_failed", (long long)res->decrypt_failed);
        reply_int(r, "decrypt_skipped", res->decrypt_skipped[0] != 0);
        reply_int(r, "missing", (long long)res->missing);
        reply_int(r, "missing_bytes", (long long)res->missing_bytes);
        reply_int(r, "source_bytes", (long long)res->source_bytes);
        reply_str(r, "error", j->error);
        reply_str(r, "detail", j->detail);
        for (unsigned i = 0; i < res->dlc_count; i++) {
            reply_raw(r, "\nDLC");
            reply_str(r, "name", res->dlc[i]);
        }
    }
    pthread_mutex_unlock(&g_lock);
    return 0;
}

/* DUMP_CANCEL: bảo lượt đang chạy dừng; những tệp đã chép xong ở lại, lần sau chép tiếp. */
static int cmd_cancel(reply_t *r) {
    pthread_mutex_lock(&g_lock);
    int on = g_running;
    if (on) __atomic_store_n(&g_job.cancel, 1, __ATOMIC_RELEASE);
    pthread_mutex_unlock(&g_lock);
    if (!on) return reply_fail(r, "no_dump", "nothing is being dumped");
    reply_raw(r, "OK");
    return 0;
}

/* DUMP_DROP: quên lượt đã xong và xoá bản gọn mà máy tính đã lấy về. */
static int cmd_drop(reply_t *r) {
    pthread_mutex_lock(&g_lock);
    if (g_running) {
        char busy[16];
        snprintf(busy, sizeof busy, "%s", g_job.args.title_id);
        pthread_mutex_unlock(&g_lock);
        return reply_fail(r, "dump_busy", "%s", busy);
    }
    clear_tree(STAGE, 0);
    free(g_job.result);
    int id = g_job.id;
    memset(&g_job, 0, sizeof g_job);
    g_job.id = id;
    pthread_mutex_unlock(&g_lock);
    reply_raw(r, "OK");
    return 0;
}

int cmd_dump(int argc, char **argv, reply_t *r) {
    if (!strcmp(argv[0], "DUMP_CHECK")) return cmd_check(argc, argv, r);
    if (!strcmp(argv[0], "DUMP_START")) return cmd_start(argc, argv, r);
    if (!strcmp(argv[0], "DUMP_STATUS")) return cmd_status(r);
    if (!strcmp(argv[0], "DUMP_CANCEL")) return cmd_cancel(r);
    if (!strcmp(argv[0], "DUMP_DROP")) return cmd_drop(r);
    return reply_fail(r, "unknown_command", "%.40s", argv[0]);
}

/* ── Máy chủ FTP ────────────────────────────────────────────────────────── */

/* ftpsrv giải tệp chạy lúc gửi, bằng đúng thủ thuật này nhưng không khoá và có cả firmware 14.00 tới 14.23, nơi nó làm sập máy. self-prospero.c vì vậy không được
 * dịch kèm; lời gọi của nó đi qua chỗ đã kiểm tra ở trên.
 *
 * Giải không được (máy đang bận nhận gói, đoạn hỏng) thì gửi nguyên tệp: lúc ấy ftpsrv đã mở đầu câu trả lời nhiều dòng, báo lỗi ở giữa làm máy bên kia đợi mãi. */
int self_extract_elf(int self_fd, int elf_fd);
int psvh_self_extract_elf(int self_fd, int elf_fd);
int psvh_self_extract_elf(int self_fd, int elf_fd) {
    int kind = self_kind(self_fd), rc = -1;
    if (kind == 1) rc = self_extract_elf(self_fd, elf_fd);
    else if (kind == 2 && dump_can_decrypt() && sony_enter(10000) == 0) {
        if (take_identity() == 0) {
            rc = self_extract_elf(self_fd, elf_fd);
            creds_set_authid(AUTHID_SAVE_TOOL);
        }
        sony_leave_now();
    }
    if (rc == 0 || (rc != 0 && kind > 0 && errno == EBADMSG)) return rc;     /* EBADMSG: giải xong mà tổng kiểm lệch, ftpsrv tự báo rồi vẫn gửi */
    plog("ftp: an executable was sent as it is");
    char *buf = malloc(256 * 1024);
    off_t at = 0;
    ssize_t n = -1;
    if (buf && ftruncate(elf_fd, 0) == 0)
        while ((n = pread(self_fd, buf, 256 * 1024, at)) > 0 && ad_pwrite_all(elf_fd, buf, (size_t)n, at) == 0) at += n;
    free(buf);
    return n == 0 ? 0 : -1;
}

#ifndef PSVH_HOST
#include <elf.h>

void *app_dump_map_segment(int fd, uint64_t vaddr, uint64_t filesz, uint64_t align, int segment_index);
void *self_map_segment(int fd, const Elf64_Phdr *phdr, size_t ind);
void *self_map_segment(int fd, const Elf64_Phdr *phdr, size_t ind) {
    return app_dump_map_segment(fd, phdr->p_vaddr, phdr->p_filesz, phdr->p_align, (int)ind);
}
#endif
