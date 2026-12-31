/* Truyền tệp tốc độ cao trực tiếp trên cổng điều khiển: PUT, PUT_BATCH, PUT_CLEAN, GET, GET_BATCH.
 *
 * Dùng hai luồng tách biệt (nhận mạng / ghi đĩa cho PUT; đọc đĩa / gửi mạng cho GET) qua bộ đệm vòng lớn trên heap (8 × 1 MiB),
 * cửa sổ socket 4 MiB, fsync mỗi 32 MiB và giữ tệp dở kèm cỡ + mtime của nguồn để nối lại đúng bản gốc.
 * Tham khảo thiết kế đường ống hai luồng và kích cỡ bộ đệm từ ps5upload (payload/smb/smbd_copy.c, src/webui_files.c), GPL-3.0-or-later.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "files.h"

#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <unistd.h>

#define RING_SLOTS      8
#define RING_SLOT_SIZE  (1024u * 1024u)
#define PIPE_THRESHOLD  (512u * 1024u)
#define XFER_IDLE_MS    30000u
#define BATCH_MAX_FILES 100000L

static unsigned g_batch_seq = 1;

static void xfer_send_err(int fd, const char *code, const char *fmt, ...) {
    reply_t r;
    reply_init(&r);
    char msg[512];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(msg, sizeof msg, fmt, ap);
    va_end(ap);
    reply_fail(&r, code, "%s", msg);
    reply_raw(&r, "\n");
    if (r.buf && !r.oom) (void)files_send_all(fd, r.buf, r.len);
    reply_free(&r);
}

static void xfer_send_no_space(int fd, uint64_t need, uint64_t avail) {
    reply_t r;
    reply_init(&r);
    reply_fail(&r, "no_space", "need %llu bytes, free %llu bytes",
               (unsigned long long)need, (unsigned long long)avail);
    reply_int(&r, "need", (long long)need);
    reply_int(&r, "free", (long long)avail);
    reply_int(&r, "missing", (long long)(need > avail ? need - avail : 0));
    reply_raw(&r, "\n");
    if (r.buf && !r.oom) (void)files_send_all(fd, r.buf, r.len);
    reply_free(&r);
}

/* ── Bộ đệm vòng cho đường ống hai luồng ────────────────────────────────── */

typedef struct {
    uint8_t        *slots[RING_SLOTS];
    size_t          lens[RING_SLOTS];
    int             head;
    int             tail;
    int             count;
    int             eof;       /* luồng sản xuất đã kết thúc */
    int             prod_err;  /* lỗi bên luồng sản xuất (mạng hoặc đọc đĩa) */
    int             cons_err;  /* errno bên luồng tiêu thụ (ghi đĩa hoặc gửi mạng) */
    int             stop;      /* luồng tiêu thụ yêu cầu dừng sớm */
    int             file_fd;
    uint64_t        offset;
    uint64_t        total;
    pthread_mutex_t mu;
    pthread_cond_t  cv;
} xfer_ring_t;

static int ring_init(xfer_ring_t *r) {
    memset(r, 0, sizeof *r);
    for (int i = 0; i < RING_SLOTS; i++) {
        r->slots[i] = malloc(RING_SLOT_SIZE);
        if (!r->slots[i]) {
            for (int k = 0; k < i; k++) free(r->slots[k]);
            return -1;
        }
    }
    pthread_mutex_init(&r->mu, NULL);
    pthread_cond_init(&r->cv, NULL);
    return 0;
}

static void ring_destroy(xfer_ring_t *r) {
    for (int i = 0; i < RING_SLOTS; i++) free(r->slots[i]);
    pthread_cond_destroy(&r->cv);
    pthread_mutex_destroy(&r->mu);
}

static int write_all_fd(int fd, const uint8_t *p, size_t n) {
    while (n > 0) {
        ssize_t w = write(fd, p, n);
        if (w < 0 && errno == EINTR) continue;
        if (w <= 0) return w < 0 ? errno : EIO;
        p += w;
        n -= (size_t)w;
    }
    return 0;
}

/* Luồng ghi đĩa cho PUT: lấy từng khối 1 MiB từ bộ đệm vòng, ghi ra đĩa và fsync mỗi 32 MiB. */
static void *put_writer_thread(void *arg) {
    xfer_ring_t *r = (xfer_ring_t *)arg;
    name_thread("psvh-putw");
    uint64_t since_sync = 0;
#ifdef PSVH_HOST
    int die_mid = getenv("PSVH_DIE_AT") && strcmp(getenv("PSVH_DIE_AT"), "put_mid") == 0;
    uint64_t written_total = 0;
#endif

    for (;;) {
        pthread_mutex_lock(&r->mu);
        while (r->count == 0 && !r->eof) pthread_cond_wait(&r->cv, &r->mu);
        if (r->count == 0 && r->eof) {
            pthread_mutex_unlock(&r->mu);
            break;
        }
        int idx = r->head;
        size_t len = r->lens[idx];
        pthread_mutex_unlock(&r->mu);

        int err = write_all_fd(r->file_fd, r->slots[idx], len);
        if (err == 0) {
            since_sync += len;
#ifdef PSVH_HOST
            written_total += len;
            if (die_mid && written_total >= RING_SLOT_SIZE) _exit(9);
#endif
            if (since_sync >= FILES_FSYNC_EVERY) {
                if (files_fsync_fd(r->file_fd) != 0) err = errno;
                since_sync = 0;
            }
        }

        pthread_mutex_lock(&r->mu);
        r->head = (r->head + 1) % RING_SLOTS;
        r->count--;
        if (err != 0) {
            r->cons_err = err;
            r->stop = 1;
            pthread_cond_signal(&r->cv);
            pthread_mutex_unlock(&r->mu);
            break;
        }
        pthread_cond_signal(&r->cv);
        pthread_mutex_unlock(&r->mu);
    }
    return NULL;
}

/* Dọn các tệp .psvh-part.* cũ cùng tên gốc (từ phiên bản nguồn cũ đã đổi cỡ/mtime). */
static void sweep_old_parts(const char *target, const char *keep_part) {
    char *dir = malloc(FILES_PATH_MAX);
    char *full = malloc(FILES_PATH_MAX);
    if (!dir || !full) {
        free(dir); free(full);
        return;
    }
    files_parent_dir(target, dir, FILES_PATH_MAX);
    const char *base = files_base_name(target);
    char prefix[280];
    int plen = snprintf(prefix, sizeof prefix, ".%s.psvh-part.", base);
    const char *keep_base = keep_part ? files_base_name(keep_part) : "";
    DIR *d = (plen > 0 && plen < 250) ? opendir(dir) : NULL;
    struct dirent *e;
    while (d && (e = readdir(d)) != NULL) {
        if (strncmp(e->d_name, prefix, (size_t)plen) != 0) continue;
        if (strcmp(e->d_name, keep_base) == 0) continue;
        if (files_join(dir, e->d_name, full, FILES_PATH_MAX) == 0) (void)unlink(full);
    }
    if (d) closedir(d);
    free(dir);
    free(full);
}

static int ensure_rel_parents(const char *base_dir, const char *full_path, char *cached_dir, size_t cached_cap) {
    char *parent = malloc(FILES_PATH_MAX);
    if (!parent) return -1;
    files_parent_dir(full_path, parent, FILES_PATH_MAX);
    if (cached_dir && cached_dir[0] && strcmp(parent, cached_dir) == 0) {
        free(parent);
        return 0;
    }
    size_t blen = strlen(base_dir);
    if (strlen(parent) <= blen) {
        if (cached_dir) snprintf(cached_dir, cached_cap, "%s", parent);
        free(parent);
        return 0;
    }
    for (char *p = parent + blen + 1; *p; p++) {
        if (*p != '/') continue;
        *p = '\0';
        if (mkdir(parent, 0777) != 0 && errno != EEXIST) {
            int e = errno;
            free(parent);
            errno = e;
            return -1;
        }
        *p = '/';
    }
    if (mkdir(parent, 0777) != 0 && errno != EEXIST) {
        int e = errno;
        free(parent);
        errno = e;
        return -1;
    }
    if (cached_dir) snprintf(cached_dir, cached_cap, "%s", parent);
    free(parent);
    return 0;
}

/* PUT <đường dẫn> <cỡ> <mtime> <quyền bát phân> <replace|skip|keep> */
static void handle_put(int fd, int argc, char **argv, const uint8_t *extra, size_t extra_len) {
    char *target = malloc(FILES_PATH_MAX);
    char *resolved = malloc(FILES_PATH_MAX);
    char *part = malloc(FILES_PATH_MAX);
    char *parent = malloc(FILES_PATH_MAX);
    if (!target || !resolved || !part || !parent) {
        free(target); free(resolved); free(part); free(parent);
        xfer_send_err(fd, "memory", "out of memory");
        return;
    }
    conflict_t conflict = CONFLICT_REPLACE;
    if (argc < 6 || files_normalize_path(argv[1], target, FILES_PATH_MAX) != 0 ||
        files_parse_conflict(argv[5], &conflict) != 0) {
        free(target); free(resolved); free(part); free(parent);
        xfer_send_err(fd, "bad_request", "PUT <path> <size> <mtime> <mode> <replace|skip|keep>");
        return;
    }
    if (!files_can_write(target) || files_is_root(target) || argv[1][strlen(argv[1]) - 1] == '/') {
        free(target); free(resolved); free(part); free(parent);
        xfer_send_err(fd, "protected", "cannot write to %s", argv[1]);
        return;
    }
    uint64_t size = strtoull(argv[2], NULL, 10);
    int64_t mtime = (int64_t)strtoll(argv[3], NULL, 10);
    unsigned long mode = strtoul(argv[4], NULL, 8);
    if (mode == 0 || mode > 07777ul) mode = 0644;

    snprintf(resolved, FILES_PATH_MAX, "%s", target);
    struct stat st;
    if (lstat(target, &st) == 0) {
        if (conflict == CONFLICT_SKIP) {
            reply_t r;
            reply_init(&r);
            reply_raw(&r, "OK");
            reply_int(&r, "skipped", 1);
            reply_str(&r, "path", target);
            reply_raw(&r, "\n");
            (void)files_send_all(fd, r.buf, r.len);
            reply_free(&r);
            free(target); free(resolved); free(part); free(parent);
            return;
        }
        if (conflict == CONFLICT_KEEP) {
            files_parent_dir(target, parent, FILES_PATH_MAX);
            if (files_unique_path(parent, files_base_name(target), 0, resolved, FILES_PATH_MAX) != 0) {
                free(target); free(resolved); free(part); free(parent);
                xfer_send_err(fd, "exists", "cannot pick unique name");
                return;
            }
        } else if (S_ISDIR(st.st_mode)) {
            free(target); free(resolved); free(part); free(parent);
            xfer_send_err(fd, "is_dir", "destination is a folder");
            return;
        }
    }

    if (files_part_path(resolved, size, mtime, part, FILES_PATH_MAX) != 0) {
        free(target); free(resolved); free(part); free(parent);
        xfer_send_err(fd, "bad_path", "destination path too long");
        return;
    }

    /* Đảm bảo thư mục cha tồn tại. */
    files_parent_dir(resolved, parent, FILES_PATH_MAX);
    struct stat pst;
    if (stat(parent, &pst) != 0 || !S_ISDIR(pst.st_mode)) {
        free(target); free(resolved); free(part); free(parent);
        xfer_send_err(fd, "missing", "parent folder does not exist");
        return;
    }

    /* Nối lại từ tệp dở nếu trùng đúng (size, mtime). */
    uint64_t offset = 0;
    struct stat part_st;
    if (lstat(part, &part_st) == 0 && S_ISREG(part_st.st_mode) && part_st.st_size > 0 && (uint64_t)part_st.st_size <= size) {
        offset = (uint64_t)part_st.st_size;
    }

    /* Kiểm tra dung lượng trống cho phần còn lại. */
    uint64_t remaining = size - offset;
    if (remaining > 0) {
        struct statfs sf;
        if (statfs(parent, &sf) == 0 && sf.f_bsize > 0) {
            uint64_t avail = sf.f_bavail > 0 ? (uint64_t)sf.f_bavail * (uint64_t)sf.f_bsize : 0;
            if (remaining > avail) {
                free(target); free(resolved); free(part); free(parent);
                xfer_send_no_space(fd, remaining, avail);
                return;
            }
        }
    }

    int oflags = O_WRONLY | O_CREAT | O_NOFOLLOW | (offset == 0 ? O_TRUNC : 0);
    int out_fd = open(part, oflags, 0644);
    if (out_fd < 0) {
        int e = errno;
        free(target); free(resolved); free(part); free(parent);
        xfer_send_err(fd, files_errno_code(e), "%s", strerror(e));
        return;
    }
    if (offset > 0 && lseek(out_fd, (off_t)offset, SEEK_SET) < 0) {
        int e = errno;
        close(out_fd);
        free(target); free(resolved); free(part); free(parent);
        xfer_send_err(fd, files_errno_code(e), "%s", strerror(e));
        return;
    }

    /* Xoá tệp dở cũ của nguồn trước (khác cỡ/mtime) để không chiếm ổ đĩa. */
    sweep_old_parts(resolved, part);

    files_tune_socket(fd, SO_RCVBUF);

    /* Dòng trả lời 1: báo vị trí nối lại, sau đó chuyển kết nối sang luồng byte thô. */
    {
        reply_t r;
        reply_init(&r);
        reply_raw(&r, "OK");
        reply_int(&r, "offset", (long long)offset);
        reply_str(&r, "path", resolved);
        reply_raw(&r, "\n");
        int sfail = (!r.buf || r.oom || files_send_all(fd, r.buf, r.len) != 0);
        reply_free(&r);
        if (sfail) {
            close(out_fd);
            free(target); free(resolved); free(part); free(parent);
            return;
        }
    }

    int net_err = 0;
    int disk_err = 0;
    uint8_t *sr_buf = malloc(65536);
    if (!sr_buf) {
        close(out_fd);
        free(target); free(resolved); free(part); free(parent);
        xfer_send_err(fd, "memory", "out of memory");
        return;
    }
    sock_reader_t sr;
    sr_init(&sr, fd, sr_buf, 65536, extra, extra_len, XFER_IDLE_MS);

    if (remaining >= PIPE_THRESHOLD) {
        /* Đường ống hai luồng + bộ đệm vòng 8 MiB. */
        xfer_ring_t *ring = calloc(1, sizeof *ring);
        if (!ring || ring_init(ring) != 0) {
            free(ring);
            free(sr_buf);
            close(out_fd);
            free(target); free(resolved); free(part); free(parent);
            xfer_send_err(fd, "memory", "out of memory");
            return;
        }
        ring->file_fd = out_fd;
        pthread_t wt;
        if (files_start_joinable(&wt, put_writer_thread, ring) != 0) {
            ring_destroy(ring);
            free(ring);
            free(sr_buf);
            close(out_fd);
            free(target); free(resolved); free(part); free(parent);
            xfer_send_err(fd, "thread", "%s", strerror(errno));
            return;
        }

        uint64_t got = 0;
        while (got < remaining) {
            pthread_mutex_lock(&ring->mu);
            while (ring->count == RING_SLOTS && !ring->stop) pthread_cond_wait(&ring->cv, &ring->mu);
            if (ring->stop) {
                disk_err = ring->cons_err;
                pthread_mutex_unlock(&ring->mu);
                break;
            }
            int idx = ring->tail;
            pthread_mutex_unlock(&ring->mu);

            size_t want = remaining - got > RING_SLOT_SIZE ? RING_SLOT_SIZE : (size_t)(remaining - got);
            size_t filled = 0;
            while (filled < want) {
                ssize_t n = sr_read_chunk(&sr, ring->slots[idx] + filled, want - filled);
                if (n <= 0) {
                    net_err = 1;
                    break;
                }
                filled += (size_t)n;
                got += (uint64_t)n;
            }

            if (filled > 0) {
                pthread_mutex_lock(&ring->mu);
                ring->lens[idx] = filled;
                ring->tail = (ring->tail + 1) % RING_SLOTS;
                ring->count++;
                pthread_cond_signal(&ring->cv);
                pthread_mutex_unlock(&ring->mu);
            }
            if (net_err) break;
        }

        pthread_mutex_lock(&ring->mu);
        ring->eof = 1;
        pthread_cond_signal(&ring->cv);
        pthread_mutex_unlock(&ring->mu);
        pthread_join(wt, NULL);
        if (!disk_err) disk_err = ring->cons_err;
        ring_destroy(ring);
        free(ring);
    } else if (remaining > 0) {
        /* Tệp nhỏ (< 512 KiB): nhận và ghi trực tiếp trên cùng luồng. */
        uint8_t *buf = malloc((size_t)remaining);
        if (!buf) {
            disk_err = ENOMEM;
        } else {
            uint64_t got = 0;
            while (got < remaining) {
                ssize_t n = sr_read_chunk(&sr, buf + got, (size_t)(remaining - got));
                if (n <= 0) { net_err = 1; break; }
                got += (uint64_t)n;
            }
            if (got > 0) disk_err = write_all_fd(out_fd, buf, (size_t)got);
            free(buf);
        }
    }
    free(sr_buf);

    if (!disk_err && files_fsync_fd(out_fd) != 0) disk_err = errno;
    if (close(out_fd) != 0 && !disk_err) disk_err = errno;

    if (net_err) {
        /* Đứt mạng giữa chừng: GIỮ tệp .psvh-part.<size>.<mtime> để lần sau nối tiếp ngay từ offset mới. */
        free(target); free(resolved); free(part); free(parent);
        return;
    }

    if (disk_err) {
        if (disk_err == ENOSPC || disk_err == EDQUOT) unlink(part);
        xfer_send_err(fd, files_errno_code(disk_err), "%s", strerror(disk_err));
        free(target); free(resolved); free(part); free(parent);
        return;
    }

    /* Đã nhận đủ toàn bộ tệp: đặt quyền, mtime rồi đổi tên nguyên tử vào vị trí đích. */
    if (chmod(part, (mode_t)mode) != 0 && !files_exfat_ignorable(part, errno)) {
        /* Không làm hỏng lượt tải chỉ vì hệ tệp bỏ qua quyền. */
    }
    if (mtime > 0) {
        struct timeval tv[2];
        tv[0].tv_sec = (time_t)mtime;
        tv[0].tv_usec = 0;
        tv[1].tv_sec = (time_t)mtime;
        tv[1].tv_usec = 0;
        (void)utimes(part, tv);
    }

    if (files_safe_rename(part, resolved) != 0) {
        int e = errno;
        unlink(part);
        xfer_send_err(fd, files_errno_code(e), "%s", strerror(e));
        free(target); free(resolved); free(part); free(parent);
        return;
    }

    reply_t r;
    reply_init(&r);
    reply_raw(&r, "OK");
    reply_int(&r, "bytes", (long long)size);
    reply_str(&r, "path", resolved);
    reply_raw(&r, "\n");
    if (r.buf && !r.oom) (void)files_send_all(fd, r.buf, r.len);
    reply_free(&r);
    free(target); free(resolved); free(part); free(parent);
}

/* PUT_CLEAN <đường dẫn> <cỡ> <mtime>: dọn tệp dở khi người dùng chủ động huỷ tải lên. */
int cmd_put_clean(int argc, char **argv, reply_t *r) {
    char *target = malloc(FILES_PATH_MAX);
    char *part = malloc(FILES_PATH_MAX);
    if (!target || !part) {
        free(target); free(part);
        return reply_fail(r, "memory", "out of memory");
    }
    if (argc < 4 || files_normalize_path(argv[1], target, FILES_PATH_MAX) != 0) {
        free(target); free(part);
        return reply_fail(r, "bad_request", "PUT_CLEAN <path> <size> <mtime>");
    }
    if (!files_can_write(target)) {
        free(target); free(part);
        return reply_fail(r, "protected", "protected path");
    }
    uint64_t size = strtoull(argv[2], NULL, 10);
    int64_t mtime = (int64_t)strtoll(argv[3], NULL, 10);
    if (files_part_path(target, size, mtime, part, FILES_PATH_MAX) == 0) {
        (void)unlink(part);
    }
    free(target);
    free(part);
    reply_raw(r, "OK");
    return 0;
}

/* Kiểm tra đường dẫn tương đối an toàn cho PUT_BATCH (không bắt đầu bằng /, không chứa thành phần '..'). */
static int safe_rel_path(const char *rel) {
    if (!rel || !rel[0] || rel[0] == '/') return 0;
    const char *p = rel;
    while (*p) {
        const char *start = p;
        while (*p && *p != '/') p++;
        size_t len = (size_t)(p - start);
        if (len == 0) return 0;
        if (len == 1 && start[0] == '.') return 0;
        if (len == 2 && start[0] == '.' && start[1] == '.') return 0;
        if (*p == '/') p++;
    }
    return 1;
}

/* PUT_BATCH <thư mục đích> <replace|skip|keep>: nhận hàng nghìn tệp nhỏ nối tiếp trên một kết nối không mất vòng lặp RTT. */
static void handle_put_batch(int fd, int argc, char **argv, const uint8_t *extra, size_t extra_len) {
    char *dest = malloc(FILES_PATH_MAX);
    if (!dest) {
        xfer_send_err(fd, "memory", "out of memory");
        return;
    }
    conflict_t conflict = CONFLICT_REPLACE;
    if (argc < 3 || files_normalize_path(argv[1], dest, FILES_PATH_MAX) != 0 ||
        files_parse_conflict(argv[2], &conflict) != 0) {
        free(dest);
        xfer_send_err(fd, "bad_request", "PUT_BATCH <dest_dir> <replace|skip|keep>");
        return;
    }
    if (!files_can_write(dest)) {
        free(dest);
        xfer_send_err(fd, "protected", "cannot write to %s", argv[1]);
        return;
    }
    struct stat dst;
    if (stat(dest, &dst) != 0 || !S_ISDIR(dst.st_mode)) {
        free(dest);
        xfer_send_err(fd, "not_dir", "destination folder does not exist");
        return;
    }

    files_tune_socket(fd, SO_RCVBUF);
    if (files_send_all(fd, "OK\n", 3) != 0) {
        free(dest);
        return;
    }

    enum { RBUF_SZ = 2 * 1024 * 1024, WBUF_SZ = 256 * 1024 };
    uint8_t *rbuf = malloc(RBUF_SZ);
    uint8_t *wbuf = malloc(WBUF_SZ);
    char *line = malloc(FILES_PATH_MAX * 3);
    char *full = malloc(FILES_PATH_MAX);
    char *resolved = malloc(FILES_PATH_MAX);
    char *tmp = malloc(FILES_PATH_MAX);
    char *cached_dir = calloc(1, FILES_PATH_MAX);
    if (!rbuf || !wbuf || !line || !full || !resolved || !tmp || !cached_dir) {
        free(rbuf); free(wbuf); free(line); free(full); free(resolved); free(tmp); free(cached_dir); free(dest);
        return;
    }

    sock_reader_t sr;
    sr_init(&sr, fd, rbuf, RBUF_SZ, extra, extra_len, XFER_IDLE_MS);

    reply_t fails;
    reply_init(&fails);
    uint64_t ok_files = 0, ok_bytes = 0, skipped = 0, failed = 0, since_sync = 0;
    int proto_err = 0, nospace_err = 0;

    for (;;) {
        ssize_t ll = sr_read_line(&sr, line, FILES_PATH_MAX * 3);
        if (ll < 0) { proto_err = 1; break; }
        if (strcmp(line, "END") == 0) break;

        char *f[8];
        int nf = 0;
        for (char *p = line; p && nf < 8;) {
            f[nf++] = p;
            p = strchr(p, '\t');
            if (p) *p++ = '\0';
        }
        for (int i = 0; i < nf; i++) percent_decode(f[i]);
        if (nf < 2) { proto_err = 1; break; }

        if (strcmp(f[0], "D") == 0) {
            if (!safe_rel_path(f[1]) || files_join(dest, f[1], full, FILES_PATH_MAX) != 0) {
                failed++;
                reply_raw(&fails, "\nFAIL");
                reply_str(&fails, "path", f[1]);
                reply_str(&fails, "error", "bad_path");
                reply_str(&fails, "detail", "invalid relative folder path");
                continue;
            }
            if (ensure_rel_parents(dest, full, cached_dir, FILES_PATH_MAX) != 0 ||
                (mkdir(full, 0777) != 0 && errno != EEXIST)) {
                int e = errno;
                failed++;
                reply_raw(&fails, "\nFAIL");
                reply_str(&fails, "path", full);
                reply_str(&fails, "error", files_errno_code(e));
                reply_str(&fails, "detail", strerror(e));
                continue;
            }
            if (nf >= 3) {
                unsigned long m = strtoul(f[2], NULL, 8);
                if (m > 0 && m <= 07777ul) (void)chmod(full, (mode_t)m);
            }
            continue;
        }

        if (strcmp(f[0], "F") != 0 || nf < 5) { proto_err = 1; break; }
        uint64_t fsize = strtoull(f[2], NULL, 10);
        int64_t fmtime = (int64_t)strtoll(f[3], NULL, 10);
        unsigned long fmode = strtoul(f[4], NULL, 8);
        if (fmode == 0 || fmode > 07777ul) fmode = 0644;

        if (!safe_rel_path(f[1]) || files_join(dest, f[1], full, FILES_PATH_MAX) != 0 || !files_can_write(full)) {
            if (sr_drain(&sr, fsize) != 0) { proto_err = 1; break; }
            failed++;
            reply_raw(&fails, "\nFAIL");
            reply_str(&fails, "path", f[1]);
            reply_str(&fails, "error", "bad_path");
            reply_str(&fails, "detail", "invalid relative file path");
            continue;
        }

        if (ensure_rel_parents(dest, full, cached_dir, FILES_PATH_MAX) != 0) {
            int e = errno;
            if (sr_drain(&sr, fsize) != 0) { proto_err = 1; break; }
            failed++;
            reply_raw(&fails, "\nFAIL");
            reply_str(&fails, "path", full);
            reply_str(&fails, "error", files_errno_code(e));
            reply_str(&fails, "detail", strerror(e));
            continue;
        }

        snprintf(resolved, FILES_PATH_MAX, "%s", full);
        struct stat est;
        int skip_this = 0;
        const char *pre_err_code = NULL;
        const char *pre_err_msg = NULL;
        if (lstat(full, &est) == 0) {
            if (conflict == CONFLICT_SKIP) {
                skip_this = 1;
            } else if (conflict == CONFLICT_KEEP) {
                char pdir[FILES_PATH_MAX];
                files_parent_dir(full, pdir, sizeof pdir);
                if (files_unique_path(pdir, files_base_name(full), 0, resolved, FILES_PATH_MAX) != 0) {
                    pre_err_code = "exists";
                    pre_err_msg = "cannot pick unique name";
                }
            } else if (S_ISDIR(est.st_mode)) {
                pre_err_code = "is_dir";
                pre_err_msg = "destination is a folder";
            }
        }

        if (skip_this) {
            if (sr_drain(&sr, fsize) != 0) { proto_err = 1; break; }
            skipped++;
            continue;
        }
        if (pre_err_code) {
            if (sr_drain(&sr, fsize) != 0) { proto_err = 1; break; }
            failed++;
            reply_raw(&fails, "\nFAIL");
            reply_str(&fails, "path", full);
            reply_str(&fails, "error", pre_err_code);
            reply_str(&fails, "detail", pre_err_msg);
            continue;
        }

        unsigned seq = __atomic_add_fetch(&g_batch_seq, 1, __ATOMIC_RELAXED);
        char pdir[FILES_PATH_MAX];
        char tname[128];
        files_parent_dir(resolved, pdir, sizeof pdir);
        snprintf(tname, sizeof tname, ".psvh-b-%d-%u.part", (int)getpid(), seq);
        if (files_join(pdir, tname, tmp, FILES_PATH_MAX) != 0) {
            if (sr_drain(&sr, fsize) != 0) { proto_err = 1; break; }
            failed++;
            reply_raw(&fails, "\nFAIL");
            reply_str(&fails, "path", full);
            reply_str(&fails, "error", "bad_path");
            reply_str(&fails, "detail", "path too long");
            continue;
        }

        int out_fd = open(tmp, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0644);
        if (out_fd < 0) {
            int e = errno;
            if (sr_drain(&sr, fsize) != 0) { proto_err = 1; break; }
            failed++;
            reply_raw(&fails, "\nFAIL");
            reply_str(&fails, "path", full);
            reply_str(&fails, "error", files_errno_code(e));
            reply_str(&fails, "detail", strerror(e));
            if (e == ENOSPC || e == EDQUOT) { nospace_err = 1; break; }
            continue;
        }

        uint64_t left = fsize;
        int werr = 0;
        while (left > 0) {
            size_t want = left > WBUF_SZ ? WBUF_SZ : (size_t)left;
            ssize_t n = sr_read_chunk(&sr, wbuf, want);
            if (n <= 0) { proto_err = 1; break; }
            left -= (uint64_t)n;
            if (!werr) {
                werr = write_all_fd(out_fd, wbuf, (size_t)n);
                since_sync += (uint64_t)n;
            }
        }
        if (proto_err) {
            close(out_fd);
            unlink(tmp);
            break;
        }
        if (!werr && since_sync >= FILES_FSYNC_EVERY) {
            if (files_fsync_fd(out_fd) != 0) werr = errno;
            since_sync = 0;
        }
        if (close(out_fd) != 0 && !werr) werr = errno;

        if (!werr) {
            if (chmod(tmp, (mode_t)fmode) != 0 && !files_exfat_ignorable(tmp, errno)) { /* bỏ qua trên exFAT */ }
            if (fmtime > 0) {
                struct timeval tv[2];
                tv[0].tv_sec = (time_t)fmtime; tv[0].tv_usec = 0;
                tv[1].tv_sec = (time_t)fmtime; tv[1].tv_usec = 0;
                (void)utimes(tmp, tv);
            }
            if (files_safe_rename(tmp, resolved) != 0) werr = errno;
        }

        if (werr) {
            unlink(tmp);
            failed++;
            reply_raw(&fails, "\nFAIL");
            reply_str(&fails, "path", full);
            reply_str(&fails, "error", files_errno_code(werr));
            reply_str(&fails, "detail", strerror(werr));
            if (werr == ENOSPC || werr == EDQUOT) { nospace_err = 1; break; }
        } else {
            ok_files++;
            ok_bytes += fsize;
        }
    }

    if (!proto_err) {
        if (nospace_err) {
            xfer_send_err(fd, "no_space", "no space left on device");
        } else {
            reply_t r;
            reply_init(&r);
            reply_raw(&r, "OK");
            reply_int(&r, "files", (long long)ok_files);
            reply_int(&r, "bytes", (long long)ok_bytes);
            reply_int(&r, "skipped", (long long)skipped);
            reply_int(&r, "failed", (long long)failed);
            if (fails.buf && fails.len > 0 && !fails.oom) reply_raw(&r, "%.*s", (int)fails.len, fails.buf);
            reply_raw(&r, "\n");
            if (r.buf && !r.oom) (void)files_send_all(fd, r.buf, r.len);
            reply_free(&r);
        }
    }

    reply_free(&fails);
    free(rbuf); free(wbuf); free(line); free(full); free(resolved); free(tmp); free(cached_dir); free(dest);
}

/* ── GET (đọc đĩa + gửi mạng trên hai luồng tách biệt) ──────────────────── */

static void *get_reader_thread(void *arg) {
    xfer_ring_t *r = (xfer_ring_t *)arg;
    name_thread("psvh-getr");
    uint64_t done = 0;

    while (done < r->total) {
        pthread_mutex_lock(&r->mu);
        while (r->count == RING_SLOTS && !r->stop) pthread_cond_wait(&r->cv, &r->mu);
        if (r->stop) {
            pthread_mutex_unlock(&r->mu);
            break;
        }
        int idx = r->tail;
        pthread_mutex_unlock(&r->mu);

        size_t want = r->total - done > RING_SLOT_SIZE ? RING_SLOT_SIZE : (size_t)(r->total - done);
        size_t got = 0;
        int rerr = 0;
        while (got < want) {
            ssize_t n = pread(r->file_fd, r->slots[idx] + got, want - got, (off_t)(r->offset + done + got));
            if (n < 0 && errno == EINTR) continue;
            if (n <= 0) { rerr = n < 0 ? errno : EIO; break; }
            got += (size_t)n;
        }

        pthread_mutex_lock(&r->mu);
        if (got > 0) {
            r->lens[idx] = got;
            r->tail = (r->tail + 1) % RING_SLOTS;
            r->count++;
            done += got;
        }
        if (rerr) {
            r->prod_err = rerr;
            r->eof = 1;
            pthread_cond_signal(&r->cv);
            pthread_mutex_unlock(&r->mu);
            break;
        }
        pthread_cond_signal(&r->cv);
        pthread_mutex_unlock(&r->mu);
    }

    pthread_mutex_lock(&r->mu);
    r->eof = 1;
    pthread_cond_signal(&r->cv);
    pthread_mutex_unlock(&r->mu);
    return NULL;
}

/* GET <đường dẫn> [offset] [max_bytes] */
static void handle_get(int fd, int argc, char **argv) {
    char *path = malloc(FILES_PATH_MAX);
    if (!path) {
        xfer_send_err(fd, "memory", "out of memory");
        return;
    }
    if (argc < 2 || files_normalize_path(argv[1], path, FILES_PATH_MAX) != 0) {
        free(path);
        xfer_send_err(fd, "bad_path", "GET <path> [offset] [max_bytes]");
        return;
    }
    uint64_t offset = argc > 2 && argv[2][0] ? strtoull(argv[2], NULL, 10) : 0;
    int have_max = (argc > 3 && argv[3][0] != '\0');
    uint64_t max_bytes = have_max ? strtoull(argv[3], NULL, 10) : 0;

    int in_fd = open(path, O_RDONLY | O_NONBLOCK);
    if (in_fd < 0) {
        int e = errno;
        free(path);
        xfer_send_err(fd, files_errno_code(e), "%s", strerror(e));
        return;
    }
    struct stat st;
    if (fstat(in_fd, &st) != 0 || !S_ISREG(st.st_mode)) {
        int is_reg_err = (fstat(in_fd, &st) == 0);
        int e = errno;
        close(in_fd);
        free(path);
        xfer_send_err(fd, is_reg_err ? "not_file" : files_errno_code(e),
                      "%s", is_reg_err ? "not a regular file" : strerror(e));
        return;
    }
    (void)fcntl(in_fd, F_SETFL, fcntl(in_fd, F_GETFL, 0) & ~O_NONBLOCK);
    free(path);

    uint64_t fsize = st.st_size > 0 ? (uint64_t)st.st_size : 0;
    if (offset > fsize) offset = fsize;
    uint64_t send_len = fsize - offset;
    if (have_max && send_len > max_bytes) send_len = max_bytes;

    files_tune_socket(fd, SO_SNDBUF);

    {
        reply_t r;
        reply_init(&r);
        reply_raw(&r, "OK");
        reply_int(&r, "size", (long long)fsize);
        reply_int(&r, "mtime", st.st_mtime > 0 ? (long long)st.st_mtime : 0);
        reply_int(&r, "send", (long long)send_len);
        reply_raw(&r, "\n");
        int sfail = (!r.buf || r.oom || files_send_all(fd, r.buf, r.len) != 0);
        reply_free(&r);
        if (sfail) {
            close(in_fd);
            return;
        }
    }

    if (send_len >= PIPE_THRESHOLD) {
        xfer_ring_t *ring = calloc(1, sizeof *ring);
        if (ring && ring_init(ring) == 0) {
            ring->file_fd = in_fd;
            ring->offset = offset;
            ring->total = send_len;
            pthread_t rt;
            if (files_start_joinable(&rt, get_reader_thread, ring) == 0) {
                for (;;) {
                    pthread_mutex_lock(&ring->mu);
                    while (ring->count == 0 && !ring->eof) pthread_cond_wait(&ring->cv, &ring->mu);
                    if (ring->count == 0 && ring->eof) {
                        pthread_mutex_unlock(&ring->mu);
                        break;
                    }
                    int idx = ring->head;
                    size_t len = ring->lens[idx];
                    pthread_mutex_unlock(&ring->mu);

                    int serr = files_send_all(fd, ring->slots[idx], len);

                    pthread_mutex_lock(&ring->mu);
                    ring->head = (ring->head + 1) % RING_SLOTS;
                    ring->count--;
                    if (serr != 0) {
                        ring->stop = 1;
                        pthread_cond_signal(&ring->cv);
                        pthread_mutex_unlock(&ring->mu);
                        break;
                    }
                    pthread_cond_signal(&ring->cv);
                    pthread_mutex_unlock(&ring->mu);
                }
                pthread_join(rt, NULL);
                ring_destroy(ring);
                free(ring);
                close(in_fd);
                return;
            }
            ring_destroy(ring);
        }
        free(ring);
    }

    /* Tệp nhỏ (< 512 KiB) hoặc dự phòng khi không tạo được luồng. */
    size_t bcap = send_len > 262144 ? 262144 : (size_t)(send_len ? send_len : 1);
    uint8_t *buf = malloc(bcap);
    uint64_t sent = 0;
    while (buf && sent < send_len) {
        size_t want = send_len - sent > bcap ? bcap : (size_t)(send_len - sent);
        ssize_t n = pread(in_fd, buf, want, (off_t)(offset + sent));
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) break;
        if (files_send_all(fd, buf, (size_t)n) != 0) break;
        sent += (uint64_t)n;
    }
    free(buf);
    close(in_fd);
}

/* GET_BATCH <số lượng>: tải nhiều tệp nhỏ nối tiếp trên một kết nối duy nhất. */
static void handle_get_batch(int fd, int argc, char **argv, const uint8_t *extra, size_t extra_len) {
    if (argc < 2) {
        xfer_send_err(fd, "bad_request", "GET_BATCH <count>");
        return;
    }
    long count = strtol(argv[1], NULL, 10);
    if (count < 0 || count > BATCH_MAX_FILES) {
        xfer_send_err(fd, "bad_request", "invalid count");
        return;
    }

    uint8_t *rbuf = malloc(65536);
    char *line = malloc(FILES_PATH_MAX * 3);
    char **paths = count > 0 ? calloc((size_t)count, sizeof *paths) : NULL;
    if (!rbuf || !line || (count > 0 && !paths)) {
        free(rbuf); free(line); free(paths);
        xfer_send_err(fd, "memory", "out of memory");
        return;
    }
    sock_reader_t sr;
    sr_init(&sr, fd, rbuf, 65536, extra, extra_len, XFER_IDLE_MS);
    int rfail = 0;
    for (long i = 0; i < count; i++) {
        if (sr_read_line(&sr, line, FILES_PATH_MAX * 3) < 0) { rfail = 1; break; }
        percent_decode(line);
        paths[i] = strdup(line);
        if (!paths[i]) { rfail = 1; break; }
    }
    free(rbuf);
    free(line);
    if (rfail) {
        for (long i = 0; i < count; i++) free(paths[i]);
        free(paths);
        xfer_send_err(fd, "truncated", "missing paths");
        return;
    }

    files_tune_socket(fd, SO_SNDBUF);
    if (files_send_all(fd, "OK\n", 3) != 0) {
        for (long i = 0; i < count; i++) free(paths[i]);
        free(paths);
        return;
    }

    enum { GBUF_SZ = 512 * 1024 };
    uint8_t *buf = malloc(GBUF_SZ);
    char *norm = malloc(FILES_PATH_MAX);
    int broken = (!buf || !norm);

    for (long i = 0; !broken && i < count; i++) {
        reply_t hdr;
        reply_init(&hdr);
        if (files_normalize_path(paths[i], norm, FILES_PATH_MAX) != 0) {
            reply_raw(&hdr, "E");
            reply_str(&hdr, "path", paths[i]);
            reply_str(&hdr, "error", "bad_path");
            reply_str(&hdr, "detail", "invalid path");
            reply_raw(&hdr, "\n");
            if (files_send_all(fd, hdr.buf, hdr.len) != 0) broken = 1;
            reply_free(&hdr);
            continue;
        }
        int in_fd = open(norm, O_RDONLY | O_NONBLOCK);
        struct stat st;
        if (in_fd < 0 || fstat(in_fd, &st) != 0 || !S_ISREG(st.st_mode)) {
            int e = in_fd < 0 ? errno : (fstat(in_fd, &st) != 0 ? errno : EINVAL);
            int not_reg = (in_fd >= 0 && fstat(in_fd, &st) == 0 && !S_ISREG(st.st_mode));
            if (in_fd >= 0) close(in_fd);
            reply_raw(&hdr, "E");
            reply_str(&hdr, "path", norm);
            reply_str(&hdr, "error", not_reg ? "not_file" : files_errno_code(e));
            reply_str(&hdr, "detail", not_reg ? "not a regular file" : strerror(e));
            reply_raw(&hdr, "\n");
            if (files_send_all(fd, hdr.buf, hdr.len) != 0) broken = 1;
            reply_free(&hdr);
            continue;
        }
        (void)fcntl(in_fd, F_SETFL, fcntl(in_fd, F_GETFL, 0) & ~O_NONBLOCK);
        uint64_t fsize = st.st_size > 0 ? (uint64_t)st.st_size : 0;
        reply_raw(&hdr, "F");
        reply_str(&hdr, "path", norm);
        reply_int(&hdr, "size", (long long)fsize);
        reply_int(&hdr, "mtime", st.st_mtime > 0 ? (long long)st.st_mtime : 0);
        reply_raw(&hdr, "\n");
        if (files_send_all(fd, hdr.buf, hdr.len) != 0) {
            broken = 1;
            reply_free(&hdr);
            close(in_fd);
            break;
        }
        reply_free(&hdr);

        uint64_t sent = 0;
        while (sent < fsize) {
            size_t want = fsize - sent > GBUF_SZ ? GBUF_SZ : (size_t)(fsize - sent);
            ssize_t n = pread(in_fd, buf, want, (off_t)sent);
            if (n < 0 && errno == EINTR) continue;
            if (n <= 0) { broken = 1; break; }
            if (files_send_all(fd, buf, (size_t)n) != 0) { broken = 1; break; }
            sent += (uint64_t)n;
        }
        close(in_fd);
    }

    if (!broken) (void)files_send_all(fd, "END\n", 4);
    free(buf);
    free(norm);
    for (long i = 0; i < count; i++) free(paths[i]);
    free(paths);
}

int files_xfer_stream(int fd, const char *cmd, int argc, char **argv, const uint8_t *extra, size_t extra_len) {
    if (!strcmp(cmd, "PUT"))       { handle_put(fd, argc, argv, extra, extra_len); return 1; }
    if (!strcmp(cmd, "PUT_BATCH")) { handle_put_batch(fd, argc, argv, extra, extra_len); return 1; }
    if (!strcmp(cmd, "GET"))       { handle_get(fd, argc, argv); return 1; }
    if (!strcmp(cmd, "GET_BATCH")) { handle_get_batch(fd, argc, argv, extra, extra_len); return 1; }
    return 0;
}
