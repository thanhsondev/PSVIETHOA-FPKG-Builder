/* Người dùng của máy và mã tài khoản. SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_ACCOUNTS_H
#define PSVH_ACCOUNTS_H

#include <stddef.h>
#include <stdint.h>

/* Mã người dùng (thư mục 8 chữ số hex trong /user/home), theo thứ tự tăng dần. Trả về số người dùng. */
int local_users(uint32_t *out, int cap);
int user_name(uint32_t uid, char *out, size_t cap);
/* Mã tài khoản trong registry của người dùng. 0; -1 không có tên; -2 không ô nào mang tên đó; -3 ô chưa có mã. */
int user_account(uint32_t uid, uint64_t *account);

#endif
