/* Bộ nhớ của game đang chạy: tìm tiến trình, đọc danh sách module, đọc và ghi qua trang vật lý.
 *
 * Chuyển từ ps5upload (payload/src/cheats.c); cách đi bảng trang theo PS5 Payload SDK (crt/kernel_procio.c, John Törnblom, idlesauce, sleirsgoevy). Cả hai
 * GPL-3.0-or-later. Những điều đo trên máy thật mà ps5upload ghi lại, giữ nguyên ở đây:
 *   - Không ptrace, không đổi quyền trang: PT_ATTACH + kernel_mprotect làm treo hoặc sập máy với vài game (mã của game là MỘT vùng chỉ-chạy gần 100 MB).
 *   - Firmware tới 8.20 ghi bằng mdbg (bản riêng của game). Cao hơn thì mdbg không ghi được: ghi vào trang vật lý qua direct map của nhân. Trang ấy dùng chung cho mọi
 *     tiến trình cùng nạp nó, nên chỉ được ghi vào module của chính game hoặc vùng không thuộc module nào.
 *   - Không đi vm_map của game: vài loại vùng nhớ làm sập nhân.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "cheats.h"

#include <dlfcn.h>
#include <errno.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/sysctl.h>
#include <time.h>
#include <unistd.h>

#include <ps5/kernel.h>

int mem_code_allowed;
int mem_code_refused;

int mem_firmware(void) {
    static int fw;
    if (!fw) fw = (int)(kernel_get_fw_version() >> 16);
    return fw;
}

/* ── Một khoá cho mọi lần đọc / ghi nhân trong tiến trình ─────────────────
 *
 * Mỗi kernel_copyin / kernel_copyout của SDK ngắm một ống dùng chung vào địa chỉ bằng hai lệnh hệ thống rồi mới chuyển dữ liệu bằng lệnh thứ ba. Hai luồng cùng làm
 * thì lệnh ghi của luồng này có thể rơi vào địa chỉ luồng kia vừa ngắm: sập máy. Trước đây helper hầu như chỉ đụng nhân lúc khởi động; engine cheat thì đụng liên
 * tục, song song với creds.c và ftpsrv (giải SELF). Makefile nối bằng --wrap nên mọi lời gọi, kể cả bên trong SDK, đều đi qua đây. Cùng ý với bản vá krw_take của
 * ps5upload. Chạy cả trước khi thư viện được nạp: lúc đó không ai tranh khoá nên không gọi tới nanosleep. */
#ifndef PSVH_HOST
int32_t __real_kernel_copyin(const void *from, intptr_t to, size_t n);
int32_t __real_kernel_copyout(intptr_t from, void *to, size_t n);
int32_t __wrap_kernel_copyin(const void *from, intptr_t to, size_t n);
int32_t __wrap_kernel_copyout(intptr_t from, void *to, size_t n);

static int pipe_lock;

static void pipe_take(void) {
    for (unsigned spins = 0; __atomic_exchange_n(&pipe_lock, 1, __ATOMIC_ACQUIRE); spins++) {
        if (spins < 2000) {
            __asm__ __volatile__("pause");
        } else {
            struct timespec ts = { 0, 50000 };
            nanosleep(&ts, NULL);
        }
    }
}

/* Đợi khoá tối đa một giây rồi mở nó ra: đợi mãi thì tiến trình treo trong lúc bảng phân trang của nhân còn bị đổi (src/dump.c). */
void kernel_pipe_break(void) {
    struct timespec ts = { 0, 1000000 };
    for (int i = 0; i < 1000 && __atomic_load_n(&pipe_lock, __ATOMIC_ACQUIRE); i++) nanosleep(&ts, NULL);
    __atomic_store_n(&pipe_lock, 0, __ATOMIC_RELEASE);
}

int32_t __wrap_kernel_copyin(const void *from, intptr_t to, size_t n) {
    pipe_take();
    int32_t rc = __real_kernel_copyin(from, to, n);
    __atomic_store_n(&pipe_lock, 0, __ATOMIC_RELEASE);
    return rc;
}

int32_t __wrap_kernel_copyout(intptr_t from, void *to, size_t n) {
    pipe_take();
    int32_t rc = __real_kernel_copyout(from, to, n);
    __atomic_store_n(&pipe_lock, 0, __ATOMIC_RELEASE);
    return rc;
}
#else
void kernel_pipe_break(void) {}
#endif

/* ── Tiến trình ─────────────────────────────────────────────────────────── */

#ifdef PSVH_HOST
pid_t game_find(char title[16]) {
    int pid = 0;
    title[0] = 0;
    return host_game(&pid, title) ? pid : 0;
}
int game_title(pid_t pid, char title[16]) {
    int now = 0;
    return host_game(&now, title) && now == pid;
}
pid_t syscore_pid(void) { return getenv("PSVH_NO_WATCH") ? 0 : 1; }
#else
/* title_id nằm ở offset 16 (đo trên máy thật, xem sysinfo.c). */
typedef struct {
    uint32_t app_id;
    uint64_t unknown;
    char     title_id[14];
    char     rest[0x3c];
} app_info_t;

int game_title(pid_t pid, char title[16]) {
    typedef int (*app_info_fn)(int, app_info_t *);
    static app_info_fn app_info;
    app_info_t info;
    char id[16];
    title[0] = 0;
    if (!app_info) app_info = (app_info_fn)dlsym(RTLD_DEFAULT, "sceKernelGetAppInfo");
    memset(&info, 0, sizeof info);
    if (pid <= 0 || !app_info || app_info(pid, &info) != 0 || !info.app_id) return 0;
    memcpy(id, info.title_id, 9);
    id[9] = 0;
    if (!valid_title_id(id) || strncmp(id, "NPXS", 4) == 0) return 0;
    memcpy(title, id, 10);
    return 1;
}

/* Gọi fn cho từng tiến trình (pid, tên luồng đại diện) tới khi fn trả khác 0. */
static void each_process(int (*fn)(void *ctx, pid_t pid, const char *name), void *ctx) {
    int mib[4] = { CTL_KERN, KERN_PROC, KERN_PROC_PROC, 0 };
    size_t size = 0;
    if (sysctl(mib, 4, NULL, &size, NULL, 0) != 0) return;
    size += size / 4 + 1024;
    uint8_t *buf = malloc(size);
    if (buf && sysctl(mib, 4, buf, &size, NULL, 0) == 0) {
        for (uint8_t *p = buf; p + 600 < buf + size;) {
            int record = *(int *)p;
            char name[24];
            if (record <= 0) break;
            memcpy(name, p + 447, 19);
            name[19] = 0;
            if (fn(ctx, *(int *)(p + 72), name)) break;
            p += record;
        }
    }
    free(buf);
}

typedef struct {
    pid_t pid;
    char  title[16];
} found_t;

static int see_game(void *ctx, pid_t pid, const char *name) {
    found_t *f = ctx;
    char title[16];
    if (!game_title(pid, title)) return 0;
    int exe = strcasecmp(name, "eboot.bin") == 0;
    if (!f->pid || exe) {
        f->pid = pid;
        memcpy(f->title, title, sizeof f->title);
    }
    return exe;
}

pid_t game_find(char title[16]) {
    found_t f = { 0, "" };
    each_process(see_game, &f);
    memcpy(title, f.title, sizeof f.title);
    return f.pid;
}

static int see_syscore(void *ctx, pid_t pid, const char *name) {
    if (strcmp(name, "SceSysCore.elf") != 0) return 0;
    *(pid_t *)ctx = pid;
    return 1;
}

pid_t syscore_pid(void) {
    pid_t pid = 0;
    each_process(see_syscore, &pid);
    return pid;
}
#endif

int game_is(pid_t pid, const char *title) {
    char now[16];
    return game_title(pid, now) && strcmp(now, title) == 0;
}

static const char *tool_of(const char *name) {
    static const struct { const char *text, *id; } known[] = {
        { "ps5upload", "ps5upload" }, { "cheatrunner", "cheatrunner" }, { "elf-arsenal", "elf-arsenal" }, { "etahen", "etahen" },
    };
    for (size_t i = 0; i < sizeof known / sizeof known[0]; i++)
        for (const char *p = name; *p; p++)
            if (strncasecmp(p, known[i].text, strlen(known[i].text)) == 0) return known[i].id;
    return NULL;
}

/* ps5upload thắng khi có nhiều công cụ: chỉ nó giữ cheat liên tục và cho biết đang bật gì. */
static int see_tool(void *ctx, pid_t pid, const char *name) {
    const char **out = ctx, *id = tool_of(name);
    (void)pid;
    if (id) *out = id;
    return id && strcmp(id, "ps5upload") == 0;
}

const char *other_tool(void) {
    const char *id = NULL;
#ifdef PSVH_HOST
    const char *name;
    for (int i = 0; (name = host_other_process(i)) != NULL && !see_tool(&id, 0, name); i++) {}
#else
    each_process(see_tool, &id);
#endif
    return id;
}

/* ── Tiến trình trong nhân ──────────────────────────────────────────────── */

#ifndef PSVH_HOST
static pid_t    proc_pid;
static intptr_t proc_addr;

/* Địa chỉ struct proc. SDK nhớ mãi địa chỉ theo pid; ở đây mỗi lượt tìm lại, để không bao giờ dùng bảng trang của một tiến trình đã chết. */
static intptr_t proc_of(pid_t pid) {
    int32_t seen = 0;
    intptr_t p = 0;
    if (pid <= 0) return 0;
    if (proc_pid == pid && proc_addr && kernel_copyout(proc_addr + KERNEL_OFFSET_PROC_P_PID, &seen, sizeof seen) == 0 && seen == pid) return proc_addr;
    proc_pid = 0;
    if (kernel_copyout(KERNEL_ADDRESS_ALLPROC, &p, sizeof p) != 0) return 0;
    for (int guard = 0; p && guard < 4096; guard++) {
        if (kernel_copyout(p + KERNEL_OFFSET_PROC_P_PID, &seen, sizeof seen) != 0) return 0;
        if (seen == pid) {
            proc_pid = pid;
            proc_addr = p;
            return p;
        }
        if (kernel_copyout(p, &p, sizeof p) != 0) return 0;
    }
    return 0;
}
#endif

void mem_begin(void) {
#ifndef PSVH_HOST
    proc_pid = 0;
#endif
}

/* ── Module ─────────────────────────────────────────────────────────────── */

/* Các trường đầu của dynlib_obj_t trong nhân. */
typedef struct {
    uint64_t next, path, unknown[2];
    uint32_t refs;
    uint64_t handle, base, size;
} dynlib_t;
_Static_assert(offsetof(dynlib_t, handle) == 0x28 && offsetof(dynlib_t, base) == 0x30, "dynlib_obj_t");

typedef struct {
    int         how;    /* 'h' handle, 'n' tên, 'a' địa chỉ */
    uint64_t    a, b;
    const char *name;
} want_t;

static const char *leaf_of(const char *path) {
    const char *slash = strrchr(path, '/');
    return slash ? slash + 1 : path;
}

static int wanted(const want_t *w, const module_t *m) {
    if (w->how == 'h') return m->handle == w->a;
    if (w->how == 'a') return w->a < m->base + m->size && m->base < w->b;
    return strcasecmp(leaf_of(m->path), w->name) == 0;
}

static int find_module(pid_t pid, const want_t *w, module_t *m) {
#ifdef PSVH_HOST
    for (int i = 0; host_module(pid, i, m); i++)
        if (wanted(w, m)) return 1;
    return 0;
#else
    intptr_t proc = proc_of(pid);
    uint64_t obj = 0;
    if (!proc || kernel_copyout(proc + 0x3e8, &obj, sizeof obj) != 0 || !obj) return -1;
    for (int guard = 0; guard < 1024; guard++) {
        dynlib_t d;
        if (kernel_copyout((intptr_t)obj, &obj, sizeof obj) != 0) return -1;
        if (!obj) return 0;
        if (kernel_copyout((intptr_t)obj, &d, sizeof d) != 0) return -1;
        m->handle = d.handle;
        m->base = d.base;
        m->size = d.size;
        m->path[0] = 0;
        /* Đường dẫn chỉ đọc khi cần: mỗi module thêm một lượt đọc nhân. */
        if (w->how != 'n' && !wanted(w, m)) continue;
        if (d.path && kernel_copyout((intptr_t)d.path, m->path, sizeof m->path - 1) != 0) m->path[0] = 0;
        m->path[sizeof m->path - 1] = 0;
        if (wanted(w, m)) return 1;
    }
    return 0;
#endif
}

int module_by_handle(pid_t pid, uint64_t handle, module_t *m) {
    want_t w = { 'h', handle, 0, NULL };
    return find_module(pid, &w, m);
}

int module_by_name(pid_t pid, const char *name, module_t *m) {
    want_t w = { 'n', 0, 0, name };
    return find_module(pid, &w, m);
}

int mem_ours(pid_t pid, uint64_t addr, size_t len, char *reason, size_t cap) {
    want_t w = { 'a', addr, addr + len, NULL };
    module_t m;
    int found = find_module(pid, &w, &m);
    if (found < 0) return -1;
    if (!found) return 1; /* heap, ngăn xếp, bộ nhớ trực tiếp: của riêng game */
    if (!cheat_module_is_game(m.handle, m.path)) {
        snprintf(reason, cap, "%.60s", m.path[0] ? leaf_of(m.path) : "?");
        return 0;
    }
    if (addr < m.base || addr + len > m.base + m.size) {
        snprintf(reason, cap, "%.60s", leaf_of(m.path));
        return 0;
    }
    return 1;
}

/* ── Đọc và ghi ─────────────────────────────────────────────────────────── */

#define PTE_VALID (1ull << 0)
#define PTE_LARGE (1ull << 7)
#define PTE_FRAME 0xffffffffff000ull

/* Địa chỉ vật lý của va, số byte liền nhau từ đó, và chính mục bảng trang (cờ của nó cho biết trang có phải mã chương trình không). */
static int translate(pid_t pid, uint64_t va, uint64_t *pa, uint64_t *len, uint64_t *pte) {
#ifdef PSVH_HOST
    int code = 0;
    *pa = va;
    if (!host_translate(pid, va, len, &code)) return -1;
    *pte = PTE_VALID | (code ? 0 : 1ull << 63);
    return 0;
#else
    intptr_t proc = proc_of(pid), space = 0;
    uint64_t map[2]; /* pm_pml4 (địa chỉ ảo), pm_cr3 */
    if (!proc || !KERNEL_OFFSET_VMSPACE_VM_PMAP) return -1;
    if (kernel_copyout(proc + KERNEL_OFFSET_PROC_P_VMSPACE, &space, sizeof space) != 0 || !space) return -1;
    if (kernel_copyout(space + KERNEL_OFFSET_VMSPACE_VM_PMAP + 0x20, map, sizeof map) != 0) return -1;
    uint64_t entry = map[1];
    for (int bit = 39; bit >= 12; bit -= 9) {
        uint64_t at = map[0] - map[1] + (entry & PTE_FRAME) + ((va >> bit) & 511) * 8;
        if (kernel_copyout((intptr_t)at, &entry, sizeof entry) != 0 || !(entry & PTE_VALID)) return -1;
        if (bit == 12 || (entry & PTE_LARGE)) {
            uint64_t page = 1ull << bit;
            *pa = (entry & ((1ull << 52) - page)) | (va & (page - 1));
            *len = page - (va & (page - 1));
            *pte = entry;
            return 0;
        }
    }
    return -1;
#endif
}

#ifndef PSVH_HOST
extern const intptr_t KERNEL_ADDRESS_DMAP_BASE; /* crt của SDK tìm lúc khởi động; 0 khi không thấy */
#endif

static int copy_page(pid_t pid, uint64_t va, uint64_t pa, void *buf, size_t n, int write) {
#ifdef PSVH_HOST
    (void)pa;
    return host_copy(pid, va, buf, n, write);
#else
    (void)pid; (void)va;
    intptr_t at = KERNEL_ADDRESS_DMAP_BASE + (intptr_t)pa;
    return write ? kernel_copyin(buf, at, n) : kernel_copyout(at, buf, n);
#endif
}

static int phys_copy(pid_t pid, uint64_t addr, void *buf, size_t len, int write) {
#ifndef PSVH_HOST
    if (!KERNEL_ADDRESS_DMAP_BASE) return -1;
#endif
    for (size_t done = 0; done < len;) {
        uint64_t pa = 0, room = 0, pte = 0;
        if (translate(pid, addr + done, &pa, &room, &pte) != 0) return -1;
        if (cheat_page_locked(mem_firmware(), pte)) {
            if (cheat_code_refused(mem_firmware(), mem_code_allowed)) {
                mem_code_refused = 1;
                return -1;
            }
            mem_code_touch();
            /* Ghi dấu mất một lúc: game có thể đã đóng hoặc dời trang. */
            if (translate(pid, addr + done, &pa, &room, &pte) != 0) return -1;
        }
        size_t n = len - done < room ? len - done : (size_t)room;
        if (n == 0 || copy_page(pid, addr + done, pa, (uint8_t *)buf + done, n, write) != 0) return -1;
        done += n;
    }
    return 0;
}

#ifdef PSVH_HOST
static int debug_copy(pid_t pid, uint64_t addr, void *buf, size_t len, int write) {
    return mem_firmware() <= 0x820 ? phys_copy(pid, addr, buf, len, write) : -1;
}
#else
#include <ps5/mdbg.h>

/* mdbg mượn danh tính khác cho cả tiến trình trong lúc gọi, nên phải giữ khoá Sony: lượt cài gói đang chạy với danh tính riêng của nó. Không nghỉ sau khi nhả như
 * sony_leave vì đây là lệnh của nhân, không phải thư viện Sony. Khoá bận thì coi như chưa đọc được, lượt sau thử lại. */
static int debug_copy(pid_t pid, uint64_t addr, void *buf, size_t len, int write) {
    int tries = write ? 40 : 4;
    while (pthread_mutex_trylock(&sony_lock) != 0) {
        if (--tries <= 0) return -1;
        nap_ms(5);
    }
    int rc = write ? mdbg_copyin(pid, buf, (intptr_t)addr, len) : mdbg_copyout(pid, (intptr_t)addr, buf, len);
    pthread_mutex_unlock(&sony_lock);
    return rc == 0 ? 0 : -1;
}
#endif

static int use_debug(void) { return mem_firmware() <= 0x820; }

int mem_read(pid_t pid, uint64_t addr, void *out, size_t len) {
    if (len == 0) return 0;
    if (!cheat_addr_ok((intptr_t)addr, (int)len)) return -1;
    if (use_debug()) return debug_copy(pid, addr, out, len, 0);
    if (phys_copy(pid, addr, out, len, 0) == 0) return 0;
    /* Đọc không đổi gì nên được thử thêm đường gỡ lỗi (trang chưa nằm trong bộ nhớ). Không thử khi mã của firmware 14 đang bị khoá. */
    if (mem_firmware() >= 0x1400) return -1;
    return debug_copy(pid, addr, out, len, 0);
}

int mem_write(pid_t pid, uint64_t addr, const void *data, size_t len) {
    uint8_t back[CHEAT_PLAN_MAX_BYTES], copy[CHEAT_PLAN_MAX_BYTES];
    if (len == 0) return 0;
    if (len > sizeof back || !cheat_addr_ok((intptr_t)addr, (int)len)) return -1;
    memcpy(copy, data, len);
    int (*move)(pid_t, uint64_t, void *, size_t, int) = use_debug() ? debug_copy : phys_copy;
    if (move(pid, addr, copy, len, 1) != 0) return -1;
    if (move(pid, addr, back, len, 0) != 0) return -2;
    return memcmp(back, data, len) == 0 ? 0 : -3;
}
