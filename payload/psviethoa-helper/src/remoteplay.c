/* Remote Play: bật dịch vụ của máy, tạo mã PIN để ghép một thiết bị (Chiaki, chiaki-ng, PXPlay, PS Remote Play), rồi chờ máy báo đã ghép.
 *
 * Cách gọi libSceRemoteplay, ý nghĩa của trạng thái và hai mã lỗi lấy từ linkdev (ps5-payload-dev/linkdev, John Törnblom, GPL-3.0-or-later). Khoá registry, quyền
 * theo từng người dùng từ firmware 10.00, bảng thiết bị đã ghép, mã "đã khởi tạo" và cách làm mã PIN hết hiệu lực lấy từ ps5upload (payload/src/remoteplay.c,
 * rp_pair.c, include/rp_keys.h, GPL-3.0-or-later). Không bao giờ dừng hay mở lại dịch vụ SceRemotePlay của máy: việc đó từng làm treo một PS5 Pro (ps5upload).
 * SPDX-License-Identifier: GPL-3.0-or-later */
#include "psvh.h"
#include "accounts.h"

#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* ── Khoá registry ──────────────────────────────────────────────────────── */

#define KEY_SERVICE     1098973184                                  /* "Bật Remote Play" của cả máy */
#define KEY_USER_ID(s)  ((int)(((s) - 1) * 65536 + 125829376))      /* 16 ô người dùng */
#define KEY_ALLOWED(s)  ((int)(((s) - 1) * 65536 + 125859841))      /* người dùng này được dùng Remote Play (firmware 10.00 trở lên) */
#define KEY_DEVICE(s)   ((int)(((s) - 1) * 65536 + 1090584832))     /* 32 thiết bị đã ghép: người dùng của từng thiết bị. Khoá bí mật của chúng không bao giờ được đọc. */
#define USER_SLOTS   16
#define DEVICE_SLOTS 32

/* ── libSceRemoteplay ───────────────────────────────────────────────────── */

#define ALREADY_READY   ((int)0x80FC0003)   /* đã khởi tạo từ lần trước trong tiến trình này: nghĩa là sẵn sàng */
#define WRONG_PIN       0x80FC1047u
#define WRONG_ACCOUNT   0x80FC1040u
#define LEFT_EARLY      0x80FC1045u         /* thiết bị ngắt giữa chừng; 1046 = nó im lặng quá lâu (tên trong ps5-remoteplay-get-pin) */
#define WENT_SILENT     0x80FC1046u
#define IN_USE          ((int)0x80FC0101)   /* một phiên Remote Play đang chạy, hoặc vừa dứt chưa tới nửa phút (gặp trên 10.20; ps5upload ghi cùng nghĩa) */
/* Danh tính của tiến trình hệ thống, như ps5upload dùng cho các lệnh này. */
#define AUTHID_REMOTE   0x4800000000000006ULL
#define CALL_MS         30000u              /* lệnh Sony không trả về trong chừng này thì watchdog kết thúc helper */

/* Một mã dùng được năm phút. */
static unsigned pin_ms(void) {
#ifdef PSVH_HOST
    const char *text = getenv("PSVH_PIN_MS");
    if (text) return (unsigned)atoi(text);
#endif
    return 300000u;
}

typedef int (*get_int_fn)(int, int *);
typedef int (*set_int_fn)(int, int);
typedef int (*logins_fn)(int *);

/* Mở thư viện lúc cần chứ không khai báo lúc nối: máy nào thiếu nó thì helper vẫn chạy. Chỉ gọi khi giữ khoá Sony. */
static struct {
    int tried;
    int ready;      /* init đã xong trong tiến trình này */
    int (*init)(void *, size_t);
    int (*make_pin)(uint32_t *);
    int (*outcome)(int *, int *);
    int (*drop_pin)(int);
    int (*session)(int, int *);
} rp;

static int library(void) {
    if (!rp.tried) {
        static const char *const paths[] = { "/system/common/lib/libSceRemoteplay.sprx", "/system_ex/common_ex/lib/libSceRemoteplay.sprx", "/system/priv/lib/libSceRemoteplay.sprx" };
        void *lib = NULL;
        for (size_t i = 0; i < sizeof paths / sizeof paths[0] && !lib; i++) lib = dlopen(paths[i], RTLD_NOW);
        if (!lib) lib = RTLD_DEFAULT;
        rp.init = (int (*)(void *, size_t))dlsym(lib, "sceRemoteplayInitialize");
        rp.make_pin = (int (*)(uint32_t *))dlsym(lib, "sceRemoteplayGeneratePinCode");
        rp.outcome = (int (*)(int *, int *))dlsym(lib, "sceRemoteplayConfirmDeviceRegist");
        rp.drop_pin = (int (*)(int))dlsym(lib, "sceRemoteplayNotifyPinCodeError");
        rp.session = (int (*)(int, int *))dlsym(lib, "sceRemoteplayGetConnectionStatus");
        rp.tried = 1;
        plog("remoteplay: library %s", rp.init && rp.make_pin && rp.outcome ? "ready" : "not on this firmware");
    }
    return rp.init && rp.make_pin && rp.outcome;
}

static int read_int(int key, int *value) {
    get_int_fn get = (get_int_fn)dlsym(RTLD_DEFAULT, "sceRegMgrGetInt");
    *value = 0;
    return get ? get(key, value) : -1;
}

static int write_int(int key, int value) {
    set_int_fn set = (set_int_fn)dlsym(RTLD_DEFAULT, "sceRegMgrSetInt");
    return set ? set(key, value) : -1;
}

/* Khoá Sony và danh tính của dịch vụ Remote Play đi cùng nhau: danh tính là của cả tiến trình nên phải trả lại trước khi nhả khoá. */
static void take_identity(void) { creds_set_authid(AUTHID_REMOTE); }
static void give_back(void) { creds_set_authid(AUTHID_SAVE_TOOL); }

/* ── Người dùng được ghép ───────────────────────────────────────────────── */

static int slot_of(uint32_t uid) {
    for (int s = 1; s <= USER_SLOTS; s++) {
        int id = 0;
        if (read_int(KEY_USER_ID(s), &id) == 0 && (uint32_t)id == uid) return s;
    }
    return 0;
}

/* Máy chỉ nhận mã tài khoản của người đang đăng nhập. Ưu tiên người ở phía trước; ở màn hình chính có firmware báo không có ai ở phía trước dù vẫn có người đăng
 * nhập, khi đó lấy người đăng nhập đầu tiên đã có mã. 0 = không có ai dùng được. */
static uint32_t pairing_user(uint64_t *account) {
    uint32_t uid = front_user();
    if (uid && user_account(uid, account) == 0 && *account) return uid;
    int ids[16];
    for (size_t i = 0; i < 16; i++) ids[i] = -1;
    logins_fn logins = (logins_fn)dlsym(RTLD_DEFAULT, "sceUserServiceGetLoginUserIdList");
    if (logins && logins(ids) == 0)
        for (size_t i = 0; i < 16; i++)
            if (ids[i] > 0 && user_account((uint32_t)ids[i], account) == 0 && *account) return (uint32_t)ids[i];
    *account = 0;
    return 0;
}

/* Quyền dùng Remote Play của từng người: 1 / 0; -1 = firmware này không có mục đó, hoặc không đọc được. */
static int user_allowed(uint32_t uid) {
    int slot, allowed = 0;
    if (firmware_major() < 10 || !uid || !(slot = slot_of(uid))) return -1;
    return read_int(KEY_ALLOWED(slot), &allowed) == 0 ? allowed == 1 : -1;
}

static int paired_devices(void) {
    int n = 0;
    for (int s = 1; s <= DEVICE_SLOTS; s++) {
        int uid = 0;
        n += read_int(KEY_DEVICE(s), &uid) == 0 && uid != 0 && uid != -1;
    }
    return n;
}

/* ── Lượt ghép ──────────────────────────────────────────────────────────── */

enum { IDLE, WAITING, PAIRED, FAILED, EXPIRED };
static const char *const state_name[] = { "idle", "waiting", "paired", "failed", "expired" };

/* Khoá riêng, không bao giờ giữ khi đang gọi Sony: huỷ và hỏi trạng thái không phải đợi một lệnh Sony chậm. */
static struct {
    pthread_mutex_t lock;
    int      state;
    unsigned turn;      /* tăng ở mỗi mã mới và mỗi lần huỷ: câu trả lời cho mã cũ thì bỏ */
    int      owed;      /* còn một mã đã bỏ mà máy chưa được báo */
    int      devices;   /* số thiết bị đã ghép lúc tạo mã */
    int      watched;   /* luồng chờ đang chạy */
    uint64_t until;
    char     pin[12];
    char     why[24];
} turn = { .lock = PTHREAD_MUTEX_INITIALIZER };

static void end_turn(int state, const char *why) { /* gọi khi giữ turn.lock */
    turn.state = state;
    turn.pin[0] = 0;
    snprintf(turn.why, sizeof turn.why, "%s", why);
}

/* Một lần hỏi máy: hết hạn chưa, đã ghép chưa. Chỉ gọi khi giữ khoá Sony. */
static void look(void) {
    pthread_mutex_lock(&turn.lock);
    if (turn.state == WAITING && mono_ms() >= turn.until) {
        end_turn(EXPIRED, "");
        turn.owed = 1;
    }
    int waiting = turn.state == WAITING, owed = turn.owed, before = turn.devices;
    unsigned mine = turn.turn;
    turn.owed = 0;
    pthread_mutex_unlock(&turn.lock);
    if (!waiting && !owed) return;  /* không có mã nào: không hỏi Sony, không đổi danh tính */

    int status = 0, error = 0, rc = -1;
    take_identity();
    if (owed && rp.drop_pin) rp.drop_pin(1);
    if (waiting) rc = rp.outcome(&status, &error);
    give_back();
    if (!waiting) return;
    int final = rc == 0 && status >= 2 && status <= 4;  /* 2 đã ghép, 3 bị từ chối, 4 máy ngừng lượt ghép */
    /* Bảng thiết bị chỉ dài thêm khi có máy vừa ghép xong: đủ để biết, kể cả khi lệnh trên không nói. */
    int grew = !final && paired_devices() > before;
    if (!final && !grew) return;

    int done = 0, failed = 0;
    pthread_mutex_lock(&turn.lock);
    if (turn.turn == mine && turn.state == WAITING) {
        if (grew || status == 2) {
            end_turn(PAIRED, "");
            done = 1;
        } else {
            char code[24];
            snprintf(code, sizeof code, "0x%08x", (unsigned)error);
            end_turn(FAILED, (uint32_t)error == WRONG_PIN ? "pin" : (uint32_t)error == WRONG_ACCOUNT ? "account" : (uint32_t)error == LEFT_EARLY || (uint32_t)error == WENT_SILENT ? "network"
                           : status == 4 ? "stopped" : code);
            turn.owed = 1;
            failed = 1;
        }
    }
    pthread_mutex_unlock(&turn.lock);
    if (done || failed) plog("remoteplay: %s (status %d, 0x%08x)", done ? "paired" : "refused", status, (unsigned)error);
    if (done) toast("PSVIETHOA Helper\nRemote Play: device paired");
}

/* Chờ cho tới khi mã được dùng, hết hạn hay bị huỷ, kể cả khi ứng dụng trên máy tính đã đóng: nhờ vậy mã nào cũng được báo hết hiệu lực đúng lúc. */
static void *wait_for_device(void *arg) {
    (void)arg;
    name_thread("psvh-remote");
    for (;;) {
        pthread_mutex_lock(&turn.lock);
        int more = turn.state == WAITING || turn.owed;
        if (!more) turn.watched = 0;
        pthread_mutex_unlock(&turn.lock);
        if (!more) return NULL;
        if (!rest_quiet() && pthread_mutex_trylock(&sony_lock) == 0) {
            look();
            sony_leave_now();
        }
        nap_ms(2000);
    }
}

/* Người này đang chơi từ xa không: 1 / 0; -1 = không biết. Chỉ hỏi khi thư viện đã khởi tạo cho một mã PIN: có nơi lệnh khởi tạo không bao giờ trả về (ps5-remoteplay-get-pin), nên mở trang ra xem thì
 * không được gọi nó. */
static int in_session(uint32_t uid) {
    int status = 0;
    if (!rp.ready || !rp.session || !uid) return -1;
    take_identity();
    int rc = rp.session((int)uid, &status);
    give_back();
    return rc == 0 ? status == 1 : -1;
}

/* ── Lệnh ───────────────────────────────────────────────────────────────── */

static int reply_state(reply_t *r) { /* gọi khi giữ khoá Sony */
    uint64_t account = 0;
    uint32_t uid = pairing_user(&account);
    int on = 0, known = read_int(KEY_SERVICE, &on) == 0;
    reply_raw(r, "OK");
    reply_int(r, "supported", library());
    reply_int(r, "on", known ? on == 1 : -1);
    reply_int(r, "allowed", user_allowed(uid));
    reply_hex(r, "uid", uid, 8);
    reply_hex(r, "account", account, 16);
    reply_int(r, "devices", paired_devices());
    reply_int(r, "session", in_session(uid));
    pthread_mutex_lock(&turn.lock);
    uint64_t now = mono_ms();
    reply_str(r, "state", state_name[turn.state]);
    if (turn.state == WAITING) {
        reply_str(r, "pin", turn.pin);
        reply_int(r, "left", turn.until > now ? (long long)((turn.until - now + 999) / 1000) : 0);
    }
    if (turn.state == FAILED) reply_str(r, "why", turn.why);
    pthread_mutex_unlock(&turn.lock);
    return 0;
}

/* Bật hay tắt Remote Play của máy; bật thì cho phép luôn người dùng sắp ghép (từ firmware 10.00 máy hỏi riêng từng người). */
static int switch_service(int on, reply_t *r) {
    uint64_t account = 0;
    uint32_t uid = on ? pairing_user(&account) : 0;
    int slot = uid && firmware_major() >= 10 ? slot_of(uid) : 0;
    int rc = write_int(KEY_SERVICE, on);
    if (rc == 0 && slot) rc = write_int(KEY_ALLOWED(slot), 1);
    plog("remoteplay: switched %s: 0x%08x", on ? "on" : "off", (unsigned)rc);
    return rc == 0 ? reply_state(r) : reply_fail(r, "remote_switch", "0x%08x", (unsigned)rc);
}

static int new_pin(reply_t *r) {
    uint64_t account = 0;
    uint32_t uid, pin = 0;
    int on = 0, rc;
    if (!library()) return reply_fail(r, "unsupported", "libSceRemoteplay is not on this firmware");
    if (!(uid = pairing_user(&account))) return reply_fail(r, "remote_no_account", "no signed-in user has an account id");
    if ((read_int(KEY_SERVICE, &on) == 0 && on != 1) || user_allowed(uid) == 0) return reply_fail(r, "remote_off", "Remote Play is switched off on the console, or for this user");

    pthread_mutex_lock(&turn.lock);
    unsigned mine = ++turn.turn;
    end_turn(IDLE, "");
    turn.owed = 0;  /* mã cũ, nếu còn, được bỏ ngay dưới đây */
    pthread_mutex_unlock(&turn.lock);

    install_watch(CALL_MS);
    take_identity();
    rc = rp.init(NULL, 0);
    if (rc == 0 || rc == ALREADY_READY) {
        rp.ready = 1;
        if (rp.drop_pin) rp.drop_pin(1);
        rc = rp.make_pin(&pin);
    }
    give_back();
    install_watch(0);
    plog("remoteplay: new PIN: 0x%08x", (unsigned)rc);  /* chính mã PIN không bao giờ vào nhật ký */
    if (rc != 0) return reply_fail(r, rc == IN_USE ? "remote_in_use" : "remote_pin", "0x%08x", (unsigned)rc);

    int devices = paired_devices(), watch = 0;
    pthread_mutex_lock(&turn.lock);
    if (turn.turn == mine) {
        turn.state = WAITING;
        turn.devices = devices;
        turn.until = mono_ms() + pin_ms();
        snprintf(turn.pin, sizeof turn.pin, "%08u", (unsigned)(pin % 100000000u));
    } else {
        turn.owed = 1;  /* vừa bị huỷ trong lúc đang tạo */
    }
    if (!turn.watched) watch = turn.watched = 1;
    pthread_mutex_unlock(&turn.lock);
    pthread_t t;
    if (watch && start_thread(&t, wait_for_device, NULL) != 0) {
        pthread_mutex_lock(&turn.lock);
        turn.watched = 0;
        pthread_mutex_unlock(&turn.lock);
    }
    return reply_state(r);
}

/* REMOTEPLAY [on | off | pin | cancel] */
int cmd_remoteplay(int argc, char **argv, reply_t *r) {
    const char *what = argc > 1 ? argv[1] : "";
    int off = strcmp(what, "off") == 0;
    if (*what && !off && strcmp(what, "on") != 0 && strcmp(what, "pin") != 0 && strcmp(what, "cancel") != 0) return reply_fail(r, "bad_request", "REMOTEPLAY [on|off|pin|cancel]");
    if (off || strcmp(what, "cancel") == 0) {  /* bỏ mã trước, không đợi khoá Sony */
        pthread_mutex_lock(&turn.lock);
        turn.turn++;
        if (turn.state == WAITING) turn.owed = 1;
        end_turn(IDLE, "");
        pthread_mutex_unlock(&turn.lock);
    }
    if (sony_enter(5000) != 0) return reply_fail(r, "busy", "a package is being handed to the console");
    look();
    int rc = strcmp(what, "pin") == 0 ? new_pin(r) : off || strcmp(what, "on") == 0 ? switch_service(!off, r) : reply_state(r);
    if (*what) sony_leave();
    else sony_leave_now();
    return rc;
}

/* Helper sắp dừng: máy không tự cho mã hết hạn (ps5-remoteplay-get-pin), nên mã còn dùng được phải bị bỏ trước khi đi. */
void remoteplay_stop(void) {
    pthread_mutex_lock(&turn.lock);
    int live = turn.state == WAITING || turn.owed;
    turn.turn++;
    if (live) turn.owed = 1;
    end_turn(IDLE, "");
    pthread_mutex_unlock(&turn.lock);
    if (!live || sony_enter(3000) != 0) return;
    look();
    sony_leave_now();
}
