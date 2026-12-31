#!/bin/zsh
# Bài thử trang Tệp với phần HTTP thật trong C: files.mjs (kiểu PS5) và phone.mjs (điện thoại), mỗi phần một helper giả và một máy giả riêng, chạy cùng lúc.
#
#   make host && cd <thư mục có node_modules/playwright>
#   <repo>/payload/psviethoa-helper/page/tests/files.sh [tep nhieu l1 can anh len viec lon]
#
# PORT=20350 cổng đầu (mỗi phần bốn cổng); ENGINE=webkit|chromium (mất mạng giữa chừng chỉ thử được trên chromium); CHROME=<trình duyệt riêng>; KEEP=1 giữ ảnh
# và máy giả. "lon" tạo một tệp 6 GB. SPDX-License-Identifier: GPL-3.0-or-later
here=${0:A:h}; home=${here:h:h}; port=${PORT:-20350}; helper=${HELPER:-$home/build/host/psviethoa-helper-host}; export ENGINE=${ENGINE:-webkit}
what=($@); (( $#what )) || what=(tep nhieu l1 can anh len viec)
tmp=$(mktemp -d); servers=(); runs=(); trap 'kill $servers 2>/dev/null' EXIT
python3 $home/page/build.py > $tmp/build.txt || { cat $tmp/build.txt; exit 1; }
for k in $what; do
  root=$tmp/$k; out=$tmp/$k-anh; mkdir -p $out; python3 $here/tree.py $root > /dev/null; test=files.mjs; free=()
  [[ $k == (len|viec|lon) ]] && test=phone.mjs; [[ $k == len ]] && free=(PSVH_USB_FREE=1048576)
  env $free PSVH_ROOT=$root PSVH_PORT=$port PSVH_FTP_PORT=$((port + 1)) PSVH_PAGE_PORT=$((port + 2)) PSVH_PAGE_DIR=$home/build/page PSVH_LOADER_PORT=$((port + 3)) PSVH_USB_DEV=1 $helper > /dev/null 2>&1 & pid=$!; servers+=$pid
  ( for i in {1..100}; do curl -s -o /dev/null -m 1 http://127.0.0.1:$((port + 2))/mark.png && break; sleep .1; done
    MAY=$root OUT=$out ONLY=$k HPID=$pid node $here/$test http://127.0.0.1:$((port + 2))/ > $tmp/$k.txt 2>&1 ) & runs+=$!; port=$((port + 4))
done
bad=0; for r in $runs; do wait $r || bad=1; done
for k in $what; do echo "── $k"; cat $tmp/$k.txt; done
if (( bad )) || [[ -n $KEEP ]]; then echo "ảnh và máy giả: $tmp"; else kill $servers 2>/dev/null; wait; rm -rf -- "${tmp:?}"; fi
exit $bad
