/* Bản giả lập các hàm đọc/ghi quyền tiến trình của PS5 Payload SDK. SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_HOST_KERNEL_H
#define PSVH_HOST_KERNEL_H
#include <stdint.h>
#include <sys/types.h>
uint32_t kernel_get_fw_version(void);
int32_t  kernel_set_ucred_authid(pid_t, uint64_t);
uint64_t kernel_get_ucred_authid(pid_t);
int32_t  kernel_set_ucred_caps(pid_t, const uint8_t[16]);
int32_t  kernel_set_ucred_attrs(pid_t, const uint8_t[32]);
intptr_t kernel_get_root_vnode(void);
int32_t  kernel_set_proc_rootdir(pid_t, intptr_t);
int32_t  kernel_set_proc_jaildir(pid_t, intptr_t);
int32_t  kernel_set_ucred_uid(pid_t, uid_t);
int32_t  kernel_set_ucred_ruid(pid_t, uid_t);
int32_t  kernel_set_ucred_svuid(pid_t, uid_t);
int32_t  kernel_set_ucred_rgid(pid_t, gid_t);
int32_t  kernel_set_ucred_svgid(pid_t, gid_t);
#endif
