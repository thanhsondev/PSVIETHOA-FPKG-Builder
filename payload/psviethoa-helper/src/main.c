/* PSVIETHOA Helper: điểm vào, cổng điều khiển và vòng nhận lệnh.
 *
 * Giao thức cổng điều khiển (9145): mỗi kết nối một lệnh. Yêu cầu là một dòng, các tham số cách nhau bằng TAB và mã hoá phần trăm. Trả lời bắt đầu
 * bằng "OK" hoặc "ERR", theo sau là các cặp "khoá=giá trị" cách nhau bằng TAB; danh sách thì mỗi mục một dòng. Hết trả lời thì đóng kết nối.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "games.h"

#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <unistd.h>

#define REQUEST_MAX     8192
#define REQUEST_MS      10000u
#define MAX_CONNECTIONS 24
#define MAX_ARGS        8

static int g_stop;
static int g_connections;
static int g_listener = -1;
static int g_log_fd = 2;
static int g_port = PSVH_CONTROL_PORT;
static int g_ftp = PSVH_FTP_PORT;

void psvh_request_stop(void) {
    files_shutdown();
    __atomic_store_n(&g_stop, 1, __ATOMIC_RELEASE);
}

/* Giữ chuỗi nhận dạng trong ELF kể cả khi trình biên dịch gộp chuỗi. */
__attribute__((used)) const char psvh_banner[] = PSVH_BANNER;

int psvh_page_port(void);
static const char *own_version(void);

/* ── Lệnh ───────────────────────────────────────────────────────────────── */

static int cmd_hello(reply_t *r) {
    uint32_t rc = 0;
    char fw[16];
    int state = install_state(&rc);
    firmware_text(fw, sizeof fw);
    reply_raw(r, "OK");
    reply_str(r, "name", "psviethoa-helper");
    reply_str(r, "version", own_version());
    reply_str(r, "build", PSVH_BUILD);
    reply_int(r, "protocol", PSVH_PROTOCOL);
    reply_int(r, "pid", getpid());
    reply_str(r, "fw", fw);
    reply_int(r, "ftp", g_ftp);
    reply_int(r, "page", psvh_page_port());
    reply_str(r, "install", state == 1 ? "ready" : state == 0 ? "starting" : "failed");
    if (state < 0) reply_hex(r, "install_rc", rc, 8);
    reply_int(r, "installing", install_inflight(NULL) ? 1 : 0);
    return 0;
}

/* REACH <cổng>: PS5 có mở được kết nối về máy tính đang hỏi không. Cài kiểu stream cần chiều này (tường lửa hay chặn nhất). */
static int cmd_reach(int argc, char **argv, const char *peer, reply_t *r) {
    long port = 0;
    if (argc < 2 || !parse_int(argv[1], 1, 65535, &port)) return reply_fail(r, "bad_port", "REACH <port>");
    struct sockaddr_in to;
    memset(&to, 0, sizeof to);
    to.sin_family = AF_INET;
    to.sin_port = htons((uint16_t)port);
    if (inet_pton(AF_INET, peer, &to.sin_addr) != 1) return reply_fail(r, "bad_peer", "%s", peer);
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return reply_fail(r, "socket", "%s", strerror(errno));
    fcntl(fd, F_SETFL, fcntl(fd, F_GETFL, 0) | O_NONBLOCK);
    int err = 0;
    if (connect(fd, (struct sockaddr *)&to, sizeof to) != 0) {
        err = errno;
        if (err == EINPROGRESS) {
            struct pollfd p = { fd, POLLOUT, 0 };
            socklen_t n = sizeof err;
            err = ETIMEDOUT;
            if (poll(&p, 1, 5000) > 0) getsockopt(fd, SOL_SOCKET, SO_ERROR, &err, &n);
        }
    }
    close(fd);
    if (err) return reply_fail(r, err == ETIMEDOUT ? "timeout" : "unreachable", "%s:%ld: %s", peer, port, strerror(err));
    reply_raw(r, "OK");
    return 0;
}

static int cmd_toast(int argc, char **argv, reply_t *r) {
    if (argc < 2 || !argv[1][0]) return reply_fail(r, "bad_text", "TOAST <text>");
    toast("%s", argv[1]);
    reply_raw(r, "OK");
    return 0;
}

/* STOP [force]: từ chối khi đang giao gói cho Sony hoặc còn save đang mở; "force" bỏ qua lời từ chối đó, nhưng lúc thoát vẫn đợi việc đang ghi dở (main). */
static int cmd_stop(int argc, char **argv, reply_t *r, int *accepted) {
    int force = argc > 1 && strcmp(argv[1], "force") == 0;
    if ((install_inflight(NULL) || local_install_busy()) && !force) return reply_fail(r, "busy", "a package is being handed to the console");
    if (!force && saves_busy()) return reply_fail(r, "save_open", "a save is still open");
    if (!force && dump_running()) return reply_fail(r, "dump_busy", "a game is being dumped");
    *accepted = 1;
    reply_raw(r, "OK");
    return 0;
}

void psvh_run_command(char *line, const char *peer, reply_t *r, int *stop, int from_page) {
    char *argv[MAX_ARGS];
    int argc = 0;
    for (char *p = line; p && argc < MAX_ARGS;) {
        argv[argc++] = p;
        p = strchr(p, '\t');
        if (p) *p++ = 0;
    }
    for (int i = 0; i < argc; i++) percent_decode(argv[i]);
    const char *c = argv[0];
    if (from_page) {
        static const char *const allowed[] = {
            "HELLO","INFO","VOLUMES","PROCESSES","DU","TITLES","TITLE","GAMES","GAME_CHECK","GAME_PLACE","GAME_ADD","GAME_CONNECT","GAME_REMOVE","GAME_SOURCE",
            "LAUNCH","CLOSE","UNINSTALL","USERS","ACCOUNT","REMOTEPLAY","SIGNIN","SAVES","JUNK","JUNK_DELETE","LIST","STAT","MKDIR","RENAME","CHMOD","FS_STAT",
            "EXISTING","JOB_NEW","JOB_ADD","JOB_PATHS","JOB_GO","JOB_START","JOB_STATUS","JOB_CANCEL","JOB_RESULTS","JOB_DROP",
            "LOCAL_INSTALL","LOCAL_STATUS","LOCAL_CANCEL","DUMP_CHECK","DUMP_START","DUMP_STATUS","DUMP_CANCEL","CHEATS","FAN","POWER","TOAST","STOP","PAGE","PAGE_LOG","PAYLOAD_RUN","PKG_INFO"
        };
        int ok = 0;
        for (size_t i = 0; i < sizeof allowed / sizeof allowed[0]; i++) if (!strcmp(c, allowed[i])) { ok = 1; break; }
        if (!ok && strncmp(c, "CHEAT_", 6) != 0) { reply_fail(r, "not_here", "this command is not available from the page"); return; }
        if (!strcmp(c, "STOP") && argc > 1) { reply_fail(r, "not_here", "STOP force is not available from the page"); return; }
    }
    if (!strcmp(c, "HELLO")) cmd_hello(r);
    else if (!strcmp(c, "INFO")) cmd_info(r);
    else if (!strcmp(c, "VOLUMES")) cmd_volumes(r);
    else if (!strcmp(c, "REACH")) cmd_reach(argc, argv, peer, r);
    else if (!strcmp(c, "INSTALL")) cmd_install(argc, argv, peer, r);
    else if (!strcmp(c, "TITLE")) cmd_title(argc, argv, r);
    else if (!strcmp(c, "TITLES")) cmd_titles(r);
    else if (!strcmp(c, "LOCAL_INSTALL")) cmd_local_install(argc, argv, r);
    else if (!strcmp(c, "LOCAL_STATUS")) cmd_local_status(argc, argv, r);
    else if (!strcmp(c, "LOCAL_CANCEL")) cmd_local_cancel(argc, argv, r);
    else if (!strcmp(c, "GAME_CHECK")) cmd_game_check(argc, argv, r);
    else if (!strcmp(c, "GAME_PLACE")) cmd_game_place(argc, argv, r);
    else if (!strcmp(c, "GAME_ADD")) cmd_game_add(argc, argv, r);
    else if (!strcmp(c, "GAME_CONNECT")) cmd_game_connect(argc, argv, r);
    else if (!strcmp(c, "GAME_REMOVE")) cmd_game_remove(argc, argv, r);
    else if (!strcmp(c, "GAME_SOURCE")) cmd_game_source(argc, argv, r);
    else if (!strcmp(c, "GAMES")) cmd_games(r);
    else if (!strcmp(c, "UNINSTALL")) cmd_uninstall(argc, argv, r);
    else if (!strcmp(c, "LAUNCH")) cmd_launch(argc, argv, r);
    else if (!strcmp(c, "CLOSE")) cmd_close_game(r);
    else if (!strcmp(c, "USERS")) cmd_users(r);
    else if (!strcmp(c, "ACCOUNT")) cmd_account(argc, argv, r);
    else if (!strcmp(c, "REMOTEPLAY")) cmd_remoteplay(argc, argv, r);
    else if (!strcmp(c, "SIGNIN")) cmd_signin(argc, argv, r);
    else if (!strncmp(c, "DUMP_", 5)) cmd_dump(argc, argv, r);
    else if (!strcmp(c, "SAVES")) cmd_saves(argc, argv, r);
    else if (!strcmp(c, "SAVE_OPEN")) cmd_save_open(argc, argv, r);
    else if (!strcmp(c, "SAVE_CLOSE")) cmd_save_close(argc, argv, r);
    else if (!strcmp(c, "SAVE_STATUS")) cmd_save_status(r);
    else if (!strcmp(c, "SAVE_OWNER")) cmd_save_owner(argc, argv, r);
    else if (!strcmp(c, "SAVE_PUT")) cmd_save_put(argc, argv, r);
    else if (!strcmp(c, "DU")) cmd_du(argc, argv, r);
    else if (!strcmp(c, "PROCESSES")) cmd_processes(r);
    else if (!strcmp(c, "JUNK")) cmd_junk(r);
    else if (!strcmp(c, "JUNK_DELETE")) cmd_junk_delete(argc, argv, r);
    else if (!strcmp(c, "POWER")) cmd_power(argc, argv, r);
    else if (!strncmp(c, "CHEAT", 5)) cmd_cheats(argc, argv, r);
    else if (!strcmp(c, "FAN")) cmd_fan(argc, argv, r);
    else if (!strcmp(c, "TOAST")) cmd_toast(argc, argv, r);
    else if (!strcmp(c, "PAGE")) {
        if (argc == 1) page_status(r);
        else if (argc >= 3 && (!strcmp(argv[1], "tile") || !strcmp(argv[1], "lan"))) page_set_option(argv[1], argv[2], r);
        else reply_fail(r, "bad_request", "PAGE [tile|lan] [on|off]");
    }
    else if (!strcmp(c, "PAGE_LOG")) page_append_log(argc > 1 ? argv[1] : "", r);
    else if (!strcmp(c, "PAYLOAD_RUN")) page_payload_run(argc > 1 ? argv[1] : "", r);
    else if (!strcmp(c, "PKG_INFO")) cmd_pkg_info(argc, argv, r);
    else if (!strcmp(c, "STOP")) cmd_stop(argc, argv, r, stop);
    else if (files_dispatch(argc, argv, r)) { /* đã xử lý */ }
    else reply_fail(r, "unknown_command", "%.40s", c);
}

/* ── Kết nối ────────────────────────────────────────────────────────────── */

typedef struct {
    int  fd;
    char peer[INET_ADDRSTRLEN];
} client_t;

static void send_all(int fd, const char *data, size_t n) {
    while (n > 0) {
        ssize_t w = send(fd, data, n, 0);
        if (w < 0 && errno == EINTR) continue;
        if (w <= 0) return;
        data += w;
        n -= (size_t)w;
    }
}

static void *client_worker(void *arg) {
    client_t c = *(client_t *)arg;
    free(arg);
    name_thread("psvh-client");
    int yes = 1;
    struct timeval send_tv = { 15, 0 };
    setsockopt(c.fd, SOL_SOCKET, SO_SNDTIMEO, &send_tv, sizeof send_tv);
    setsockopt(c.fd, SOL_SOCKET, SO_KEEPALIVE, &yes, sizeof yes);
    setsockopt(c.fd, IPPROTO_TCP, TCP_NODELAY, &yes, sizeof yes);

    char *line = malloc(REQUEST_MAX + 1);
    size_t len = 0;
    size_t extra_off = 0;
    int complete = 0;
    uint64_t until = mono_ms() + REQUEST_MS;
    while (line && !complete && len < REQUEST_MAX) {
        uint64_t now = mono_ms();
        if (now >= until) break;
        struct pollfd p = { c.fd, POLLIN, 0 };
        if (poll(&p, 1, (int)(until - now)) <= 0) break;
        ssize_t n = recv(c.fd, line + len, REQUEST_MAX - len, 0);
        if (n <= 0) break;
        len += (size_t)n;
        line[len] = 0;
        char *end = strchr(line, '\n');
        if (end) {
            extra_off = (size_t)(end + 1 - line);
            *end = 0;
            if (end > line && end[-1] == '\r') end[-1] = 0;
            complete = 1;
        }
    }

    int stop = 0;
    if (complete && !files_try_stream_command(c.fd, line, (const uint8_t *)line + extra_off, len - extra_off)) {
        reply_t r;
        reply_init(&r);
        psvh_run_command(line, c.peer, &r, &stop, 0);
        reply_raw(&r, "\n");
        static const char no_memory[] = "ERR\terror=memory\tdetail=out of memory\n";
        if (r.oom || !r.buf) send_all(c.fd, no_memory, sizeof no_memory - 1);
        else send_all(c.fd, r.buf, r.len);
        reply_free(&r);
    }
    free(line);
    shutdown(c.fd, SHUT_WR);
    close(c.fd);
    if (stop) {
        plog("helper: stop accepted");
        psvh_request_stop();
    }
    __atomic_sub_fetch(&g_connections, 1, __ATOMIC_ACQ_REL);
    return NULL;
}

static int open_listener(void) {
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return -1;
    int yes = 1;
    setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof yes);
    struct sockaddr_in at;
    memset(&at, 0, sizeof at);
    at.sin_family = AF_INET;
    at.sin_addr.s_addr = htonl(INADDR_ANY);
    at.sin_port = htons((uint16_t)g_port);
    if (bind(fd, (struct sockaddr *)&at, sizeof at) != 0 || listen(fd, 16) != 0) {
        int e = errno;
        close(fd);
        errno = e;
        return -1;
    }
    /* Không chặn: kết nối bị huỷ giữa poll() và accept() không được làm đứng vòng lặp. */
    fcntl(fd, F_SETFL, fcntl(fd, F_GETFL, 0) | O_NONBLOCK);
    return fd;
}

/* ── Nhường chỗ giữa hai bản helper ─────────────────────────────────────── */

/* Mở một kết nối tới cổng của chính máy này; -1 khi không có ai nghe. */
static int dial_self(int port) {
    struct sockaddr_in to;
    struct timeval limit = { 4, 0 };
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return -1;
    memset(&to, 0, sizeof to);
    to.sin_family = AF_INET;
    to.sin_port = htons((uint16_t)port);
    to.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &limit, sizeof limit);
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &limit, sizeof limit);
    if (connect(fd, (struct sockaddr *)&to, sizeof to) != 0) { close(fd); return -1; }
    return fd;
}

/* Hỏi helper đang chạy một lệnh. 0 khi có câu trả lời, -1 khi không có ai hoặc nó im lặng. */
static int ask_running(const char *command, char *out, size_t cap) {
    int fd = dial_self(g_port);
    size_t len = 0;
    if (fd < 0) return -1;
    send_all(fd, command, strlen(command));
    while (len + 1 < cap) {
        ssize_t n = recv(fd, out + len, cap - 1 - len, 0);
        if (n <= 0) break;
        len += (size_t)n;
    }
    out[len] = 0;
    close(fd);
    return len ? 0 : -1;
}

/* Giá trị của "khoá=" trong một câu trả lời; chuỗi rỗng khi không có. */
static void reply_field(const char *line, const char *key, char *out, size_t cap) {
    size_t k = strlen(key), n = 0;
    out[0] = 0;
    for (const char *p = line; (p = strchr(p, '\t')) != NULL;) {
        p++;
        if (strncmp(p, key, k) == 0 && p[k] == '=') {
            for (p += k + 1; *p && *p != '\t' && *p != '\n' && n + 1 < cap;) out[n++] = *p++;
            out[n] = 0;
            return;
        }
    }
}

/* So hai phiên bản như ứng dụng (UpdateChecker.IsNewer): số trước, rồi bản chính thức mới hơn bản thử, "test10" mới hơn "test9". <0, 0 hoặc >0. */
static int version_order(const char *a, const char *b) {
    for (int i = 0; i < 4; i++) {
        long x = strtol(a, (char **)&a, 10), y = strtol(b, (char **)&b, 10);
        if (x != y) return x < y ? -1 : 1;
        if (*a == '.') a++;
        if (*b == '.') b++;
    }
    int test_a = *a == '-', test_b = *b == '-';
    if (test_a != test_b) return test_a ? -1 : 1;
    while (*a && *b) {
        if (*a >= '0' && *a <= '9' && *b >= '0' && *b <= '9') {
            long x = strtol(a, (char **)&a, 10), y = strtol(b, (char **)&b, 10);
            if (x != y) return x < y ? -1 : 1;
        } else {
            if (*a != *b) return *a < *b ? -1 : 1;
            a++;
            b++;
        }
    }
    return (*a != 0) - (*b != 0);
}

/* Phiên bản của chính bản này. Bản chạy trên máy tính đổi được bằng PSVH_VERSION_AS để thử việc bản mới thay bản cũ. */
static const char *own_version(void) {
#ifdef PSVH_HOST
    const char *as = getenv("PSVH_VERSION_AS");
    if (as && *as) return as;
#endif
    return PSVH_VERSION;
}

/* Các bản thử trước khi phát hành mang số của ứng dụng (3.5.0-test1 tới 4.0.0). Từ khi helper có số riêng, bắt đầu lại từ 1.0.0, mọi số kiểu đó đều cũ hơn. Cùng quy tắc với
 * HelperPayload.IsNewer trong ứng dụng. */
static int has_app_number(const char *v) { return strncmp(v, "3.5.0", 5) == 0 || strncmp(v, "4.0.0", 5) == 0; }
static int helper_order(const char *a, const char *b) {
    int x = has_app_number(a), y = has_app_number(b);
    return x != y ? y - x : version_order(a, b);
}

/* Có một helper khác đang chạy (mở tay từ Payload Manager, bản tự chạy sau jailbreak, hai máy tính cùng gửi). Mới hơn, hoặc đúng bản này: để yên nó. Cũ hơn: bảo nó dừng.
 * 0 = nó sẽ thoát, *pid là tiến trình phải đợi; 1 = không có ai; -1 = bản đang chạy ở lại. */
static int displace_running(int *pid) {
    char hello[1024], name[40], version[64], build[32], id[16];
    if (ask_running("HELLO\n", hello, sizeof hello) != 0) return 1;
    reply_field(hello, "name", name, sizeof name);
    reply_field(hello, "version", version, sizeof version);
    reply_field(hello, "build", build, sizeof build);
    reply_field(hello, "pid", id, sizeof id);
    if (strcmp(name, "psviethoa-helper") != 0) {
        plog("helper: port %d belongs to another program", g_port);
        return -1;
    }
    int order = helper_order(own_version(), version);
    if (order < 0 || (order == 0 && strcmp(build, PSVH_BUILD) == 0)) {
        plog("helper: %s is already running", version);
        return -1;
    }
    if (ask_running("STOP\n", hello, sizeof hello) != 0 || strncmp(hello, "OK", 2) != 0) {
        plog("helper: %s is busy and stays", version);
        return -1;
    }
    *pid = atoi(id);
    plog("helper: taking over from %s (pid %d)", version, *pid);
    return 0;
}

/* Lấy cổng điều khiển. Trước khi bản cũ thoát hẳn thì không làm gì khác: hai helper cùng đụng tới nhân máy một lúc có thể làm sập PS5. Cổng điều khiển của nó đóng ngay khi
 * nhận STOP, tiến trình thì có thể còn đợi một việc ghi hay một lời gọi Sony; cổng FTP chỉ đóng khi tiến trình kết thúc. */
static int claim_port(void) {
    uint64_t start = mono_ms(), quiet = 0;
    int old = 0, asked = 0;
    for (;;) {
        uint64_t now = mono_ms(), waited = now - start;
        int ftp = dial_self(g_ftp), held = ftp >= 0;
        if (held) { close(ftp); quiet = 0; }
        else if (!quiet) quiet = now;
        /* Một tiến trình đã thoát mà cha nó chưa dọn vẫn còn số hiệu, nên chỉ đợi số hiệu biến mất thêm vài giây. */
        if (!held && old > 0 && now - quiet < 3000 && kill(old, 0) == 0) held = 1;
        /* Cổng FTP do một chương trình lạ giữ thì không đợi mãi: helper vẫn chạy, chỉ thiếu FTP cho tới khi cổng trống. */
        if ((!held || waited > (asked ? 75000u : 5000u)) && (g_listener = open_listener()) >= 0) return 0;
        if (!asked) {
            int r = displace_running(&old);
            if (r < 0) return -1;
            asked = r == 0;
        }
        if (waited > (asked ? 80000u : 8000u)) {
            plog("helper: port %d is taken (%s)", g_port, strerror(errno));
            return -1;
        }
        nap_ms(250);
    }
}

/* 0 khi cổng nghe còn tốt, -1 khi accept hỏng kiểu không tự khỏi. */
static int accept_client(void) {
    struct sockaddr_in from;
    socklen_t n = sizeof from;
    int fd = accept(g_listener, (struct sockaddr *)&from, &n);
    if (fd < 0) {
        if (errno == EINTR || errno == EAGAIN || errno == ECONNABORTED) return 0;
        if (errno == 163) rest_note(30);
        return -1;
    }
    fcntl(fd, F_SETFL, fcntl(fd, F_GETFL, 0) & ~O_NONBLOCK);
    client_t *c = calloc(1, sizeof *c);
    pthread_t t;
    if (!c || __atomic_add_fetch(&g_connections, 1, __ATOMIC_ACQ_REL) > MAX_CONNECTIONS) {
        static const char full[] = "ERR\terror=too_many_connections\n";
        send_all(fd, full, sizeof full - 1);
        /* Đóng khi còn dữ liệu chưa đọc thì máy bên kia nhận RST và mất câu trả lời: đọc bỏ một nhịp ngắn trước. */
        shutdown(fd, SHUT_WR);
        struct pollfd p = { fd, POLLIN, 0 };
        char waste[512];
        for (int i = 0; i < 4 && poll(&p, 1, 50) > 0 && recv(fd, waste, sizeof waste, 0) > 0; i++) {}
        if (c) __atomic_sub_fetch(&g_connections, 1, __ATOMIC_ACQ_REL);
        free(c);
        close(fd);
        return 0;
    }
    c->fd = fd;
    inet_ntop(AF_INET, &from.sin_addr, c->peer, sizeof c->peer);
    if (start_thread(&t, client_worker, c) != 0) {
        __atomic_sub_fetch(&g_connections, 1, __ATOMIC_ACQ_REL);
        free(c);
        close(fd);
    }
    return 0;
}

/* Lệnh cài không bao giờ trả về thì giữ khoá Sony mãi mãi. Quá hạn thì kết thúc tiến trình; ứng dụng nạp lại helper ở lượt sau. Luồng này không lấy
 * khoá nào và không gọi Sony, và đóng cổng trước khi thoát để bản mới nghe được ngay. */
static void *watchdog(void *arg) {
    (void)arg;
    name_thread("psvh-watch");
    for (;;) {
        uint64_t since = install_inflight(NULL), ceiling = 0;
        install_inflight(&ceiling);
        if (since && since == install_inflight(NULL) && mono_ms() - since > ceiling) {
            static const char msg[] = "helper: the install call never returned; exiting\n";
            (void)!write(g_log_fd, msg, sizeof msg - 1);
            if (g_listener >= 0) close(g_listener);
            dump_before_exit();
            _exit(3);
        }
        nap_ms(5000);
    }
    return NULL;
}

static void open_log(void) {
    static const char path[] = PSVH_DATA "/helper.log";
    struct stat st;
    mkdir(PSVH_HOME, 0777);
    mkdir(PSVH_DATA, 0777);
    mkdir(PSVH_DATA "/inbox", 0777);
    int flags = O_WRONLY | O_CREAT | O_APPEND | (stat(path, &st) == 0 && st.st_size > 512 * 1024 ? O_TRUNC : 0);
    int fd = open(path, flags, 0644);
    if (fd >= 0) {
        dup2(fd, 1);
        dup2(fd, 2);
        close(fd);
    }
    setvbuf(stdout, NULL, _IOLBF, 0);
    setvbuf(stderr, NULL, _IOLBF, 0);
    g_log_fd = 2;
}

int main(void) {
    /* SIGPIPE bị chặn ở mọi luồng (luồng mới thừa hưởng) và bị bỏ qua ở mức tiến trình: ghi vào kết nối đã đóng chỉ trả về EPIPE. Riêng lúc gắn save,
     * Sony đòi SIGPIPE ở mặc định; chỉ luồng gọi mở chặn (saves.c), các luồng khác vẫn an toàn. */
    sigset_t pipe_only;
    sigemptyset(&pipe_only);
    sigaddset(&pipe_only, SIGPIPE);
    pthread_sigmask(SIG_BLOCK, &pipe_only, NULL);
    signal(SIGPIPE, SIG_IGN);

#ifdef PSVH_HOST
    if (getenv("PSVH_PORT")) g_port = atoi(getenv("PSVH_PORT"));
    if (getenv("PSVH_FTP_PORT")) g_ftp = atoi(getenv("PSVH_FTP_PORT"));
#endif
    /* Tên tiến trình mặc định là "payload.elf"; vài loader dừng mọi thứ mang tên đó khi nạp payload mới. */
    name_thread("psviethoa-helper");
    open_log();
    plog("=== %s start ===", psvh_banner);

    if (claim_port() != 0) return 0;

    if (creds_escalate() != 0) plog("helper: not every privilege could be raised");
    dump_start();
    files_init();
    saves_start();
    install_start_init();
    page_start();
    tile_start();
    games_start();
    cheats_start();
    ftp_start(g_ftp);
    pthread_t dog;
    start_thread(&dog, watchdog, NULL);
    toast("PSVIETHOA Helper %s", PSVH_VERSION);

    uint64_t broken_since = 0;
    while (!__atomic_load_n(&g_stop, __ATOMIC_ACQUIRE)) {
        struct pollfd p = { g_listener, POLLIN, 0 };
        int n = poll(&p, 1, 250);
        rest_tick();
        int broken = n < 0 ? errno != EINTR : n > 0 && (!(p.revents & POLLIN) || accept_client() != 0);
        if (broken) {
            /* Chế độ nghỉ làm hỏng cổng nghe: poll báo lỗi, hoặc báo có kết nối mà accept luôn trả lỗi lạ của Sony (163). Hỏng liên tục 5 giây thì mở lại. */
            if (!broken_since) broken_since = mono_ms();
            if (mono_ms() - broken_since > 5000) {
                plog("helper: listener broken, reopening");
                close(g_listener);
                while ((g_listener = open_listener()) < 0 && !__atomic_load_n(&g_stop, __ATOMIC_ACQUIRE)) nap_ms(500);
                broken_since = 0;
            }
            nap_ms(100);
        } else {
            broken_since = 0;
        }
    }
    close(g_listener);
    page_stop();
    cheats_stop();
    remoteplay_stop();
    dump_quiesce(20000);
    /* Thoát giữa một lệnh Sony có thể làm treo dịch vụ của máy, và giữa lúc ghi save thì để lại dở dang: đợi cả hai xong rồi giữ khoá tới khi thoát. */
    saves_quiesce(20000);
    games_quiesce(20000);
    if (sony_enter(10000) != 0) plog("helper: a console call was still running");
    plog("helper: stopped");
    dump_before_exit();
    _exit(0);
}
