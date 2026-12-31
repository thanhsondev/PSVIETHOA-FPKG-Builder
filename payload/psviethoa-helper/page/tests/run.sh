#!/bin/zsh
# Chạy các bài thử của trang, chia phần và chạy song song, mỗi phần một máy giả riêng (127.0.0.1).
#
#   make host && cd <thư mục có node_modules/playwright>
#   <repo>/payload/psviethoa-helper/page/tests/run.sh bridge   qua dev.py, không cần phần HTTP trong C
#   …/run.sh server                                            với phần HTTP thật trong C (PSVH_PAGE_PORT)
#   …/run.sh faults                                            những lúc hỏng: helper chết, rút ổ, ổ đầy, hai máy cùng mở
#
# PORT=20350 cổng đầu (dùng 48 cổng liền nhau); HOW=ps5 chỉ chạy một kiểu; ENGINE=webkit|chromium; HELPER=<bản helper chạy trên máy tính>. EMBEDDED=1: "server" dùng
# trang đã biên dịch vào helper thay cho build/page. ELF loader giả nghe ở PSVH_LOADER_PORT, không bao giờ là cổng 9021 của máy này.
# SPDX-License-Identifier: GPL-3.0-or-later
here=${0:A:h}; home=${here:h:h}; mode=${1:-bridge}; port=${PORT:-20350}; engine=${ENGINE:-webkit}; helper=${HELPER:-$home/build/host/psviethoa-helper-host}
tmp=$(mktemp -d); servers=(); runs=(); outs=()
trap 'kill $servers 2>/dev/null' EXIT
python3 $home/page/build.py > /dev/null || exit 1
node $here/unit.mjs || exit 1
if [[ $mode == faults ]]; then
  for part in 'câu trả lời|ô web' 'giữa lúc cài|không trả lời' 'đang chép|rút ổ|ổ đầy' 'TV và|mỗi gói|máy mới' 'bị đóng|2.000|nhiều máy'; do
    ONLY=$part HELPER=$helper node $here/faults.mjs $tmp $port $engine > $tmp/$port.txt 2>&1 & runs+=$!; outs+=$tmp/$port.txt; port=$((port + 4))
  done
else
  parts=('^Trang chủ|^Cheat|^Game' '^Cài PKG|^Cài đặt|^Quạt' '^Tệp|^Save|^Dọn|^Payload|^Đóng' '^Thử|^Bền')
  for how in ${=HOW:-mouse keys ps5}; do for k in 1 2 3 4; do
    root=$tmp/$how$k; web=$((port + 2)); python3 $here/tree.py $root
    if [[ $mode == server ]]; then
      python3 -c 'import socket, sys
s = socket.create_server(("127.0.0.1", int(sys.argv[1])))
while True:
    c = s.accept()[0]
    while c.recv(65536): pass
    c.close()' $((port + 3)) & servers+=$!
      dir=$home/build/page; [[ -n $EMBEDDED ]] && dir=
      env PSVH_ROOT=$root PSVH_PORT=$port PSVH_FTP_PORT=$((port + 1)) PSVH_PAGE_PORT=$web PSVH_PAGE_DIR=$dir PSVH_LOADER_PORT=$((port + 3)) PSVH_RATE=9 PSVH_USB_DEV=1 $helper > /dev/null 2>&1 & servers+=$!
    else
      env PSVH_ROOT=$root PSVH_PORT=$port PSVH_FTP_PORT=$((port + 1)) PSVH_RATE=9 PSVH_USB_DEV=1 $helper > /dev/null 2>&1 & servers+=$!
      python3 $home/page/dev.py --root $root --helper $port --port $web > /dev/null 2>&1 & servers+=$!
    fi
    ( sleep 1; [[ $k == 3 ]] && curl -s -o /dev/null -H 'X-PSVH: 1' --data-binary $'LAUNCH\tPPSA01234\n' http://127.0.0.1:$web/api
      [[ $mode == server ]] && export REAL=$root; ONLY=$parts[$k] node $here/flow.mjs http://127.0.0.1:$web/ $how $engine > $tmp/$port.txt 2>&1 ) & runs+=$!; outs+=$tmp/$port.txt; port=$((port + 4))
  done; done
fi
bad=0; for r in $runs; do wait $r || bad=1; done
cat $outs
# Mỗi lần chạy tạo tới 2 GB máy giả: đạt hết thì dọn, hỏng thì để lại mà xem.
if ((bad)); then echo "kết quả và cây giả: $tmp"; else kill $servers 2>/dev/null; wait; rm -rf -- "${tmp:?}"; fi
exit $bad
