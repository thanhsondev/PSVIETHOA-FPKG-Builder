/* dlc_probe: game này thấy những DLC nào? SPDX-License-Identifier: GPL-3.0-or-later
 *
 * "PS5 báo đã cài" không nói lên điều đó: gói game mang bộ giả lập DLC thì game hỏi bộ giả lập và không thấy gói DLC nào. Chương trình này mở game, dừng nó ở câu lệnh đầu
 * tiên của eboot.bin, gọi đúng các hàm libSceAppContent / libSceNpEntitlementAccess trong tiến trình của game, đọc thử tệp trong từng DLC, rồi thả game ra. Nó không ghi gì
 * vào game. Kết quả in ra kết nối tới trình nạp (cổng 9021). Cách mở và dừng game học từ hbldr của websrv (John Törnblom).
 */
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>
#include <sys/event.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <sys/sysctl.h>
#include <sys/wait.h>
#include <ps5/kernel.h>
#include "pt.h"

#ifndef TITLE
#error "make TITLE=PPSA12345"
#endif
#define MAX_DLC 64
#define MAX_FILES 12

typedef struct { uint32_t size, user_id, app_opt; uint64_t crash_report; uint32_t check_flag; } launch_ctx_t;
int sceUserServiceInitialize(void *);
int sceUserServiceGetForegroundUser(uint32_t *);
int sceSystemServiceGetAppIdOfRunningBigApp(void);
int sceSystemServiceLaunchApp(const char *, char **, launch_ctx_t *);

static pid_t game;
static intptr_t stop_at;    /* chỗ đặt int3: câu lệnh đầu của eboot.bin */
static struct reg entry;    /* thanh ghi của game lúc tới đó */
static int broken;          /* một lời gọi đã hỏng: đóng game thay vì thả nó chạy tiếp */
static int launched = -1;

static void nap(int ms) { struct timespec t = { ms / 1000, (ms % 1000) * 1000000L }; nanosleep(&t, NULL); }
static void too_long(int sig) { (void)sig; puts("timed out"); fflush(stdout); _exit(9); }

static pid_t find_pid(const char *name) {
    int mib[4] = { CTL_KERN, KERN_PROC, 8, 0 };
    size_t n = 0;
    pid_t pid = -1;
    if (sysctl(mib, 4, NULL, &n, NULL, 0)) return -1;
    n += 65536;
    uint8_t *all = malloc(n);
    if (!all || sysctl(mib, 4, all, &n, NULL, 0)) return -1;
    for (uint8_t *p = all; p < all + n; p += *(int *)p) if (!strcmp(name, (char *)&p[447])) pid = *(pid_t *)&p[72];
    free(all);
    return pid;
}

static void *launch(void *arg) {
    char *none[1] = { NULL };
    launch_ctx_t ctx;
    (void)arg;
    memset(&ctx, 0, sizeof ctx);
    ctx.size = sizeof ctx;
    launched = sceUserServiceGetForegroundUser(&ctx.user_id) ? -1 : sceSystemServiceLaunchApp(TITLE, none, &ctx);
    return NULL;
}

/* Tín hiệu làm game dừng; -1 = hết giờ, -2 = game đã thoát. */
static int wait_stop(int ms) {
    int status = 0;
    for (int i = 0; i < ms; i++, nap(1)) {
        pid_t pid = waitpid(game, &status, WNOHANG);
        if (pid == game) return WIFSTOPPED(status) ? WSTOPSIG(status) : -2;
        if (pid < 0 && errno != EINTR) return -2;
    }
    return -1;
}

/* Gọi một hàm trong game. Địa chỉ trở về trỏ vào int3 còn đặt ở stop_at nên game dừng lại ngay khi hàm xong. */
static long call(const char *name, intptr_t fn, long a, long b, long c, long d, long f) {
    struct reg r = entry;
    if (broken) return -1;
    if (!fn) { printf("  %s: not found\n", name); return -1; }
    r.r_rsp = ((entry.r_rsp - 0x4000) & ~15L) - 8;
    r.r_rip = fn; r.r_rdi = a; r.r_rsi = b; r.r_rdx = c; r.r_rcx = d; r.r_r9 = f; r.r_rax = 0;
    if (pt_setlong(game, r.r_rsp, stop_at) || pt_setregs(game, &r) || pt_continue(game, 0)) { printf("  %s: %s\n", name, strerror(errno)); broken = 1; return -1; }
    for (;;) {
        int sig = wait_stop(15000);
        if (sig == SIGTRAP && !pt_getregs(game, &r) && r.r_rip == stop_at + 1) return r.r_rax;
        if ((sig == SIGTRAP || sig == SIGCONT || sig == SIGSTOP) && !pt_continue(game, 0)) continue;
        printf("  %s: stopped by %d\n", name, sig);
        broken = 1;
        return -1;
    }
}

static intptr_t in_libkernel(const char *name) {
    intptr_t fn = kernel_dynlib_dlsym(game, 0x1, name);
    return fn ? fn : kernel_dynlib_dlsym(game, 0x2001, name);
}

/* Thư viện nằm trong hộp cát của game: công cụ backport đã gắn bản giả lập đè lên thì đây chính là bản giả lập, đúng như game sẽ nạp. */
static uint32_t load(intptr_t mem, const char *word, const char *name) {
    uint32_t handle = 0;
    char path[128];
    if (!kernel_dynlib_handle(game, name, &handle) && handle) return handle;
    snprintf(path, sizeof path, "/%s/common/lib/%s", word, name);
    pt_copyin(game, path, mem, strlen(path) + 1);
    pt_setlong(game, mem + 0x200, 0);
    int rc = (int)call("sceKernelLoadStartModule", in_libkernel("sceKernelLoadStartModule"), mem, 0, 0, 0, mem + 0x200);
    if (rc <= 0) printf("%s: 0x%08x\n", name, (unsigned)rc);
    return rc > 0 ? (uint32_t)rc : 0;
}
#define FN(lib, name) name, kernel_dynlib_dlsym(game, lib, name)

static void hex(const uint8_t *data, int n) { for (int i = 0; i < n; i++) printf("%02x", data[i]); }

/* Vài tệp đầu tiên của một DLC đã gắn, với cỡ và 16 byte đầu để so với nguồn. */
static void list(intptr_t mem, const char *folder, int depth, int *left) {
    static char names[3][4096];
    long got, fd;
    pt_copyin(game, folder, mem, strlen(folder) + 1);
    if (depth > 2 || (fd = pt_syscall(game, SYS_open, mem, O_RDONLY, 0)) < 0 || fd > 100000) return;
    got = pt_syscall(game, SYS_getdents, fd, mem + 0x1000, 4096);
    memset(names[depth], 0, 4096);
    if (got > 0 && got <= 4096) pt_copyout(game, mem + 0x1000, names[depth], got);
    pt_syscall(game, SYS_close, fd);
    for (long at = 0; at < got && *left > 0; at += *(uint16_t *)(names[depth] + at + 4)) {
        const char *entry_name = names[depth] + at + 8;
        char path[300];
        uint8_t head[16] = { 0 };
        if (!*(uint16_t *)(names[depth] + at + 4)) break;
        if (entry_name[0] == '.') continue;
        snprintf(path, sizeof path, "%s/%s", folder, entry_name);
        if (names[depth][at + 6] == 4) { list(mem, path, depth + 1, left); continue; }
        pt_copyin(game, path, mem, strlen(path) + 1);
        if ((fd = pt_syscall(game, SYS_open, mem, O_RDONLY, 0)) < 0 || fd > 100000) { printf("    %s: cannot be opened\n", path); continue; }
        long shown = pt_syscall(game, SYS_read, fd, mem + 0x1000, sizeof head);
        pt_copyout(game, mem + 0x1000, head, sizeof head);
        printf("    %s: %ld bytes, starts with ", path, pt_syscall(game, SYS_lseek, fd, 0, SEEK_END));
        hex(head, shown > 0 && shown <= 16 ? (int)shown : 0);
        puts("");
        pt_syscall(game, SYS_close, fd);
        (*left)--;
    }
}

static void ask(void) {
    static const char *const kinds[] = { "NONE", "PSGD", "PSAC", "PSAL", "PSCONS", "PSVC", "PSSUBS" };
    char word[64] = "", labels[MAX_DLC][20];
    intptr_t mem = pt_mmap(game, 0, 0x10000, PROT_READ | PROT_WRITE, MAP_ANONYMOUS | MAP_PRIVATE, -1, 0);
    if (!mem || mem == -1) { puts("no memory in the game"); return; }
    intptr_t hits = mem + 0x3000, label = mem + 0x3100, out = mem + 0x3200, zero = mem + 0x3400, items = mem + 0x4000;
    long at = call("sceKernelGetFsSandboxRandomWord", in_libkernel("sceKernelGetFsSandboxRandomWord"), 0, 0, 0, 0, 0);
    if (at && at != -1) pt_copyout(game, at, word, sizeof word - 1);

    uint32_t lib = load(mem, word, "libSceAppContent.sprx");
    if (!lib) return;
    call(FN(lib, "sceAppContentInitialize"), zero, zero + 0x100, 0, 0, 0);
    long rc = call(FN(lib, "sceAppContentGetAddcontInfoList"), 0, items, MAX_DLC, hits, 0);
    int count = pt_getint(game, hits);
    printf("sceAppContentGetAddcontInfoList: 0x%08x, %d DLC\n", (unsigned)rc, count);
    if (rc || count < 0 || count > MAX_DLC) count = 0;
    for (int i = 0; i < count && !broken; i++) {
        uint8_t item[24], key[16] = { 0 };
        char mount[17] = "";
        int left = MAX_FILES;
        pt_copyout(game, items + i * 24, item, sizeof item);
        memcpy(labels[i], item, 20);
        labels[i][17] = 0;
        pt_copyin(game, labels[i], label, 20);
        long key_rc = call(FN(lib, "sceAppContentGetEntitlementKey"), 0, label, out, 0, 0);
        pt_copyout(game, out, key, sizeof key);
        long mount_rc = call(FN(lib, "sceAppContentAddcontMount"), 0, label, out, 0, 0);
        if (!mount_rc) pt_copyout(game, out, mount, 16);
        printf("  %-16s status %u, key 0x%08x ", labels[i], *(uint32_t *)(item + 20), (unsigned)key_rc);
        hex(key, 16);
        printf(", mount 0x%08x %s\n", (unsigned)mount_rc, mount);
        if (mount_rc) continue;
        list(mem, mount, 0, &left);
        pt_copyin(game, mount, out, 16);
        call(FN(lib, "sceAppContentAddcontUnmount"), out, 0, 0, 0, 0);
    }

    if (!(lib = load(mem, word, "libSceNpEntitlementAccess.sprx"))) return;
    call(FN(lib, "sceNpEntitlementAccessInitialize"), zero, zero + 0x100, 0, 0, 0);
    pt_setint(game, hits, 0);
    rc = call(FN(lib, "sceNpEntitlementAccessGetAddcontEntitlementInfoList"), 0, items, MAX_DLC, hits, 0);
    count = pt_getint(game, hits);
    printf("sceNpEntitlementAccessGetAddcontEntitlementInfoList: 0x%08x, %d DLC\n", (unsigned)rc, count);
    for (int i = 0; !rc && i < count && i < MAX_DLC; i++) {
        uint8_t item[28];
        pt_copyout(game, items + i * 28, item, sizeof item);
        uint32_t kind = *(uint32_t *)(item + 20);
        item[17] = 0;
        printf("  %-16s %s, status %u\n", item, kind < 7 ? kinds[kind] : "?", *(uint32_t *)(item + 24));
    }
}

static int give_up(const char *what) {
    printf("%s: %s\n", what, strerror(errno));
    if (game > 0) pt_detach(game, SIGKILL);
    return 1;
}

int main(void) {
    struct kevent event;
    struct timespec patience = { 20, 0 };
    pthread_t thread;
    uint8_t original = 0, int3 = 0xcc;
    int sig;
    setvbuf(stdout, NULL, _IOLBF, 0);
    signal(SIGALRM, too_long);
    alarm(75);
    sceUserServiceInitialize(NULL);
    if (sceSystemServiceGetAppIdOfRunningBigApp() > 0) { puts("a game is running, nothing was touched"); return 2; }

    /* Bắt tiến trình game ngay khi SceSysCore tạo ra nó. */
    int queue = kqueue();
    EV_SET(&event, find_pid("SceSysCore.elf"), EVFILT_PROC, EV_ADD | EV_ENABLE | EV_CLEAR, NOTE_FORK | NOTE_EXEC | NOTE_TRACK, 0, NULL);
    if (queue < 0 || kevent(queue, &event, 1, NULL, 0, NULL) < 0) return give_up("SceSysCore");
    pthread_create(&thread, NULL, launch, NULL);
    do {
        if (kevent(queue, NULL, 0, &event, 1, &patience) <= 0) { printf("the game did not start: 0x%08x\n", (unsigned)launched); return 3; }
    } while (!(event.fflags & NOTE_CHILD));
    pid_t pid = (pid_t)event.ident;
    if (pt_attach(pid)) return give_up("attach");
    game = pid;
    if (pt_follow_exec(game) || pt_continue(game, SIGCONT) || pt_await_exec(game)) return give_up("exec");
    pt_lwp_events(game, 0);

    /* 599: nạp các thư viện game cần. Sau đó mới biết câu lệnh đầu của eboot.bin nằm đâu. */
    pt_syscall(game, 599);
    stop_at = kernel_dynlib_entry_addr(game, 0);
    int protection = kernel_get_vmem_protection(game, stop_at, 1);
    intptr_t page = stop_at & ~0x3fffL;
    if (!stop_at || kernel_mprotect(game, page, 0x4000, PROT_READ | PROT_WRITE | PROT_EXEC) || pt_copyout(game, stop_at, &original, 1) || pt_copyin(game, &int3, stop_at, 1)) return give_up("breakpoint");
    if (pt_continue(game, SIGCONT)) return give_up("continue");
    while ((sig = wait_stop(20000)) > 0 && (pt_getregs(game, &entry) || entry.r_rip != stop_at + 1)) {
        if ((sig != SIGTRAP && sig != SIGCONT && sig != SIGSTOP) || pt_continue(game, 0)) return give_up("the game stopped early");
    }
    if (sig <= 0) return give_up("the game never reached its first instruction");

    ask();

    /* Trả mọi thứ về như cũ rồi thả game. */
    entry.r_rip = stop_at;
    broken |= pt_copyin(game, &original, stop_at, 1) || pt_setregs(game, &entry);
    if (protection > 0) kernel_mprotect(game, page, 0x4000, protection);
    pt_detach(game, broken ? SIGKILL : 0);
    for (int i = 0; i < 100 && launched == -1; i++) nap(100);
    puts("done");
    return 0;
}
