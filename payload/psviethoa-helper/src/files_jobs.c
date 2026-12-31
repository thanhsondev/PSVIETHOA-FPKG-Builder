/* Tác vụ nền quản lý tệp trên PS5: sao chép, di chuyển, xoá đệ quy, phân quyền đệ quy, tìm kiếm và tính mã băm (CRC32 + SHA256).
 *
 * Tham khảo vòng duyệt an toàn, chống vòng lặp liên kết, không vượt sang ổ gắn lồng và fsync định kỳ từ ps5upload
 * (payload/src/fs_jobs.c, include/cross_device.h), GPL-3.0-or-later.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "files.h"

#include <ctype.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/mount.h>
#include <sys/param.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <unistd.h>

#define MAX_ACTIVE_JOBS   4
#define MAX_JOB_SLOTS     16
#define MAX_JOB_PATHS     100000u
#define MAX_JOB_FAILURES  2000u
#define MAX_FIND_RESULTS  50000u
#define COPY_BUF_SIZE     (1024u * 1024u)
#define STAGED_IDLE_MS    60000u
#define FINISHED_TTL_MS   180000u

typedef enum {
    JK_COPY = 0,
    JK_MOVE,
    JK_DELETE,
    JK_CHMOD,
    JK_FIND,
    JK_HASH,
} job_kind_t;

typedef enum {
    JS_STAGED = 0,
    JS_SCANNING,
    JS_RUNNING,
    JS_DONE,
    JS_CANCELLED,
    JS_FAILED,
} job_state_t;

typedef struct {
    char *path;
    char *code;
    char *detail;
} job_fail_t;

typedef struct {
    char     *path;
    char     *name;
    char     *target;
    uint8_t   type;      /* 0=dir, 1=file, 2=link, 3=other */
    uint8_t   link_dir;
    uint16_t  mode;
    int64_t   size;
    int64_t   mtime;
} find_hit_t;

typedef struct {
    uint64_t        id;
    job_kind_t      kind;
    job_state_t     state;
    int             refcount;
    int             cancel;        /* atomic */
    uint64_t        created_ms;
    uint64_t        updated_ms;

    char          **paths;
    size_t          path_count;
    size_t          path_cap;

    char            dest[FILES_PATH_MAX];
    char            pattern[512];
    conflict_t      conflict;
    unsigned        mode;
    int             recursive;

    pthread_mutex_t lock;
    uint64_t        bytes;
    uint64_t        total_bytes;
    uint64_t        files;
    uint64_t        total_files;
    uint64_t        skipped;
    uint64_t        failed_total;
    char            current[FILES_PATH_MAX];

    char            err_code[48];
    char            err_detail[256];
    uint64_t        need_bytes;
    uint64_t        free_bytes;

    char            crc32_hex[16];
    char            sha256_hex[72];

    job_fail_t     *fails;
    size_t          fail_count;
    size_t          fail_cap;

    find_hit_t     *hits;
    size_t          hit_count;
    size_t          hit_cap;
    int             truncated;
} file_job_t;

static pthread_mutex_t g_jobs_lock = PTHREAD_MUTEX_INITIALIZER;
static file_job_t     *g_jobs[MAX_JOB_SLOTS];
static uint64_t        g_next_job_id = 1;
static unsigned        g_tmp_seq = 1;

static const char *kind_name(job_kind_t k) {
    switch (k) {
    case JK_COPY: return "copy";
    case JK_MOVE: return "move";
    case JK_DELETE: return "delete";
    case JK_CHMOD: return "chmod";
    case JK_FIND: return "find";
    case JK_HASH: return "hash";
    }
    return "unknown";
}

static const char *state_name(job_state_t s) {
    switch (s) {
    case JS_STAGED: return "staged";
    case JS_SCANNING: return "scanning";
    case JS_RUNNING: return "running";
    case JS_DONE: return "done";
    case JS_CANCELLED: return "cancelled";
    case JS_FAILED: return "failed";
    }
    return "unknown";
}

static int job_is_finished(job_state_t s) {
    return s == JS_DONE || s == JS_CANCELLED || s == JS_FAILED;
}

static int job_is_active(job_state_t s) {
    return s == JS_SCANNING || s == JS_RUNNING;
}

static int job_cancelled(const file_job_t *j) {
    return __atomic_load_n(&j->cancel, __ATOMIC_ACQUIRE) != 0;
}

static void job_free(file_job_t *j) {
    if (!j) return;
    for (size_t i = 0; i < j->path_count; i++) free(j->paths[i]);
    free(j->paths);
    for (size_t i = 0; i < j->fail_count; i++) {
        free(j->fails[i].path);
        free(j->fails[i].code);
        free(j->fails[i].detail);
    }
    free(j->fails);
    for (size_t i = 0; i < j->hit_count; i++) {
        free(j->hits[i].path);
        free(j->hits[i].name);
        free(j->hits[i].target);
    }
    free(j->hits);
    pthread_mutex_destroy(&j->lock);
    free(j);
}

static void job_put(file_job_t *j) {
    if (!j) return;
    int left;
    pthread_mutex_lock(&g_jobs_lock);
    left = --j->refcount;
    pthread_mutex_unlock(&g_jobs_lock);
    if (left <= 0) job_free(j);
}

static file_job_t *job_find_get(uint64_t id) {
    file_job_t *found = NULL;
    pthread_mutex_lock(&g_jobs_lock);
    for (int i = 0; i < MAX_JOB_SLOTS; i++) {
        if (g_jobs[i] && g_jobs[i]->id == id) {
            found = g_jobs[i];
            found->refcount++;
            break;
        }
    }
    pthread_mutex_unlock(&g_jobs_lock);
    return found;
}

/* Dọn các tác vụ cũ đã xong hoặc đang đợi quá lâu (gọi khi đã giữ g_jobs_lock). */
static void reap_locked(uint64_t now, int need_slot) {
    int oldest_finished = -1;
    uint64_t oldest_ts = UINT64_MAX;
    for (int i = 0; i < MAX_JOB_SLOTS; i++) {
        file_job_t *j = g_jobs[i];
        if (!j) continue;
        pthread_mutex_lock(&j->lock);
        job_state_t st = j->state;
        uint64_t ts = j->updated_ms;
        pthread_mutex_unlock(&j->lock);
        int expired = (job_is_finished(st) && now - ts > FINISHED_TTL_MS) ||
                      (st == JS_STAGED && now - ts > STAGED_IDLE_MS);
        if (expired) {
            g_jobs[i] = NULL;
            if (--j->refcount <= 0) job_free(j);
            continue;
        }
        if (job_is_finished(st) && ts < oldest_ts) {
            oldest_ts = ts;
            oldest_finished = i;
        }
    }
    if (need_slot) {
        int free_slot = -1;
        for (int i = 0; i < MAX_JOB_SLOTS; i++) {
            if (!g_jobs[i]) { free_slot = i; break; }
        }
        if (free_slot < 0 && oldest_finished >= 0) {
            file_job_t *j = g_jobs[oldest_finished];
            g_jobs[oldest_finished] = NULL;
            if (--j->refcount <= 0) job_free(j);
        }
    }
}

static int count_active_locked(void) {
    int n = 0;
    for (int i = 0; i < MAX_JOB_SLOTS; i++) {
        if (!g_jobs[i]) continue;
        pthread_mutex_lock(&g_jobs[i]->lock);
        if (job_is_active(g_jobs[i]->state)) n++;
        pthread_mutex_unlock(&g_jobs[i]->lock);
    }
    return n;
}

static file_job_t *job_alloc(job_kind_t kind) {
    uint64_t now = mono_ms();
    pthread_mutex_lock(&g_jobs_lock);
    reap_locked(now, 1);
    int slot = -1;
    for (int i = 0; i < MAX_JOB_SLOTS; i++) {
        if (!g_jobs[i]) { slot = i; break; }
    }
    if (slot < 0) {
        pthread_mutex_unlock(&g_jobs_lock);
        return NULL;
    }
    file_job_t *j = calloc(1, sizeof *j);
    if (!j) {
        pthread_mutex_unlock(&g_jobs_lock);
        return NULL;
    }
    pthread_mutex_init(&j->lock, NULL);
    j->id = g_next_job_id++;
    j->kind = kind;
    j->state = JS_STAGED;
    j->created_ms = now;
    j->updated_ms = now;
    j->refcount = 2; /* 1 cho bảng, 1 cho người gọi */
    g_jobs[slot] = j;
    pthread_mutex_unlock(&g_jobs_lock);
    return j;
}

static void job_set_current(file_job_t *j, const char *path) {
    pthread_mutex_lock(&j->lock);
    snprintf(j->current, sizeof j->current, "%s", path ? path : "");
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);
}

static void job_add_progress(file_job_t *j, uint64_t files_delta, uint64_t bytes_delta, uint64_t skipped_delta) {
    pthread_mutex_lock(&j->lock);
    j->files += files_delta;
    j->bytes += bytes_delta;
    j->skipped += skipped_delta;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);
}

static void job_set_totals(file_job_t *j, uint64_t total_files, uint64_t total_bytes) {
    pthread_mutex_lock(&j->lock);
    j->total_files = total_files;
    j->total_bytes = total_bytes;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);
}

static void job_record_fail(file_job_t *j, const char *path, const char *code, const char *detail) {
    pthread_mutex_lock(&j->lock);
    j->failed_total++;
    j->updated_ms = mono_ms();
    if (j->fail_count < MAX_JOB_FAILURES) {
        if (j->fail_count >= j->fail_cap) {
            size_t ncap = j->fail_cap ? j->fail_cap * 2 : 32;
            if (ncap > MAX_JOB_FAILURES) ncap = MAX_JOB_FAILURES;
            job_fail_t *nf = realloc(j->fails, ncap * sizeof *nf);
            if (nf) {
                j->fails = nf;
                j->fail_cap = ncap;
            }
        }
        if (j->fail_count < j->fail_cap) {
            job_fail_t *f = &j->fails[j->fail_count];
            f->path = strdup(path ? path : "");
            f->code = strdup(code ? code : "io");
            f->detail = strdup(detail ? detail : "");
            if (f->path && f->code && f->detail) {
                j->fail_count++;
            } else {
                free(f->path); free(f->code); free(f->detail);
            }
        }
    }
    pthread_mutex_unlock(&j->lock);
}

static int job_append_path_locked(file_job_t *j, const char *raw) {
    char norm[FILES_PATH_MAX];
    if (j->state != JS_STAGED) return -2;
    if (j->path_count >= MAX_JOB_PATHS) return -3;
    if (files_normalize_path(raw, norm, sizeof norm) != 0) return -1;
    if (j->path_count >= j->path_cap) {
        size_t ncap = j->path_cap ? j->path_cap * 2 : 64;
        if (ncap > MAX_JOB_PATHS) ncap = MAX_JOB_PATHS;
        char **np = realloc(j->paths, ncap * sizeof *np);
        if (!np) return -4;
        j->paths = np;
        j->path_cap = ncap;
    }
    char *dup = strdup(norm);
    if (!dup) return -4;
    j->paths[j->path_count++] = dup;
    j->updated_ms = mono_ms();
    return 0;
}

/* ── Đếm cây trước khi chạy (scanning) ──────────────────────────────────── */

typedef struct {
    file_job_t *j;
    uint64_t    files;
    uint64_t    bytes;
    uint64_t    cross_bytes;
    int         have_dest_dev;
    dev_t       dest_dev;
    uint64_t    last_report_ms;
} scan_ctx_t;

static void scan_tree(scan_ctx_t *sc, const char *path, int depth, dev_t root_dev) {
    if (depth > FILES_MAX_DEPTH || job_cancelled(sc->j)) return;
    struct stat st;
    if (lstat(path, &st) != 0) return;
    if (depth > 0 && st.st_dev != root_dev) return;
    if (!S_ISDIR(st.st_mode)) {
        sc->files++;
        if (S_ISREG(st.st_mode)) {
            sc->bytes += (uint64_t)st.st_size;
            if (sc->have_dest_dev && st.st_dev != sc->dest_dev) sc->cross_bytes += (uint64_t)st.st_size;
        }
        uint64_t now = mono_ms();
        if (now - sc->last_report_ms >= 100) {
            sc->last_report_ms = now;
            job_set_totals(sc->j, sc->files, sc->bytes);
        }
        return;
    }
    DIR *d = opendir(path);
    if (!d) return;
    char *child = malloc(FILES_PATH_MAX);
    struct dirent *e;
    while (child && (e = readdir(d)) != NULL && !job_cancelled(sc->j)) {
        if (strcmp(e->d_name, ".") == 0 || strcmp(e->d_name, "..") == 0) continue;
        if (files_join(path, e->d_name, child, FILES_PATH_MAX) != 0) continue;
        scan_tree(sc, child, depth + 1, root_dev);
    }
    free(child);
    closedir(d);
}

/* ── Sao chép / di chuyển ───────────────────────────────────────────────── */

static int make_copy_temp_path(const char *dst, char *out, size_t cap) {
    char *dir = malloc(FILES_PATH_MAX);
    if (!dir) return -1;
    files_parent_dir(dst, dir, FILES_PATH_MAX);
    const char *base = files_base_name(dst);
    unsigned seq = __atomic_add_fetch(&g_tmp_seq, 1, __ATOMIC_RELAXED);
    char name[300];
    int n = snprintf(name, sizeof name, ".%s.psvh-cp.%d.%u", base, (int)getpid(), seq);
    if (n <= 0 || n >= 245) {
        n = snprintf(name, sizeof name, ".psvh-cp-%d-%u-%llx.tmp", (int)getpid(), seq, (unsigned long long)mono_ms());
    }
    int rc = (n > 0 && n < 255) ? files_join(dir, name, out, cap) : -1;
    free(dir);
    return rc;
}

/* Chép một tệp thường nguyên tử vào dst (qua tệp tạm cùng thư mục, fsync mỗi 32 MB, giữ quyền và mtime, phát hiện nguồn đổi giữa chừng).
 * Trả 0 = xong, -2 = bị huỷ, -1 = lỗi (đã ghi vào job->fails). */
static int copy_file_atomic(file_job_t *j, const char *src, const char *dst, uint8_t *buf, size_t buf_cap) {
    int sfd = open(src, O_RDONLY | O_NONBLOCK | O_NOFOLLOW);
    if (sfd < 0) {
        int e = errno;
        job_record_fail(j, src, files_errno_code(e), strerror(e));
        return -1;
    }
    struct stat st_before;
    if (fstat(sfd, &st_before) != 0) {
        int e = errno;
        close(sfd);
        job_record_fail(j, src, files_errno_code(e), strerror(e));
        return -1;
    }
    if (!S_ISREG(st_before.st_mode)) {
        close(sfd);
        job_add_progress(j, 0, 0, 1);
        return 0;
    }
    (void)fcntl(sfd, F_SETFL, fcntl(sfd, F_GETFL, 0) & ~O_NONBLOCK);

    char *tmp = malloc(FILES_PATH_MAX);
    if (!tmp || make_copy_temp_path(dst, tmp, FILES_PATH_MAX) != 0) {
        free(tmp);
        close(sfd);
        job_record_fail(j, dst, "bad_path", "destination path too long");
        return -1;
    }

    int dfd = open(tmp, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0644);
    if (dfd < 0) {
        int e = errno;
        free(tmp);
        close(sfd);
        job_record_fail(j, dst, files_errno_code(e), strerror(e));
        return -1;
    }

    int rc = 0;
    int last_err = 0;
    uint64_t written = 0;
    uint64_t since_sync = 0;
#ifdef PSVH_HOST
    const char *delay_env = getenv("PSVH_COPY_DELAY_MS");
    unsigned delay_ms = delay_env ? (unsigned)atoi(delay_env) : 0;
    int die_mid = getenv("PSVH_DIE_AT") && strcmp(getenv("PSVH_DIE_AT"), "copy_mid") == 0;
#endif

    for (;;) {
        if (job_cancelled(j)) {
            rc = -2;
            break;
        }
        ssize_t r = read(sfd, buf, buf_cap);
        if (r < 0 && errno == EINTR) continue;
        if (r < 0) {
            last_err = errno;
            rc = -1;
            break;
        }
        if (r == 0) break;

        ssize_t off = 0;
        while (off < r) {
            ssize_t w = write(dfd, buf + off, (size_t)(r - off));
            if (w < 0 && errno == EINTR) continue;
            if (w <= 0) {
                last_err = w < 0 ? errno : EIO;
                rc = -1;
                break;
            }
            off += w;
        }
        if (rc != 0) break;
        written += (uint64_t)r;
        since_sync += (uint64_t)r;
        job_add_progress(j, 0, (uint64_t)r, 0);

        if (since_sync >= FILES_FSYNC_EVERY) {
            if (files_fsync_fd(dfd) != 0) {
                last_err = errno;
                rc = -1;
                break;
            }
            since_sync = 0;
        }
#ifdef PSVH_HOST
        if (die_mid && written > 0) _exit(9);
        if (delay_ms > 0) nap_ms(delay_ms);
#endif
    }

    struct stat st_after;
    int fstat_ok = (rc == 0 && fstat(sfd, &st_after) == 0);
    close(sfd);

    if (rc == 0 && (!fstat_ok || st_after.st_size != st_before.st_size ||
                    st_after.st_mtime != st_before.st_mtime ||
                    written != (uint64_t)st_before.st_size)) {
        close(dfd);
        unlink(tmp);
        free(tmp);
        job_record_fail(j, src, "changed", "file changed while being copied");
        return -1;
    }

    if (rc == 0 && files_fsync_fd(dfd) != 0) {
        last_err = errno;
        rc = -1;
    }
    if (close(dfd) != 0 && rc == 0) {
        last_err = errno;
        rc = -1;
    }

    if (rc == 0) {
        mode_t mode = st_before.st_mode & 07777;
        if (mode != 0 && chmod(tmp, mode) != 0 && !files_exfat_ignorable(tmp, errno)) {
            /* Không làm hỏng bản sao chỉ vì quyền không áp được trên ổ lạ. */
        }
        struct timeval tv[2];
        tv[0].tv_sec = st_before.st_atime;
        tv[0].tv_usec = 0;
        tv[1].tv_sec = st_before.st_mtime;
        tv[1].tv_usec = 0;
        (void)utimes(tmp, tv);

        if (files_safe_rename(tmp, dst) != 0) {
            last_err = errno;
            rc = -1;
        }
    }

    if (rc != 0) {
        unlink(tmp);
        if (rc == -1) job_record_fail(j, dst, files_errno_code(last_err), strerror(last_err));
    } else {
        job_add_progress(j, 1, 0, 0);
    }
    free(tmp);
    return rc;
}

static int copy_symlink(file_job_t *j, const char *src, const char *dst, conflict_t conflict) {
    char *target = malloc(FILES_PATH_MAX);
    if (!target) return -1;
    ssize_t rl = readlink(src, target, FILES_PATH_MAX - 1);
    if (rl < 0) {
        int e = errno;
        free(target);
        job_record_fail(j, src, files_errno_code(e), strerror(e));
        return -1;
    }
    target[rl] = '\0';

    struct stat dst_st;
    if (lstat(dst, &dst_st) == 0) {
        if (conflict == CONFLICT_SKIP) {
            free(target);
            job_add_progress(j, 0, 0, 1);
            return 0;
        }
        if (conflict == CONFLICT_REPLACE) {
            if (S_ISDIR(dst_st.st_mode)) {
                free(target);
                job_record_fail(j, dst, "is_dir", "cannot replace folder with link");
                return -1;
            }
            if (unlink(dst) != 0) {
                int e = errno;
                free(target);
                job_record_fail(j, dst, files_errno_code(e), strerror(e));
                return -1;
            }
        }
    }

    if (symlink(target, dst) != 0) {
        int e = errno;
        free(target);
        if (files_exfat_ignorable(dst, e)) {
            /* Ổ USB exFAT không hỗ trợ liên kết tượng trưng: không coi là lỗi. */
            job_add_progress(j, 0, 0, 1);
            return 1; /* 1 = bỏ qua vì exFAT (move không xoá nguồn) */
        }
        job_record_fail(j, dst, files_errno_code(e), strerror(e));
        return -1;
    }
    free(target);
    job_add_progress(j, 1, 0, 0);
    return 0;
}

/* Chép đệ quy src vào dst_path; nếu delete_src=1 (move khác ổ) thì xoá từng tệp/thư mục nguồn ngay sau khi chép xong.
 * Trả 0 = trọn vẹn (có thể xoá thư mục nguồn), 1 = có mục bị bỏ qua/lỗi (không xoá thư mục nguồn), -2 = bị huỷ. */
static int copy_tree_item(file_job_t *j, const char *src, const char *dst, conflict_t conflict,
                          int delete_src, int depth, dev_t src_root_dev, uint8_t *buf, size_t buf_cap) {
    if (depth > FILES_MAX_DEPTH) {
        job_record_fail(j, src, "too_deep", "directory nesting too deep");
        return 1;
    }
    if (job_cancelled(j)) return -2;

    struct stat sst;
    if (lstat(src, &sst) != 0) {
        int e = errno;
        job_record_fail(j, src, files_errno_code(e), strerror(e));
        return 1;
    }
    if (depth > 0 && sst.st_dev != src_root_dev) {
        job_record_fail(j, src, "mount", "refused to cross into mounted drive");
        return 1;
    }

    job_set_current(j, src);

    char *actual_dst = malloc(FILES_PATH_MAX);
    if (!actual_dst) {
        job_record_fail(j, dst, "memory", "out of memory");
        return 1;
    }
    snprintf(actual_dst, FILES_PATH_MAX, "%s", dst);

    struct stat dst_st;
    int dst_exists = (lstat(actual_dst, &dst_st) == 0);
    if (dst_exists) {
        /* Cùng chính inode đó (vd. chép/di chuyển vào chính thư mục cha). */
        if (dst_st.st_dev == sst.st_dev && dst_st.st_ino == sst.st_ino) {
            if (conflict == CONFLICT_KEEP) {
                char *dir = malloc(FILES_PATH_MAX);
                int ok = dir != NULL;
                if (ok) {
                    files_parent_dir(dst, dir, FILES_PATH_MAX);
                    ok = files_unique_path(dir, files_base_name(dst), S_ISDIR(sst.st_mode), actual_dst, FILES_PATH_MAX) == 0;
                }
                free(dir);
                if (!ok) {
                    free(actual_dst);
                    job_record_fail(j, dst, "exists", "cannot pick unique name");
                    return 1;
                }
                dst_exists = 0;
            } else if (conflict == CONFLICT_SKIP) {
                free(actual_dst);
                job_add_progress(j, 0, 0, 1);
                return 1;
            } else {
                free(actual_dst);
                job_record_fail(j, dst, "same_path", "source and destination are the same item");
                return 1;
            }
        } else if (S_ISDIR(sst.st_mode)) {
            if (S_ISDIR(dst_st.st_mode)) {
                /* Thư mục trùng tên: KeepBoth tạo tên (2), Skip/Replace trộn bên trong. */
                if (conflict == CONFLICT_KEEP) {
                    char *dir = malloc(FILES_PATH_MAX);
                    int ok = dir != NULL;
                    if (ok) {
                        files_parent_dir(dst, dir, FILES_PATH_MAX);
                        ok = files_unique_path(dir, files_base_name(dst), 1, actual_dst, FILES_PATH_MAX) == 0;
                    }
                    free(dir);
                    if (!ok) {
                        free(actual_dst);
                        job_record_fail(j, dst, "exists", "cannot pick unique folder name");
                        return 1;
                    }
                    dst_exists = 0;
                }
            } else {
                if (conflict == CONFLICT_SKIP) {
                    free(actual_dst);
                    job_add_progress(j, 0, 0, 1);
                    return 1;
                }
                if (conflict == CONFLICT_KEEP) {
                    char *dir = malloc(FILES_PATH_MAX);
                    int ok = dir != NULL;
                    if (ok) {
                        files_parent_dir(dst, dir, FILES_PATH_MAX);
                        ok = files_unique_path(dir, files_base_name(dst), 1, actual_dst, FILES_PATH_MAX) == 0;
                    }
                    free(dir);
                    if (!ok) {
                        free(actual_dst);
                        job_record_fail(j, dst, "exists", "cannot pick unique folder name");
                        return 1;
                    }
                    dst_exists = 0;
                } else {
                    if (unlink(actual_dst) != 0) {
                        int e = errno;
                        free(actual_dst);
                        job_record_fail(j, dst, files_errno_code(e), strerror(e));
                        return 1;
                    }
                    dst_exists = 0;
                }
            }
        } else {
            /* Nguồn là tệp hoặc liên kết. */
            if (conflict == CONFLICT_SKIP) {
                free(actual_dst);
                job_add_progress(j, 0, 0, 1);
                return 1;
            }
            if (conflict == CONFLICT_KEEP) {
                char *dir = malloc(FILES_PATH_MAX);
                int ok = dir != NULL;
                if (ok) {
                    files_parent_dir(dst, dir, FILES_PATH_MAX);
                    ok = files_unique_path(dir, files_base_name(dst), 0, actual_dst, FILES_PATH_MAX) == 0;
                }
                free(dir);
                if (!ok) {
                    free(actual_dst);
                    job_record_fail(j, dst, "exists", "cannot pick unique file name");
                    return 1;
                }
                dst_exists = 0;
            } else if (S_ISDIR(dst_st.st_mode)) {
                free(actual_dst);
                job_record_fail(j, dst, "is_dir", "cannot replace folder with file");
                return 1;
            }
        }
    }

    if (S_ISLNK(sst.st_mode)) {
        int lrc = copy_symlink(j, src, actual_dst, conflict);
        free(actual_dst);
        if (lrc == 0 && delete_src) {
            if (unlink(src) != 0 && errno != ENOENT) {
                job_record_fail(j, src, files_errno_code(errno), strerror(errno));
                return 1;
            }
        }
        return lrc == 0 ? 0 : 1;
    }

    if (S_ISREG(sst.st_mode)) {
        int crc = copy_file_atomic(j, src, actual_dst, buf, buf_cap);
        free(actual_dst);
        if (crc == -2) return -2;
        if (crc != 0) return 1;
        if (delete_src) {
            if (unlink(src) != 0 && errno != ENOENT) {
                job_record_fail(j, src, files_errno_code(errno), strerror(errno));
                return 1;
            }
            if (sst.st_size >= (off_t)(100 * 1024 * 1024)) files_fsync_parent(src);
        }
        return 0;
    }

    if (!S_ISDIR(sst.st_mode)) {
        /* Thiết bị, FIFO, socket: không mở và không sao chép. */
        free(actual_dst);
        job_add_progress(j, 0, 0, 1);
        return 1;
    }

    /* Thư mục: tạo nếu chưa có, chép toàn bộ con, đặt lại mtime và quyền. */
    if (!dst_exists) {
        if (mkdir(actual_dst, 0777) != 0 && errno != EEXIST) {
            int e = errno;
            free(actual_dst);
            job_record_fail(j, dst, files_errno_code(e), strerror(e));
            return 1;
        }
    }

    DIR *d = opendir(src);
    if (!d) {
        int e = errno;
        free(actual_dst);
        job_record_fail(j, src, files_errno_code(e), strerror(e));
        return 1;
    }

    char *csrc = malloc(FILES_PATH_MAX);
    char *cdst = malloc(FILES_PATH_MAX);
    int had_issue = 0;
    struct dirent *e;
    while (csrc && cdst && (e = readdir(d)) != NULL) {
        if (strcmp(e->d_name, ".") == 0 || strcmp(e->d_name, "..") == 0) continue;
        if (job_cancelled(j)) {
            had_issue = -2;
            break;
        }
        if (files_join(src, e->d_name, csrc, FILES_PATH_MAX) != 0 ||
            files_join(actual_dst, e->d_name, cdst, FILES_PATH_MAX) != 0) {
            job_record_fail(j, src, "bad_path", "child path too long");
            had_issue = 1;
            continue;
        }
        int sub = copy_tree_item(j, csrc, cdst, conflict, delete_src, depth + 1, src_root_dev, buf, buf_cap);
        if (sub == -2) {
            had_issue = -2;
            break;
        }
        if (sub != 0) had_issue = 1;
    }
    free(csrc);
    free(cdst);
    closedir(d);

    if (had_issue != -2) {
        mode_t mode = sst.st_mode & 07777;
        if (mode != 0 && chmod(actual_dst, mode) != 0 && !files_exfat_ignorable(actual_dst, errno)) {
            /* Bỏ qua nếu hệ tệp không hỗ trợ. */
        }
        struct timeval tv[2];
        tv[0].tv_sec = sst.st_atime;
        tv[0].tv_usec = 0;
        tv[1].tv_sec = sst.st_mtime;
        tv[1].tv_usec = 0;
        (void)utimes(actual_dst, tv);

        if (delete_src && had_issue == 0) {
            if (rmdir(src) != 0 && errno != ENOENT) {
                job_record_fail(j, src, files_errno_code(errno), strerror(errno));
                had_issue = 1;
            } else {
                files_fsync_parent(src);
            }
        }
    }
    free(actual_dst);
    return had_issue;
}

/* Di chuyển cùng ổ đĩa: đổi tên trực tiếp; nếu thư mục trùng thì trộn từng mục con bằng đổi tên tức thì. */
static int move_same_device(file_job_t *j, const char *src, const char *dst, conflict_t conflict,
                            int depth, dev_t root_dev) {
    if (depth > FILES_MAX_DEPTH) {
        job_record_fail(j, src, "too_deep", "directory nesting too deep");
        return 1;
    }
    if (job_cancelled(j)) return -2;

    struct stat sst;
    if (lstat(src, &sst) != 0) {
        job_record_fail(j, src, files_errno_code(errno), strerror(errno));
        return 1;
    }
    if (depth > 0 && sst.st_dev != root_dev) {
        job_record_fail(j, src, "mount", "refused to cross into mounted drive");
        return 1;
    }

    job_set_current(j, src);

    char *actual_dst = malloc(FILES_PATH_MAX);
    if (!actual_dst) {
        job_record_fail(j, dst, "memory", "out of memory");
        return 1;
    }
    snprintf(actual_dst, FILES_PATH_MAX, "%s", dst);

    struct stat dst_st;
    int dst_exists = (lstat(actual_dst, &dst_st) == 0);
    if (dst_exists) {
        if (dst_st.st_dev == sst.st_dev && dst_st.st_ino == sst.st_ino) {
            if (conflict == CONFLICT_KEEP) {
                char *dir = malloc(FILES_PATH_MAX);
                int ok = dir != NULL;
                if (ok) {
                    files_parent_dir(dst, dir, FILES_PATH_MAX);
                    ok = files_unique_path(dir, files_base_name(dst), S_ISDIR(sst.st_mode), actual_dst, FILES_PATH_MAX) == 0;
                }
                free(dir);
                if (!ok) {
                    free(actual_dst);
                    job_record_fail(j, dst, "exists", "cannot pick unique name");
                    return 1;
                }
                dst_exists = 0;
            } else {
                free(actual_dst);
                job_add_progress(j, 0, 0, 1);
                return 0;
            }
        } else if (S_ISDIR(sst.st_mode) && S_ISDIR(dst_st.st_mode) && conflict != CONFLICT_KEEP) {
            /* Trộn thư mục cùng ổ. */
            DIR *d = opendir(src);
            if (!d) {
                job_record_fail(j, src, files_errno_code(errno), strerror(errno));
                free(actual_dst);
                return 1;
            }
            char *csrc = malloc(FILES_PATH_MAX);
            char *cdst = malloc(FILES_PATH_MAX);
            int had_issue = 0;
            struct dirent *e;
            while (csrc && cdst && (e = readdir(d)) != NULL) {
                if (strcmp(e->d_name, ".") == 0 || strcmp(e->d_name, "..") == 0) continue;
                if (job_cancelled(j)) { had_issue = -2; break; }
                if (files_join(src, e->d_name, csrc, FILES_PATH_MAX) != 0 ||
                    files_join(actual_dst, e->d_name, cdst, FILES_PATH_MAX) != 0) {
                    job_record_fail(j, src, "bad_path", "child path too long");
                    had_issue = 1;
                    continue;
                }
                int sub = move_same_device(j, csrc, cdst, conflict, depth + 1, root_dev);
                if (sub == -2) { had_issue = -2; break; }
                if (sub != 0) had_issue = 1;
            }
            free(csrc);
            free(cdst);
            closedir(d);
            free(actual_dst);
            if (had_issue == 0) {
                (void)rmdir(src);
            }
            return had_issue;
        } else if (conflict == CONFLICT_SKIP) {
            free(actual_dst);
            job_add_progress(j, 0, 0, 1);
            return 1;
        } else if (conflict == CONFLICT_KEEP) {
            char *dir = malloc(FILES_PATH_MAX);
            int ok = dir != NULL;
            if (ok) {
                files_parent_dir(dst, dir, FILES_PATH_MAX);
                ok = files_unique_path(dir, files_base_name(dst), S_ISDIR(sst.st_mode), actual_dst, FILES_PATH_MAX) == 0;
            }
            free(dir);
            if (!ok) {
                free(actual_dst);
                job_record_fail(j, dst, "exists", "cannot pick unique name");
                return 1;
            }
            dst_exists = 0;
        } else if (S_ISDIR(dst_st.st_mode) != S_ISDIR(sst.st_mode)) {
            free(actual_dst);
            job_record_fail(j, dst, S_ISDIR(dst_st.st_mode) ? "is_dir" : "not_dir", "cannot replace different item type");
            return 1;
        }
    }

    if (files_safe_rename(src, actual_dst) != 0) {
        int e = errno;
        free(actual_dst);
        job_record_fail(j, src, files_errno_code(e), strerror(e));
        return 1;
    }
    free(actual_dst);
    job_add_progress(j, 1, S_ISREG(sst.st_mode) ? (uint64_t)sst.st_size : 0, 0);
    return 0;
}

static void run_copy_or_move(file_job_t *j, int is_move) {
    struct stat dest_st;
    if (!files_can_write(j->dest) || stat(j->dest, &dest_st) != 0 || !S_ISDIR(dest_st.st_mode)) {
        pthread_mutex_lock(&j->lock);
        j->state = JS_FAILED;
        snprintf(j->err_code, sizeof j->err_code, "%s", !files_can_write(j->dest) ? "protected" : "not_dir");
        snprintf(j->err_detail, sizeof j->err_detail, "invalid destination folder %s", j->dest);
        j->updated_ms = mono_ms();
        pthread_mutex_unlock(&j->lock);
        return;
    }

    /* Giai đoạn đếm (scanning). */
    pthread_mutex_lock(&j->lock);
    j->state = JS_SCANNING;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);

    scan_ctx_t sc;
    memset(&sc, 0, sizeof sc);
    sc.j = j;
    sc.have_dest_dev = 1;
    sc.dest_dev = dest_st.st_dev;

    for (size_t i = 0; i < j->path_count && !job_cancelled(j); i++) {
        struct stat st;
        if (lstat(j->paths[i], &st) != 0) continue;
        if (is_move && st.st_dev == dest_st.st_dev) {
            /* Di chuyển cùng ổ đĩa: đổi tên trực tiếp, đếm nhanh 1 mục. */
            sc.files++;
            if (S_ISREG(st.st_mode)) sc.bytes += (uint64_t)st.st_size;
        } else {
            scan_tree(&sc, j->paths[i], 0, st.st_dev);
        }
    }
    job_set_totals(j, sc.files, sc.bytes);
    if (job_cancelled(j)) {
        pthread_mutex_lock(&j->lock);
        j->state = JS_CANCELLED;
        j->updated_ms = mono_ms();
        pthread_mutex_unlock(&j->lock);
        return;
    }

    /* Kiểm tra dung lượng trống trước khi sao chép sang ổ khác (và báo thiếu bao nhiêu byte). */
    if (sc.cross_bytes > 0) {
        struct statfs sf;
        if (statfs(j->dest, &sf) == 0 && sf.f_bsize > 0) {
            uint64_t avail = sf.f_bavail > 0 ? (uint64_t)sf.f_bavail * (uint64_t)sf.f_bsize : 0;
            if (sc.cross_bytes > avail) {
                pthread_mutex_lock(&j->lock);
                j->state = JS_FAILED;
                snprintf(j->err_code, sizeof j->err_code, "no_space");
                snprintf(j->err_detail, sizeof j->err_detail, "need %llu bytes, free %llu bytes",
                         (unsigned long long)sc.cross_bytes, (unsigned long long)avail);
                j->need_bytes = sc.cross_bytes;
                j->free_bytes = avail;
                j->updated_ms = mono_ms();
                pthread_mutex_unlock(&j->lock);
                return;
            }
        }
    }

    uint8_t *buf = malloc(COPY_BUF_SIZE);
    if (!buf) {
        pthread_mutex_lock(&j->lock);
        j->state = JS_FAILED;
        snprintf(j->err_code, sizeof j->err_code, "memory");
        snprintf(j->err_detail, sizeof j->err_detail, "out of memory");
        j->updated_ms = mono_ms();
        pthread_mutex_unlock(&j->lock);
        return;
    }

    pthread_mutex_lock(&j->lock);
    j->state = JS_RUNNING;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);

    char *dst_item = malloc(FILES_PATH_MAX);
    int cancelled = 0;
    for (size_t i = 0; dst_item && i < j->path_count; i++) {
        if (job_cancelled(j)) { cancelled = 1; break; }
        const char *src = j->paths[i];
        if (is_move && !files_can_destroy(src, 0)) {
            job_record_fail(j, src, "protected", "cannot move protected path or drive root");
            continue;
        }
        if (files_is_same_or_inside(src, j->dest)) {
            job_record_fail(j, src, "into_self", "cannot copy or move a folder into itself");
            continue;
        }
        struct stat sst;
        if (lstat(src, &sst) != 0) {
            job_record_fail(j, src, files_errno_code(errno), strerror(errno));
            continue;
        }
        const char *base = files_base_name(src);
        if (!base[0] || files_join(j->dest, base, dst_item, FILES_PATH_MAX) != 0) {
            job_record_fail(j, src, "bad_path", "destination path too long");
            continue;
        }
        if (!files_can_write(dst_item) || files_is_root(dst_item)) {
            job_record_fail(j, dst_item, "protected", "cannot overwrite protected destination");
            continue;
        }

        int rc;
        if (is_move && sst.st_dev == dest_st.st_dev) {
            rc = move_same_device(j, src, dst_item, j->conflict, 0, sst.st_dev);
        } else {
            rc = copy_tree_item(j, src, dst_item, j->conflict, is_move, 0, sst.st_dev, buf, COPY_BUF_SIZE);
        }
        if (rc == -2) { cancelled = 1; break; }
    }
    free(dst_item);
    free(buf);

    pthread_mutex_lock(&j->lock);
    j->state = cancelled || job_cancelled(j) ? JS_CANCELLED : JS_DONE;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);
}

/* ── Xoá đệ quy ─────────────────────────────────────────────────────────── */

static int delete_tree(file_job_t *j, const char *path, int depth, dev_t root_dev) {
    if (depth > FILES_MAX_DEPTH) {
        job_record_fail(j, path, "too_deep", "directory nesting too deep");
        return 1;
    }
    if (job_cancelled(j)) return -2;

    struct stat st;
    if (lstat(path, &st) != 0) {
        if (errno == ENOENT) return 0;
        job_record_fail(j, path, files_errno_code(errno), strerror(errno));
        return 1;
    }
    if (depth > 0 && st.st_dev != root_dev) {
        job_record_fail(j, path, "mount", "refused to delete mounted drive");
        return 1;
    }

    job_set_current(j, path);
    if (!S_ISDIR(st.st_mode)) {
        if (unlink(path) != 0) {
            if (errno == ENOENT) return 0;
            if (errno == EBUSY) {
                int freed = 0;
                for (int k = 0; k < 10 && !job_cancelled(j); k++) {
                    nap_ms(100);
                    if (unlink(path) == 0 || errno == ENOENT) { freed = 1; break; }
                    if (errno != EBUSY) break;
                }
                if (!freed) {
                    job_record_fail(j, path, files_errno_code(errno), strerror(errno));
                    return 1;
                }
            } else {
                job_record_fail(j, path, files_errno_code(errno), strerror(errno));
                return 1;
            }
        }
        job_add_progress(j, 1, S_ISREG(st.st_mode) ? (uint64_t)st.st_size : 0, 0);
        if (st.st_size >= (off_t)(100 * 1024 * 1024)) files_fsync_parent(path);
        return 0;
    }

    DIR *d = opendir(path);
    if (!d) {
        job_record_fail(j, path, files_errno_code(errno), strerror(errno));
        return 1;
    }
    char *child = malloc(FILES_PATH_MAX);
    int child_fail = 0;
    struct dirent *e;
    while (child && (e = readdir(d)) != NULL) {
        if (strcmp(e->d_name, ".") == 0 || strcmp(e->d_name, "..") == 0) continue;
        if (job_cancelled(j)) { child_fail = -2; break; }
        if (files_join(path, e->d_name, child, FILES_PATH_MAX) != 0) {
            job_record_fail(j, path, "bad_path", "child path too long");
            child_fail = 1;
            continue;
        }
        int sub = delete_tree(j, child, depth + 1, root_dev);
        if (sub == -2) { child_fail = -2; break; }
        if (sub != 0) child_fail = 1;
    }
    free(child);
    closedir(d);

    if (child_fail == -2) return -2;
    if (rmdir(path) != 0 && errno != ENOENT) {
        if (!child_fail) job_record_fail(j, path, files_errno_code(errno), strerror(errno));
        return 1;
    }
    files_fsync_parent(path);
    return child_fail;
}

static void run_delete(file_job_t *j) {
    pthread_mutex_lock(&j->lock);
    j->state = JS_SCANNING;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);

    scan_ctx_t sc;
    memset(&sc, 0, sizeof sc);
    sc.j = j;
    for (size_t i = 0; i < j->path_count && !job_cancelled(j); i++) {
        if (!files_can_destroy(j->paths[i], 1)) continue;
        struct stat st;
        if (lstat(j->paths[i], &st) == 0) scan_tree(&sc, j->paths[i], 0, st.st_dev);
    }
    job_set_totals(j, sc.files, sc.bytes);

    pthread_mutex_lock(&j->lock);
    if (job_cancelled(j)) {
        j->state = JS_CANCELLED;
        j->updated_ms = mono_ms();
        pthread_mutex_unlock(&j->lock);
        return;
    }
    j->state = JS_RUNNING;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);

    int cancelled = 0;
    for (size_t i = 0; i < j->path_count; i++) {
        if (job_cancelled(j)) { cancelled = 1; break; }
        const char *p = j->paths[i];
        if (!files_can_destroy(p, 1)) {
            job_record_fail(j, p, "protected", "cannot delete system folder or drive root");
            continue;
        }
        struct stat st;
        if (lstat(p, &st) != 0) {
            if (errno == ENOENT) continue;
            job_record_fail(j, p, files_errno_code(errno), strerror(errno));
            continue;
        }
        if (delete_tree(j, p, 0, st.st_dev) == -2) { cancelled = 1; break; }
    }

    pthread_mutex_lock(&j->lock);
    j->state = cancelled || job_cancelled(j) ? JS_CANCELLED : JS_DONE;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);
}

/* ── Phân quyền đệ quy ──────────────────────────────────────────────────── */

static int chmod_tree(file_job_t *j, const char *path, int depth, dev_t root_dev) {
    if (depth > FILES_MAX_DEPTH) {
        job_record_fail(j, path, "too_deep", "directory nesting too deep");
        return 1;
    }
    if (job_cancelled(j)) return -2;

    struct stat st;
    if (lstat(path, &st) != 0) {
        job_record_fail(j, path, files_errno_code(errno), strerror(errno));
        return 1;
    }
    if (depth > 0 && st.st_dev != root_dev) {
        job_record_fail(j, path, "mount", "refused to cross into mounted drive");
        return 1;
    }
    if (S_ISLNK(st.st_mode)) {
        job_add_progress(j, 1, 0, 0);
        return 0;
    }

    job_set_current(j, path);
    if (chmod(path, (mode_t)j->mode) != 0) {
        int e = errno;
        if (!files_exfat_ignorable(path, e)) {
            job_record_fail(j, path, files_errno_code(e), strerror(e));
        }
    }
    if (!S_ISDIR(st.st_mode) || !j->recursive) {
        job_add_progress(j, 1, 0, 0);
        return 0;
    }

    DIR *d = opendir(path);
    if (!d) {
        job_record_fail(j, path, files_errno_code(errno), strerror(errno));
        return 1;
    }
    char *child = malloc(FILES_PATH_MAX);
    int rc = 0;
    struct dirent *e;
    while (child && (e = readdir(d)) != NULL) {
        if (strcmp(e->d_name, ".") == 0 || strcmp(e->d_name, "..") == 0) continue;
        if (job_cancelled(j)) { rc = -2; break; }
        if (files_join(path, e->d_name, child, FILES_PATH_MAX) != 0) {
            job_record_fail(j, path, "bad_path", "child path too long");
            continue;
        }
        int sub = chmod_tree(j, child, depth + 1, root_dev);
        if (sub == -2) { rc = -2; break; }
    }
    free(child);
    closedir(d);
    return rc;
}

static void run_chmod(file_job_t *j) {
    pthread_mutex_lock(&j->lock);
    j->state = JS_SCANNING;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);

    scan_ctx_t sc;
    memset(&sc, 0, sizeof sc);
    sc.j = j;
    for (size_t i = 0; i < j->path_count && !job_cancelled(j); i++) {
        if (!files_can_write(j->paths[i]) || files_is_root(j->paths[i])) continue;
        if (!j->recursive) {
            sc.files++;
        } else {
            struct stat st;
            if (lstat(j->paths[i], &st) == 0) scan_tree(&sc, j->paths[i], 0, st.st_dev);
        }
    }
    job_set_totals(j, sc.files, sc.bytes);

    pthread_mutex_lock(&j->lock);
    if (job_cancelled(j)) {
        j->state = JS_CANCELLED;
        j->updated_ms = mono_ms();
        pthread_mutex_unlock(&j->lock);
        return;
    }
    j->state = JS_RUNNING;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);

    int cancelled = 0;
    for (size_t i = 0; i < j->path_count; i++) {
        if (job_cancelled(j)) { cancelled = 1; break; }
        const char *p = j->paths[i];
        if (!files_can_write(p) || files_is_root(p)) {
            job_record_fail(j, p, "protected", "cannot change permissions of protected path");
            continue;
        }
        struct stat st;
        if (lstat(p, &st) != 0) {
            job_record_fail(j, p, files_errno_code(errno), strerror(errno));
            continue;
        }
        if (chmod_tree(j, p, 0, st.st_dev) == -2) { cancelled = 1; break; }
    }

    pthread_mutex_lock(&j->lock);
    j->state = cancelled || job_cancelled(j) ? JS_CANCELLED : JS_DONE;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);
}

/* ── Tìm kiếm (UTF-8 không phân biệt hoa thường, glob hoặc chuỗi con) ───── */

static uint32_t utf8_next(const char **p) {
    const unsigned char *s = (const unsigned char *)*p;
    if (!*s) return 0;
    if (*s < 0x80) { *p += 1; return *s; }
    if ((*s & 0xE0) == 0xC0 && s[1]) {
        uint32_t cp = ((uint32_t)(s[0] & 0x1F) << 6) | (uint32_t)(s[1] & 0x3F);
        *p += 2;
        return cp;
    }
    if ((*s & 0xF0) == 0xE0 && s[1] && s[2]) {
        uint32_t cp = ((uint32_t)(s[0] & 0x0F) << 12) | ((uint32_t)(s[1] & 0x3F) << 6) | (uint32_t)(s[2] & 0x3F);
        *p += 3;
        return cp;
    }
    if ((*s & 0xF8) == 0xF0 && s[1] && s[2] && s[3]) {
        uint32_t cp = ((uint32_t)(s[0] & 0x07) << 18) | ((uint32_t)(s[1] & 0x3F) << 12) |
                      ((uint32_t)(s[2] & 0x3F) << 6) | (uint32_t)(s[3] & 0x3F);
        *p += 4;
        return cp;
    }
    *p += 1;
    return *s;
}

/* Đổi chữ hoa sang chữ thường cho ASCII, Latin-1, Latin mở rộng và toàn bộ bảng chữ cái tiếng Việt (U+1EA0..U+1EFF). */
static uint32_t cp_lower(uint32_t cp) {
    if (cp >= 'A' && cp <= 'Z') return cp + 32;
    if ((cp >= 0x00C0 && cp <= 0x00D6) || (cp >= 0x00D8 && cp <= 0x00DE)) return cp + 32;
    if (cp >= 0x0100 && cp <= 0x012E && (cp & 1) == 0) return cp + 1;
    if (cp >= 0x0132 && cp <= 0x0136 && (cp & 1) == 0) return cp + 1;
    if (cp >= 0x0139 && cp <= 0x0147 && (cp & 1) == 1) return cp + 1;
    if (cp >= 0x014A && cp <= 0x0176 && (cp & 1) == 0) return cp + 1;
    if (cp == 0x0178) return 0x00FF;
    if (cp == 0x01A0 || cp == 0x01AF) return cp + 1; /* Ơ->ơ, Ư->ư */
    if (cp >= 0x1EA0 && cp <= 0x1EFE && (cp & 1) == 0) return cp + 1; /* Tiếng Việt có dấu */
    return cp;
}

static size_t to_lower_cps(const char *s, uint32_t *out, size_t cap) {
    size_t n = 0;
    const char *p = s;
    while (*p && n < cap) out[n++] = cp_lower(utf8_next(&p));
    return n;
}

static int glob_match_cps(const uint32_t *pat, size_t plen, const uint32_t *str, size_t slen) {
    size_t pi = 0, si = 0, star_p = (size_t)-1, star_s = 0;
    while (si < slen) {
        if (pi < plen && (pat[pi] == '?' || pat[pi] == str[si])) {
            pi++;
            si++;
        } else if (pi < plen && pat[pi] == '*') {
            star_p = pi++;
            star_s = si;
        } else if (star_p != (size_t)-1) {
            pi = star_p + 1;
            si = ++star_s;
        } else {
            return 0;
        }
    }
    while (pi < plen && pat[pi] == '*') pi++;
    return pi == plen;
}

static int name_matches(const uint32_t *pat, size_t plen, int is_glob, const char *name) {
    uint32_t ncps[260];
    size_t nlen = to_lower_cps(name, ncps, 260);
    if (plen == 0) return 1;
    if (is_glob) return glob_match_cps(pat, plen, ncps, nlen);
    if (plen > nlen) return 0;
    for (size_t i = 0; i + plen <= nlen; i++) {
        if (memcmp(ncps + i, pat, plen * sizeof(uint32_t)) == 0) return 1;
    }
    return 0;
}

static void find_push_hit(file_job_t *j, const char *full, const char *name, const struct stat *st) {
    uint8_t type = S_ISDIR(st->st_mode) ? 0 : S_ISREG(st->st_mode) ? 1 : S_ISLNK(st->st_mode) ? 2 : 3;
    char *target = NULL;
    uint8_t link_dir = 0;
    if (type == 2) {
        char tb[FILES_PATH_MAX];
        ssize_t rl = readlink(full, tb, sizeof tb - 1);
        tb[rl >= 0 ? rl : 0] = '\0';
        target = strdup(tb);
        struct stat tst;
        if (stat(full, &tst) == 0 && S_ISDIR(tst.st_mode)) link_dir = 1;
    }
    pthread_mutex_lock(&j->lock);
    if (j->hit_count >= MAX_FIND_RESULTS) {
        j->truncated = 1;
        pthread_mutex_unlock(&j->lock);
        free(target);
        return;
    }
    if (j->hit_count >= j->hit_cap) {
        size_t ncap = j->hit_cap ? j->hit_cap * 2 : 128;
        if (ncap > MAX_FIND_RESULTS) ncap = MAX_FIND_RESULTS;
        find_hit_t *nh = realloc(j->hits, ncap * sizeof *nh);
        if (!nh) {
            j->truncated = 1;
            pthread_mutex_unlock(&j->lock);
            free(target);
            return;
        }
        j->hits = nh;
        j->hit_cap = ncap;
    }
    find_hit_t *h = &j->hits[j->hit_count];
    h->path = strdup(full);
    h->name = strdup(name);
    h->target = target;
    h->type = type;
    h->link_dir = link_dir;
    h->mode = (uint16_t)(st->st_mode & 07777);
    h->size = S_ISREG(st->st_mode) ? (int64_t)st->st_size : 0;
    h->mtime = st->st_mtime > 0 ? (int64_t)st->st_mtime : 0;
    if (h->path && h->name) {
        j->hit_count++;
        j->files++;
    } else {
        free(h->path); free(h->name); free(h->target);
    }
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);
}

typedef struct {
    file_job_t *j;
    uint32_t    pat[260];
    size_t      plen;
    int         is_glob;
    int         have_skip_data;
    dev_t       data_dev;
    ino_t       data_ino;
    int         stay_on_dev;
    dev_t       root_dev;
    uint32_t    visited;
} find_ctx_t;

static int is_pseudo_dir(const char *p) {
    return strcmp(p, "/dev") == 0 || strcmp(p, "/proc") == 0 || strcmp(p, "/mnt/sandbox") == 0;
}

static void find_walk(find_ctx_t *fc, const char *dir, int depth) {
    if (depth > FILES_MAX_DEPTH || job_cancelled(fc->j)) return;
    if (fc->j->truncated) return;
    DIR *d = opendir(dir);
    if (!d) return;
    char *child = malloc(FILES_PATH_MAX);
    struct dirent *e;
    while (child && (e = readdir(d)) != NULL && !job_cancelled(fc->j)) {
        if (strcmp(e->d_name, ".") == 0 || strcmp(e->d_name, "..") == 0) continue;
        if (files_join(dir, e->d_name, child, FILES_PATH_MAX) != 0) continue;
        if (is_pseudo_dir(child)) continue;
        struct stat st;
        if (lstat(child, &st) != 0) continue;
        if (fc->have_skip_data && S_ISDIR(st.st_mode) && strcmp(child, "/data") != 0 &&
            (strcmp(child, "/user/data") == 0 || (st.st_dev == fc->data_dev && st.st_ino == fc->data_ino))) {
            /* /data là nullfs của /user/data: không duyệt trùng hai lần. Máy thật cho hai nơi hai st_dev khác nhau, nên so cả đường dẫn. */
            continue;
        }
        if ((++fc->visited & 255u) == 0) job_set_current(fc->j, child);
        if (name_matches(fc->pat, fc->plen, fc->is_glob, e->d_name)) {
            find_push_hit(fc->j, child, e->d_name, &st);
        }
        if (S_ISDIR(st.st_mode)) {
            if (!fc->stay_on_dev || st.st_dev == fc->root_dev) {
                find_walk(fc, child, depth + 1);
            }
        }
    }
    free(child);
    closedir(d);
}

static void run_find(file_job_t *j) {
    pthread_mutex_lock(&j->lock);
    j->state = JS_RUNNING;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);

    find_ctx_t fc;
    memset(&fc, 0, sizeof fc);
    fc.j = j;
    fc.plen = to_lower_cps(j->pattern, fc.pat, 260);
    fc.is_glob = (strchr(j->pattern, '*') != NULL || strchr(j->pattern, '?') != NULL);

    if (j->dest[0] == '\0' || strcmp(j->dest, "*") == 0) {
        /* Tìm trên mọi ổ đĩa đang gắn. */
        static const char *const roots[] = {
            "/data", "/user",
            "/mnt/ext0", "/mnt/ext1",
            "/mnt/usb0", "/mnt/usb1", "/mnt/usb2", "/mnt/usb3",
            "/mnt/usb4", "/mnt/usb5", "/mnt/usb6", "/mnt/usb7",
        };
        struct stat dst;
        if (stat("/data", &dst) == 0) {
            fc.have_skip_data = 1;
            fc.data_dev = dst.st_dev;
            fc.data_ino = dst.st_ino;
        }
        for (size_t i = 0; i < sizeof roots / sizeof roots[0] && !job_cancelled(j); i++) {
            struct stat st;
            if (i >= 2 && !mounted_on(roots[i])) continue;
            if (stat(roots[i], &st) != 0 || !S_ISDIR(st.st_mode)) continue;
            fc.stay_on_dev = 1;
            fc.root_dev = st.st_dev;
            find_walk(&fc, roots[i], 0);
        }
    } else {
        struct stat st;
        if (stat(j->dest, &st) != 0 || !S_ISDIR(st.st_mode)) {
            pthread_mutex_lock(&j->lock);
            j->state = JS_FAILED;
            snprintf(j->err_code, sizeof j->err_code, "%s", files_errno_code(errno));
            snprintf(j->err_detail, sizeof j->err_detail, "cannot search %s", j->dest);
            j->updated_ms = mono_ms();
            pthread_mutex_unlock(&j->lock);
            return;
        }
        fc.stay_on_dev = strcmp(j->dest, "/") != 0;
        fc.root_dev = st.st_dev;
        find_walk(&fc, j->dest, 0);
    }

    pthread_mutex_lock(&j->lock);
    j->state = job_cancelled(j) ? JS_CANCELLED : JS_DONE;
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);
}

/* ── Tính mã băm CRC-32 + SHA-256 trong một lượt đọc ────────────────────── */

typedef struct {
    uint32_t state[8];
    uint64_t bitlen;
    uint8_t  buf[64];
    size_t   len;
} psvh_sha256_t;

static const uint32_t g_sha256_k[64] = {
    0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
    0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
    0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
    0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
    0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
    0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
    0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
    0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u,
};

static inline uint32_t rotr32(uint32_t x, unsigned n) { return (x >> n) | (x << (32u - n)); }

static void psvh_sha256_block(psvh_sha256_t *ctx, const uint8_t b[64]) {
    uint32_t w[64];
    for (int i = 0; i < 16; i++) {
        w[i] = ((uint32_t)b[i * 4] << 24) | ((uint32_t)b[i * 4 + 1] << 16) |
               ((uint32_t)b[i * 4 + 2] << 8) | (uint32_t)b[i * 4 + 3];
    }
    for (int i = 16; i < 64; i++) {
        uint32_t s0 = rotr32(w[i - 15], 7) ^ rotr32(w[i - 15], 18) ^ (w[i - 15] >> 3);
        uint32_t s1 = rotr32(w[i - 2], 17) ^ rotr32(w[i - 2], 19) ^ (w[i - 2] >> 10);
        w[i] = w[i - 16] + s0 + w[i - 7] + s1;
    }
    uint32_t a = ctx->state[0], b0 = ctx->state[1], c = ctx->state[2], d = ctx->state[3];
    uint32_t e = ctx->state[4], f = ctx->state[5], g = ctx->state[6], h = ctx->state[7];
    for (int i = 0; i < 64; i++) {
        uint32_t S1 = rotr32(e, 6) ^ rotr32(e, 11) ^ rotr32(e, 25);
        uint32_t ch = (e & f) ^ ((~e) & g);
        uint32_t t1 = h + S1 + ch + g_sha256_k[i] + w[i];
        uint32_t S0 = rotr32(a, 2) ^ rotr32(a, 13) ^ rotr32(a, 22);
        uint32_t maj = (a & b0) ^ (a & c) ^ (b0 & c);
        uint32_t t2 = S0 + maj;
        h = g; g = f; f = e; e = d + t1;
        d = c; c = b0; b0 = a; a = t1 + t2;
    }
    ctx->state[0] += a; ctx->state[1] += b0; ctx->state[2] += c; ctx->state[3] += d;
    ctx->state[4] += e; ctx->state[5] += f;  ctx->state[6] += g; ctx->state[7] += h;
}

static void psvh_sha256_init(psvh_sha256_t *ctx) {
    ctx->len = 0;
    ctx->bitlen = 0;
    ctx->state[0] = 0x6a09e667u; ctx->state[1] = 0xbb67ae85u;
    ctx->state[2] = 0x3c6ef372u; ctx->state[3] = 0xa54ff53au;
    ctx->state[4] = 0x510e527fu; ctx->state[5] = 0x9b05688cu;
    ctx->state[6] = 0x1f83d9abu; ctx->state[7] = 0x5be0cd19u;
}

static void psvh_sha256_update(psvh_sha256_t *ctx, const uint8_t *data, size_t n) {
    while (n > 0) {
        if (ctx->len == 0 && n >= 64) {
            psvh_sha256_block(ctx, data);
            ctx->bitlen += 512u;
            data += 64;
            n -= 64;
            continue;
        }
        size_t take = 64 - ctx->len;
        if (take > n) take = n;
        memcpy(ctx->buf + ctx->len, data, take);
        ctx->len += take;
        data += take;
        n -= take;
        if (ctx->len == 64) {
            psvh_sha256_block(ctx, ctx->buf);
            ctx->bitlen += 512u;
            ctx->len = 0;
        }
    }
}

static void psvh_sha256_final(psvh_sha256_t *ctx, uint8_t out[32]) {
    ctx->bitlen += (uint64_t)ctx->len * 8u;
    ctx->buf[ctx->len++] = 0x80u;
    if (ctx->len > 56) {
        memset(ctx->buf + ctx->len, 0, 64 - ctx->len);
        psvh_sha256_block(ctx, ctx->buf);
        ctx->len = 0;
    }
    memset(ctx->buf + ctx->len, 0, 56 - ctx->len);
    for (int i = 0; i < 8; i++) ctx->buf[56 + i] = (uint8_t)(ctx->bitlen >> (56 - i * 8));
    psvh_sha256_block(ctx, ctx->buf);
    for (int i = 0; i < 8; i++) {
        out[i * 4]     = (uint8_t)(ctx->state[i] >> 24);
        out[i * 4 + 1] = (uint8_t)(ctx->state[i] >> 16);
        out[i * 4 + 2] = (uint8_t)(ctx->state[i] >> 8);
        out[i * 4 + 3] = (uint8_t)(ctx->state[i]);
    }
}

static uint32_t g_crc32_tab[256];
static pthread_once_t g_crc32_once = PTHREAD_ONCE_INIT;

static void init_crc32_tab(void) {
    for (uint32_t i = 0; i < 256; i++) {
        uint32_t v = i;
        for (int b = 0; b < 8; b++) v = (v & 1u) ? (0xEDB88320u ^ (v >> 1)) : (v >> 1);
        g_crc32_tab[i] = v;
    }
}

static void run_hash(file_job_t *j) {
    pthread_once(&g_crc32_once, init_crc32_tab);
    const char *path = j->path_count > 0 ? j->paths[0] : "";
    int fd = open(path, O_RDONLY | O_NONBLOCK);
    if (fd < 0) {
        int e = errno;
        pthread_mutex_lock(&j->lock);
        j->state = JS_FAILED;
        snprintf(j->err_code, sizeof j->err_code, "%s", files_errno_code(e));
        snprintf(j->err_detail, sizeof j->err_detail, "%s", strerror(e));
        j->updated_ms = mono_ms();
        pthread_mutex_unlock(&j->lock);
        return;
    }
    struct stat st;
    if (fstat(fd, &st) != 0 || !S_ISREG(st.st_mode)) {
        int is_reg_err = (fstat(fd, &st) == 0);
        int e = errno;
        close(fd);
        pthread_mutex_lock(&j->lock);
        j->state = JS_FAILED;
        snprintf(j->err_code, sizeof j->err_code, "%s", is_reg_err ? "not_file" : files_errno_code(e));
        snprintf(j->err_detail, sizeof j->err_detail, "%s", is_reg_err ? "not a regular file" : strerror(e));
        j->updated_ms = mono_ms();
        pthread_mutex_unlock(&j->lock);
        return;
    }
    (void)fcntl(fd, F_SETFL, fcntl(fd, F_GETFL, 0) & ~O_NONBLOCK);

    uint8_t *buf = malloc(COPY_BUF_SIZE);
    if (!buf) {
        close(fd);
        pthread_mutex_lock(&j->lock);
        j->state = JS_FAILED;
        snprintf(j->err_code, sizeof j->err_code, "memory");
        snprintf(j->err_detail, sizeof j->err_detail, "out of memory");
        j->updated_ms = mono_ms();
        pthread_mutex_unlock(&j->lock);
        return;
    }

    pthread_mutex_lock(&j->lock);
    j->state = JS_RUNNING;
    j->total_files = 1;
    j->total_bytes = (uint64_t)st.st_size;
    snprintf(j->current, sizeof j->current, "%s", path);
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);

    psvh_sha256_t sha;
    psvh_sha256_init(&sha);
    uint32_t crc = 0xFFFFFFFFu;
    int io_err = 0;

    for (;;) {
        if (job_cancelled(j)) break;
        ssize_t r = read(fd, buf, COPY_BUF_SIZE);
        if (r < 0 && errno == EINTR) continue;
        if (r < 0) { io_err = errno; break; }
        if (r == 0) break;
        psvh_sha256_update(&sha, buf, (size_t)r);
        for (ssize_t i = 0; i < r; i++) crc = g_crc32_tab[(crc ^ buf[i]) & 0xFFu] ^ (crc >> 8);
        job_add_progress(j, 0, (uint64_t)r, 0);
    }
    free(buf);
    close(fd);

    pthread_mutex_lock(&j->lock);
    if (job_cancelled(j)) {
        j->state = JS_CANCELLED;
    } else if (io_err) {
        j->state = JS_FAILED;
        snprintf(j->err_code, sizeof j->err_code, "%s", files_errno_code(io_err));
        snprintf(j->err_detail, sizeof j->err_detail, "%s", strerror(io_err));
    } else {
        uint8_t digest[32];
        psvh_sha256_final(&sha, digest);
        snprintf(j->crc32_hex, sizeof j->crc32_hex, "%08x", crc ^ 0xFFFFFFFFu);
        for (int i = 0; i < 32; i++) {
            snprintf(j->sha256_hex + i * 2, 3, "%02x", digest[i]);
        }
        j->files = 1;
        j->state = JS_DONE;
    }
    j->updated_ms = mono_ms();
    pthread_mutex_unlock(&j->lock);
}

/* ── Luồng chạy tác vụ ──────────────────────────────────────────────────── */

static void *job_worker(void *arg) {
    file_job_t *j = (file_job_t *)arg;
    name_thread("psvh-fsjob");
    switch (j->kind) {
    case JK_COPY:   run_copy_or_move(j, 0); break;
    case JK_MOVE:   run_copy_or_move(j, 1); break;
    case JK_DELETE: run_delete(j); break;
    case JK_CHMOD:  run_chmod(j); break;
    case JK_FIND:   run_find(j); break;
    case JK_HASH:   run_hash(j); break;
    }
    job_put(j);
    return NULL;
}

static int launch_job(file_job_t *j, reply_t *r) {
    pthread_mutex_lock(&g_jobs_lock);
    if (count_active_locked() >= MAX_ACTIVE_JOBS) {
        pthread_mutex_unlock(&g_jobs_lock);
        return reply_fail(r, "too_many_jobs", "at most %d file jobs may run at once", MAX_ACTIVE_JOBS);
    }
    pthread_mutex_lock(&j->lock);
    if (j->state != JS_STAGED) {
        pthread_mutex_unlock(&j->lock);
        pthread_mutex_unlock(&g_jobs_lock);
        return reply_fail(r, "bad_state", "job already started");
    }
    j->state = JS_SCANNING;
    j->updated_ms = mono_ms();
    j->refcount++; /* 1 cho luồng nền */
    pthread_mutex_unlock(&j->lock);
    pthread_mutex_unlock(&g_jobs_lock);

    pthread_t t;
    if (start_thread(&t, job_worker, j) != 0) {
        pthread_mutex_lock(&j->lock);
        j->state = JS_FAILED;
        snprintf(j->err_code, sizeof j->err_code, "thread");
        snprintf(j->err_detail, sizeof j->err_detail, "%s", strerror(errno));
        pthread_mutex_unlock(&j->lock);
        job_put(j);
        return reply_fail(r, "thread", "%s", strerror(errno));
    }
    reply_raw(r, "OK");
    reply_int(r, "id", (long long)j->id);
    return 0;
}

/* ── Các lệnh điều khiển tác vụ ─────────────────────────────────────────── */

static int setup_job_from_args(job_kind_t kind, int argc, char **argv, int arg_base, file_job_t **out_job, reply_t *r) {
    file_job_t *j = job_alloc(kind);
    if (!j) return reply_fail(r, "too_many_jobs", "job table is full");

    int ok = 1;
    if (kind == JK_COPY || kind == JK_MOVE) {
        if (argc < arg_base + 2 || files_normalize_path(argv[arg_base], j->dest, sizeof j->dest) != 0 ||
            files_parse_conflict(argv[arg_base + 1], &j->conflict) != 0) {
            reply_fail(r, "bad_request", "need <dest> <skip|replace|keep>");
            ok = 0;
        }
    } else if (kind == JK_CHMOD) {
        char *end = NULL;
        unsigned long m = (argc >= arg_base + 1) ? strtoul(argv[arg_base], &end, 8) : 0xFFFF;
        if (argc < arg_base + 2 || !argv[arg_base][0] || (end && *end != '\0') || m > 07777ul) {
            reply_fail(r, "bad_mode", "need <octal_mode> <0|1>");
            ok = 0;
        } else {
            j->mode = (unsigned)m;
            j->recursive = atoi(argv[arg_base + 1]) != 0;
        }
    } else if (kind == JK_FIND) {
        if (argc < arg_base + 2) {
            reply_fail(r, "bad_request", "need <root|*> <pattern>");
            ok = 0;
        } else {
            if (argv[arg_base][0] && strcmp(argv[arg_base], "*") != 0) {
                if (files_normalize_path(argv[arg_base], j->dest, sizeof j->dest) != 0) {
                    reply_fail(r, "bad_path", "bad search root");
                    ok = 0;
                }
            } else {
                j->dest[0] = '\0';
            }
            if (ok) snprintf(j->pattern, sizeof j->pattern, "%s", argv[arg_base + 1]);
        }
    }

    if (!ok) {
        pthread_mutex_lock(&g_jobs_lock);
        for (int i = 0; i < MAX_JOB_SLOTS; i++) {
            if (g_jobs[i] == j) { g_jobs[i] = NULL; j->refcount--; break; }
        }
        pthread_mutex_unlock(&g_jobs_lock);
        job_put(j);
        return -1;
    }
    *out_job = j;
    return 0;
}

static int parse_kind(const char *s, job_kind_t *out) {
    if (!strcmp(s, "copy"))   { *out = JK_COPY; return 0; }
    if (!strcmp(s, "move"))   { *out = JK_MOVE; return 0; }
    if (!strcmp(s, "delete")) { *out = JK_DELETE; return 0; }
    if (!strcmp(s, "chmod"))  { *out = JK_CHMOD; return 0; }
    if (!strcmp(s, "find"))   { *out = JK_FIND; return 0; }
    if (!strcmp(s, "hash"))   { *out = JK_HASH; return 0; }
    return -1;
}

/* JOB_NEW <copy|move|delete|chmod> [tham số] */
static int cmd_job_new(int argc, char **argv, reply_t *r) {
    job_kind_t kind;
    if (argc < 2 || parse_kind(argv[1], &kind) != 0) return reply_fail(r, "bad_request", "JOB_NEW <kind> ...");
    file_job_t *j = NULL;
    if (setup_job_from_args(kind, argc, argv, 2, &j, r) != 0) return -1;
    reply_raw(r, "OK");
    reply_int(r, "id", (long long)j->id);
    job_put(j);
    return 0;
}

/* JOB_ADD <id> <đường dẫn 1> [đường dẫn 2 ...] */
static int cmd_job_add(int argc, char **argv, reply_t *r) {
    if (argc < 3) return reply_fail(r, "bad_request", "JOB_ADD <id> <path>...");
    uint64_t id = strtoull(argv[1], NULL, 10);
    file_job_t *j = job_find_get(id);
    if (!j) return reply_fail(r, "no_job", "unknown job %s", argv[1]);
    pthread_mutex_lock(&j->lock);
    int rc = 0;
    for (int i = 2; i < argc && rc == 0; i++) rc = job_append_path_locked(j, argv[i]);
    size_t total = j->path_count;
    pthread_mutex_unlock(&j->lock);
    job_put(j);
    if (rc == -1) return reply_fail(r, "bad_path", "invalid path");
    if (rc == -2) return reply_fail(r, "bad_state", "job already started");
    if (rc == -3) return reply_fail(r, "too_many_paths", "too many paths");
    if (rc != 0) return reply_fail(r, "memory", "out of memory");
    reply_raw(r, "OK");
    reply_int(r, "count", (long long)total);
    return 0;
}

/* JOB_PATHS <id> <số lượng>: luồng đọc <count> dòng đường dẫn (chọn 2.000+ mục trong một kết nối). */
int files_jobs_stream(int fd, const char *cmd, int argc, char **argv, const uint8_t *extra, size_t extra_len) {
    (void)cmd;
    reply_t r;
    reply_init(&r);
    if (argc < 3) {
        reply_fail(&r, "bad_request", "JOB_PATHS <id> <count>");
        reply_raw(&r, "\n");
        (void)files_send_all(fd, r.buf, r.len);
        reply_free(&r);
        return 1;
    }
    uint64_t id = strtoull(argv[1], NULL, 10);
    long count = strtol(argv[2], NULL, 10);
    if (count < 0 || count > (long)MAX_JOB_PATHS) {
        reply_fail(&r, "bad_request", "invalid path count");
        reply_raw(&r, "\n");
        (void)files_send_all(fd, r.buf, r.len);
        reply_free(&r);
        return 1;
    }
    file_job_t *j = job_find_get(id);
    if (!j) {
        reply_fail(&r, "no_job", "unknown job %s", argv[1]);
        reply_raw(&r, "\n");
        (void)files_send_all(fd, r.buf, r.len);
        reply_free(&r);
        return 1;
    }
    uint8_t *rbuf = malloc(65536);
    char *line = malloc(FILES_PATH_MAX * 3);
    if (!rbuf || !line) {
        free(rbuf); free(line);
        job_put(j);
        reply_fail(&r, "memory", "out of memory");
        reply_raw(&r, "\n");
        (void)files_send_all(fd, r.buf, r.len);
        reply_free(&r);
        return 1;
    }
    sock_reader_t sr;
    sr_init(&sr, fd, rbuf, 65536, extra, extra_len, 20000);
    int rc = 0;
    size_t total = 0;
    for (long i = 0; i < count; i++) {
        if (sr_read_line(&sr, line, FILES_PATH_MAX * 3) < 0) {
            rc = -5;
            break;
        }
        percent_decode(line);
        pthread_mutex_lock(&j->lock);
        rc = job_append_path_locked(j, line);
        total = j->path_count;
        pthread_mutex_unlock(&j->lock);
        if (rc != 0) break;
    }
    free(rbuf);
    free(line);
    job_put(j);

    if (rc == 0) {
        reply_raw(&r, "OK");
        reply_int(&r, "count", (long long)total);
    } else if (rc == -1) reply_fail(&r, "bad_path", "invalid path");
    else if (rc == -2) reply_fail(&r, "bad_state", "job already started");
    else if (rc == -3) reply_fail(&r, "too_many_paths", "too many paths");
    else if (rc == -5) reply_fail(&r, "truncated", "connection closed before all paths arrived");
    else reply_fail(&r, "memory", "out of memory");

    reply_raw(&r, "\n");
    if (r.buf && !r.oom) (void)files_send_all(fd, r.buf, r.len);
    reply_free(&r);
    return 1;
}

/* JOB_GO <id> */
static int cmd_job_go(int argc, char **argv, reply_t *r) {
    if (argc < 2) return reply_fail(r, "bad_request", "JOB_GO <id>");
    uint64_t id = strtoull(argv[1], NULL, 10);
    file_job_t *j = job_find_get(id);
    if (!j) return reply_fail(r, "no_job", "unknown job %s", argv[1]);
    int rc = launch_job(j, r);
    job_put(j);
    return rc;
}

/* JOB_START <kind> ...: gộp tạo + thêm 1 đường dẫn + chạy ngay cho tác vụ đơn (find, hash, delete, chmod, copy, move). */
static int cmd_job_start(int argc, char **argv, reply_t *r) {
    job_kind_t kind;
    if (argc < 3 || parse_kind(argv[1], &kind) != 0) return reply_fail(r, "bad_request", "JOB_START <kind> ...");

    file_job_t *j = NULL;
    int rc = 0;
    if (kind == JK_FIND) {
        if (setup_job_from_args(JK_FIND, argc, argv, 2, &j, r) != 0) return -1;
    } else if (kind == JK_HASH) {
        j = job_alloc(JK_HASH);
        if (!j) return reply_fail(r, "too_many_jobs", "job table is full");
        pthread_mutex_lock(&j->lock);
        rc = job_append_path_locked(j, argv[2]);
        pthread_mutex_unlock(&j->lock);
    } else if (kind == JK_DELETE) {
        j = job_alloc(JK_DELETE);
        if (!j) return reply_fail(r, "too_many_jobs", "job table is full");
        pthread_mutex_lock(&j->lock);
        for (int i = 2; i < argc && rc == 0; i++) rc = job_append_path_locked(j, argv[i]);
        pthread_mutex_unlock(&j->lock);
    } else if (kind == JK_CHMOD) {
        if (argc < 5) return reply_fail(r, "bad_request", "JOB_START chmod <path> <mode> <0|1>");
        if (setup_job_from_args(JK_CHMOD, argc, argv, 3, &j, r) != 0) return -1;
        pthread_mutex_lock(&j->lock);
        rc = job_append_path_locked(j, argv[2]);
        pthread_mutex_unlock(&j->lock);
    } else {
        /* copy / move: JOB_START copy|move <src> <dest> <skip|replace|keep> */
        if (argc < 5) return reply_fail(r, "bad_request", "JOB_START copy|move <src> <dest> <skip|replace|keep>");
        if (setup_job_from_args(kind, argc, argv, 3, &j, r) != 0) return -1;
        pthread_mutex_lock(&j->lock);
        rc = job_append_path_locked(j, argv[2]);
        pthread_mutex_unlock(&j->lock);
    }

    if (rc != 0) {
        pthread_mutex_lock(&g_jobs_lock);
        for (int i = 0; i < MAX_JOB_SLOTS; i++) {
            if (g_jobs[i] == j) { g_jobs[i] = NULL; j->refcount--; break; }
        }
        pthread_mutex_unlock(&g_jobs_lock);
        job_put(j);
        return reply_fail(r, rc == -1 ? "bad_path" : "memory", "cannot add path");
    }

    int lrc = launch_job(j, r);
    job_put(j);
    return lrc;
}

/* JOB_STATUS <id> [fail_offset] */
static int cmd_job_status(int argc, char **argv, reply_t *r) {
    if (argc < 2) return reply_fail(r, "bad_request", "JOB_STATUS <id> [fail_offset]");
    uint64_t id = strtoull(argv[1], NULL, 10);
    size_t fail_off = argc > 2 ? (size_t)strtoull(argv[2], NULL, 10) : 0;
    file_job_t *j = job_find_get(id);
    if (!j) return reply_fail(r, "no_job", "unknown job %s", argv[1]);

    pthread_mutex_lock(&j->lock);
    reply_raw(r, "OK");
    reply_int(r, "id", (long long)j->id);
    reply_str(r, "kind", kind_name(j->kind));
    reply_str(r, "state", state_name(j->state));
    reply_int(r, "bytes", (long long)j->bytes);
    reply_int(r, "total_bytes", (long long)j->total_bytes);
    reply_int(r, "files", (long long)j->files);
    reply_int(r, "total_files", (long long)j->total_files);
    reply_int(r, "skipped", (long long)j->skipped);
    reply_int(r, "failed", (long long)j->failed_total);
    reply_int(r, "failed_stored", (long long)j->fail_count);
    reply_str(r, "current", j->current);
    if (j->err_code[0]) {
        reply_str(r, "error", j->err_code);
        reply_str(r, "detail", j->err_detail);
    }
    if (j->need_bytes > 0) {
        reply_int(r, "need", (long long)j->need_bytes);
        reply_int(r, "free", (long long)j->free_bytes);
        reply_int(r, "missing", (long long)(j->need_bytes > j->free_bytes ? j->need_bytes - j->free_bytes : 0));
    }
    if (j->kind == JK_HASH && j->state == JS_DONE) {
        reply_str(r, "crc32", j->crc32_hex);
        reply_str(r, "sha256", j->sha256_hex);
    }
    if (j->kind == JK_FIND) {
        reply_int(r, "results", (long long)j->hit_count);
        reply_int(r, "truncated", j->truncated);
    }
    size_t sent = 0;
    for (size_t i = fail_off; i < j->fail_count && sent < 200; i++, sent++) {
        reply_raw(r, "\nFAIL");
        reply_str(r, "path", j->fails[i].path);
        reply_str(r, "error", j->fails[i].code);
        reply_str(r, "detail", j->fails[i].detail);
    }
    pthread_mutex_unlock(&j->lock);
    job_put(j);
    return 0;
}

/* JOB_CANCEL <id> */
static int cmd_job_cancel(int argc, char **argv, reply_t *r) {
    if (argc < 2) return reply_fail(r, "bad_request", "JOB_CANCEL <id>");
    uint64_t id = strtoull(argv[1], NULL, 10);
    file_job_t *j = job_find_get(id);
    if (!j) return reply_fail(r, "no_job", "unknown job %s", argv[1]);
    __atomic_store_n(&j->cancel, 1, __ATOMIC_RELEASE);
    pthread_mutex_lock(&j->lock);
    if (j->state == JS_STAGED) j->state = JS_CANCELLED;
    const char *st = state_name(j->state);
    pthread_mutex_unlock(&j->lock);
    reply_raw(r, "OK");
    reply_int(r, "id", (long long)id);
    reply_str(r, "state", st);
    job_put(j);
    return 0;
}

/* JOB_RESULTS <id> <offset> [limit]: đọc kết quả tìm kiếm từng trang (kể cả khi tác vụ đang chạy). */
static int cmd_job_results(int argc, char **argv, reply_t *r) {
    if (argc < 3) return reply_fail(r, "bad_request", "JOB_RESULTS <id> <offset> [limit]");
    uint64_t id = strtoull(argv[1], NULL, 10);
    size_t offset = (size_t)strtoull(argv[2], NULL, 10);
    size_t limit = argc > 3 ? (size_t)strtoull(argv[3], NULL, 10) : 200;
    if (limit == 0 || limit > 500) limit = 200;

    file_job_t *j = job_find_get(id);
    if (!j) return reply_fail(r, "no_job", "unknown job %s", argv[1]);

    pthread_mutex_lock(&j->lock);
    size_t total = j->hit_count;
    size_t end = offset < total ? offset + limit : offset;
    if (end > total) end = total;
    int more = (end < total) || job_is_active(j->state);
    reply_raw(r, "OK");
    reply_str(r, "state", state_name(j->state));
    reply_int(r, "total", (long long)total);
    reply_int(r, "next", (long long)end);
    reply_int(r, "more", more ? 1 : 0);
    reply_int(r, "truncated", j->truncated);
    for (size_t i = offset; i < end; i++) {
        const find_hit_t *h = &j->hits[i];
        static const char *const tnames[] = { "dir", "file", "link", "other" };
        reply_raw(r, "\nENTRY");
        reply_str(r, "path", h->path);
        reply_str(r, "name", h->name);
        reply_str(r, "type", tnames[h->type & 3]);
        reply_int(r, "size", h->size);
        reply_int(r, "mtime", h->mtime);
        reply_int(r, "mode", h->mode);
        if (h->type == 2) {
            reply_str(r, "target", h->target ? h->target : "");
            reply_int(r, "link_dir", h->link_dir);
        }
    }
    pthread_mutex_unlock(&j->lock);
    job_put(j);
    return 0;
}

/* JOB_DROP <id>: giải phóng sớm một tác vụ đã kết thúc khỏi bảng. */
static int cmd_job_drop(int argc, char **argv, reply_t *r) {
    if (argc < 2) return reply_fail(r, "bad_request", "JOB_DROP <id>");
    uint64_t id = strtoull(argv[1], NULL, 10);
    pthread_mutex_lock(&g_jobs_lock);
    for (int i = 0; i < MAX_JOB_SLOTS; i++) {
        file_job_t *j = g_jobs[i];
        if (!j || j->id != id) continue;
        __atomic_store_n(&j->cancel, 1, __ATOMIC_RELEASE);
        g_jobs[i] = NULL;
        if (--j->refcount <= 0) job_free(j);
        break;
    }
    pthread_mutex_unlock(&g_jobs_lock);
    reply_raw(r, "OK");
    return 0;
}

void files_jobs_init(void) {
    /* Đã khởi tạo tĩnh. */
}

void files_jobs_shutdown(void) {
    pthread_mutex_lock(&g_jobs_lock);
    for (int i = 0; i < MAX_JOB_SLOTS; i++) {
        if (g_jobs[i]) __atomic_store_n(&g_jobs[i]->cancel, 1, __ATOMIC_RELEASE);
    }
    pthread_mutex_unlock(&g_jobs_lock);
}

int files_jobs_dispatch(int argc, char **argv, reply_t *r) {
    const char *c = argv[0];
    if (!strcmp(c, "JOB_NEW"))     { cmd_job_new(argc, argv, r); return 1; }
    if (!strcmp(c, "JOB_ADD"))     { cmd_job_add(argc, argv, r); return 1; }
    if (!strcmp(c, "JOB_GO"))      { cmd_job_go(argc, argv, r); return 1; }
    if (!strcmp(c, "JOB_START"))   { cmd_job_start(argc, argv, r); return 1; }
    if (!strcmp(c, "JOB_STATUS"))  { cmd_job_status(argc, argv, r); return 1; }
    if (!strcmp(c, "JOB_CANCEL"))  { cmd_job_cancel(argc, argv, r); return 1; }
    if (!strcmp(c, "JOB_RESULTS")) { cmd_job_results(argc, argv, r); return 1; }
    if (!strcmp(c, "JOB_DROP"))    { cmd_job_drop(argc, argv, r); return 1; }
    return 0;
}
