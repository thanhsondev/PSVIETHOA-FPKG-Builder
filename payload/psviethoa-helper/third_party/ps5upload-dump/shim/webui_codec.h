/* PSVIETHOA: the three JSON functions app_dump_core.c asks for. The helper takes its arguments from its own protocol, so nothing is read from JSON here.
 * SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef PSVH_WEBUI_CODEC_H
#define PSVH_WEBUI_CODEC_H

#include <stddef.h>
#include <stdio.h>

static inline int webui_json_str(const char *json, size_t n, const char *key, char *out, size_t cap) {
    (void)json; (void)n; (void)key;
    if (cap) out[0] = 0;
    return 0;
}
static inline int webui_json_bool(const char *json, size_t n, const char *key, int *value) {
    (void)json; (void)n; (void)key; (void)value;
    return 0;
}

/* `s` with the characters JSON does not take escaped, NUL-terminated within cap. Returns the whole length, also when it did not fit. */
static inline size_t webui_json_escape(char *out, size_t cap, const char *s, size_t n) {
    size_t at = 0;
    for (size_t i = 0; i < n; i++) {
        unsigned char c = (unsigned char)s[i];
        char one[8];
        size_t len = c == '"' || c == '\\' ? (size_t)snprintf(one, sizeof one, "\\%c", c)
                   : c < 0x20              ? (size_t)snprintf(one, sizeof one, "\\u%04x", c)
                                           : (size_t)snprintf(one, sizeof one, "%c", c);
        for (size_t k = 0; k < len; k++, at++)
            if (out && at + 1 < cap) out[at] = one[k];
    }
    if (out && cap) out[at < cap ? at : cap - 1] = 0;
    return at;
}

#endif
