"""Test DUMP_* và tải SELF qua FTP trên máy giả: game PS5/PS4, DLC, tệp thiếu, giải mã + FW 14, mất điện, huỷ, hết chỗ, tự mở game, lite, đồng thời, đầu vào sai.

    python3 host/test_dump.py [build/host/psviethoa-helper-host] [tên bài...]

Mỗi bài chạy trên một máy giả riêng, song song được. SPDX-License-Identifier: GPL-3.0-or-later"""
from freeports import free_ports
import ftplib, hashlib, io, json, os, random, shutil, socket, struct, subprocess, sys, tempfile, threading, time
from concurrent.futures import ThreadPoolExecutor
from urllib.parse import unquote

here = os.path.dirname(os.path.abspath(__file__))
binary = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else os.path.join(here, '../build/host/psviethoa-helper-host'))
HOME = '/data/psviethoa/helper'
STAGE = HOME + '/dump-stage'
SLOW = float(os.environ.get('PSVH_TEST_SLOW', '1'))
ports = free_ports(4)
lock = threading.Lock()
failures = []


def rows(r):
    out = []
    for line in r.rstrip('\n').split('\n'):
        parts = line.split('\t')
        d = {'': parts[0]}
        for kv in parts[1:]:
            k, v = kv.split('=', 1)
            d[k] = unquote(v)
        out.append(d)
    return out


def wait(fn, s=15, what=''):
    until = time.time() + s * SLOW
    while time.time() < until:
        v = fn()
        if v:
            return v
        time.sleep(0.03)
    raise AssertionError('timeout: ' + what)


def make_self(encrypted, data, ps4=False):
    """Dựng một SELF tối giản có hai đoạn PT_LOAD và self_exinfo_t chứa SHA-256 của ELF."""
    segs = [data, data[::-1] + b'tail']
    eh = b'\x7fELF' + b'\x02\x01\x01' + bytes(9) + struct.pack('<HHIQQQIHHHHHH', 0xFE10, 62, 1, 0x100, 64, 0, 0, 64, 56, len(segs), 0, 0, 0)
    ph = b''
    phs = []
    off = 0x4000
    for s in segs:
        phs.append((off, len(s)))
        ph += struct.pack('<IIQQQQQQ', 1, 5, off, off, 0, len(s), len(s), 0x4000)
        off += (len(s) + 0x3FFF) // 0x4000 * 0x4000
    end = max(o + n for o, n in phs)
    elf = bytearray(end)
    elf[:64] = eh
    elf[64:64 + len(ph)] = ph
    for (o, n), s in zip(phs, segs):
        elf[o:o + n] = s
    elf_bytes = bytes(elf)
    digest = hashlib.sha256(elf_bytes).digest()
    exinfo = struct.pack('<QQQQ', 0x3100000000000002, 1, 0, 0) + digest

    elf_end = 32 + 32 * len(segs) + len(eh) + len(ph)
    ex_at = (elf_end + 15) & ~15
    start = ((ex_at + len(exinfo) + 0x100) + 15) & ~15
    rows_b = b''
    body = b''
    at = start
    for i, s in enumerate(segs):
        props = (2 if encrypted else 0) | 4 | (1 << 11) | (i << 20)
        rows_b += struct.pack('<QQQQ', props, at, len(s), len(s))
        body += bytes(b ^ 0x5A for b in s) if encrypted else s
        at += len(s)
    magic = 0x1D3D154F if ps4 else 0xEEF51454
    head = struct.pack('<IBBBBIHHQHHI', magic, 0, 1, 1, 0x12, 0x101, start, 0, at, len(segs), 0x22, 0)
    out = bytearray(head + rows_b + eh + ph)
    out.extend(bytes(ex_at - len(out)))
    out.extend(exinfo)
    out.extend(bytes(start - len(out)))
    out.extend(body)
    return bytes(out), elf_bytes


def verify_fself(blob, expected_elf):
    """Đọc lại một fself do app_dump_elf2fself sinh ra: kiểm tiêu đề, bảng đoạn, SHA-256 và từng byte đoạn PT_LOAD."""
    assert len(blob) >= 32, f'fself too short: {len(blob)}'
    magic, ver, mode, endian, attrs, key_type, hdr_sz, meta_sz, file_sz, n_ent, flags, _ = struct.unpack_from('<IBBBBIHHQHHI', blob, 0)
    assert magic == 0xEEF51454, hex(magic)
    assert n_ent >= 2 and n_ent % 2 == 0, n_ent
    assert hdr_sz > 32 and file_sz >= hdr_sz + meta_sz and file_sz - 16 < len(blob) <= file_sz, (hdr_sz, meta_sz, file_sz, len(blob))
    entries = []
    for i in range(n_ent):
        props, off, enc_sz, dec_sz = struct.unpack_from('<QQQQ', blob, 32 + i * 32)
        is_enc = (props >> 1) & 1
        is_signed = (props >> 2) & 1
        is_comp = (props >> 3) & 1
        has_blocks = (props >> 11) & 1
        seg_idx = (props >> 20) & 0xFFFF
        assert is_enc == 0 and is_comp == 0 and is_signed == 1, (i, hex(props))
        assert enc_sz == dec_sz, (i, enc_sz, dec_sz)
        entries.append((has_blocks, seg_idx, off, enc_sz))
    elf_off = 32 + n_ent * 32
    assert blob[elf_off:elf_off + 4] == b'\x7fELF'
    _, _, _, _, phoff, _, _, _, _, phnum, _, _, _ = struct.unpack_from('<HHIQQQIHHHHHH', blob, elf_off + 16)
    assert phnum > 0 and phoff == 64
    ex_at = ((elf_off + phoff + phnum * 56) + 15) & ~15
    digest = blob[ex_at + 32:ex_at + 64]
    assert digest == hashlib.sha256(expected_elf).digest(), 'fself exinfo SHA-256 mismatch'
    blocks = {seg_idx: (off, sz) for hb, seg_idx, off, sz in entries if hb}
    checked = 0
    for i in range(phnum):
        ptype, _, p_off, _, _, p_filesz, _, _ = struct.unpack_from('<IIQQQQQQ', blob, elf_off + phoff + i * 56)
        if ptype == 1 and p_filesz > 0:
            assert i in blocks, f'missing block entry for PT_LOAD {i}'
            boff, bsz = blocks[i]
            assert bsz == p_filesz
            assert blob[boff:boff + bsz] == expected_elf[p_off:p_off + p_filesz], f'segment {i} mismatch'
            checked += 1
    assert checked >= 1


def make_cnt(entries, byte4=0x83):
    """Dựng vùng CNT: entries = [(type_id, name_or_None, data_bytes), ...]. Luôn chèn thêm mục ../../evil.txt để kiểm chặn leo thư mục."""
    all_ents = list(entries) + [(0x1000, '../../evil.txt', b'EVIL')]
    names = bytearray(b'\0')
    name_offs = []
    for _, name, _ in all_ents:
        if name:
            name_offs.append(len(names))
            names.extend(name.encode() + b'\0')
        else:
            name_offs.append(0)
    n = 1 + len(all_ents)
    table_off = 0x200
    names_off = (table_off + n * 0x20 + 0xFF) & ~0xFF
    data_off = (names_off + len(names) + 0xFF) & ~0xFF
    buf = bytearray(data_off)
    buf[0:4] = b'\x7fCNT'
    buf[4] = byte4
    struct.pack_into('>H', buf, 0x12, n)
    struct.pack_into('>I', buf, 0x18, table_off)
    # Mục 0: bảng tên (0x0200)
    struct.pack_into('>IIIIIIII', buf, table_off, 0x0200, 0, 0, 0, names_off, len(names), 0, 0)
    buf[names_off:names_off + len(names)] = names
    cur = data_off
    for idx, ((etype, _, data), noff) in enumerate(zip(all_ents, name_offs), 1):
        struct.pack_into('>IIIIIIII', buf, table_off + idx * 0x20, etype, noff, 0, 0, cur, len(data), 0, 0)
        buf.extend(data)
        pad = (-len(data)) & 0xF
        if pad:
            buf.extend(bytes(pad))
        cur += len(data) + pad
    return bytes(buf)


def make_pfs(files):
    """Dựng ảnh PFS nhỏ (block 4 KiB) cho game PS4: superroot(0) -> uroot(1) -> các tệp / thư mục (1 cấp con), kèm mục '..' phải bị bỏ qua."""
    bs = 0x1000
    top_files = []
    subdirs = {}
    for rel, data in sorted(files.items()):
        if '/' in rel:
            d, f = rel.split('/', 1)
            assert '/' not in f
            subdirs.setdefault(d, []).append((f, data))
        else:
            top_files.append((rel, data))
    inodes = [{'blocks': 1, 'db0': 2, 'size': bs}, {'blocks': 1, 'db0': 3, 'size': bs}]  # 0=superroot, 1=uroot
    next_blk = 4
    uroot_entries = []
    dir_blocks = {}
    file_blocks = []

    def alloc_file(data):
        nonlocal next_blk
        ino = len(inodes)
        nblk = max(1, (len(data) + bs - 1) // bs)
        inodes.append({'blocks': nblk, 'db0': next_blk, 'size': len(data)})
        file_blocks.append((next_blk, data))
        next_blk += nblk
        return ino

    for fname, data in top_files:
        uroot_entries.append((alloc_file(data), 2, fname))
    for dname, items in sorted(subdirs.items()):
        dino = len(inodes)
        dblk = next_blk
        next_blk += 1
        inodes.append({'blocks': 1, 'db0': dblk, 'size': bs})
        uroot_entries.append((dino, 3, dname))
        sub_ents = [(alloc_file(data), 2, fname) for fname, data in items]
        dir_blocks[dblk] = sub_ents
    uroot_entries.append((2, 2, '..'))

    def pack_dir(entries):
        blk = bytearray(bs)
        at = 0
        for ino, etype, name in entries:
            nb = name.encode()
            es = (16 + len(nb) + 1 + 7) & ~7
            struct.pack_into('<IIII', blk, at, ino, etype, len(nb), es)
            blk[at + 16:at + 16 + len(nb)] = nb
            at += es
        return blk

    img = bytearray(next_blk * bs)
    # pfs_header_t (offset 0): blocksz ở 0x20, ndinode ở 0x30, ndinodeblock ở 0x40, superroot_ino ở 0x48
    struct.pack_into('<QQIIbbbbHHIIQQQQQ', img, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, bs, 0, next_blk, len(inodes), 0, 1, 0)
    # bảng inode ở block 1 (mỗi di_d32 dài 168 byte)
    for idx, node in enumerate(inodes):
        off = bs + idx * 168
        struct.pack_into('<HHIQQ4Q4III2QI12I5I', img, off,
                         0, 0, 0, node['size'], node['size'],
                         0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                         node['blocks'], node['db0'], *([0] * 11), *([0] * 5))
    img[2 * bs:3 * bs] = pack_dir([(1, 3, 'uroot')])
    img[3 * bs:4 * bs] = pack_dir(uroot_entries)
    for dblk, ents in dir_blocks.items():
        img[dblk * bs:(dblk + 1) * bs] = pack_dir(ents)
    for fblk, data in file_blocks:
        img[fblk * bs:fblk * bs + len(data)] = data
    return bytes(img)


def make_sfo(fields):
    keys = b''
    data = b''
    ent = b''
    for k, (t, v, cap) in sorted(fields.items()):
        ent += struct.pack('<HHIII', len(keys), t, len(v), cap, len(data))
        keys += k.encode() + b'\0'
        data += v.ljust(cap, b'\0')
    while len(keys) % 4:
        keys += b'\0'
    ko = 20 + len(ent)
    return b'\0PSF' + struct.pack('<IIII', 0x101, ko, ko + len(keys), len(fields)) + ent + keys + data


def read_sfo(blob):
    assert blob[:4] == b'\0PSF'
    _, ko, do, cnt = struct.unpack_from('<IIII', blob, 4)
    out = {}
    for i in range(cnt):
        koff, fmt, vlen, vmax, voff = struct.unpack_from('<HHIII', blob, 20 + i * 16)
        kend = blob.index(b'\0', ko + koff)
        key = blob[ko + koff:kend].decode()
        raw = blob[do + voff:do + voff + vmax]
        out[key] = raw.split(b'\0', 1)[0].decode() if fmt == 0x0204 else raw[:vlen]
    return out


def tree_files(root_dir):
    out = {}
    for d, _, fs in os.walk(root_dir):
        for f in fs:
            p = os.path.join(d, f)
            rel = os.path.relpath(p, root_dir).replace(os.sep, '/')
            out[rel] = open(p, 'rb').read()
    return out


def tree_dirs(root_dir):
    out = set()
    for d, ds, _ in os.walk(root_dir):
        for sub in ds:
            out.add(os.path.relpath(os.path.join(d, sub), root_dir).replace(os.sep, '/'))
    return out


class Helper:
    def __init__(self, **env):
        with lock:
            self.port = next(ports)
        self.root = os.path.realpath(tempfile.mkdtemp(prefix='psvh-dump-'))
        self.env = env
        self.err_path = self.root + '/../' + os.path.basename(self.root) + '.err'
        subprocess.run([sys.executable, os.path.join(here, 'fixture.py'), self.root], check=True)
        os.makedirs(self.root + '/mnt/usb0', exist_ok=True)
        os.makedirs(self.root + '/system_ex/app', exist_ok=True)
        self.write(HOME + '/page.json', b'{"tile":false,"lan":false}\n')
        self.p = None
        self.start(**env)

    def start(self, **more):
        env = {
            **os.environ,
            'PSVH_ROOT': self.root,
            'PSVH_PORT': str(self.port),
            'PSVH_FTP_PORT': str(self.port + 1),
            'PSVH_PAGE_PORT': str(self.port + 2),
            'PSVH_DUMP_FAST': '1',
            **more,
        }
        self.p = subprocess.Popen([binary], env=env, stdout=subprocess.DEVNULL, stderr=open(self.err_path, 'ab'))
        for _ in range(int(200 * SLOW)):
            try:
                self('HELLO')
                return
            except OSError:
                time.sleep(0.03)
        raise RuntimeError('helper not up')

    def restart(self, **env):
        if self.p and self.p.poll() is None:
            self.p.kill()
            self.p.wait()
        self.start(**env)

    def __call__(self, *fields, timeout=30):
        enc = lambda s: ''.join('%%%02X' % ord(c) if c < ' ' or c == '%' else c for c in s)
        with socket.create_connection(('127.0.0.1', self.port), timeout=timeout * SLOW) as s:
            s.sendall(('\t'.join(map(enc, fields)) + '\n').encode())
            data = b''
            while (b := s.recv(65536)):
                data += b
        return data.decode()

    def ok(self, *f, **k):
        r = self(*f, **k)
        assert r.startswith('OK'), (f, r)
        return rows(r)

    def err(self, code, *f, **k):
        r = self(*f, **k)
        assert r.startswith('ERR\terror=' + code + '\t') or r.startswith('ERR\terror=' + code + '\n'), (code, f, r)
        return rows(r)[0]

    def path(self, p):
        return self.root + p

    def read(self, p):
        return open(self.path(p), 'rb').read()

    def write(self, p, b):
        os.makedirs(os.path.dirname(self.path(p)), exist_ok=True)
        open(self.path(p), 'wb').write(b)

    def exists(self, p):
        return os.path.exists(self.path(p))

    def log(self):
        p = self.path(HOME + '/helper.log')
        return open(p, errors='replace').read() if os.path.exists(p) else ''

    def status(self):
        r = self.ok('DUMP_STATUS')
        return r[0], [x['name'] for x in r[1:] if x[''] == 'DLC']

    def wait_dump(self, s=18):
        def check():
            st, dlcs = self.status()
            return (st, dlcs) if st['state'] in ('done', 'failed', 'cancelled') else None
        return wait(check, s, 'dump')

    def ftp(self, timeout=10):
        for _ in range(int(100 * SLOW)):
            try:
                f = ftplib.FTP()
                f.connect('127.0.0.1', self.port + 1, timeout=timeout)
                f.login()
                return f
            except OSError:
                time.sleep(0.05)
        raise RuntimeError('ftp not up')

    def close(self, allow_exit_codes=(0, -9, -15, None)):
        code = self.p.poll() if self.p else None
        if self.p and self.p.poll() is None:
            self.p.kill()
            self.p.wait()
        bad = [l for f in (self.err_path, self.path(HOME + '/helper.log')) if os.path.exists(f)
               for l in open(f, errors='replace') if 'PANIC' in l or 'Sanitizer' in l or 'runtime error' in l]
        if os.path.exists(self.err_path):
            os.unlink(self.err_path)
        shutil.rmtree(self.root, ignore_errors=True)
        assert code not in (13, -6, -11, -10), f'helper crashed: {code}'
        assert not bad, bad[:5]


# ── 1. Game PS5 đầy đủ ───────────────────────────────────────────────────────
def ps5_full():
    'PS5 đầy đủ: _sc.pkg có/không có app.json, appmeta user+system, trophy2/uds, nhiều tầng, tên có dấu, so từng byte, tidy'
    h = yield {'PSVH_DUMP_ABSENT': '/absent_lang.pak'}
    rnd = random.Random(101)
    # Game 1: có app.json chỉ fileOffset cho _sc.pkg
    ID1 = 'PPSA70101'
    M1 = f'/sim/{ID1}/pfsmnt/{ID1}-app0'
    f_eboot = make_self(False, rnd.randbytes(16000))[0]
    f_deep = rnd.randbytes(40000)
    f_vn = 'Xin chào tiếng Việt có dấu — ăâđêôơư\n'.encode()
    f_param = json.dumps({'titleId': ID1, 'contentVersion': '01.003.000'}).encode()
    h.write(M1 + '/eboot.bin', f_eboot)
    h.write(M1 + '/a/b/c/d/e/deep.dat', f_deep)
    h.write(M1 + '/dữ liệu/tệp tiếng Việt/nhật ký.txt', f_vn)
    h.write(M1 + '/data/absent_lang.pak', rnd.randbytes(8192))
    h.write(M1 + '/sce_sys/param.json', f_param)
    h.write(M1 + '/sce_sys/from_app0.txt', b'APP0')
    # app.pkg chứa _sc.pkg CNT ở offset 0x2000, có app.json chỉ chỗ
    cnt1 = make_cnt([(0x1200, 'icon0.png', b'PKG_ICON'), (0x0403, None, b'PKG_NPBD'), (0x1000, 'param.json', b'{"old":1}'), (0x1260, None, b'<change/>')])
    pkg1 = b'\x7fFIH' + bytes(0x2000 - 4) + cnt1
    h.write(f'/user/app/{ID1}/app.pkg', pkg1)
    h.write(f'/user/app/{ID1}/app.json', json.dumps({'pieces': [{'fileOffset': 0, 'fileSize': 0x2000, 'url': 'base.pkg'}, {'fileOffset': 0x2000, 'fileSize': len(cnt1), 'url': f'UP0001-{ID1}_00-X_sc.pkg'}]}).encode())
    # appmeta của /user và /system_data (system_data đè user, user đè app.pkg)
    h.write(f'/user/appmeta/{ID1}/icon0.png', b'USER_ICON')
    h.write(f'/user/appmeta/{ID1}/from_user.txt', b'U_META')
    h.write(f'/system_data/priv/appmeta/{ID1}/icon0.png', b'SYS_ICON')
    h.write(f'/system_data/priv/appmeta/{ID1}/trophy2/npbind.dat', b'\x01\x02NPWR70101_00\x00tail')
    h.write('/user/trophy2/nobackup/conf/NPWR70101_00/TROPHY.UCP', b'TROPHY2_DATA')
    h.write('/user/np_uds/nobackup/conf/NPWR70101_00/uds.ucp', b'UDS_DATA')

    dest1 = '/mnt/usb0/bản sao/Thư mục có dấu'
    h.ok('LAUNCH', ID1)
    chk = h.ok('DUMP_CHECK', ID1, dest1)[0]
    assert chk['open'] == '1' and chk['found'] == 'none' and int(chk['app']) == len(pkg1), chk
    st0 = h.ok('DUMP_START', ID1, dest1, '-')[0]
    assert st0['path'] == f'{dest1}/{ID1}-app', st0
    st, dlcs = h.wait_dump()
    assert st['state'] == 'done' and st['missing'] == '1' and st['missing_bytes'] == '8192' and dlcs == [], (st, dlcs)
    out1 = h.path(f'{dest1}/{ID1}-app')
    files1 = tree_files(out1)
    assert 'dump-info.json' not in files1 and 'dump-missing.txt' not in files1 and 'data/absent_lang.pak' not in files1, list(files1)
    assert not h.exists(f'{dest1}/evil.txt') and not h.exists('/mnt/usb0/evil.txt')
    assert h.read(f'{dest1}/{ID1}-app-missing.txt') == b'data/absent_lang.pak\n'
    expected1 = {
        'eboot.bin': f_eboot,
        'a/b/c/d/e/deep.dat': f_deep,
        'dữ liệu/tệp tiếng Việt/nhật ký.txt': f_vn,
        'sce_sys/param.json': f_param,
        'sce_sys/from_app0.txt': b'APP0',
        'sce_sys/npbind.dat': b'PKG_NPBD',
        'sce_sys/changeinfo/changeinfo.xml': b'<change/>',
        'sce_sys/icon0.png': b'SYS_ICON',
        'sce_sys/from_user.txt': b'U_META',
        'sce_sys/trophy2/npbind.dat': b'\x01\x02NPWR70101_00\x00tail',
        'sce_sys/trophy2/trophy00.ucp': b'TROPHY2_DATA',
        'sce_sys/uds/uds00.ucp': b'UDS_DATA',
    }
    assert files1 == expected1, (set(files1) ^ set(expected1), {k: (len(files1.get(k, b'')), len(expected1.get(k, b''))) for k in set(files1) | set(expected1) if files1.get(k) != expected1.get(k)})
    assert h.ok('DUMP_CHECK', ID1, dest1)[0]['found'] == 'done'
    h.ok('CLOSE')

    # Game 2: KHÔNG có app.json — phải quét đuôi app.pkg tìm \x7FCNT\x83
    ID2 = 'PPSA70102'
    M2 = f'/sim/{ID2}/pfsmnt/{ID2}-app0'
    h.write(M2 + '/eboot.bin', f_eboot)
    h.write(M2 + '/sce_sys/param.json', json.dumps({'titleId': ID2}).encode())
    cnt2 = make_cnt([(0x0400, None, b'LIC_FROM_SCAN'), (0x1200, 'icon0.png', b'SCAN_ICON')], byte4=0x83)
    h.write(f'/user/app/{ID2}/app.pkg', b'\x7fFIH' + bytes(0x3000 - 4) + cnt2)
    h.ok('LAUNCH', ID2)
    h.ok('DUMP_START', ID2, '/mnt/usb0/nojson', '-')
    st, _ = h.wait_dump()
    assert st['state'] == 'done', st
    files2 = tree_files(h.path(f'/mnt/usb0/nojson/{ID2}-app'))
    assert files2['sce_sys/license.dat'] == b'LIC_FROM_SCAN' and files2['sce_sys/icon0.png'] == b'SCAN_ICON'
    assert 'dump-info.json' not in files2 and not h.exists(f'/mnt/usb0/nojson/{ID2}-app-missing.txt')


# ── 2. Game PS4 ──────────────────────────────────────────────────────────────
def ps4_game():
    'PS4: pfs_image.dat lồng, patch0 chép đè, CATEGORY gp -> gd, trophy, từ chối lite'
    h = yield
    ID = 'CUSA70201'
    # app0 mount chỉ có tệp giả để chứng minh bản dump lấy từ pfs_image.dat lồng, không lấy từ mount
    h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/from_mount_only.txt', b'WRONG')
    pfs_img = make_pfs({
        'base_only.bin': b'BASE_DATA_1234',
        'shared.bin': b'OLD_VERSION',
        'sub/deep.txt': b'DEEP_PS4',
    })
    h.write(f'/sim/{ID}/pfsmnt/{ID}-app0-nest/pfs_image.dat', pfs_img)
    sfo_base = make_sfo({'APP_VER': (0x0204, b'01.00\0', 8), 'CATEGORY': (0x0204, b'gd\0', 4), 'TITLE': (0x0204, b'PS4 Test\0', 32)})
    sfo_patch = make_sfo({'APP_VER': (0x0204, b'01.09\0', 8), 'CATEGORY': (0x0204, b'gp\0', 4), 'TITLE': (0x0204, b'PS4 Test\0', 32)})
    h.write(f'/user/app/{ID}/app.pkg', make_cnt([(0x1000, None, sfo_base), (0x1200, 'icon0.png', b'PS4_ICON')]))
    h.write(f'/user/patch/{ID}/patch.pkg', make_cnt([(0x1000, None, sfo_patch), (0x1220, 'pic0.png', b'PATCH_PIC')]))
    h.write(f'/sim/{ID}/pfsmnt/{ID}-patch0/shared.bin', b'PATCHED_VERSION')
    h.write(f'/sim/{ID}/pfsmnt/{ID}-patch0/patch_only.bin', b'NEW_FILE')
    h.write(f'/sim/{ID}/pfsmnt/{ID}-patch0/sce_sys/param.sfo', sfo_patch)
    h.write(f'/system_data/priv/appmeta/{ID}/nptitle.dat', b'NPTITLE_PS4')
    h.write(f'/system_data/priv/appmeta/{ID}/npbind.dat', b'\x00\x01NPWR70201_00\x00end')
    h.write('/user/trophy/conf/NPWR70201_00/TROPHY.TRP', b'PS4_TROPHY_DATA')

    h.ok('LAUNCH', ID)
    h.err('ps5_only', 'DUMP_START', ID, '/mnt/usb0/ps4', 'lite')
    r = h.ok('DUMP_START', ID, '/mnt/usb0/ps4', '-')[0]
    assert r['path'] == f'/mnt/usb0/ps4/{ID}', r
    st, _ = h.wait_dump()
    assert st['state'] == 'done', st
    out = h.path(f'/mnt/usb0/ps4/{ID}')
    fs = tree_files(out)
    assert 'from_mount_only.txt' not in fs and 'dump-info.json' not in fs
    assert not h.exists('/mnt/usb0/ps4/evil.txt')
    assert fs['base_only.bin'] == b'BASE_DATA_1234'
    assert fs['sub/deep.txt'] == b'DEEP_PS4'
    assert fs['shared.bin'] == b'PATCHED_VERSION'
    assert fs['patch_only.bin'] == b'NEW_FILE'
    assert fs['sce_sys/icon0.png'] == b'PS4_ICON' and fs['sce_sys/pic0.png'] == b'PATCH_PIC'
    assert fs['sce_sys/nptitle.dat'] == b'NPTITLE_PS4'
    assert fs['sce_sys/trophy/trophy00.trp'] == b'PS4_TROPHY_DATA'
    sfo = read_sfo(fs['sce_sys/param.sfo'])
    assert sfo['CATEGORY'] == 'gd' and sfo['APP_VER'] == '01.09', sfo


# ── 3. DLC: 0, 1, 40 gói, tắt dlc, DLC đã có sẵn ─────────────────────────────
def dlc_cases():
    'DLC: 0, 1, 40 gói; tắt tuỳ chọn dlc; DLC đã có sẵn ở nơi lưu không bị ghi đè'
    h = yield
    ID = 'PPSA70301'
    h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/eboot.bin', make_self(False, b'A' * 4096)[0])
    h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/sce_sys/param.json', json.dumps({'titleId': ID}).encode())
    h.write(f'/user/app/{ID}/app.pkg', b'\x7fFIH' + bytes(4096))

    # 0 DLC
    h.ok('LAUNCH', ID)
    h.ok('DUMP_START', ID, '/mnt/usb0/d0', 'dlc')
    st, dlcs = h.wait_dump()
    assert st['state'] == 'done' and dlcs == [], (st, dlcs)
    h.ok('CLOSE')

    # 1 DLC (+ -nest twin và DLC của game khác phải bị bỏ qua)
    D1 = f'EP0001-{ID}_00-PACK000000000001-ac'
    h.write(f'/sim/{ID}/pfsmnt/{D1}/data/item.bin', b'DLC1_BODY')
    h.write(f'/sim/{ID}/pfsmnt/{D1}-nest/pfs_image.dat', b'NEST_IGNORE')
    h.write('/sim/' + ID + '/pfsmnt/EP0001-PPSA99999_00-OTHER00000000001-ac/x.bin', b'OTHER_GAME')
    h.write(f'/user/addcont/{ID}/PACK000000000001/ac.pkg', make_cnt([(0x0400, None, b'AC_LIC')]))
    h.write(f'/user/appmeta/addcont/{ID}/PACK000000000001/icon0.png', b'AC_ICON')
    h.ok('LAUNCH', ID)
    h.ok('DUMP_START', ID, '/mnt/usb0/d1', 'dlc')
    st, dlcs = h.wait_dump()
    assert st['state'] == 'done' and dlcs == [D1], (st, dlcs)
    assert h.read(f'/mnt/usb0/d1/{D1}/data/item.bin') == b'DLC1_BODY'
    assert h.read(f'/mnt/usb0/d1/{D1}/sce_sys/license.dat') == b'AC_LIC'
    assert h.read(f'/mnt/usb0/d1/{D1}/sce_sys/icon0.png') == b'AC_ICON'
    assert not h.exists(f'/mnt/usb0/d1/{D1}-nest') and not h.exists('/mnt/usb0/d1/EP0001-PPSA99999_00-OTHER00000000001-ac')

    # Tắt dlc -> không chép DLC nào
    h.ok('DUMP_START', ID, '/mnt/usb0/d_off', '-')
    st, dlcs = h.wait_dump()
    assert st['state'] == 'done' and dlcs == [] and not h.exists(f'/mnt/usb0/d_off/{D1}'), (st, dlcs)
    h.ok('CLOSE')

    # 40 DLC + 1 DLC đã có sẵn ở nơi lưu (giữ nguyên không đổi)
    expected_dlcs = [D1]
    for i in range(2, 41):
        name = f'EP0001-{ID}_00-PACK{i:012d}-ac'
        expected_dlcs.append(name)
        h.write(f'/sim/{ID}/pfsmnt/{name}/part.bin', f'DLC_{i:02d}'.encode())
    h.ok('LAUNCH', ID)
    h.ok('DUMP_START', ID, '/mnt/usb0/d40', 'dlc')
    st, dlcs = h.wait_dump()
    assert st['state'] == 'done' and len(dlcs) == 40 and set(dlcs) == set(expected_dlcs), (st, len(dlcs))
    for i in range(2, 41):
        name = f'EP0001-{ID}_00-PACK{i:012d}-ac'
        assert h.read(f'/mnt/usb0/d40/{name}/part.bin') == f'DLC_{i:02d}'.encode()

    # DLC đã có sẵn ở nơi lưu
    pre = '/mnt/usb0/d_pre'
    h.write(f'{pre}/{D1}/sentinel.txt', b'KEEP_ME')
    h.ok('DUMP_START', ID, pre, 'dlc')
    st, dlcs = h.wait_dump()
    assert st['state'] == 'done' and len(dlcs) == 39 and D1 not in dlcs, (st, len(dlcs))
    assert h.read(f'{pre}/{D1}/sentinel.txt') == b'KEEP_ME' and not h.exists(f'{pre}/{D1}/data/item.bin')


# ── 4. Tệp thiếu dữ liệu (ABSENT & LATE) ─────────────────────────────────────
def missing_files():
    'Tệp thiếu dữ liệu từ đầu (PSVH_DUMP_ABSENT) và chỉ lộ lúc chép (PSVH_DUMP_LATE)'
    h = yield {'PSVH_DUMP_ABSENT': '/gone_data.bin,/gone_mod.sprx', 'PSVH_DUMP_LATE': '/late_hole.bin'}
    ID = 'PPSA70401'
    M = f'/sim/{ID}/pfsmnt/{ID}-app0'
    enc, elf = make_self(True, b'E' * 8192)
    h.write(M + '/eboot.bin', enc)
    h.write(M + '/sce_module/gone_mod.sprx', make_self(True, b'G' * 4096)[0])
    h.write(M + '/data/gone_data.bin', b'X' * 12345)
    h.write(M + '/data/late_hole.bin', b'L' * 65536)
    h.write(M + '/data/good.bin', b'OK_DATA' * 500)
    h.write(M + '/sce_sys/param.json', json.dumps({'titleId': ID}).encode())
    h.write(f'/user/app/{ID}/app.pkg', b'\x7fFIH' + bytes(4096))

    h.ok('LAUNCH', ID)
    h.ok('DUMP_START', ID, '/mnt/usb0/miss', 'decrypt')
    st, _ = h.wait_dump()
    assert st['state'] == 'done', st
    assert st['missing'] == '3' and st['decrypt_failed'] == '0' and st['decrypted'] == '1', st
    want_bytes = 12345 + 65536 + os.path.getsize(h.path(M + '/sce_module/gone_mod.sprx'))
    assert int(st['missing_bytes']) == want_bytes, (st['missing_bytes'], want_bytes)
    out = h.path(f'/mnt/usb0/miss/{ID}-app')
    fs = tree_files(out)
    assert 'data/gone_data.bin' not in fs and 'sce_module/gone_mod.sprx' not in fs and 'data/late_hole.bin' not in fs
    assert 'dump-missing.txt' not in fs and 'dump-info.json' not in fs
    assert fs['eboot.bin'] == elf and fs['data/good.bin'] == b'OK_DATA' * 500
    missing_list = set(h.read(f'/mnt/usb0/miss/{ID}-app-missing.txt').decode().splitlines())
    assert missing_list == {'data/gone_data.bin', 'sce_module/gone_mod.sprx', 'data/late_hole.bin'}, missing_list


# ── 5a. Giải mã trên 10.20 ───────────────────────────────────────────────────
def decrypt_10_20():
    'Giải mã trên 10.20: mã hoá thật, ký giả, lẫn cả hai, .bin thường, SELF hỏng đầu, SELF cụt; có và không có fself'
    rnd = random.Random(505)
    enc_self, enc_elf = make_self(True, rnd.randbytes(24000))
    fself_in, _ = make_self(False, rnd.randbytes(12000))
    plain_bin = b'NOT_A_SELF_DATA' * 500
    bad_hdr = bytearray(enc_self)
    bad_hdr[32 + 2 * 32:32 + 2 * 32 + 4] = b'NOPE'
    bad_hdr = bytes(bad_hdr)
    trunc_self = enc_self[:42]

    def put_game(h, gid, files):
        for rel, data in files.items():
            h.write(f'/sim/{gid}/pfsmnt/{gid}-app0/{rel}', data)
        h.write(f'/sim/{gid}/pfsmnt/{gid}-app0/sce_sys/param.json', json.dumps({'titleId': gid}).encode())
        h.write(f'/user/app/{gid}/app.pkg', b'\x7fFIH' + bytes(4096))

    h = yield {'PSVH_FW': '10200000'}
    assert h.ok('DUMP_CHECK', 'PPSA70501')[0]['decrypt'] == '1'

    # Chỉ mã hoá thật: không fself và có fself
    put_game(h, 'PPSA70501', {'eboot.bin': enc_self})
    h.ok('LAUNCH', 'PPSA70501')
    h.ok('DUMP_START', 'PPSA70501', '/mnt/usb0/dec_only', 'decrypt')
    st, _ = h.wait_dump()
    assert st['state'] == 'done' and st['decrypted'] == '1' and st['decrypt_failed'] == '0' and st['locked'] == '1' and st['plain'] == '0' and st['decrypt_skipped'] == '0', st
    assert h.read('/mnt/usb0/dec_only/PPSA70501-app/eboot.bin') == enc_elf
    assert not h.exists('/mnt/usb0/dec_only/PPSA70501-app/decrypted')

    h.ok('DUMP_START', 'PPSA70501', '/mnt/usb0/dec_fself', 'decrypt,fself')
    st, _ = h.wait_dump()
    assert st['state'] == 'done' and st['decrypted'] == '1' and st['decrypt_failed'] == '0', st
    assert h.read('/mnt/usb0/dec_fself/PPSA70501-app/decrypted/eboot.bin') == enc_elf
    verify_fself(h.read('/mnt/usb0/dec_fself/PPSA70501-app/eboot.bin'), enc_elf)
    h.ok('CLOSE')

    # Chỉ ký giả
    put_game(h, 'PPSA70502', {'eboot.bin': fself_in})
    h.ok('LAUNCH', 'PPSA70502')
    h.ok('DUMP_START', 'PPSA70502', '/mnt/usb0/fself_only', 'decrypt,fself')
    st, _ = h.wait_dump()
    assert st['state'] == 'done' and st['decrypted'] == '0' and st['decrypt_failed'] == '0' and st['plain'] == '1' and st['locked'] == '0' and st['decrypt_skipped'] == '0', st
    assert h.read('/mnt/usb0/fself_only/PPSA70502-app/eboot.bin') == fself_in
    h.ok('CLOSE')

    # Lẫn cả mã hoá, ký giả, .bin thường, SELF hỏng đầu, SELF cụt (có và không có fself)
    put_game(h, 'PPSA70503', {
        'eboot.bin': enc_self,
        'fakelib/signed.sprx': fself_in,
        'data/raw.bin': plain_bin,
        'sce_module/bad_hdr.prx': bad_hdr,
        'sce_module/trunc.self': trunc_self,
    })
    h.ok('LAUNCH', 'PPSA70503')
    h.ok('DUMP_START', 'PPSA70503', '/mnt/usb0/mixed_nofself', 'decrypt')
    st_no, _ = h.wait_dump()
    assert st_no['state'] == 'done' and st_no['decrypted'] == '1', st_no
    assert h.read('/mnt/usb0/mixed_nofself/PPSA70503-app/eboot.bin') == enc_elf
    assert h.read('/mnt/usb0/mixed_nofself/PPSA70503-app/fakelib/signed.sprx') == fself_in
    assert h.read('/mnt/usb0/mixed_nofself/PPSA70503-app/data/raw.bin') == plain_bin

    h.ok('DUMP_START', 'PPSA70503', '/mnt/usb0/mixed', 'decrypt,fself')
    st, _ = h.wait_dump()
    assert st['state'] == 'done' and st['decrypted'] == '1', st
    assert h.read('/mnt/usb0/mixed/PPSA70503-app/decrypted/eboot.bin') == enc_elf
    verify_fself(h.read('/mnt/usb0/mixed/PPSA70503-app/eboot.bin'), enc_elf)
    assert h.read('/mnt/usb0/mixed/PPSA70503-app/fakelib/signed.sprx') == fself_in
    assert h.read('/mnt/usb0/mixed/PPSA70503-app/data/raw.bin') == plain_bin
    assert h.read('/mnt/usb0/mixed/PPSA70503-app/sce_module/bad_hdr.prx') == bad_hdr
    assert h.read('/mnt/usb0/mixed/PPSA70503-app/sce_module/trunc.self') == trunc_self
    # Cả bad_hdr.prx lẫn trunc.self đều là SELF hỏng -> decrypt_failed phải bằng 2!
    assert st['decrypt_failed'] == '2', f'SELF cụt không được tính lỗi giải mã: {st}'
    h.ok('CLOSE')


# ── 5b. Firmware 14.00 & 14.42 không bao giờ gọi giải mã ─────────────────────
def fw14_no_decrypt():
    'Firmware 14.00 và 14.42: không bao giờ gọi giải mã (máy giả sẽ thoát mã 13), game ký giả dump trọn vẹn, decrypt_skipped đúng'
    rnd = random.Random(506)
    enc_self, _ = make_self(True, rnd.randbytes(24000))
    enc_self2, _ = make_self(True, rnd.randbytes(16000))
    fself_in, _ = make_self(False, rnd.randbytes(12000))
    plain_bin = b'NOT_A_SELF_DATA' * 500

    def put_game(h, gid, files):
        for rel, data in files.items():
            h.write(f'/sim/{gid}/pfsmnt/{gid}-app0/{rel}', data)
        h.write(f'/sim/{gid}/pfsmnt/{gid}-app0/sce_sys/param.json', json.dumps({'titleId': gid}).encode())
        h.write(f'/user/app/{gid}/app.pkg', b'\x7fFIH' + bytes(4096))

    for fw_hex, fw_txt in (('14000000', '14.00'), ('14420000', '14.42')):
        h = yield {'PSVH_FW': fw_hex}
        chk = h.ok('DUMP_CHECK', 'PPSA70501')[0]
        assert chk['fw'] == fw_txt and chk['decrypt'] == '0', chk

        # Game mã hoá: bỏ qua giải mã, decrypt_skipped=1, không thoát 13
        put_game(h, 'PPSA70501', {'eboot.bin': enc_self, 'sce_module/m.prx': enc_self2, 'data/a.bin': plain_bin})
        h.ok('LAUNCH', 'PPSA70501')
        h.ok('DUMP_START', 'PPSA70501', '/mnt/usb0/fw14_enc', 'decrypt,fself')
        st, _ = h.wait_dump()
        assert st['state'] == 'done' and st['decrypt_skipped'] == '1' and st['decrypted'] == '0' and int(st['locked']) >= 1, (fw_txt, st)
        assert h.read('/mnt/usb0/fw14_enc/PPSA70501-app/eboot.bin') == enc_self
        assert h.read('/mnt/usb0/fw14_enc/PPSA70501-app/sce_module/m.prx') == enc_self2
        h.ok('CLOSE')

        # Game ký giả: dump trọn vẹn, decrypt_skipped=0, plain=1, locked=0
        put_game(h, 'PPSA70502', {'eboot.bin': fself_in, 'data/a.bin': plain_bin})
        h.ok('LAUNCH', 'PPSA70502')
        h.ok('DUMP_START', 'PPSA70502', '/mnt/usb0/fw14_fself', 'decrypt,fself')
        st, _ = h.wait_dump()
        assert st['state'] == 'done' and st['decrypt_skipped'] == '0' and st['plain'] == '1' and st['locked'] == '0', (fw_txt, st)
        assert h.read('/mnt/usb0/fw14_fself/PPSA70502-app/eboot.bin') == fself_in
        assert h.read('/mnt/usb0/fw14_fself/PPSA70502-app/data/a.bin') == plain_bin
        h.ok('CLOSE')


# ── 6. Mất điện và chép tiếp / làm lại từ đầu ────────────────────────────────
def power_cut_and_resume():
    'Mất điện (PSVH_DUMP_DIE) ở nhiều mức rồi chép tiếp giống hệt một lượt liền; đổi param/tệp/tuỳ chọn thì làm lại từ đầu'
    h = yield {'PSVH_DUMP_SMALL': '100000'}
    ID = 'PPSA70601'
    M = f'/sim/{ID}/pfsmnt/{ID}-app0'
    D1 = f'EP0001-{ID}_00-DLC0000000000001-ac'
    rnd = random.Random(606)
    for i in range(5):
        h.write(f'{M}/data/chunk_{i}.bin', rnd.randbytes(1500000))
    h.write(f'{M}/data/small.txt', b'small content')
    h.write(f'{M}/eboot.bin', make_self(True, rnd.randbytes(16000))[0])
    h.write(f'{M}/sce_sys/param.json', json.dumps({'titleId': ID, 'contentVersion': '01.000.000'}).encode())
    h.write(f'/user/app/{ID}/app.pkg', b'\x7fFIH' + bytes(4096))
    h.write(f'/sim/{ID}/pfsmnt/{D1}/dlc_big.bin', rnd.randbytes(1500000))

    # Bản chuẩn một lượt liền
    h.ok('LAUNCH', ID)
    h.ok('DUMP_START', ID, '/mnt/usb0/ref', 'dlc,decrypt')
    st, _ = h.wait_dump()
    assert st['state'] == 'done', st
    ref_app = tree_files(h.path(f'/mnt/usb0/ref/{ID}-app'))
    ref_dlc = tree_files(h.path(f'/mnt/usb0/ref/{D1}'))

    # Mất điện ở các mức 0, 2, 5 MB rồi chép tiếp (dùng PSVH_DUMP_BATCH để sổ thật sự ghi nhiều đợt trong bài thử nhỏ)
    for cut_mb in (0, 2, 5):
        dest = f'/mnt/usb0/cut_{cut_mb}'
        h.restart(PSVH_DUMP_DIE=str(cut_mb), PSVH_DUMP_SMALL='100000', PSVH_DUMP_BATCH='1000000')
        h.ok('LAUNCH', ID)
        h.ok('DUMP_START', ID, dest, 'dlc,decrypt')
        assert h.p.wait(15) == 9, f'expected die(9) at {cut_mb}MB'
        # Đánh dấu mtime cũ để xác nhận tệp đã ghi sổ không bị chép lại
        marked = []
        for i in range(5):
            p = h.path(f'{dest}/{ID}-app/data/chunk_{i}.bin')
            if os.path.exists(p) and os.path.getsize(p) == 1500000:
                os.utime(p, (1000000, 1000000))
                marked.append(p)
        h.restart(PSVH_DUMP_SMALL='100000', PSVH_DUMP_BATCH='1000000')
        h.ok('LAUNCH', ID)
        chk = h.ok('DUMP_CHECK', ID, dest)[0]
        assert chk['found'] == 'unfinished', (cut_mb, chk)
        h.ok('DUMP_START', ID, dest, 'dlc,decrypt')
        st, dlcs = h.wait_dump()
        assert st['state'] == 'done' and dlcs == [D1], (cut_mb, st, dlcs)
        if cut_mb >= 5:
            assert int(st['kept_bytes']) > 0, (cut_mb, st)
            assert any(int(os.stat(p).st_mtime) == 1000000 for p in marked), (cut_mb, marked)
        assert tree_files(h.path(f'{dest}/{ID}-app')) == ref_app, f'app mismatch after cut {cut_mb}MB'
        assert tree_files(h.path(f'{dest}/{D1}')) == ref_dlc, f'dlc mismatch after cut {cut_mb}MB'

    # Helper dựng một lượt bị cắt dở kèm tệp mồ côi old_stale.dat (nếu làm lại từ đầu thì tệp này phải biến mất)
    def cut_half(dest, opts='dlc'):
        h.restart(PSVH_DUMP_DIE='2', PSVH_DUMP_SMALL='100000')
        h.ok('LAUNCH', ID)
        h.ok('DUMP_START', ID, dest, opts)
        assert h.p.wait(15) == 9
        h.write(f'{dest}/{ID}-app/old_stale.dat', b'STALE')
        h.restart(PSVH_DUMP_SMALL='100000')
        h.ok('LAUNCH', ID)

    # 6a: Đổi param.json giữa hai lượt -> làm lại từ đầu
    cut_half('/mnt/usb0/chg_param')
    h.write(f'{M}/sce_sys/param.json', json.dumps({'titleId': ID, 'contentVersion': '01.001.000'}).encode())
    h.ok('DUMP_START', ID, '/mnt/usb0/chg_param', 'dlc')
    st, _ = h.wait_dump()
    assert st['state'] == 'done' and not h.exists(f'/mnt/usb0/chg_param/{ID}-app/old_stale.dat'), st
    assert b'01.001.000' in h.read(f'/mnt/usb0/chg_param/{ID}-app/sce_sys/param.json')

    # 6b: Đổi một tệp dữ liệu giữa hai lượt -> làm lại từ đầu
    cut_half('/mnt/usb0/chg_file')
    h.write(f'{M}/data/small.txt', b'CHANGED_FILE_SIZE_NOW')
    h.ok('DUMP_START', ID, '/mnt/usb0/chg_file', 'dlc')
    st, _ = h.wait_dump()
    assert st['state'] == 'done' and not h.exists(f'/mnt/usb0/chg_file/{ID}-app/old_stale.dat'), st
    assert h.read(f'/mnt/usb0/chg_file/{ID}-app/data/small.txt') == b'CHANGED_FILE_SIZE_NOW'

    # 6c: Đổi tuỳ chọn giữa hai lượt (dlc -> - và - -> decrypt) -> làm lại từ đầu
    cut_half('/mnt/usb0/chg_opt', opts='dlc')
    h.ok('DUMP_START', ID, '/mnt/usb0/chg_opt', '-')
    st, dlcs = h.wait_dump()
    assert st['state'] == 'done' and dlcs == [] and not h.exists(f'/mnt/usb0/chg_opt/{ID}-app/old_stale.dat'), st


# ── 7. Dừng giữa chừng (CANCEL) và game tự đóng (CLOSE) ──────────────────────
def cancel_and_game_closed():
    'Dừng giữa chừng (PSVH_DUMP_SLOW + DUMP_CANCEL) rồi tiếp; game tự đóng (PSVH_DUMP_CLOSE) -> game_closed rồi tiếp được'
    rnd = random.Random(707)
    ID = 'PPSA70701'
    files = {f'data/f{i}.bin': rnd.randbytes(1200000) for i in range(6)}
    files['sce_sys/param.json'] = json.dumps({'titleId': ID}).encode()

    def seed(h):
        for rel, b in files.items():
            h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/{rel}', b)
        h.write(f'/user/app/{ID}/app.pkg', b'\x7fFIH' + bytes(4096))

    # 7a: DUMP_CANCEL rồi chép tiếp
    h = yield {'PSVH_DUMP_SLOW': '120', 'PSVH_DUMP_SMALL': '100000', 'PSVH_DUMP_BATCH': '1000000'}
    seed(h)
    h.ok('LAUNCH', ID)
    h.err('no_dump', 'DUMP_CANCEL')
    h.ok('DUMP_START', ID, '/mnt/usb0/can', '-')
    wait(lambda: int(h.status()[0].get('bytes', '0')) >= 2400000, what='progress before cancel')
    h.ok('DUMP_CANCEL')
    st, _ = h.wait_dump()
    assert st['state'] == 'cancelled' and h.exists(f'/mnt/usb0/can/{ID}-app/dump-incomplete.txt'), st
    h.err('no_dump', 'DUMP_CANCEL')
    kept_before = []
    for i in range(6):
        p = h.path(f'/mnt/usb0/can/{ID}-app/data/f{i}.bin')
        if os.path.exists(p) and os.path.getsize(p) == 1200000:
            os.utime(p, (1000000, 1000000))
            kept_before.append(p)
    assert kept_before
    h.restart(PSVH_DUMP_SMALL='100000', PSVH_DUMP_BATCH='1000000')
    h.ok('LAUNCH', ID)
    h.ok('DUMP_START', ID, '/mnt/usb0/can', '-')
    st, _ = h.wait_dump()
    assert st['state'] == 'done' and int(st['kept_bytes']) > 0, st
    assert any(int(os.stat(p).st_mtime) == 1000000 for p in kept_before)
    assert tree_files(h.path(f'/mnt/usb0/can/{ID}-app')) == files

    # 7b: PSVH_DUMP_CLOSE -> game_closed, rồi mở lại và chép tiếp trong cùng tiến trình helper
    h = yield {'PSVH_DUMP_CLOSE': '2', 'PSVH_DUMP_SMALL': '100000'}
    seed(h)
    h.ok('LAUNCH', ID)
    h.ok('DUMP_START', ID, '/mnt/usb0/cls', '-')
    st, _ = h.wait_dump()
    assert st['state'] == 'failed' and st['error'] == 'game_closed', st
    assert h.exists(f'/mnt/usb0/cls/{ID}-app/dump-incomplete.txt')
    h.ok('DUMP_START', ID, '/mnt/usb0/cls', 'launch')
    st, _ = h.wait_dump()
    assert st['state'] == 'done', st
    assert tree_files(h.path(f'/mnt/usb0/cls/{ID}-app')) == files


# ── 8. Hết chỗ, ổ không cắm, nơi lưu cấm, đã có bản xong ─────────────────────
def space_drive_paths_exists():
    'Hết chỗ (no_space với 2 số), ổ không cắm (no_drive), nơi lưu cấm, nơi lưu đã có bản xong (exists, không đổi tệp)'
    h = yield {'PSVH_USB_FREE': str(20 << 20)}
    ID = 'PPSA70801'
    h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/data/big.bin', b'Z' * (2 << 20))
    h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/sce_sys/param.json', json.dumps({'titleId': ID}).encode())
    h.write(f'/user/app/{ID}/app.pkg', b'\x7fFIH' + bytes(4096))
    h.ok('LAUNCH', ID)

    # Hết chỗ (cần > 64 MiB margin + 2 MiB, còn 20 MiB)
    chk = h.ok('DUMP_CHECK', ID, '/mnt/usb0/full')[0]
    assert int(chk['free']) == (20 << 20), chk
    h.ok('DUMP_START', ID, '/mnt/usb0/full', '-')
    st, _ = h.wait_dump()
    assert st['state'] == 'failed' and st['error'] == 'no_space', st
    nums = st['detail'].split()
    assert len(nums) == 2 and all(x.isdigit() for x in nums) and int(nums[0]) > int(nums[1]) == (20 << 20), st

    # Ổ không cắm
    for p in ('/mnt/usb9/dump', '/mnt/ext0/dump'):
        h.err('no_drive', 'DUMP_CHECK', ID, p)
        h.err('no_drive', 'DUMP_START', ID, p, '-')

    # Nơi lưu cấm
    for p in ('/system/dump', '/mnt/sandbox/dump', HOME + '/dump', HOME, '/mnt/usb0', '/data', '/', '/mnt/shadowmnt/x'):
        h.err('protected', 'DUMP_START', ID, p, '-')
    for p in ('/mnt/usb0/a/../b', 'mnt/usb0/dump'):
        h.err('bad_path', 'DUMP_START', ID, p, '-')

    # Nơi lưu đã có bản xong -> exists, không tệp nào bị đổi
    done_dir = '/data/done_dump'
    h.ok('DUMP_START', ID, done_dir, '-')
    st, _ = h.wait_dump()
    assert st['state'] == 'done', st
    target = h.path(f'{done_dir}/{ID}-app')
    h.write(f'{done_dir}/{ID}-app/user_patch.bin', b'MY_MOD')
    before = {rel: (open(os.path.join(target, rel), 'rb').read(), os.lstat(os.path.join(target, rel)).st_mtime_ns)
              for rel in tree_files(target)}
    h.ok('DUMP_START', ID, done_dir, '-')
    st, _ = h.wait_dump()
    assert st['state'] == 'failed' and st['error'] == 'exists', st
    after = {rel: (open(os.path.join(target, rel), 'rb').read(), os.lstat(os.path.join(target, rel)).st_mtime_ns)
             for rel in tree_files(target)}
    assert after == before


# ── 9. Tuỳ chọn launch ───────────────────────────────────────────────────────
def launch_cases():
    'launch: tự mở, game khác đang chạy -> other_running, không đăng nhập -> no_user, không mở được, mở rồi tự đóng, game từ thư mục -> no_package'
    ID = 'PPSA70901'
    ID_OTHER = 'PPSA70902'
    ID_BAD = 'PPSA70903'
    ID_FOLDER = 'PPSA70904'

    def seed(h):
        h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/data/ok.bin', b'LAUNCH_OK')
        h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/sce_sys/param.json', json.dumps({'titleId': ID}).encode())
        h.write(f'/user/app/{ID}/app.pkg', b'\x7fFIH' + bytes(4096))
        h.write(f'/user/app/{ID_OTHER}/app.pkg', b'\x7fFIH' + bytes(4096))
        h.write(f'/user/app/{ID_BAD}/app.pkg', b'\x7fFIH' + bytes(4096))

    # 9a: tự mở thành công + other_running + không mở được + game chạy từ thư mục -> no_package
    h = yield
    seed(h)
    h.err('not_running', 'DUMP_START', ID, '/mnt/usb0/l1', '-')
    h.ok('DUMP_START', ID, '/mnt/usb0/l1', 'launch')
    st, _ = h.wait_dump()
    assert st['state'] == 'done' and h.read(f'/mnt/usb0/l1/{ID}-app/data/ok.bin') == b'LAUNCH_OK', st
    h.ok('CLOSE')

    # Game khác đang chạy -> other_running
    h.ok('LAUNCH', ID_OTHER)
    e = h.err('other_running', 'DUMP_START', ID, '/mnt/usb0/l2', 'launch')
    assert e['detail'] == ID_OTHER, e
    h.ok('CLOSE')

    # Game không mở được (.stuck-<id> -> 0x80B21141)
    h.write(f'/.stuck-{ID_BAD}', b'')
    h.ok('DUMP_START', ID_BAD, '/mnt/usb0/l3', 'launch')
    st, _ = h.wait_dump()
    assert st['state'] == 'failed' and st['error'] == 'sony', st

    # Game chạy từ thư mục (GAME_ADD, không có app.pkg) -> no_package
    fg = '/data/homebrew/folder_game'
    h.write(fg + '/eboot.bin', make_self(False, b'F' * 4096)[0])
    os.chmod(h.path(fg + '/eboot.bin'), 0o777)
    h.write(fg + '/sce_sys/param.json', json.dumps({'titleId': ID_FOLDER, 'contentVersion': '01.000.000', 'localizedParameters': {'defaultLanguage': 'en-US', 'en-US': {'titleName': 'Folder Game'}}}).encode())
    h.write(fg + '/sce_sys/icon0.png', b'\x89PNG' + b'x' * 200)
    h.ok('GAME_ADD', fg)
    h.err('no_package', 'DUMP_START', ID_FOLDER, '/mnt/usb0/l4', 'launch')
    h.ok('LAUNCH', ID_FOLDER)
    h.err('no_package', 'DUMP_START', ID_FOLDER, '/mnt/usb0/l4', 'launch')
    h.ok('CLOSE')

    # 9b: không đăng nhập -> no_user
    h = yield {'PSVH_NO_FRONT': '1'}
    seed(h)
    h.ok('DUMP_START', ID, '/mnt/usb0/l_nouser', 'launch')
    st, _ = h.wait_dump()
    assert st['state'] == 'failed' and st['error'] == 'no_user', st

    # 9c: game mở nhưng chưa kịp gắn pfsmnt đã tự đóng -> not_running
    h = yield
    seed(h)
    h.ok('DUMP_START', ID_OTHER, '/mnt/usb0/l_nomnt', 'launch')
    for _ in range(2):
        wait(lambda: h.ok('INFO')[0]['running'] == ID_OTHER, what='launched without pfsmnt')
        h.ok('CLOSE')
    st, _ = h.wait_dump()
    assert st['state'] == 'failed' and st['error'] == 'not_running', st
    h.ok('CLOSE')

    # 9d: game mở, gắn xong pfsmnt rồi tự đóng trong lúc chờ 15s -> phải báo mã lỗi rõ (không để rỗng!)
    h.ok('DUMP_START', ID, '/mnt/usb0/l_close', 'launch')
    wait(lambda: h.exists(f'/mnt/sandbox/pfsmnt/{ID}-app0'), what='mounted after launch')
    h.ok('CLOSE')
    st, _ = h.wait_dump()
    assert st['state'] == 'failed' and st['error'] in ('game_closed', 'not_running'), f'lỗi bị rỗng khi game mở rồi tự đóng: {st}'


# ── 10. Chế độ lite và DUMP_DROP ─────────────────────────────────────────────
def lite_mode():
    'lite: stage đè lên cây đang gắn giống hệt từng tệp với bản dump đầy đủ; DUMP_DROP xoá stage'
    h = yield {'PSVH_DUMP_ABSENT': '/skip_me.bin'}
    ID = 'PPSA71001'
    M = f'/sim/{ID}/pfsmnt/{ID}-app0'
    D1 = f'EP0001-{ID}_00-DLC0000000000001-ac'
    rnd = random.Random(1010)
    enc, _ = make_self(True, rnd.randbytes(16000))
    fself_in, _ = make_self(False, rnd.randbytes(8000))
    big = rnd.randbytes(500000)
    param = json.dumps({'titleId': ID, 'contentVersion': '01.000.000'}).encode()
    h.write(M + '/eboot.bin', enc)
    h.write(M + '/fakelib/lib.sprx', fself_in)
    h.write(M + '/data/big.dat', big)
    h.write(M + '/data/skip_me.bin', b'ABSENT' * 500)
    h.write(M + '/sce_sys/param.json', param)
    cnt = make_cnt([(0x0403, None, b'NPBD_PKG'), (0x1200, 'icon0.png', b'ICON_PKG'), (0x1000, 'param.json', b'{"old":1}')])
    h.write(f'/user/app/{ID}/app.pkg', b'\x7fFIH' + bytes(0x2000 - 4) + cnt)
    h.write(f'/user/app/{ID}/app.json', json.dumps({'pieces': [{'fileOffset': 0x2000, 'fileSize': len(cnt), 'url': 'x_sc.pkg'}]}).encode())
    h.write(f'/user/appmeta/{ID}/icon0.png', b'ICON_META')
    h.write(f'/system_data/priv/appmeta/{ID}/trophy2/npbind.dat', b'xxNPWR71001_00\0')
    h.write('/user/trophy2/nobackup/conf/NPWR71001_00/TROPHY.UCP', b'TROP')
    h.write(f'/sim/{ID}/pfsmnt/{D1}/dlc.dat', b'DLC_DATA_123')
    h.write(f'/user/appmeta/addcont/{ID}/DLC0000000000001/icon0.png', b'DLC_ICON')

    h.ok('LAUNCH', ID)
    h.ok('DUMP_START', ID, '/mnt/usb0/full', 'dlc,decrypt,fself')
    st_full, _ = h.wait_dump()
    assert st_full['state'] == 'done', st_full

    # <folder> bị bỏ qua khi lite bật
    r_lite = h.ok('DUMP_START', ID, '-', 'lite,dlc,decrypt,fself')[0]
    assert r_lite['path'] == f'{STAGE}/{ID}-app', r_lite
    st_lite, dlcs = h.wait_dump()
    assert st_lite['state'] == 'done' and st_lite['lite'] == '1' and int(st_lite['source_bytes']) > len(big) and dlcs == [D1], (st_lite, dlcs)
    # Dữ liệu lớn mà máy tính tự chép không được nằm trong stage
    assert not h.exists(f'{STAGE}/{ID}-app/data/big.dat') and not h.exists(f'{STAGE}/{D1}/dlc.dat')

    # Ghép stage đè lên cây đang gắn (bỏ các tệp nêu trong dump-missing.txt, giống máy tính làm theo PROTOCOL.md)
    def merge(mounted_rel, stage_rel):
        miss_path = h.path(stage_rel + '/dump-missing.txt')
        missing = set(open(miss_path).read().splitlines()) if os.path.exists(miss_path) else set()
        merged = {k: v for k, v in tree_files(h.path(mounted_rel)).items() if k not in missing}
        for k, v in tree_files(h.path(stage_rel)).items():
            if k == 'dump-missing.txt':
                continue
            merged[k] = v
        return merged

    merged_app = merge(f'/mnt/sandbox/pfsmnt/{ID}-app0', f'{STAGE}/{ID}-app')
    full_app = tree_files(h.path(f'/mnt/usb0/full/{ID}-app'))
    merged_dlc = merge(f'/mnt/sandbox/pfsmnt/{D1}', f'{STAGE}/{D1}')
    full_dlc = tree_files(h.path(f'/mnt/usb0/full/{D1}'))
    assert merged_dlc == full_dlc, (set(merged_dlc) ^ set(full_dlc))
    assert merged_app == full_app, f'stage + mounted khác bản dump đầy đủ: thừa {set(merged_app) - set(full_app)}, thiếu {set(full_app) - set(merged_app)}'

    h.ok('DUMP_DROP')
    assert not h.exists(STAGE) and h.status()[0]['state'] == 'none'


# ── 11. Đồng thời: dump_busy, STOP / STOP force, 4 kết nối hỏi 50 lần/giây ──
def concurrency_stop_polling():
    'Hai lượt cùng lúc -> dump_busy; STOP bị từ chối, STOP force dừng gọn; 4 kết nối hỏi DUMP_STATUS 50 lần/giây'
    h = yield {'PSVH_DUMP_SLOW': '50'}
    ID = 'PPSA71101'
    rnd = random.Random(1111)
    for i in range(12):
        h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/data/b{i}.bin', rnd.randbytes(600000))
    h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/sce_sys/param.json', json.dumps({'titleId': ID}).encode())
    h.write(f'/user/app/{ID}/app.pkg', b'\x7fFIH' + bytes(4096))

    h.ok('LAUNCH', ID)
    h.ok('DUMP_START', ID, '/mnt/usb0/conc', '-')
    wait(lambda: h.status()[0]['state'] in ('counting', 'running'), what='dump started')
    h.err('dump_busy', 'DUMP_START', ID, '/mnt/usb0/conc2', '-')
    h.err('dump_busy', 'DUMP_DROP')
    h.err('dump_busy', 'STOP')
    assert h.ok('INFO')[0]['dumping'] == '1'

    errors = []
    counts = [0] * 4
    stop_poll = threading.Event()

    def poller(idx):
        prev_bytes = -1
        while not stop_poll.is_set():
            t0 = time.monotonic()
            try:
                st, _ = h.status()
                assert st['state'] in ('starting', 'counting', 'running', 'done', 'cancelled', 'failed'), st
                b = int(st.get('bytes', '0'))
                assert b >= prev_bytes, (prev_bytes, b, st)
                prev_bytes = b
                if st['state'] not in ('done', 'cancelled', 'failed'):
                    assert 'path' not in st and 'error' not in st, st
                counts[idx] += 1
            except BaseException as e:
                errors.append((idx, repr(e)))
                return
            rem = 0.02 - (time.monotonic() - t0)
            if rem > 0:
                time.sleep(rem)

    ts = [threading.Thread(target=poller, args=(i,)) for i in range(4)]
    for t in ts:
        t.start()
    time.sleep(1.5)
    stop_poll.set()
    for t in ts:
        t.join(5)
    assert not errors, errors[:3]
    assert sum(counts) >= 150, counts

    h.ok('STOP', 'force')
    rc = h.p.wait(10)
    assert rc == 0, f'STOP force exited with {rc}'


# ── 12. Đầu vào sai và dòng lệnh rất dài ─────────────────────────────────────
def bad_inputs():
    'Tên tuỳ chọn lạ -> bad_option; mã game sai -> bad_title; dòng lệnh rất dài'
    h = yield
    ID = 'PPSA71201'
    h.write(f'/sim/{ID}/pfsmnt/{ID}-app0/a.bin', b'x')
    h.write(f'/user/app/{ID}/app.pkg', b'\x7fFIH' + bytes(4096))
    h.ok('LAUNCH', ID)

    for opt in ('bogus', 'decrypt,bogus', 'LAUNCH', 'dlc,,fself', 'fself,unknown_opt'):
        h.err('bad_option', 'DUMP_START', ID, '/mnt/usb0/x', opt)
    for bad_id in ('PPSA123', 'ppsa71201', '123456789', '../../etc', 'PPSA712010', ''):
        h.err('bad_title', 'DUMP_CHECK', bad_id)
        h.err('bad_title', 'DUMP_START', bad_id, '/mnt/usb0/x', '-')
    h.err('bad_title', 'DUMP_START', ID, '/mnt/usb0/x')

    # Đường dẫn rất dài (> 1024 byte) và tuỳ chọn rất dài (< 8192 byte)
    h.err('bad_path', 'DUMP_START', ID, '/mnt/usb0/' + 'a' * 1500, '-')
    h.err('bad_option', 'DUMP_START', ID, '/mnt/usb0/x', 'x' * 3000)

    # Dòng lệnh vượt REQUEST_MAX (8192 byte): đóng sạch, helper vẫn sống và trả lời
    with socket.create_connection(('127.0.0.1', h.port), timeout=5) as s:
        s.sendall((f'DUMP_START\t{ID}\t/mnt/usb0/' + 'z' * 10000 + '\t-\n').encode())
        s.settimeout(2)
        try:
            s.recv(4096)
        except OSError:
            pass
    h.ok('HELLO')


# ── 13. FTP: giải mã trên 10.20, nguyên tệp SELF trên 14.00 & 14.42 ─────────
def ftp_self_firmware():
    'FTP: trên 10.20 tải eboot.bin mã hoá ra ELF như trước; trên 14.00 & 14.42 tải nguyên SELF và SIZE khớp'
    rnd = random.Random(1313)
    enc_self, enc_elf = make_self(True, rnd.randbytes(16000))
    fself_in, fself_elf = make_self(False, rnd.randbytes(12000))

    def ftp_get(f, path):
        buf = io.BytesIO()
        f.retrbinary('RETR ' + path, buf.write)
        return buf.getvalue()

    # 14.00 và 14.42: luôn gửi nguyên tệp SELF và SIZE khớp kích thước SELF
    for fw_hex in ('14000000', '14420000'):
        h = yield {'PSVH_FW': fw_hex}
        h.write('/data/ftp/eboot.bin', enc_self)
        h.write('/data/ftp/fself.bin', fself_in)
        f = h.ftp()
        try:
            assert f.size('/data/ftp/eboot.bin') == len(enc_self), (fw_hex, f.size('/data/ftp/eboot.bin'), len(enc_self))
            assert ftp_get(f, '/data/ftp/eboot.bin') == enc_self, fw_hex
            assert f.size('/data/ftp/fself.bin') == len(fself_in), fw_hex
            assert ftp_get(f, '/data/ftp/fself.bin') == fself_in, fw_hex
        finally:
            f.quit()

    # 10.20: tải ra ELF và SIZE khớp kích thước ELF (cả ký giả lẫn mã hoá)
    h = yield {'PSVH_FW': '10200000'}
    h.write('/data/ftp/eboot.bin', enc_self)
    h.write('/data/ftp/fself.bin', fself_in)
    f = h.ftp(timeout=3)
    try:
        assert f.size('/data/ftp/fself.bin') == len(fself_elf)
        assert ftp_get(f, '/data/ftp/fself.bin') == fself_elf
        assert f.size('/data/ftp/eboot.bin') == len(enc_elf)
        got = ftp_get(f, '/data/ftp/eboot.bin')
        assert got == enc_elf, (len(got), len(enc_elf))
    finally:
        f.close()


def run(test):
    g = test()
    t = time.time()
    try:
        env = next(g)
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
        failures.append(test.__name__)
        print(f'FAIL  {test.__name__} ({time.time() - t:.1f}s): {e!r}', flush=True)
        traceback.print_exc()


tests = [
    ps5_full,
    ps4_game,
    dlc_cases,
    missing_files,
    decrypt_10_20,
    fw14_no_decrypt,
    power_cut_and_resume,
    cancel_and_game_closed,
    space_drive_paths_exists,
    launch_cases,
    lite_mode,
    concurrency_stop_polling,
    bad_inputs,
    ftp_self_firmware,
]
if __name__ == '__main__':
    only = sys.argv[2:]
    tests = [t for t in tests if not only or t.__name__ in only]
    with ThreadPoolExecutor(8) as pool:
        list(pool.map(run, tests))
    print('FAILED: ' + ', '.join(failures) if failures else f'{len(tests)} dump tests passed')
    sys.exit(bool(failures))
