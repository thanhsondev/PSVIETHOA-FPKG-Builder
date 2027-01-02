/* Người dùng của máy: tên, mã tài khoản, kích hoạt tài khoản ngoại tuyến.
 *
 * Bố cục khoá registry, cờ, kiểu và cách suy mã từ tên lấy từ offact (ps5-payload-dev/offact, GPL-3.0) qua ps5upload (payload/src/profile.c).
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"
#include "accounts.h"

#include <dirent.h>
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

int sceUserServiceInitialize(void *);
int sceUserServiceGetUserName(int uid, char *name, size_t cap);
int sceUserServiceGetForegroundUser(int *uid);
int sceRegMgrGetStr(int key, char *out, size_t cap);
int sceRegMgrGetBin(int key, void *out, size_t cap);

/* 16 ô tài khoản, mỗi ô cách nhau 65536. */
#define SLOTS         16
#define KEY(slot, base) ((int)(((slot) - 1) * 65536 + (base)))
#define KEY_UID(s)    KEY(s, 125829376)
#define KEY_NAME(s)   KEY(s, 125829632)
#define KEY_ID(s)     KEY(s, 125830400)
#define KEY_FLAGS(s)  KEY(s, 125831168)
#define KEY_TYPE(s)   KEY(s, 125874183)
/* Cỡ đúng của mục tên và kiểu trong registry: ghi cỡ khác bị trả 0x800D0208. */
#define FIELD_BYTES   17
#define ACTIVE_FLAGS  0x1002

static void user_service_once(void) { sceUserServiceInitialize(NULL); }
static void user_service(void) {
    static pthread_once_t once = PTHREAD_ONCE_INIT;
    pthread_once(&once, user_service_once);
}

static int compare_u32(const void *a, const void *b) {
    uint32_t x = *(const uint32_t *)a, y = *(const uint32_t *)b;
    return x < y ? -1 : x > y;
}

int local_users(uint32_t *out, int cap) {
    DIR *d = opendir("/user/home");
    int n = 0;
    if (!d) return 0;
    struct dirent *e;
    while (n < cap && (e = readdir(d)) != NULL) {
        char *end = NULL;
        if (strlen(e->d_name) != 8 || e->d_name[0] == '.') continue;
        unsigned long id = strtoul(e->d_name, &end, 16);
        if (end && *end == 0 && id != 0) out[n++] = (uint32_t)id;
    }
    closedir(d);
    qsort(out, (size_t)n, sizeof *out, compare_u32);
    return n;
}

int user_name(uint32_t uid, char *out, size_t cap) {
    char name[FIELD_BYTES + 1] = "";
    char path[64];
    user_service();
    if (sceUserServiceGetUserName((int)uid, name, FIELD_BYTES) != 0 || !name[0]) {
        /* Người dùng chưa đăng nhập ở vài firmware: tên còn nằm trong thư mục của họ. */
        snprintf(path, sizeof path, "/user/home/%08x/username.dat", (unsigned)uid);
        if (read_small_file(path, name, FIELD_BYTES) <= 0) name[0] = 0;
    }
    snprintf(out, cap, "%s", name);
    return out[0] ? 0 : -1;
}

int user_slot(uint32_t uid) {
    char name[64];
    if (user_name(uid, name, sizeof name) != 0) return -1;
    for (int s = 1; s <= SLOTS; s++) {
        char slot[32] = "";
        if (sceRegMgrGetStr(KEY_NAME(s), slot, sizeof slot) >= 0 && strcmp(slot, name) == 0) return s;
    }
    return -2;
}

int name_is_shared(const char *name) {
    uint32_t users[32];
    char other[64];
    int same = 0;
    for (int i = 0, n = local_users(users, 32); i < n; i++) same += user_name(users[i], other, sizeof other) == 0 && strcmp(other, name) == 0;
    return same > 1;
}

int slot_by_id(uint32_t uid) {
    int (*get)(int, int *) = (int (*)(int, int *))dlsym(RTLD_DEFAULT, "sceRegMgrGetInt");
    for (int s = 1; get && s <= SLOTS; s++) {
        int id = 0;
        if (get(KEY_UID(s), &id) == 0 && (uint32_t)id == uid) return s;
    }
    return 0;
}

int slot_account(int slot, uint64_t *account) {
    *account = 0;
    return sceRegMgrGetBin(KEY_ID(slot), account, sizeof *account) < 0 ? -3 : 0;
}

int user_account(uint32_t uid, uint64_t *account) {
    *account = 0;
    int slot = user_slot(uid);
    return slot < 0 ? slot : slot_account(slot, account);
}

uint32_t front_user(void) {
    int uid = 0;
    user_service();
    return sceUserServiceGetForegroundUser(&uid) == 0 && uid != -1 ? (uint32_t)uid : 0;
}

/* Mọi lệnh hỏi dịch vụ người dùng và registry nằm trong khoá Sony: hai lệnh chồng lên nhau làm sập máy (CE-108262-9, ps5upload runtime.c), và lúc một gói đang được
 * giao thì danh tính của tiến trình khác nên registry từ chối. */

/* USERS */
int cmd_users(reply_t *r) {
    uint32_t users[32];
    int n = local_users(users, 32);
    if (sony_enter(5000) != 0) return reply_fail(r, "busy", "a package is being handed to the console");
    uint32_t front = front_user();
    reply_raw(r, "OK");
    for (int i = 0; i < n; i++) {
        char name[64];
        uint64_t account = 0;
        user_name(users[i], name, sizeof name);
        int why = user_account(users[i], &account);
        reply_raw(r, "\nUSER");
        reply_hex(r, "uid", users[i], 8);
        reply_str(r, "name", name);
        if (why == 0) reply_hex(r, "account", account, 16);
        else reply_int(r, "account_error", why); /* không đọc được: khác với "chưa kích hoạt" */
        reply_int(r, "front", front == users[i]);
    }
    sony_leave_now();
    return 0;
}

/* Mã tài khoản suy từ tên như offact: FNV-1a khởi đầu bằng 0 (phép chia nguyên trong bản gốc cho ra 0; giữ nguyên để ra cùng một mã). Bit cao nhất thì bỏ: mã thật của PSN luôn dưới 2^63, và
 * PXPlay hỏi mã dạng số với tối đa 19 chữ số, mà một nửa số tên cho ra mã lớn hơn thế. */
static uint64_t account_from_name(const char *name) {
    uint64_t h = 0;
    for (; *name; name++) h = 0x100000001B3ULL * (h ^ (uint8_t)*name);
    return h & INT64_MAX;
}

/* ACCOUNT <uid> <mã 16 hex | auto>: đặt mã tài khoản cho người dùng ngoại tuyến (kiểu "np", cờ 0x1002). Hỏng giữa chừng thì trả lại như cũ. */
int cmd_account(int argc, char **argv, reply_t *r) {
    typedef int (*set_int_fn)(int, int);
    typedef int (*set_bytes_fn)(int, const void *, size_t);
    if (argc < 3) return reply_fail(r, "bad_request", "ACCOUNT <uid> <account|auto>");
    uint64_t uid64, account = 0;
    int own_name = strcmp(argv[2], "auto") == 0;
    if (!parse_hex(argv[1], 8, &uid64)) return reply_fail(r, "no_user", "a user id is 8 hex digits");
    if (!own_name && (!parse_hex(argv[2], 16, &account) || account == 0)) return reply_fail(r, "bad_account", "an account id is 16 hex digits, not all zero");
    uint32_t uid = (uint32_t)uid64;
    /* Hàm ghi được tìm lúc chạy: thiếu một ký hiệu lúc nạp thì cả helper không khởi động được. */
    set_int_fn set_int = (set_int_fn)dlsym(RTLD_DEFAULT, "sceRegMgrSetInt");
    set_bytes_fn set_str = (set_bytes_fn)dlsym(RTLD_DEFAULT, "sceRegMgrSetStr");
    set_bytes_fn set_bin = (set_bytes_fn)dlsym(RTLD_DEFAULT, "sceRegMgrSetBin");
    if (!set_int || !set_str || !set_bin) return reply_fail(r, "unsupported", "this firmware does not offer the registry calls");
    char type[FIELD_BYTES] = "np", old_type[FIELD_BYTES + 1] = ""; /* Sony đọc đủ 17 byte dù chuỗi ngắn hơn */
    uint64_t old_account = 0;
    int rc, step = 0;
    char name[64];
    if (sony_enter(5000) != 0) return reply_fail(r, "busy", "a package is being handed to the console");
    int slot = user_slot(uid);
    if (slot < 0 || user_name(uid, name, sizeof name) != 0) {
        sony_leave_now();
        return reply_fail(r, "no_user", "user %08x has no account slot", (unsigned)uid);
    }
    if (name_is_shared(name)) {
        sony_leave_now();
        return reply_fail(r, "same_name", "%s", name);
    }
    if (own_name) account = account_from_name(name);
    int known = sceRegMgrGetBin(KEY_ID(slot), &old_account, sizeof old_account) >= 0 && sceRegMgrGetStr(KEY_TYPE(slot), old_type, FIELD_BYTES) >= 0;
    if ((rc = set_bin(KEY_ID(slot), &account, sizeof account)) == 0 && ++step && (rc = set_str(KEY_TYPE(slot), type, FIELD_BYTES)) == 0 && ++step)
        rc = set_int(KEY_FLAGS(slot), ACTIVE_FLAGS);
    if (rc != 0 && known) {
        if (step >= 2) set_str(KEY_TYPE(slot), old_type, FIELD_BYTES);
        if (step >= 1) set_bin(KEY_ID(slot), &old_account, sizeof old_account);
    }
    sony_leave();
    plog("account: slot %d (%08x) -> %016llx: 0x%08x", slot, (unsigned)uid, (unsigned long long)account, (unsigned)rc);
    if (rc != 0) return reply_fail(r, "registry", "0x%08x%s", (unsigned)rc, known || step == 0 ? "" : "; the old values were not known, so nothing was put back");
    reply_raw(r, "OK");
    reply_hex(r, "account", account, 16);
    return 0;
}
