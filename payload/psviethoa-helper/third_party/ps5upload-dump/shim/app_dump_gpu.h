/* PSVIETHOA: stands in for ps5upload's GPU companion for firmware 14.xx, which is not part of the helper. Nothing is ever decrypted with the GPU here.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_APP_DUMP_GPU_H
#define PSVH_APP_DUMP_GPU_H

#include <stddef.h>
#include <string.h>

#include "app_dump.h"

typedef struct {
    int files, good, uncheckable, unverified, misplaced, encrypted;
} gpudec_result_t;

static inline int gpudec_available(void) { return 0; }
static inline int gpudec_placed(const gpudec_result_t *g) { return g->good + g->uncheckable + g->unverified; }
static inline int gpudec_run(const app_dump_hooks_t *h, const char *app_dir, const char *dump, const char *patch_dir, const char *patch_dump, int fself,
                             gpudec_result_t *res, char *err, size_t err_size) {
    (void)h; (void)app_dir; (void)dump; (void)patch_dir; (void)patch_dump; (void)fself;
    memset(res, 0, sizeof *res);
    if (err_size) err[0] = 0;
    return -1;
}

#endif
