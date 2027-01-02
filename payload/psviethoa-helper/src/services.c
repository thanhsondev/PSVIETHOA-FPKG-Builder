/* Máy chủ FTP kèm trong helper: ftpsrv của John Törnblom, giữ nguyên mã nguồn. Makefile đổi tên vài hàm trong srv.c và cmd.c thành các hàm dưới đây.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"

#include <netinet/in.h>
#include <netinet/tcp.h>
#include <string.h>
#include <sys/socket.h>

#include "../third_party/ftpsrv/cmd.h"
#include "../third_party/ftpsrv/self.h"
#include "../third_party/ftpsrv/srv.h"

static int g_ftp_port;

/* SITE KILL của ftpsrv kết thúc cả tiến trình; ở đây tiến trình là của helper, nên chỉ đóng phiên FTP này. */
int psvh_ftp_kill(ftp_env_t *env, const char *arg);
int psvh_ftp_kill(ftp_env_t *env, const char *arg) {
    (void)env; (void)arg;
    return -1;
}

/* Một trang web mở trên bất kỳ máy nào trong nhà có thể gửi yêu cầu HTTP tới cổng FTP; ftpsrv bỏ qua dòng lạ rồi chạy tiếp, nên các dòng trong thân yêu cầu
 * thành lệnh thật (DELE…). Dòng đầu của HTTP là lệnh lạ có " HTTP/": đóng kết nối ngay. */
int psvh_ftp_unknown(ftp_env_t *env, const char *arg);
int psvh_ftp_unknown(ftp_env_t *env, const char *arg) {
    if (strstr(arg, " HTTP/") || strncmp(arg, "HTTP/", 5) == 0) {
        plog("ftp: a web request was refused");
        return -1;
    }
    return ftp_cmd_unknown(env, arg);
}

/* Tải một tệp chạy qua FTP thì ftpsrv giải mã nó trước khi gửi. Firmware không giải được (14.00 trở lên: đọc là sập máy) thì coi như tệp thường, gửi nguyên. */
int psvh_self_is_valid(const char *path);
int psvh_self_is_valid(const char *path) { return dump_can_decrypt() ? self_is_valid(path) : 0; }
size_t psvh_self_get_elfsize(const char *path);
size_t psvh_self_get_elfsize(const char *path) { return dump_can_decrypt() ? self_get_elfsize(path) : 0; }

/* Máy tính ngủ hoặc rút mạng thì phiên FTP không bao giờ thấy kết nối đóng: keepalive kết thúc nó sau vài phút thay vì giữ luồng và bộ đệm mãi. */
int psvh_ftp_accept(int listener, struct sockaddr *from, socklen_t *n);
int psvh_ftp_accept(int listener, struct sockaddr *from, socklen_t *n) {
    int fd = accept(listener, from, n), yes = 1;
    if (fd >= 0) setsockopt(fd, SOL_SOCKET, SO_KEEPALIVE, &yes, sizeof yes);
#ifdef TCP_KEEPIDLE
    int idle = 60, every = 15;
    if (fd >= 0) {
        setsockopt(fd, IPPROTO_TCP, TCP_KEEPIDLE, &idle, sizeof idle);
        setsockopt(fd, IPPROTO_TCP, TCP_KEEPINTVL, &every, sizeof every);
    }
#endif
    return fd;
}

/* Luồng của mỗi phiên FTP: ngăn xếp mặc định của PS5 chỉ có 64 KiB, mà gửi một tệp chạy thì luồng này phải giải mã nó. */
int psvh_ftp_thread(pthread_t *t, const pthread_attr_t *attr, void *(*fn)(void *), void *arg);
int psvh_ftp_thread(pthread_t *t, const pthread_attr_t *attr, void *(*fn)(void *), void *arg) {
    pthread_attr_t big;
    (void)attr;
    pthread_attr_init(&big);
    pthread_attr_setstacksize(&big, 512 * 1024);
    int rc = pthread_create(t, &big, fn, arg);
    pthread_attr_destroy(&big);
    return rc;
}

static void *ftp_worker(void *arg) {
    (void)arg;
    name_thread("psvh-ftp");
    for (;;) {
        /* Trả về khi máy chưa có địa chỉ mạng hoặc cổng hỏng sau chế độ nghỉ: thử lại như main() của ftpsrv. */
        ftp_serve((uint16_t)g_ftp_port, 0);
        nap_ms(3000);
    }
    return NULL;
}

void ftp_start(int port) {
    pthread_t t;
    g_ftp_port = port;
    if (start_thread(&t, ftp_worker, NULL) != 0) plog("ftp: thread not started");
}
