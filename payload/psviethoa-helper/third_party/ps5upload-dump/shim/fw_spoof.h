/* PSVIETHOA: the SDK in third_party/sdk-crt reads the version from the console's own libkernel, which stays right on a spoofed console and cannot fault.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_FW_SPOOF_H
#define PSVH_FW_SPOOF_H

#include <ps5/kernel.h>

static inline unsigned int fw_safe_kernel_version(void) { return kernel_get_fw_version(); }

#endif
