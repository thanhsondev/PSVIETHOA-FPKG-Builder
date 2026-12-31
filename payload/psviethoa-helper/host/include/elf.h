/* Vài kiểu ELF mà third_party/ftpsrv/self.c cần, cho hệ điều hành không có <elf.h> (macOS). SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_HOST_ELF_H
#define PSVH_HOST_ELF_H
#include <stdint.h>
typedef struct {
    unsigned char e_ident[16];
    uint16_t e_type, e_machine;
    uint32_t e_version;
    uint64_t e_entry, e_phoff, e_shoff;
    uint32_t e_flags;
    uint16_t e_ehsize, e_phentsize, e_phnum, e_shentsize, e_shnum, e_shstrndx;
} Elf64_Ehdr;
typedef struct {
    uint32_t p_type, p_flags;
    uint64_t p_offset, p_vaddr, p_paddr, p_filesz, p_memsz, p_align;
} Elf64_Phdr;
#endif
