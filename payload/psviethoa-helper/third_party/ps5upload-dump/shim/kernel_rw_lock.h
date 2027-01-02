/* PSVIETHOA: held around the one mmap() during which the kernel's pager table is changed (src/dump.c). Single kernel reads and writes have a lock of their
 * own (src/cheats_mem.c), which is always taken inside this one.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_KERNEL_RW_LOCK_H
#define PSVH_KERNEL_RW_LOCK_H

#include <pthread.h>

extern pthread_mutex_t kernel_rw_lock;

#endif
