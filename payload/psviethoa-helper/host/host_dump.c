/* Phần giả lập cho DUMP_*: dữ liệu của game hiện ra khi game mở và biến mất khi nó đóng, tệp chạy "mã hoá" và nhân giải được nó, phần của gói không có trên máy,
 * mất điện và game tự đóng giữa chừng.
 *
 *   $PSVH_ROOT/sim/<mã game>/pfsmnt/…  những thư mục máy gắn vào /mnt/sandbox/pfsmnt khi game này chạy (<mã>-app0, <mã>-patch0, <mã>-app0-nest, …-ac)
 * "Mã hoá" ở đây là đảo từng byte với 0x5A, cờ trong bảng đoạn như tệp thật.
 * Biến môi trường: PSVH_FW (từ 14.00 thì đọc trang mã là sập máy), PSVH_DUMP_ABSENT (đuôi đường dẫn, cách nhau bằng dấu phẩy: tệp có tên mà không có dữ liệu),
 * PSVH_DUMP_LATE (như trên nhưng chỉ lộ ra lúc chép), PSVH_DUMP_DIE (mất điện sau chừng này MB), PSVH_DUMP_CLOSE (game tự đóng sau chừng này MB),
 * PSVH_DUMP_SLOW (ms mỗi lần đọc), PSVH_DUMP_SMALL (từ cỡ này một tệp được ghi vào sổ). SPDX-License-Identifier: GPL-3.0-or-later */
#define PSVH_HOST_RAW 1
#include "host.h"
#include "ps5/kernel.h"
#include "../third_party/ps5upload-dump/include/app_dump.h"
#include "../third_party/ps5upload-dump/include/app_dump_int.h"

#include <errno.h>
#include <string.h>

#define AD_ENOBLK 0x5f

static uint64_t g_read;
static int g_closed_once;

int sceSystemServiceKillApp(int id, int a, int b, int c);

/* Gắn dữ liệu của game vừa mở, bỏ của game vừa đóng. */
void host_dump_running(const char *id) {
    char dir[2048], name[2048], to[2048];
    snprintf(dir, sizeof dir, "%s", host_path("/mnt/sandbox/pfsmnt"));
    DIR *d = opendir(dir);
    for (struct dirent *e; d && (e = readdir(d)) != NULL;) {
        struct stat st;
        snprintf(name, sizeof name, "%s/%s", dir, e->d_name);
        if (lstat(name, &st) == 0 && S_ISLNK(st.st_mode)) unlink(name);
    }
    if (d) closedir(d);
    if (!id || !id[0]) return;
    snprintf(to, sizeof to, "/sim/%s/pfsmnt", id);
    snprintf(to, sizeof to, "%s", host_path(to));
    if ((d = opendir(to)) == NULL) return;
    snprintf(name, sizeof name, "%s", host_path("/mnt/sandbox"));
    mkdir(name, 0777);
    mkdir(dir, 0777);
    for (struct dirent *e; (e = readdir(d)) != NULL;) {
        char target[4200], at[4200];
        if (e->d_name[0] == '.') continue;
        snprintf(target, sizeof target, "%s/%s", to, e->d_name);
        snprintf(at, sizeof at, "%s/%s", dir, e->d_name);
        symlink(target, at);
    }
    closedir(d);
}

static int listed(const char *var, const char *path) {
    char all[2048], *rest = all, *one;
    const char *v = getenv(var);
    if (!v) return 0;
    snprintf(all, sizeof all, "%s", v);
    while ((one = strsep(&rest, ",")) != NULL) {
        size_t n = strlen(one), p = strlen(path);
        if (n && p >= n && !strcmp(path + p - n, one)) return 1;
    }
    return 0;
}

static int absent(const char *path, uint64_t size) { return size != 0 && listed("PSVH_DUMP_ABSENT", path); }

static ssize_t slow_pread(int fd, void *buf, size_t n, off_t off) {
    const char *die = getenv("PSVH_DUMP_DIE"), *close_at = getenv("PSVH_DUMP_CLOSE"), *slow = getenv("PSVH_DUMP_SLOW");
    char path[1100];
    if (getenv("PSVH_DUMP_LATE") && fcntl(fd, F_GETPATH, path) == 0 && off + (off_t)n > 4096 && listed("PSVH_DUMP_LATE", path)) {
        errno = AD_ENOBLK;
        return -1;
    }
    if (slow) usleep((useconds_t)atoi(slow) * 1000);
    ssize_t got = pread(fd, buf, n, off);
    if (got > 0) g_read += (uint64_t)got;
    if (die && g_read > strtoull(die, NULL, 10) << 20) _exit(9);
    if (close_at && !g_closed_once && g_read > strtoull(close_at, NULL, 10) << 20) {
        g_closed_once = 1;
        sceSystemServiceKillApp(0x60000007, -1, 0, 0);
        host_dump_running("");
        errno = ENXIO;
        return -1;
    }
    return got;
}

static uint32_t firmware(void) { return kernel_get_fw_version(); }
static int supported(void) { return firmware() < 0x14000000u; }

static int fake_decrypt(int in, int out, int (*cancelled)(void *), void *arg) {
    uint8_t head[32], row[32], buf[4096];
    ad_ehdr_t eh;
    ad_phdr_t ph;
    if (!supported()) {
        fprintf(stderr, "[kernel] PANIC: a code page was read\n");
        _exit(13);
    }
    if (cancelled && cancelled(arg)) return APP_DUMP_SELF_CANCELLED;
    if (pread(in, head, 32, 0) != 32) return APP_DUMP_SELF_FAILED;
    unsigned rows = head[24] | head[25] << 8;
    if (rows == 0 || rows > 4096) return APP_DUMP_SELF_FAILED;
    off_t elf = 32 + rows * 32;
    if (pread(in, &eh, sizeof eh, elf) != sizeof eh || memcmp(eh.e_ident, "\177ELF", 4)) return APP_DUMP_SELF_FAILED;
    if (eh.e_phnum == 0 || eh.e_phnum > 256) return APP_DUMP_SELF_FAILED;
    if (pwrite(out, &eh, sizeof eh, 0) != sizeof eh) return APP_DUMP_SELF_FAILED;
    for (int i = 0; i < eh.e_phnum; i++) {
        int found = 0;
        if (cancelled && cancelled(arg)) return APP_DUMP_SELF_CANCELLED;
        if (pread(in, &ph, sizeof ph, elf + (off_t)sizeof eh + i * (off_t)sizeof ph) != sizeof ph) return APP_DUMP_SELF_FAILED;
        if (pwrite(out, &ph, sizeof ph, (off_t)sizeof eh + i * (off_t)sizeof ph) != sizeof ph) return APP_DUMP_SELF_FAILED;
        for (unsigned k = 0; k < rows; k++) {
            uint64_t at;
            if (pread(in, row, 32, 32 + k * 32) != 32) return APP_DUMP_SELF_FAILED;
            if (!(row[1] & 8) || (row[2] >> 4 | row[3] << 4 | (row[4] & 15) << 12) != i) continue;   /* has_blocks, segment_index */
            found = 1;
            memcpy(&at, row + 8, 8);
            for (uint64_t done = 0; done < ph.p_filesz;) {
                if (cancelled && cancelled(arg)) return APP_DUMP_SELF_CANCELLED;
                size_t n = ph.p_filesz - done > sizeof buf ? sizeof buf : (size_t)(ph.p_filesz - done);
                if (pread(in, buf, n, (off_t)(at + done)) != (ssize_t)n) return APP_DUMP_SELF_FAILED;
                if (row[0] & 2) for (size_t b = 0; b < n; b++) buf[b] ^= 0x5A;
                if (pwrite(out, buf, n, (off_t)(ph.p_offset + done)) != (ssize_t)n) return APP_DUMP_SELF_FAILED;
                done += n;
            }
        }
        if (ph.p_type == AD_PT_LOAD && ph.p_filesz > 0 && !found) return APP_DUMP_SELF_FAILED;
    }
    return APP_DUMP_SELF_OK;
}

/* Máy chủ FTP xin nhân gắn một đoạn đã giải của tệp SELF (ftpsrv/self.h). */
#include "../third_party/ftpsrv/self.h"
#include <sys/mman.h>
void *self_map_segment(int fd, const Elf64_Phdr *phdr, size_t ind) {
    uint8_t head[32], row[32];
    if (!supported()) {
        fprintf(stderr, "[kernel] PANIC: a code page was read over FTP\n");
        _exit(13);
    }
    void *m = mmap(NULL, phdr->p_filesz, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON, -1, 0);
    if (m == MAP_FAILED || pread(fd, head, 32, 0) != 32) return MAP_FAILED;
    unsigned rows = head[24] | head[25] << 8;
    for (unsigned k = 0; k < rows; k++) {
        uint64_t at;
        if (pread(fd, row, 32, 32 + k * 32) != 32) break;
        if (!(row[1] & 8) || (size_t)(row[2] >> 4 | row[3] << 4 | (row[4] & 15) << 12) != ind) continue;
        memcpy(&at, row + 8, 8);
        if (pread(fd, m, phdr->p_filesz, (off_t)at) != (ssize_t)phdr->p_filesz) break;
        if (row[0] & 2) for (uint64_t b = 0; b < phdr->p_filesz; b++) ((uint8_t *)m)[b] ^= 0x5A;
        return m;
    }
    munmap(m, phdr->p_filesz);
    errno = EIO;
    return MAP_FAILED;
}

__attribute__((constructor)) static void setup(void) {
    app_dump_platform.fw_version = firmware;
    app_dump_platform.decrypt_supported = supported;
    app_dump_platform.decrypt_self = fake_decrypt;
    app_dump_absent = absent;
    ad_pread = slow_pread;
    if (getenv("PSVH_DUMP_SMALL")) ad_jn_small = strtoull(getenv("PSVH_DUMP_SMALL"), NULL, 10);
    if (getenv("PSVH_DUMP_BATCH")) ad_jn_batch_bytes = strtoull(getenv("PSVH_DUMP_BATCH"), NULL, 10);
}
