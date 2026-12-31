/* Quyền của tiến trình: root, thư mục gốc thật, mọi capability, và danh tính (authid) theo việc đang làm.
 * Cách nâng quyền theo ps5upload (payload/installer/escalate.c) và PS5 Dump Forge (ps5/installer.c), cả hai GPL-3.0-or-later.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"

#include <stdio.h>
#include <string.h>
#include <sys/types.h>
#include <unistd.h>

#include <ps5/kernel.h>

pthread_mutex_t sony_lock = PTHREAD_MUTEX_INITIALIZER;

int sony_enter(unsigned wait_ms) {
    uint64_t until = mono_ms() + wait_ms;
    while (pthread_mutex_trylock(&sony_lock) != 0) {
        uint64_t now = mono_ms();
        if (now > until && (install_inflight(NULL) || now - until + wait_ms > 12000u)) return -1;
        nap_ms(50);
    }
    return 0;
}

void sony_leave(void) {
    nap_ms(200);
    pthread_mutex_unlock(&sony_lock);
}

void sony_leave_now(void) { pthread_mutex_unlock(&sony_lock); }

int creds_escalate(void) {
    pid_t pid = getpid();
    int rc = 0;
    if (kernel_set_ucred_uid(pid, 0) != 0) rc = -1;
    if (kernel_set_ucred_ruid(pid, 0) != 0) rc = -1;
    if (kernel_set_ucred_svuid(pid, 0) != 0) rc = -1;
    if (kernel_set_ucred_rgid(pid, 0) != 0) rc = -1;
    if (kernel_set_ucred_svgid(pid, 0) != 0) rc = -1;

    intptr_t root = kernel_get_root_vnode();
    if (root) {
        if (kernel_set_proc_rootdir(pid, root) != 0) rc = -1;
        if (kernel_set_proc_jaildir(pid, root) != 0) rc = -1;
    }

    uint8_t caps[16];
    memset(caps, 0xff, sizeof caps);
    if (kernel_set_ucred_caps(pid, caps) != 0) rc = -1;

    /* attrs[0] = 0x80: thiếu dòng này thì Sony từ chối lệnh cài ngay cả khi authid đúng (đo bởi PS5 Dump Forge). */
    uint8_t attrs[32];
    memset(attrs, 0, sizeof attrs);
    attrs[0] = 0x80;
    if (kernel_set_ucred_attrs(pid, attrs) != 0) rc = -1;

    if (creds_set_authid(AUTHID_SAVE_TOOL) != 0) rc = -1;
    return rc;
}

/* Gọi khi đang giữ sony_lock (hoặc lúc khởi động, khi chưa có luồng nào khác). */
int creds_set_authid(uint64_t authid) {
    pid_t pid = getpid();
    for (int i = 0; i < 3; i++) {
        (void)kernel_set_ucred_authid(pid, authid);
        if (kernel_get_ucred_authid(pid) == authid) return 0;
    }
    plog("creds: authid %016llx not set", (unsigned long long)authid);
    return -1;
}

/* Phiên bản firmware dạng BCD 0xMMmm0000 (0x10200000 = 10.20). SDK đọc nó từ libkernel của máy, không đụng bộ nhớ nhân, và giữ đúng cả khi
 * phiên bản báo ra ngoài đã bị giả. */
static uint32_t firmware_bcd(void) {
    static uint32_t cached;
    if (!cached) cached = kernel_get_fw_version();
    return cached;
}

int firmware_major(void) {
    uint32_t v = firmware_bcd();
    return (int)((v >> 28) * 10 + (v >> 24 & 15));
}

void firmware_text(char *out, size_t cap) {
    uint32_t v = firmware_bcd();
    snprintf(out, cap, "%u.%02x", (v >> 28) * 10 + (v >> 24 & 15), v >> 16 & 0xff);
}
