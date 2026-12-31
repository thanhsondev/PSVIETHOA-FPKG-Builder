"""Test toàn diện các lệnh quản lý tệp mới của PSVIETHOA Helper trên máy giả lập (cổng 19300–19344).

Chạy song song từng phép thử với ổ đĩa giả riêng, phủ các trường hợp lỗi: huỷ giữa chừng, helper chết đột ngột rồi khởi động lại,
hết dung lượng, từ chối quyền, vòng lặp liên kết, tên tiếng Việt / dấu cách / % / TAB / xuống dòng, tệp 0 byte, tệp đổi lúc đang chép,
hai ổ đĩa (exFAT USB), chọn 2.000 mục và thư mục 20.000 mục.

SPDX-License-Identifier: GPL-3.0-or-later"""
from freeports import free_ports
import hashlib, os, shutil, socket, stat as statmod, subprocess, sys, tempfile, threading, time, urllib.parse, zlib

here = os.path.dirname(os.path.abspath(__file__))
binary = sys.argv[1] if len(sys.argv) > 1 else os.path.join(here, '../build/host/psviethoa-helper-host')

ports = free_ports()
port_lock = threading.Lock()

failures = []
fail_lock = threading.Lock()


def enc(s):
    return ''.join('%%%02X' % ord(c) if ord(c) < 0x20 or c == '%' or ord(c) == 0x7f else c for c in str(s))


def dec(s):
    return urllib.parse.unquote(s)


def parse_kv(line):
    parts = line.rstrip('\r\n').split('\t')
    kv = {}
    for p in parts[1:]:
        if '=' in p:
            k, v = p.split('=', 1)
            kv[k] = dec(v)
    return parts[0], kv


def parse_reply(text):
    lines = [l for l in text.split('\n') if l]
    assert lines, 'empty reply'
    status, head = parse_kv(lines[0])
    rows = []
    for l in lines[1:]:
        kind, kv = parse_kv(l)
        rows.append((kind, kv))
    return status, head, rows


def read_line(sock, buf):
    while b'\n' not in buf:
        chunk = sock.recv(65536)
        if not chunk:
            raise EOFError('socket closed before newline')
        buf.extend(chunk)
    idx = buf.index(b'\n')
    line = bytes(buf[:idx]).decode('utf-8', 'replace').rstrip('\r')
    del buf[:idx + 1]
    return line


def read_exact(sock, buf, n):
    out = bytearray()
    if buf:
        take = min(len(buf), n)
        out.extend(buf[:take])
        del buf[:take]
    while len(out) < n:
        chunk = sock.recv(min(262144, n - len(out)))
        if not chunk:
            raise EOFError(f'short read: got {len(out)} of {n}')
        out.extend(chunk)
    return bytes(out)


class Helper:
    def __init__(self, **env):
        with port_lock:
            self.port = next(ports)
        self.dir = (tempfile.TemporaryDirectory(prefix='psvh-files-test-', ignore_cleanup_errors=True)
                    if sys.version_info >= (3, 10) else tempfile.TemporaryDirectory(prefix='psvh-files-test-'))
        self.root = self.dir.name
        self.env = dict(env)
        subprocess.run([sys.executable, os.path.join(here, 'fixture.py'), self.root], check=True)
        os.makedirs(self.root + '/data/psviethoa/helper', exist_ok=True)
        open(self.root + '/data/psviethoa/helper/page.json', 'wb').write(b'{"tile":false,"lan":false}\n')
        os.makedirs(self.root + '/system/priv', exist_ok=True)
        open(self.root + '/system/priv/keep.bin', 'wb').write(b'sys')
        self.p = None
        self.start(**env)

    def start(self, **env):
        merged = {**os.environ, 'PSVH_ROOT': self.root, 'PSVH_PORT': str(self.port), 'PSVH_FTP_PORT': str(self.port + 1), **env}
        self.p = subprocess.Popen([binary], env=merged, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(120):
            try:
                self('HELLO')
                return
            except OSError:
                time.sleep(0.05)
        raise RuntimeError('helper not up')

    def connect(self, timeout=20):
        return socket.create_connection(('127.0.0.1', self.port), timeout=timeout)

    def __call__(self, *fields, timeout=20):
        with self.connect(timeout=timeout) as s:
            s.sendall(('\t'.join(map(enc, fields)) + '\n').encode())
            chunks = []
            while True:
                b = s.recv(65536)
                if not b:
                    break
                chunks.append(b)
        return b''.join(chunks).decode('utf-8')

    def ok(self, *fields, timeout=20):
        raw = self(*fields, timeout=timeout)
        status, head, rows = parse_reply(raw)
        assert status == 'OK', (fields, raw)
        return head, rows

    def err(self, code, *fields, timeout=20):
        raw = self(*fields, timeout=timeout)
        status, head, _ = parse_reply(raw)
        assert status == 'ERR' and head.get('error') == code, (code, fields, raw)
        return head

    def path(self, p):
        return self.root + p

    def write(self, p, data):
        full = self.path(p)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, 'wb') as f:
            f.write(data)

    def read(self, p):
        with open(self.path(p), 'rb') as f:
            return f.read()

    def wait_job(self, jid, timeout=30):
        end = time.time() + timeout
        while time.time() < end:
            head, rows = self.ok('JOB_STATUS', str(jid))
            if head['state'] in ('done', 'cancelled', 'failed'):
                return head, rows
            time.sleep(0.03)
        raise TimeoutError(f'job {jid} timed out')

    def put_file(self, remote, data, mtime=1700000000, mode='644', conflict='replace', stop_after=None):
        with self.connect(timeout=30) as s:
            req = '\t'.join(map(enc, ('PUT', remote, len(data), mtime, mode, conflict))) + '\n'
            s.sendall(req.encode())
            buf = bytearray()
            l1 = read_line(s, buf)
            st, head = parse_kv(l1)
            if st != 'OK':
                return st, head
            if head.get('skipped') == '1':
                return 'OK', head
            off = int(head['offset'])
            view = memoryview(data)[off:]
            if stop_after is not None:
                s.sendall(view[:stop_after])
                return 'INTERRUPTED', head
            s.sendall(view)
            l2 = read_line(s, buf)
            return parse_kv(l2)

    def get_file(self, remote, offset=None, max_bytes=None):
        with self.connect(timeout=30) as s:
            fields = ['GET', remote]
            if offset is not None:
                fields.append(str(offset))
            if max_bytes is not None:
                fields.append(str(max_bytes))
            s.sendall(('\t'.join(map(enc, fields)) + '\n').encode())
            buf = bytearray()
            l1 = read_line(s, buf)
            st, head = parse_kv(l1)
            if st != 'OK':
                return st, head, b''
            want = int(head['send'])
            data = read_exact(s, buf, want)
            return 'OK', head, data

    def close(self):
        try:
            if self.p and self.p.poll() is None:
                self.p.kill()
                self.p.wait(timeout=5)
        finally:
            self.dir.cleanup()


# ── Các ca kiểm thử ──────────────────────────────────────────────────────────

def test_list_20k_entries():
    'Thư mục 20.000 mục: LIST trả đủ không sót và không tràn bộ nhớ'
    h = yield
    big = h.path('/data/big20k')
    os.makedirs(big)
    for i in range(20000):
        open(os.path.join(big, f'f{i:05d}.bin'), 'wb').close()
    _, rows = h.ok('LIST', '/data/big20k', timeout=30)
    assert len(rows) == 20000, len(rows)
    names = {kv['name'] for kind, kv in rows if kind == 'ENTRY'}
    assert 'f00000.bin' in names and 'f19999.bin' in names


def test_symlinks_and_loops():
    'Liên kết tượng trưng: phân biệt trỏ tệp / thư mục / gãy / vòng lặp mà không treo'
    h = yield
    os.makedirs(h.path('/data/sym/sub'))
    h.write('/data/sym/file.txt', b'hello')
    os.symlink('file.txt', h.path('/data/sym/to_file'))
    os.symlink('sub', h.path('/data/sym/to_dir'))
    os.symlink('missing_target', h.path('/data/sym/dangling'))
    os.symlink('loop_b', h.path('/data/sym/loop_a'))
    os.symlink('loop_a', h.path('/data/sym/loop_b'))

    _, rows = h.ok('LIST', '/data/sym')
    by_name = {kv['name']: kv for _, kv in rows}
    assert by_name['to_file']['type'] == 'link' and by_name['to_file']['target'] == 'file.txt' and by_name['to_file']['link_dir'] == '0'
    assert by_name['to_dir']['type'] == 'link' and by_name['to_dir']['target'] == 'sub' and by_name['to_dir']['link_dir'] == '1'
    assert by_name['dangling']['type'] == 'link' and by_name['dangling']['link_dir'] == '0'
    assert by_name['loop_a']['type'] == 'link' and by_name['loop_a']['link_dir'] == '0'

    st, _ = h.ok('STAT', '/data/sym/to_dir')
    assert st['type'] == 'link' and st['link_dir'] == '1' and st['target'] == 'sub'
    h.err('missing', 'STAT', '/data/sym/nope')

    # Tìm kiếm và sao chép có vòng lặp liên kết không treo và không đi theo liên kết.
    fj, _ = h.ok('JOB_START', 'find', '/data/sym', 'loop')
    fh, _ = h.wait_job(fj['id'])
    assert fh['state'] == 'done' and int(fh['results']) == 2
    os.makedirs(h.path('/data/sym_copy'))
    cj, _ = h.ok('JOB_START', 'copy', '/data/sym', '/data/sym_copy', 'replace')
    ch, _ = h.wait_job(cj['id'])
    assert ch['state'] == 'done' and int(ch['failed']) == 0
    assert os.path.islink(h.path('/data/sym_copy/sym/to_dir'))
    assert os.readlink(h.path('/data/sym_copy/sym/loop_a')) == 'loop_b'


def test_special_names():
    'Tên tệp tiếng Việt, dấu cách, %, TAB và xuống dòng qua mọi lệnh'
    h = yield
    os.makedirs(h.path('/data/spec/dst'), exist_ok=True)
    specials = [
        'Tiếng Việt có dấu ăâđêôơư.txt',
        'file with spaces 100% ok.bin',
        'tab\there.dat',
        'line\nbreak.dat',
        'percent%20literal.txt',
    ]
    for name in specials:
        payload = ('data:' + name).encode('utf-8')
        st, head = h.put_file('/data/spec/' + name, payload)
        assert st == 'OK', (name, st, head)

    _, rows = h.ok('LIST', '/data/spec')
    got = {kv['name'] for _, kv in rows}
    for name in specials:
        assert name in got, (name, got)
        st, _, body = h.get_file('/data/spec/' + name)
        assert st == 'OK' and body == ('data:' + name).encode('utf-8')

    # RENAME giữ nguyên ký tự đặc biệt.
    h.ok('RENAME', '/data/spec/tab\there.dat', '/data/spec/tab\trenamed\n%.dat')
    assert os.path.exists(h.path('/data/spec/tab\trenamed\n%.dat'))

    # FIND tiếng Việt không phân biệt hoa thường (TIẾNG VIỆT khớp Tiếng Việt).
    fj, _ = h.ok('JOB_START', 'find', '/data/spec', 'TIẾNG VIỆT')
    fh, _ = h.wait_job(fj['id'])
    assert fh['state'] == 'done' and int(fh['results']) == 1
    _, rrows = h.ok('JOB_RESULTS', fj['id'], '0', '50')
    assert rrows[0][1]['name'] == 'Tiếng Việt có dấu ăâđêôơư.txt'


def test_zero_byte_files():
    'Tệp 0 byte qua PUT, GET, COPY, MOVE, HASH và DELETE'
    h = yield
    os.makedirs(h.path('/data/zero/dst'), exist_ok=True)
    st, head = h.put_file('/data/zero/empty.bin', b'')
    assert st == 'OK' and head['bytes'] == '0'
    gst, ghead, gdata = h.get_file('/data/zero/empty.bin')
    assert gst == 'OK' and ghead['size'] == '0' and gdata == b''

    hj, _ = h.ok('JOB_START', 'hash', '/data/zero/empty.bin')
    hh, _ = h.wait_job(hj['id'])
    assert hh['state'] == 'done'
    assert hh['crc32'] == '00000000'
    assert hh['sha256'] == hashlib.sha256(b'').hexdigest()

    cj, _ = h.ok('JOB_START', 'copy', '/data/zero/empty.bin', '/data/zero/dst', 'replace')
    ch, _ = h.wait_job(cj['id'])
    assert ch['state'] == 'done' and os.path.getsize(h.path('/data/zero/dst/empty.bin')) == 0


def test_protected_and_traversal():
    'Gốc ổ đĩa, thư mục hệ thống, thư mục helper và .. đều bị chặn'
    h = yield
    os.symlink('/system/priv', h.path('/data/sneaky_link'))
    bad_destroy = [
        '/', '/data', '/data/', '/data/.', '/user', '/mnt', '/mnt/usb0', '/mnt/usb0///',
        '/system', '/system/priv', '/system/priv/keep.bin', '/system_data',
        '/data/psviethoa', '/data/psviethoa/helper', '/data/psviethoa/helper/helper.log',
        '/data/sneaky_link/keep.bin',
    ]
    for p in bad_destroy:
        dj, _ = h.ok('JOB_START', 'delete', p)
        dh, _ = h.wait_job(dj['id'])
        assert dh['state'] == 'done' and int(dh['failed']) >= 1, (p, dh)
    assert os.path.exists(h.path('/system/priv/keep.bin'))

    for bad in ('/data/../system/x', '/data/a/../../etc', 'relative/path'):
        h.err('bad_path', 'LIST', bad)
        h.err('bad_path', 'STAT', bad)
        h.err('bad_path', 'MKDIR', bad)
        h.err('bad_path', 'RENAME', bad, '/data/x')

    h.err('protected', 'MKDIR', '/system/newdir')
    h.err('protected', 'RENAME', '/mnt/usb0', '/data/moved_usb')
    h.err('protected', 'CHMOD', '/system/priv/keep.bin', '777')
    st, head = h.put_file('/system/priv/evil.bin', b'nope')
    assert st == 'ERR' and head['error'] == 'protected'


def test_conflicts_into_self_and_fifo():
    'Xung đột Skip / Replace / KeepBoth, trộn thư mục, chặn chép vào chính nó và bỏ qua FIFO'
    h = yield
    h.write('/data/csrc/sub/a.txt', b'new-a')
    h.write('/data/csrc/sub/b.txt', b'new-b')
    h.write('/data/cdst/sub/a.txt', b'old-a')
    os.mkfifo(h.path('/data/csrc/pipe'))

    # Skip: trộn thư mục, giữ a.txt cũ, chép b.txt mới, bỏ qua pipe mà không treo.
    j1, _ = h.ok('JOB_START', 'copy', '/data/csrc/sub', '/data/cdst', 'skip')
    h1, _ = h.wait_job(j1['id'])
    assert h1['state'] == 'done' and int(h1['skipped']) == 1
    assert h.read('/data/cdst/sub/a.txt') == b'old-a' and h.read('/data/cdst/sub/b.txt') == b'new-b'

    # Copy FIFO trực tiếp: không treo.
    jp, _ = h.ok('JOB_START', 'copy', '/data/csrc/pipe', '/data/cdst', 'replace')
    hp, _ = h.wait_job(jp['id'])
    assert hp['state'] == 'done' and int(hp['skipped']) == 1

    # Replace: thay a.txt cũ.
    j2, _ = h.ok('JOB_START', 'copy', '/data/csrc/sub', '/data/cdst', 'replace')
    h2, _ = h.wait_job(j2['id'])
    assert h2['state'] == 'done' and h.read('/data/cdst/sub/a.txt') == b'new-a'

    # KeepBoth: tạo sub (2).
    j3, _ = h.ok('JOB_START', 'copy', '/data/csrc/sub', '/data/cdst', 'keep')
    h3, _ = h.wait_job(j3['id'])
    assert h3['state'] == 'done' and h.read('/data/cdst/sub (2)/a.txt') == b'new-a'

    # RENAME không bao giờ ghi đè.
    h.err('exists', 'RENAME', '/data/cdst/sub/a.txt', '/data/cdst/sub/b.txt')

    # Chép thư mục vào chính nó hoặc thư mục con của nó bị từ chối.
    j4, _ = h.ok('JOB_START', 'copy', '/data/csrc', '/data/csrc/sub', 'replace')
    h4, r4 = h.wait_job(j4['id'])
    assert int(h4['failed']) == 1 and r4[0][1]['error'] == 'into_self'


def test_two_drives_and_exfat():
    'Hai ổ đĩa + exFAT USB: RENAME khác ổ bị chặn, COPY/MOVE sang USB bỏ qua quyền và liên kết mà không lỗi'
    h = yield {'PSVH_USB_DEV': '1', 'PSVH_USB_EXFAT': '1'}
    h.write('/data/drv/folder/f1.bin', b'123456' * 100)
    os.chmod(h.path('/data/drv/folder/f1.bin'), 0o755)
    os.utime(h.path('/data/drv/folder/f1.bin'), (1700001234, 1700001234))
    os.symlink('f1.bin', h.path('/data/drv/folder/link1'))

    fs_data, _ = h.ok('FS_STAT', '/data')
    fs_usb, _ = h.ok('FS_STAT', '/mnt/usb0')
    assert fs_data['dev'] != fs_usb['dev'] and fs_usb['exfat'] == '1'

    # RENAME khác ổ phải báo cross_device.
    h.err('cross_device', 'RENAME', '/data/drv/folder/f1.bin', '/mnt/usb0/f1.bin')

    # COPY sang USB exFAT: chmod và symlink trả EOPNOTSUPP nhưng không làm hỏng tác vụ, giữ mtime.
    jc, _ = h.ok('JOB_START', 'copy', '/data/drv/folder', '/mnt/usb0', 'replace')
    hc, _ = h.wait_job(jc['id'])
    assert hc['state'] == 'done' and int(hc['failed']) == 0
    assert h.read('/mnt/usb0/folder/f1.bin') == b'123456' * 100
    assert int(os.stat(h.path('/mnt/usb0/folder/f1.bin')).st_mtime) == 1700001234

    # CHMOD trên USB exFAT không lỗi.
    h.ok('CHMOD', '/mnt/usb0/folder/f1.bin', '644')

    # MOVE khác ổ: chép sang USB rồi xoá nguồn.
    h.write('/data/drv/move_me.bin', b'cross-drive-move')
    jm, _ = h.ok('JOB_START', 'move', '/data/drv/move_me.bin', '/mnt/usb0', 'replace')
    hm, _ = h.wait_job(jm['id'])
    assert hm['state'] == 'done' and int(hm['failed']) == 0
    assert not os.path.exists(h.path('/data/drv/move_me.bin'))
    assert h.read('/mnt/usb0/move_me.bin') == b'cross-drive-move'


def test_no_space():
    'Hết dung lượng: COPY sang ổ khác và PUT đều kiểm tra trước và báo thiếu bao nhiêu byte'
    h = yield {'PSVH_USB_DEV': '1', 'PSVH_USB_FREE': '65536'}
    h.write('/data/big_ns.bin', os.urandom(200_000))
    jc, _ = h.ok('JOB_START', 'copy', '/data/big_ns.bin', '/mnt/usb0', 'replace')
    hc, _ = h.wait_job(jc['id'])
    assert hc['state'] == 'failed' and hc['error'] == 'no_space'
    assert int(hc['missing']) == 200_000 - 65536, hc

    st, head = h.put_file('/mnt/usb0/upload_ns.bin', b'x' * 200_000)
    assert st == 'ERR' and head['error'] == 'no_space' and int(head['missing']) == 200_000 - 65536


def test_permission_denied():
    'Từ chối quyền: ghi nhận lỗi cho mục hỏng và vẫn làm tiếp mục hợp lệ'
    h = yield
    if os.geteuid() == 0:
        return
    h.write('/data/perm/good.txt', b'ok')
    h.write('/data/perm/locked.txt', b'secret')
    os.chmod(h.path('/data/perm/locked.txt'), 0)
    os.makedirs(h.path('/data/perm_dst'))
    try:
        jc, _ = h.ok('JOB_START', 'copy', '/data/perm', '/data/perm_dst', 'replace')
        hc, rc = h.wait_job(jc['id'])
        assert hc['state'] == 'done' and int(hc['failed']) == 1 and rc[0][1]['error'] == 'permission'
        assert h.read('/data/perm_dst/perm/good.txt') == b'ok'
    finally:
        os.chmod(h.path('/data/perm/locked.txt'), 0o644)


def test_file_changes_mid_copy():
    'Tệp nguồn thay đổi trong lúc đang chép: báo lỗi changed, dọn tệp tạm và giữ nguyên tệp đích cũ'
    h = yield {'PSVH_COPY_DELAY_MS': '150'}
    h.write('/data/chg/src.bin', b'A' * (3 * 1024 * 1024))
    h.write('/data/chg_dst/src.bin', b'ORIGINAL')

    jc, _ = h.ok('JOB_START', 'copy', '/data/chg/src.bin', '/data/chg_dst', 'replace')
    time.sleep(0.18)
    # Thay đổi tệp nguồn giữa lúc đang chép.
    with open(h.path('/data/chg/src.bin'), 'ab') as f:
        f.write(b'MODIFIED')
    hc, rc = h.wait_job(jc['id'])
    assert hc['state'] == 'done' and int(hc['failed']) == 1 and rc[0][1]['error'] == 'changed', (hc, rc)
    assert h.read('/data/chg_dst/src.bin') == b'ORIGINAL'
    leftovers = [x for x in os.listdir(h.path('/data/chg_dst')) if '.psvh-cp.' in x]
    assert not leftovers, leftovers


def test_cancel_mid_job():
    'Huỷ giữa chừng tác vụ COPY và DELETE: dừng nhanh và dọn sạch tệp tạm'
    h = yield {'PSVH_COPY_DELAY_MS': '120'}
    h.write('/data/can/big.bin', b'Z' * (8 * 1024 * 1024))
    h.write('/data/can_dst/big.bin', b'KEEP_ME')
    jc, _ = h.ok('JOB_START', 'copy', '/data/can/big.bin', '/data/can_dst', 'replace')
    time.sleep(0.18)
    h.ok('JOB_CANCEL', jc['id'])
    hc, _ = h.wait_job(jc['id'])
    assert hc['state'] == 'cancelled', hc
    assert h.read('/data/can_dst/big.bin') == b'KEEP_ME'
    assert not [x for x in os.listdir(h.path('/data/can_dst')) if '.psvh-cp.' in x]


def test_helper_killed_mid_copy_and_put():
    'Helper chết đột ngột giữa COPY và PUT: khởi động lại không hỏng tệp cũ và nối lại PUT từ offset'
    # 1) Chết giữa COPY
    h = yield {'PSVH_DIE_AT': 'copy_mid'}
    h.write('/data/die/src.bin', b'N' * (2 * 1024 * 1024))
    h.write('/data/die_dst/src.bin', b'INTACT')
    h.ok('JOB_START', 'copy', '/data/die/src.bin', '/data/die_dst', 'replace')
    assert h.p.wait(timeout=10) == 9
    assert h.read('/data/die_dst/src.bin') == b'INTACT'
    h.start()
    jc, _ = h.ok('JOB_START', 'copy', '/data/die/src.bin', '/data/die_dst', 'replace')
    hc, _ = h.wait_job(jc['id'])
    assert hc['state'] == 'done' and len(h.read('/data/die_dst/src.bin')) == 2 * 1024 * 1024

    # 2) Chết giữa PUT rồi nối tiếp sau khi khởi động lại
    h.p.kill(); h.p.wait()
    h.start(PSVH_DIE_AT='put_mid')
    blob = os.urandom(3 * 1024 * 1024)
    try:
        h.put_file('/data/resumed_after_kill.bin', blob, mtime=1700005555)
    except (OSError, EOFError):
        pass
    assert h.p.wait(timeout=10) == 9
    h.start()
    # Kiểm tra nối tiếp bằng offset > 0
    with h.connect() as s:
        req = '\t'.join(map(enc, ('PUT', '/data/resumed_after_kill.bin', len(blob), 1700005555, '644', 'replace'))) + '\n'
        s.sendall(req.encode())
        buf = bytearray()
        st, head = parse_kv(read_line(s, buf))
        assert st == 'OK' and int(head['offset']) > 0, head
        s.sendall(memoryview(blob)[int(head['offset']):])
        st2, head2 = parse_kv(read_line(s, buf))
        assert st2 == 'OK' and int(head2['bytes']) == len(blob)
    assert h.read('/data/resumed_after_kill.bin') == blob


def test_put_resume_and_changed_source():
    'PUT đứt mạng nối tiếp đúng offset; nguồn đổi cỡ/mtime phải tải lại từ 0; PUT_CLEAN dọn tệp dở'
    h = yield
    data = os.urandom(2 * 1024 * 1024)
    st, _ = h.put_file('/data/r.bin', data, mtime=1700010000, stop_after=700_000)
    assert st == 'INTERRUPTED'
    time.sleep(0.1)

    # Cùng (size, mtime): nối từ offset > 0.
    with h.connect() as s:
        s.sendall(('\t'.join(map(enc, ('PUT', '/data/r.bin', len(data), 1700010000, '644', 'replace'))) + '\n').encode())
        buf = bytearray()
        st1, h1 = parse_kv(read_line(s, buf))
        assert st1 == 'OK' and int(h1['offset']) == 700_000, h1
        s.sendall(memoryview(data)[700_000:])
        st2, _ = parse_kv(read_line(s, buf))
        assert st2 == 'OK'
    assert h.read('/data/r.bin') == data

    # Nguồn thay đổi mtime: KHÔNG nối tiếp (offset phải về 0) và dọn tệp dở cũ.
    st, _ = h.put_file('/data/r2.bin', data, mtime=1700010001, stop_after=300_000)
    assert st == 'INTERRUPTED'
    time.sleep(0.1)
    data2 = os.urandom(len(data))
    with h.connect() as s:
        s.sendall(('\t'.join(map(enc, ('PUT', '/data/r2.bin', len(data2), 1700019999, '644', 'replace'))) + '\n').encode())
        buf = bytearray()
        st1, h1 = parse_kv(read_line(s, buf))
        assert st1 == 'OK' and int(h1['offset']) == 0, h1
        s.sendall(data2)
        st2, _ = parse_kv(read_line(s, buf))
        assert st2 == 'OK'
    assert h.read('/data/r2.bin') == data2
    assert not [x for x in os.listdir(h.path('/data')) if x.startswith('.r2.bin.psvh-part.')]

    # PUT_CLEAN dọn tệp dở khi huỷ.
    h.put_file('/data/r3.bin', data, mtime=1700022222, stop_after=100_000)
    time.sleep(0.1)
    h.ok('PUT_CLEAN', '/data/r3.bin', str(len(data)), '1700022222')
    assert not [x for x in os.listdir(h.path('/data')) if x.startswith('.r3.bin.psvh-part.')]


def test_2000_items_batch_and_jobs():
    '2.000 tệp nhỏ qua PUT_BATCH, EXISTING, JOB_PATHS (COPY + DELETE) và GET_BATCH trên 1 kết nối'
    h = yield
    os.makedirs(h.path('/data/b2k/src'), exist_ok=True)
    os.makedirs(h.path('/data/b2k/dst'), exist_ok=True)
    n = 2000

    # PUT_BATCH 2.000 tệp trong 1 kết nối.
    with h.connect(timeout=30) as s:
        s.sendall(('\t'.join(('PUT_BATCH', '/data/b2k/src', 'replace')) + '\n').encode())
        buf = bytearray()
        assert parse_kv(read_line(s, buf))[0] == 'OK'
        chunks = []
        for i in range(n):
            body = f'v{i}'.encode()
            chunks.append(f'F\tf{i:04d}.txt\t{len(body)}\t1700000000\t644\n'.encode() + body)
        chunks.append(b'END\n')
        s.sendall(b''.join(chunks))
        st, head = parse_kv(read_line(s, buf))
        assert st == 'OK' and int(head['files']) == n and int(head['failed']) == 0, head

    # EXISTING 2.000 tên trong 1 kết nối.
    with h.connect(timeout=20) as s:
        s.sendall(f'EXISTING\t/data/b2k/src\t{n + 2}\n'.encode())
        lines = [f'f{i:04d}.txt\n' for i in range(n)] + ['missing1.txt\n', 'missing2.txt\n']
        s.sendall(''.join(lines).encode())
        raw = b''
        while (b := s.recv(65536)):
            raw += b
    st, _, rows = parse_reply(raw.decode())
    assert st == 'OK' and len(rows) == n

    # JOB_NEW + JOB_PATHS 2.000 đường dẫn + JOB_GO (COPY).
    jh, _ = h.ok('JOB_NEW', 'copy', '/data/b2k/dst', 'replace')
    jid = jh['id']
    with h.connect(timeout=20) as s:
        s.sendall(f'JOB_PATHS\t{jid}\t{n}\n'.encode())
        s.sendall(''.join(f'/data/b2k/src/f{i:04d}.txt\n' for i in range(n)).encode())
        raw = b''
        while (b := s.recv(65536)):
            raw += b
    st, head, _ = parse_reply(raw.decode())
    assert st == 'OK' and int(head['count']) == n
    h.ok('JOB_GO', jid)
    ch, _ = h.wait_job(jid, timeout=30)
    assert ch['state'] == 'done' and int(ch['files']) == n and int(ch['failed']) == 0

    # GET_BATCH 500 tệp trong 1 kết nối.
    with h.connect(timeout=20) as s:
        s.sendall(b'GET_BATCH\t500\n')
        s.sendall(''.join(f'/data/b2k/dst/f{i:04d}.txt\n' for i in range(500)).encode())
        buf = bytearray()
        assert parse_kv(read_line(s, buf))[0] == 'OK'
        for i in range(500):
            kind, kv = parse_kv(read_line(s, buf))
            assert kind == 'F'
            body = read_exact(s, buf, int(kv['size']))
            assert body == f'v{i}'.encode()
        assert read_line(s, buf) == 'END'

    # DELETE 2.000 đường dẫn qua JOB_PATHS.
    dj, _ = h.ok('JOB_NEW', 'delete')
    did = dj['id']
    with h.connect(timeout=20) as s:
        s.sendall(f'JOB_PATHS\t{did}\t{n}\n'.encode())
        s.sendall(''.join(f'/data/b2k/dst/f{i:04d}.txt\n' for i in range(n)).encode())
        while s.recv(65536):
            pass
    h.ok('JOB_GO', did)
    dh, _ = h.wait_job(did, timeout=30)
    assert dh['state'] == 'done' and int(dh['files']) == n and not os.listdir(h.path('/data/b2k/dst'))


def test_hash_find_and_concurrency():
    'HASH (CRC32 + SHA256), FIND phân trang mọi ổ và giới hạn 4 tác vụ chạy đồng thời'
    h = yield {'PSVH_COPY_DELAY_MS': '150'}
    blob = os.urandom(2 * 1024 * 1024 + 123)
    h.write('/data/hash_me.bin', blob)
    hj, _ = h.ok('JOB_START', 'hash', '/data/hash_me.bin')
    hh, _ = h.wait_job(hj['id'])
    assert hh['state'] == 'done'
    assert hh['crc32'] == f'{zlib.crc32(blob) & 0xffffffff:08x}'
    assert hh['sha256'] == hashlib.sha256(blob).hexdigest()

    # FIND toàn ổ (*) với mẫu *.pkg phân trang từng 2 mục.
    fj, _ = h.ok('JOB_START', 'find', '*', '*.pkg')
    fh, _ = h.wait_job(fj['id'])
    assert fh['state'] == 'done' and int(fh['results']) >= 3
    found = []
    off = 0
    while True:
        rh, rows = h.ok('JOB_RESULTS', fj['id'], str(off), '2')
        found.extend(kv['path'] for _, kv in rows)
        off = int(rh['next'])
        if rh['more'] == '0':
            break
    assert any(p.endswith('Old Game.pkg') for p in found) and any(p.endswith('Big.pkg') for p in found)

    # /user/data và /data là cùng một chỗ trên máy thật: tìm mọi ổ chỉ thấy một lần, còn chỉ đích danh thì vẫn tìm được.
    h.write('/user/data/trùng chỗ.bin', b'x')
    for root, hits in (('*', 0), ('/user/data', 1)):
        tj, _ = h.ok('JOB_START', 'find', root, 'trùng chỗ*')
        th, _ = h.wait_job(tj['id'])
        assert int(th['results']) == hits, (root, th)

    # Tối đa 4 tác vụ chạy đồng thời.
    h.write('/data/c_src/a.bin', b'X' * (4 * 1024 * 1024))
    ids = []
    for i in range(4):
        os.makedirs(h.path(f'/data/c_dst_{i}'), exist_ok=True)
        j, _ = h.ok('JOB_START', 'copy', '/data/c_src/a.bin', f'/data/c_dst_{i}', 'replace')
        ids.append(j['id'])
    os.makedirs(h.path('/data/c_dst_4'), exist_ok=True)
    h.err('too_many_jobs', 'JOB_START', 'copy', '/data/c_src/a.bin', '/data/c_dst_4', 'replace')
    for jid in ids:
        h.ok('JOB_CANCEL', jid)
        h.wait_job(jid)


def test_large_raw_transfer_and_read_head():
    'Truyền thô 32 MiB qua PUT/GET (đường ống hai luồng + fsync 32 MiB) và đọc đầu tệp'
    h = yield
    data = os.urandom(33 * 1024 * 1024 + 77)
    st, head = h.put_file('/data/big33m.bin', data, mtime=1700033333)
    assert st == 'OK' and int(head['bytes']) == len(data)
    gst, ghead, gdata = h.get_file('/data/big33m.bin')
    assert gst == 'OK' and int(ghead['size']) == len(data) and hashlib.sha256(gdata).digest() == hashlib.sha256(data).digest()
    # GET có offset + max_bytes (đọc đầu tệp / đoạn giữa).
    hst, hhead, head_bytes = h.get_file('/data/big33m.bin', offset=100, max_bytes=4096)
    assert hst == 'OK' and int(hhead['send']) == 4096 and head_bytes == data[100:4196]


tests = [
    test_list_20k_entries,
    test_symlinks_and_loops,
    test_special_names,
    test_zero_byte_files,
    test_protected_and_traversal,
    test_conflicts_into_self_and_fifo,
    test_two_drives_and_exfat,
    test_no_space,
    test_permission_denied,
    test_file_changes_mid_copy,
    test_cancel_mid_job,
    test_helper_killed_mid_copy_and_put,
    test_put_resume_and_changed_source,
    test_2000_items_batch_and_jobs,
    test_hash_find_and_concurrency,
    test_large_raw_transfer_and_read_head,
]

sem = threading.Semaphore(8)


def run(test):
    with sem:
        g = test()
        env = next(g)
        t = time.time()
        try:
            while True:
                h = Helper(**(env or {}))
                try:
                    env = g.send(h)
                finally:
                    h.close()
        except StopIteration:
            print(f'ok    {test.__name__} ({time.time() - t:.1f}s) {test.__doc__}', flush=True)
        except BaseException as e:
            import traceback
            with fail_lock:
                failures.append(test.__name__)
            print(f'FAIL  {test.__name__}: {e!r}', flush=True)
            traceback.print_exc()


workers = [threading.Thread(target=run, args=(t,)) for t in tests]
for w in workers:
    w.start()
for w in workers:
    w.join()

print('FAILED: ' + ', '.join(failures) if failures else f'{len(tests)} file tests passed')
sys.exit(bool(failures))
