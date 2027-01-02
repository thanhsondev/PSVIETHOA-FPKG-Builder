# PSVIETHOA Helper. `make` cần PS5 Payload SDK (https://github.com/ps5-payload-dev/sdk):
#   PS5_PAYLOAD_SDK=~/ps5-payload-sdk make        → psviethoa-helper.elf (tệp được nhúng vào ứng dụng)
#   make host                                     → build/host/psviethoa-helper-host: cùng mã nguồn chạy trên máy tính, dùng để test
#   make test                                     → build bản đó rồi chạy các bài test trong host/
# SPDX-License-Identifier: GPL-3.0-or-later

ELF    := psviethoa-helper.elf
BUILD  := build
PSVH_VERSION ?= $(shell sed -n 's:.*<HelperVersion>\([^<]*\)</HelperVersion>.*:\1:p' ../../Directory.Build.props | head -1)
PAGE_INPUTS := $(shell find page -type f ! -path 'page/tests/*' ! -path 'page/demo/*' ! -path 'page/README.md' ! -path '*/__pycache__/*' ! -name '*.pyc' -print 2>/dev/null | LC_ALL=C sort)
# Thứ tự byte (LC_ALL=C): cùng mã nguồn thì mọi máy ra cùng một mã, và bài test HelperBuildTests tính lại được.
PSVH_INPUTS := $(shell find src -type f ! -path '*/__pycache__/*' ! -name '*.pyc' -print 2>/dev/null | LC_ALL=C sort) $(PAGE_INPUTS) $(shell find third_party/sdk-crt -type f -print 2>/dev/null | LC_ALL=C sort)
PSVH_BUILD ?= $(shell for f in $(PSVH_INPUTS); do shasum -a 256 "$$f"; done | shasum -a 256 | cut -c1-8)
PSVH_META := $(BUILD)/psvh_build.h
PAGE_DATA := $(BUILD)/page_data.c
FTPSRV := third_party/ftpsrv
CACHE  ?= ../../.cache
CHEATS := third_party/ps5upload-cheats
AES    := third_party/tiny-aes-c
CRT    := third_party/sdk-crt
# Phần chép game của ps5upload. Nó đổi tên tệp vừa chép xong: cũng phải qua safe_rename.
DUMP   := third_party/ps5upload-dump
DUMP_FLAGS := -I$(DUMP)/include -I$(DUMP)/shim

# SQLite (public domain): đọc và cập nhật savedata.db / app.db của máy. Không firmware nào có sẵn libSceSqlite.
SQLITE_VERSION := 3550000
SQLITE_SHA256  := c3408626159420e3096ff78825648787eb92e3e1250ecbae1ea096cfeb1fd782
SQLITE_DIR     := $(CACHE)/sqlite-amalgamation-$(SQLITE_VERSION)
SQLITE_FLAGS   := -Os -w -DSQLITE_OS_UNIX=1 -DSQLITE_THREADSAFE=1 -DSQLITE_TEMP_STORE=2 -DSQLITE_OMIT_LOAD_EXTENSION=1 \
                  -DSQLITE_OMIT_DEPRECATED=1 -DSQLITE_DEFAULT_MEMSTATUS=0

SRCS      := $(wildcard src/*.c)
HEADERS   := $(wildcard src/*.h) $(wildcard $(FTPSRV)/*.h) $(wildcard $(CHEATS)/include/*.h) $(AES)/aes.h $(wildcard $(DUMP)/include/*.h) $(wildcard $(DUMP)/shim/*.h)
LIB_SRCS  := $(wildcard $(CHEATS)/src/*.c) $(AES)/aes.c $(wildcard $(DUMP)/src/*.c)
FTP_SRCS  := $(addprefix $(FTPSRV)/,cmd.c io.c notify.c self.c sha256.c srv.c)
# rename() sang ổ khác làm sập nhân của PS5 thay vì trả EXDEV: mọi lệnh đổi tên của ftpsrv đi qua safe_rename (src/util.c).
FTP_TAG   := -DVERSION_TAG='"PSVIETHOA Helper (ftpsrv 0bda5c6)"'
FTP_SAFE  := -Drename=safe_rename
# Riêng srv.c: xem src/services.c.
FTP_HOOKS := -Dftp_cmd_KILL=psvh_ftp_kill -Dftp_cmd_unknown=psvh_ftp_unknown -Daccept=psvh_ftp_accept -Dpthread_create=psvh_ftp_thread
# Riêng cmd.c: giải tệp chạy lúc gửi chỉ trên firmware làm được (src/services.c).
FTP_SELF  := -Dself_is_valid=psvh_self_is_valid -Dself_get_elfsize=psvh_self_get_elfsize -Dself_extract_elf=psvh_self_extract_elf
# Đường dẫn trong ELF không được lộ thư mục của máy build.
CFLAGS    := -O2 -Wall -Wextra -Wno-unused-parameter -std=gnu11 -Isrc -I$(BUILD) -I$(SQLITE_DIR) -ffile-prefix-map=$(abspath .)=.

.PHONY: all host test clean sqlite
all: $(ELF)

# ── SQLite ────────────────────────────────────────────────────────────────
sqlite: $(SQLITE_DIR)/sqlite3.c
$(SQLITE_DIR)/sqlite3.c:
	@mkdir -p $(CACHE)
	curl -fsSL -o $(CACHE)/sqlite.zip https://sqlite.org/2026/sqlite-amalgamation-$(SQLITE_VERSION).zip
	echo "$(SQLITE_SHA256)  $(CACHE)/sqlite.zip" | shasum -a 256 -c -
	unzip -qo $(CACHE)/sqlite.zip -d $(CACHE) && rm $(CACHE)/sqlite.zip
	touch $@

# ── PS5 ───────────────────────────────────────────────────────────────────
ifneq ($(filter-out host test clean,$(or $(MAKECMDGOALS),all)),)
ifndef PS5_PAYLOAD_SDK
$(error PS5_PAYLOAD_SDK is not set)
endif
PS5_CC := $(PS5_PAYLOAD_SDK)/bin/prospero-clang
PS5_STRIP := $(PS5_PAYLOAD_SDK)/bin/prospero-strip
endif

# -lSceIpmi phải đứng trước -lSceAppInstUtil: ngược lại thì bộ nạp của máy lặng lẽ không chạy ELF (ps5upload, sdk#26).
PS5_LIBS := -lSceSystemService -lSceUserService -lSceIpmi -lSceAppInstUtil -lSceNotification -lSceRegMgr \
            -lSceFsInternalForVsh -lkernel_sys -lpthread

PS5_OBJS := $(patsubst src/%.c,$(BUILD)/ps5/%.o,$(SRCS)) $(BUILD)/ps5/page_data.o \
            $(patsubst $(FTPSRV)/%.c,$(BUILD)/ps5/ftpsrv/%.o,$(FTP_SRCS) $(FTPSRV)/cmd-prospero.c $(FTPSRV)/io-freebsd.c) \
            $(BUILD)/ps5/sqlite3.o $(patsubst third_party/%.c,$(BUILD)/ps5/lib/%.o,$(LIB_SRCS))

# Mọi lần đọc / ghi nhân đi qua một khoá chung (src/cheats_mem.c), kể cả lời gọi bên trong mã khởi động của SDK.
PS5_LINK := -Wl,--wrap=kernel_copyin -Wl,--wrap=kernel_copyout

# Mã khởi động (crt1.o) dựng từ third_party/sdk-crt thay cho tệp có sẵn trong SDK: biết firmware mới hơn bản SDK đã phát hành, và không tắt ngang
# khi một lần dò trong nhân không thấy gì. Cờ dịch và cách gộp giống crt/Makefile của SDK.
CRT1      := $(BUILD)/ps5/crt1.o
CRT_OBJS  := $(addprefix $(BUILD)/ps5/crt/,$(addsuffix .o,crt syscall klog nid kernel rtld rtld_so rtld_sprx rtld_payload rtld_dlfcn mdbg patch kernel_procio kernel_iommu _start))
CRT_FLAGS := -ffreestanding -fno-builtin -nostdlib -fPIC -target x86_64-sie-ps5 -fno-plt -fno-stack-protector -fvisibility-nodllstorageclass=default \
             -Wall -fms-extensions -Wno-microsoft-anon-tag -O1 -ffile-prefix-map=$(abspath .)=.
LLVM_BIN  := $(shell $(PS5_PAYLOAD_SDK)/bin/prospero-llvm-config --bindir 2>/dev/null)
CRT_LD    := $(firstword $(wildcard $(LLVM_BIN)/ld.lld) $(shell command -v ld.lld 2>/dev/null) $(wildcard $(shell brew --prefix lld 2>/dev/null)/bin/ld.lld))

$(CRT1): $(CRT_OBJS)
	$(CRT_LD) -m elf_x86_64 -r -o $@ $^

$(BUILD)/ps5/crt/%.o: $(CRT)/%.c $(wildcard $(CRT)/*.h) Makefile
	@mkdir -p $(@D)
	$(PS5_PAYLOAD_SDK)/bin/clang -c $(CRT_FLAGS) -o $@ $<

$(BUILD)/ps5/crt/%.o: $(CRT)/%.S Makefile
	@mkdir -p $(@D)
	$(PS5_PAYLOAD_SDK)/bin/clang -c $(CRT_FLAGS) -masm=intel -o $@ $<

$(BUILD)/ps5/%.o: src/%.c $(HEADERS) $(SQLITE_DIR)/sqlite3.c Makefile $(PSVH_META)
	@mkdir -p $(@D)
	$(PS5_CC) $(CFLAGS) -Werror -include $(PSVH_META) -c -o $@ $<

$(BUILD)/ps5/ftpsrv/%.o: $(FTPSRV)/%.c $(HEADERS) Makefile
	@mkdir -p $(@D)
	$(PS5_CC) -O2 -Wall -ffile-prefix-map=$(abspath .)=. $(FTP_TAG) $(FTP_SAFE) $(if $(filter srv,$*),$(FTP_HOOKS)) $(if $(filter cmd,$*),$(FTP_SELF)) -c -o $@ $<

$(BUILD)/ps5/lib/%.o: third_party/%.c $(HEADERS) Makefile
	@mkdir -p $(@D)
	$(PS5_CC) -O2 -Wall -Werror -std=gnu11 -I$(CHEATS)/include $(DUMP_FLAGS) $(if $(filter ps5upload-dump/%,$*),-Drename=safe_rename) -ffile-prefix-map=$(abspath .)=. -c -o $@ $<

$(BUILD)/ps5/sqlite3.o: $(SQLITE_DIR)/sqlite3.c Makefile
	@mkdir -p $(@D)
	$(PS5_CC) $(SQLITE_FLAGS) -c -o $@ $<

$(ELF): $(CRT1) $(PS5_OBJS)
	@# crt1.o nằm cuối như SDK tự xếp: đứng đầu thì _start rơi vào địa chỉ 0, mà có bộ nạp coi e_entry = 0 là tệp không chạy được.
	$(PS5_CC) $(PS5_LINK) -nostartfiles -Wno-unused-command-line-argument -o $@ $(PS5_OBJS) $(PS5_LIBS) $(CRT1)
	$(PS5_STRIP) --strip-debug $@

# ── Máy tính (test) ───────────────────────────────────────────────────────
HOST_CC   ?= cc
HOST_BIN  := $(BUILD)/host/psviethoa-helper-host
HOST_FLAGS := -g -O1 -Wall -Wno-unused-parameter -std=gnu11 -DPSVH_HOST $(FTP_TAG) -Isrc -Ihost/include -include host/host.h
HOST_OBJS := $(patsubst src/%.c,$(BUILD)/host/%.o,$(SRCS)) $(BUILD)/host/page_data.o $(patsubst host/%.c,$(BUILD)/host/%.o,$(wildcard host/*.c)) \
             $(patsubst $(FTPSRV)/%.c,$(BUILD)/host/ftpsrv/%.o,$(FTP_SRCS) $(FTPSRV)/cmd-linux.c) \
             $(patsubst third_party/%.c,$(BUILD)/host/lib/%.o,$(LIB_SRCS))

host: $(HOST_BIN)

$(PSVH_META): $(PSVH_INPUTS) ../../Directory.Build.props Makefile
	@mkdir -p $(@D)
	@tmp="$@.tmp"; printf '%s\n' '#ifndef PSVH_BUILD_H' '#define PSVH_BUILD_H' '#define PSVH_VERSION "$(PSVH_VERSION)"' '#define PSVH_BUILD "$(PSVH_BUILD)"' '#endif' > "$$tmp"; if test -r "$@" && cmp -s "$$tmp" "$@"; then :; else mv "$$tmp" "$@"; fi; test ! -e "$$tmp" || unlink "$$tmp"

$(PAGE_DATA): $(PAGE_INPUTS)
	@mkdir -p $(@D)
	@if test -f page/build.py; then python3 page/build.py --source page --out-c $@; else printf '%s\n' \
	 'const unsigned char psvh_page_index_gz[]={0}; const unsigned int psvh_page_index_gz_len=0;' \
	 'const unsigned char psvh_page_css_gz[]={0}; const unsigned int psvh_page_css_gz_len=0;' \
	 'const unsigned char psvh_page_js_gz[]={0}; const unsigned int psvh_page_js_gz_len=0;' \
	 'const unsigned char psvh_page_icon0[]={0}; const unsigned int psvh_page_icon0_len=0;' \
	 'const unsigned char psvh_page_mark[]={0}; const unsigned int psvh_page_mark_len=0;' \
	 'const unsigned char psvh_page_text_vi_gz[]={0}; const unsigned int psvh_page_text_vi_gz_len=0;' \
	 'const unsigned char psvh_page_text_zh_gz[]={0}; const unsigned int psvh_page_text_zh_gz_len=0;' \
	 'const unsigned char psvh_page_text_ko_gz[]={0}; const unsigned int psvh_page_text_ko_gz_len=0;' \
	 'const unsigned char psvh_page_text_ru_gz[]={0}; const unsigned int psvh_page_text_ru_gz_len=0;' \
	 'const unsigned char psvh_page_text_fr_gz[]={0}; const unsigned int psvh_page_text_fr_gz_len=0;' \
	 'const unsigned char psvh_page_text_de_gz[]={0}; const unsigned int psvh_page_text_de_gz_len=0;' \
	 'const unsigned char psvh_page_text_it_gz[]={0}; const unsigned int psvh_page_text_it_gz_len=0;' \
	 'const unsigned char psvh_page_text_es_gz[]={0}; const unsigned int psvh_page_text_es_gz_len=0;' \
	 'const unsigned char psvh_page_text_ar_gz[]={0}; const unsigned int psvh_page_text_ar_gz_len=0;' \
	 > $@; fi

$(BUILD)/host/page_data.o: $(PAGE_DATA) $(HEADERS) Makefile $(PSVH_META)
	@mkdir -p $(@D)
	$(HOST_CC) $(HOST_FLAGS) -I$(BUILD) -include $(PSVH_META) -c -o $@ $<

$(BUILD)/ps5/page_data.o: $(PAGE_DATA) $(HEADERS) Makefile $(PSVH_META)
	@mkdir -p $(@D)
	$(PS5_CC) $(CFLAGS) -Werror -include $(PSVH_META) -c -o $@ $<

$(HOST_BIN): $(HOST_OBJS)
	$(HOST_CC) -o $@ $^ -lsqlite3 -lpthread

$(BUILD)/host/%.o: src/%.c $(HEADERS) $(wildcard host/*.h) Makefile $(PSVH_META)
	@mkdir -p $(@D)
	$(HOST_CC) $(HOST_FLAGS) -I$(BUILD) -include $(PSVH_META) -c -o $@ $<

$(BUILD)/host/%.o: host/%.c $(HEADERS) $(wildcard host/*.h) Makefile $(PSVH_META)
	@mkdir -p $(@D)
	$(HOST_CC) $(HOST_FLAGS) -I$(BUILD) -include $(PSVH_META) -c -o $@ $<

$(BUILD)/host/ftpsrv/%.o: $(FTPSRV)/%.c $(HEADERS) $(wildcard host/*.h) Makefile
	@mkdir -p $(@D)
	$(HOST_CC) $(HOST_FLAGS) $(if $(filter srv,$*),$(filter-out -Daccept%,$(FTP_HOOKS)) -DPSVH_FTP_SRV) $(if $(filter cmd,$*),$(FTP_SELF)) -c -o $@ $<

$(BUILD)/host/lib/%.o: third_party/%.c $(HEADERS) $(wildcard host/*.h) Makefile
	@mkdir -p $(@D)
	$(HOST_CC) $(HOST_FLAGS) -I$(CHEATS)/include $(DUMP_FLAGS) -c -o $@ $<

test: host
	python3 host/test.py $(HOST_BIN)
	python3 host/test_page.py $(HOST_BIN)
	python3 host/test_files.py $(HOST_BIN)
	python3 host/test_cheats.py $(HOST_BIN)
	python3 host/test_tile.py $(HOST_BIN)
	python3 host/test_games.py $(HOST_BIN)
	python3 host/test_remote.py $(HOST_BIN)
	python3 host/test_signin.py $(HOST_BIN)
	python3 host/test_dump.py $(HOST_BIN)

clean:
	rm -rf $(BUILD)
