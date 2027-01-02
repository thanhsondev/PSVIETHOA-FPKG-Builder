/* Bản chạy trên máy tính của helper (make host): cùng mã nguồn, chỉ thay thư viện Sony bằng bản giả lập và đặt mọi đường dẫn của PS5 dưới một thư mục
 * ($PSVH_ROOT). Tệp này được nạp sẵn (-include) trước mọi tệp nguồn. Chỉ dùng để test; không có trong ELF.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_HOST_H
#define PSVH_HOST_H

#define _DARWIN_C_SOURCE 1
#include <dirent.h>
#include <dlfcn.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/statvfs.h>
#include <sys/time.h>
#include <sys/types.h>
#include <sys/uio.h>
#include <unistd.h>
#include <sqlite3.h>

/* "/user/home" → "$PSVH_ROOT/user/home". Bộ đệm riêng theo luồng, dùng được bốn đường dẫn cùng lúc. */
const char *host_path(const char *path);
int host_is_mounted(const char *path);
int host_rename(const char *from, const char *to);
int host_unlink(const char *path);
int host_accept(int fd, struct sockaddr *from, socklen_t *n);
int host_stat(const char *path, struct stat *st);
int host_lstat(const char *path, struct stat *st);
int host_statfs(const char *path, struct statfs *sf);
int host_statvfs(const char *path, struct statvfs *sf);
int host_chmod(const char *path, mode_t mode);
ssize_t host_readlink(const char *path, char *buf, size_t cap);
int host_symlink(const char *target, const char *linkpath);
int host_utimes(const char *path, const struct timeval times[2]);
char *host_realpath(const char *path, char *resolved);

/* host_games.c: bảng gắn, ảnh đĩa, ô game. */
const char *host_through_mounts(const char *path, char *buf, size_t cap);
void host_name_mount(const char *path, struct statfs *sf);
int host_mkdir(const char *path, mode_t mode);
int host_game_mounts(struct statfs *out, int cap);
int host_nmount(struct iovec *v, unsigned n, int flags);
int host_unmount(const char *path, int flags);
void *host_dlsym(void *handle, const char *name);
void host_app_row(const char *id, int there);
long host_task_add(const char *content, unsigned long long total);
void host_task_loaded(long item);
void host_task_closed(long item);
void host_task_failed(long item, unsigned code);
void host_task_dropped(long item);
long host_task_open(const char *title);
void host_tile_call(const char *operation, const char *id);
int host_before_uninstall(const char *id, int *rc);
int host_other_processes(char (*names)[24], int cap);
const char *host_running_title(void);
/* host_dump.c: dữ liệu của game đang chạy hiện ở /mnt/sandbox/pfsmnt. */
void host_dump_running(const char *id);

#ifndef PSVH_HOST_RAW
#define nmount(v, n, f)         host_nmount(v, n, f)
#define unmount(p, f)           host_unmount(p, f)
#define dlsym(h, n)             host_dlsym(h, n)
#define open(p, ...)            open(host_path(p), __VA_ARGS__)
#define opendir(p)              opendir(host_path(p))
#define stat(p, b)              host_stat(p, b)
#define lstat(p, b)             host_lstat(p, b)
#define statfs(p, b)            host_statfs(p, b)
#define statvfs(p, b)           host_statvfs(p, b)
#define mkdir(p, m)             host_mkdir(p, m)
#define access(p, m)            access(host_path(p), m)
#define rmdir(p)                rmdir(host_path(p))
#define unlink(p)               host_unlink(p)
#define remove(p)               remove(host_path(p))
#define rename(a, b)            host_rename(a, b)
#ifdef PSVH_FTP_SRV
int psvh_ftp_accept(int fd, struct sockaddr *from, socklen_t *n);
#define accept(f, a, n)         psvh_ftp_accept(f, a, n)
#else
#define accept(f, a, n)         host_accept(f, a, n)
#endif
#define chmod(p, m)             host_chmod(p, m)
#define readlink(p, b, s)       host_readlink(p, b, s)
#define symlink(t, p)           host_symlink(t, p)
#define utimes(p, t)            host_utimes(p, t)
#define realpath(p, r)          host_realpath(p, r)
#define sqlite3_open_v2(p, ...) sqlite3_open_v2(host_path(p), __VA_ARGS__)
#endif

#ifdef __APPLE__
#define st_mtim st_mtimespec
#endif

#endif
