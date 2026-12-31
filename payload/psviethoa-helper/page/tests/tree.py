"""Dựng một PS5 giả đầy đủ cho trang: game có bìa, update, DLC, save, cheat, gói trên các ổ, tệp thừa, payload.

    python3 page/tests/tree.py /tmp/ps5-page [thư mục bìa riêng <tên game>.png] [--games 300] [--files 2000] [--owner 1]

Dựng trên host/fixture.py. Tệp lớn là tệp thưa: chỉ có kích thước, không chiếm đĩa. Mọi tên và dữ liệu đều tự đặt.
SPDX-License-Identifier: GPL-3.0-or-later"""
import json, os, random, sqlite3, struct, subprocess, sys, time

here = os.path.dirname(os.path.abspath(__file__))
HOST = os.path.join(here, '../../host')
GB = 1 << 30
MB = 1 << 20

GAMES = [  # tên, mã, phiên bản, GB game gốc, GB update, DLC, cài cách đây mấy giờ
    ('Astro Garden', 'PPSA01234', '01.004.000', 41.2, 3.1, 2, 5), ('Hollow Coast', 'PPSA02110', '01.012.000', 58.7, 6.4, 0, 26),
    ('Chrome Alley', 'PPSA03381', '01.002.000', 73.4, 0, 3, 50), ('Lantern Marsh', 'PPSA04120', '01.000.000', 21.9, 0, 0, 80),
    ('Copper Canyon', 'PPSA05530', '01.031.000', 96.3, 12.8, 1, 130), ('Night Ferry', 'PPSA06612', '01.000.000', 33.6, 0, 0, 200),
    ('Iron Orchard', 'CUSA07714', '01.50', 23.1, 1.9, 0, 300), ('Quiet Harbour', 'PPSA08205', '01.007.000', 39.9, 0.6, 0, 420),
    ('Glass Tide', 'PPSA09347', '01.001.000', 17.4, 0, 0, 700), ('Neon Parish', 'PPSA10458', '02.003.000', 62.0, 8.8, 0, 900),
    ('Winter Signal', 'PPSA11569', '01.000.000', 12.3, 0, 0, 1100), ('Ember Line', 'PPSA12670', '01.110.000', 88.2, 21.5, 4, 1300),
    ('Moss Kingdom', 'CUSA13781', '01.12', 9.4, 0.3, 0, 1500), ('Orbit Nine', 'PPSA14892', '01.000.000', 5.2, 0, 0, 1800),
    ('Salt Runner', 'PPSA15903', '01.006.000', 27.7, 1.1, 0, 2100), ('Paper Racer', 'CUSA00123', '01.50', 7.8, 0, 0, 2500),
    ('Violet Meridian', 'PPSA17025', '01.000.000', 49.0, 0, 0, 2900), ('Stone Lullaby', 'PPSA18136', '01.002.000', 14.6, 0, 0, 3300),
]

# bìa tự vẽ của bản xem thử, dùng khi không đưa thư mục bìa riêng
COVERS = {**{g[0]: g[1] for g in GAMES}, 'Glass Tide': 'PPSA20501', 'Violet Meridian': 'PPSA22077', 'Moss Kingdom': 'CUSA21044'}


def main():
    args = [a for a in sys.argv[1:] if not a.startswith('--')]
    opt = {sys.argv[i][2:]: int(sys.argv[i + 1]) for i in range(1, len(sys.argv) - 1) if sys.argv[i].startswith('--')}
    args = [a for a in args if not a.isdigit()]
    root, covers = args[0], args[1] if len(args) > 1 else ''
    subprocess.run([sys.executable, os.path.join(HOST, 'fixture.py'), root], check=True)
    now = time.time()

    def put(path, data=b'', size=0, at=None):
        full = root + path
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, 'wb') as f:
            f.write(data)
            if size > len(data):
                f.truncate(int(size))
        if at:
            os.utime(full, (at, at))

    def text(path):
        with open(path, 'rb') as f:
            return f.read()

    ns = {}
    source = open(os.path.join(HOST, 'fixture.py'), encoding='utf-8').read()
    argv, sys.argv = sys.argv, ['fixture.py', root + '/.discard']  # mượn hàm sfo / save của fixture.py, không giữ cây nó dựng
    try:
        exec(compile(source, 'fixture.py', 'exec'), ns)
    finally:
        sys.argv = argv
        import shutil
        shutil.rmtree(root + '/.discard', ignore_errors=True)

    def param(title, name, version):
        return json.dumps({'titleId': title, 'contentVersion': version, 'applicationDrmType': 'standard', 'localizedParameters': {
            'defaultLanguage': 'en-US', 'en-US': {'titleName': name}}}, ensure_ascii=False).encode()

    def package(name, title, version, kind='app', size=0, label='', cover=b''):
        """Gói đủ để helper nhận: phần đầu FIH / CNT, param.json hoặc param.sfo, ảnh bìa."""
        ps4 = title.startswith('CUSA')
        label = label or (''.join(c for c in name.upper() if c.isalnum() and c.isascii()) + '0' * 16)[:16]
        content = f'UP9000-{title}_00-{label}'
        kind_type = {'app': 0x1A if ps4 else 0x20, 'patch': 0x1A if ps4 else 0x20, 'addon': 0x1B if ps4 else 0x21}[kind]
        flags = 0x40000000 if kind == 'patch' else 0
        meta = ns['sfo']({'TITLE': (0x204, name.encode() + b'\0', 128), 'APP_VER': (0x204, version.encode() + b'\0', 8), 'TITLE_ID': (0x204, title.encode() + b'\0', 12)}) if ps4 else param(title, name, version)
        at = 0 if ps4 else 0x10000
        entries = [(0x1000 if ps4 else 0x2000, meta)] + ([(0x1200, cover)] if cover else [])
        c = bytearray(0x2000)
        c[:4] = b'\x7fCNT'
        c[0x40:0x64] = content.encode()
        struct.pack_into('>II', c, 0x74, kind_type, flags)
        struct.pack_into('>I', c, 0x10, len(entries))
        struct.pack_into('>I', c, 0x18, 0x1000)
        for i, (ident, data) in enumerate(entries):
            struct.pack_into('>IIIIII', c, 0x1000 + i * 32, ident, 0, 0, 0, len(c), len(data))
            c += data + b'\0' * (-len(data) % 16)
        if ps4:
            return bytes(c)
        b = bytearray(at)
        b[:4] = b'\x7fFIH'
        b[0x58:0x60] = struct.pack('<Q', at)
        return bytes(b) + bytes(c)

    def art(name):
        path = os.path.join(covers, name + '.png') if covers else os.path.join(here, '../demo/covers', COVERS.get(name, '-') + '.jpg')
        return text(path) if os.path.exists(path) else b''

    # ── Game đã cài ──
    db = sqlite3.connect(root + '/system_data/priv/mms/app.db')
    db.execute('DELETE FROM tbl_contentinfo')
    games = list(GAMES)
    for i in range(len(games), opt.get('games', 0)):
        a, b = random.Random(i).sample([w for n, *_ in GAMES for w in n.split()], 2)
        games.append((f'{a} {b} {i}', f'PPSA{20000 + i}', '01.000.000', 1 + i % 60, 0, 0, 3400 + i * 3))
    for name, title, version, base, patch, dlc, hours in games:
        at = now - hours * 3600
        ps4 = title.startswith('CUSA')
        db.execute('INSERT OR REPLACE INTO tbl_contentinfo VALUES (?,?)', (title, name))
        meta = f'/user/appmeta/{title}/'
        if ps4:
            put(meta + 'param.sfo', ns['sfo']({'TITLE': (0x204, name.encode() + b'\0', 128), 'APP_VER': (0x204, version.encode() + b'\0', 8)}))
        else:
            put(meta + 'param.json', param(title, name, version))
        cover = art(name) or (art(GAMES[hash(title) % len(GAMES)][0]) if opt.get('games') else b'')
        if cover:
            put(meta + 'icon0.png', cover)
        put(f'/user/app/{title}/app.pkg', package(name, title, version), base * GB, at)
        os.utime(root + f'/user/app/{title}', (at, at))
        if patch:
            put(f'/user/patch/{title}/patch.pkg', package(name, title, version, 'patch'), patch * GB, at)
        for d in range(dlc):
            put(f'/user/addcont/{title}/DLC{d:013d}/ac.pkg', package(name, title, version, 'addon', label=f'DLC{d:013d}'), (0.3 + d * 0.4) * GB, at)
    db.commit()
    db.close()

    # ── Gói trên các ổ ──
    pk = lambda n, t, v, k='app', l='': package(n, t, v, k, label=l, cover=art(n))
    put('/mnt/usb0/PKG/PPSA20501-Tidebound.pkg', package('Tidebound', 'PPSA20501', '01.000.000', cover=art('Glass Tide')), 38 * MB)
    put('/mnt/usb0/PKG/PPSA20501-Tidebound-A0100-V0103.pkg', package('Tidebound', 'PPSA20501', '01.003.000', 'patch', cover=art('Glass Tide')), 9 * MB)
    put('/mnt/usb0/PKG/PPSA20501-Tidebound-DLC-Soundtrack.pkg', package('Tidebound: Soundtrack', 'PPSA20501', '01.000.000', 'addon', 'SOUNDTRACK000001'), 3 * MB)
    put('/mnt/usb0/PKG/PPSA03381-Chrome Alley-A0100-V0112.pkg', pk('Chrome Alley', 'PPSA03381', '01.012.000', 'patch'), 1.4 * GB)
    put('/mnt/ext1/pkg/CUSA21044 - Juniper Falls (Deluxe Edition with Bonus Chapters and Original Soundtrack) [v1.00].pkg',
        package('Juniper Falls: Deluxe Edition with Bonus Chapters and Original Soundtrack', 'CUSA21044', '01.00', cover=art('Moss Kingdom')), 46.2 * GB)
    put('/mnt/usb0/PKG/CUSA30155-Tin Lighthouse.pkg', package('Tin Lighthouse', 'CUSA30155', '01.00', cover=art('Glass Tide')), 5 * MB)
    put('/data/pkg/Meridian Drift.pkg', package('Meridian Drift', 'PPSA22077', '01.000.000', cover=art('Violet Meridian')), 71.8 * GB)
    put('/data/pkg/broken-download.pkg', b'not a package', 300 * MB)

    # ── Tệp để duyệt ──
    for n, s in (('Trailers/launch.mp4', 412 * MB), ('Trailers/teaser.mp4', 96 * MB), ('notes.txt', 2400), ('screenshots.zip', 188 * MB), ('homebrew/itemzflow.elf', 6 * MB), ('homebrew/readme.txt', 900)):
        put('/mnt/usb0/' + n, b'x' * min(int(s), 900), s if s < 3000 else min(s, 512 * MB))
    for i in range(1, 7):
        put(f'/mnt/usb0/Save the photos/2026-0{i}/holiday-{i}.jpg', b'j' * 5000)
    put('/data/payloads/kstuff.elf', b'\x7fELF' + b'\0' * 4000, 412 * 1024)
    put('/data/payloads/ftpsrv.elf', b'\x7fELF' + b'\0' * 4000, 188 * 1024)
    put('/mnt/usb0/payloads/etaHEN-2.1b.bin', b'\x7fELF' + b'\0' * 4000, 3 * MB)
    put('/mnt/usb0/payloads/shadowmountplus.elf', b'\x7fELF' + b'\0' * 4000, 640 * 1024)
    os.makedirs(root + '/mnt/usb0/Empty folder', exist_ok=True)
    for i in range(opt.get('files', 0)):
        put(f'/data/many/file-{i:05d}.dat', b'x' * (i % 700))

    if opt.get('owner'):  # 32 game mà nửa số nằm trên ổ đang rút ra, 126 save
        db = sqlite3.connect(root + '/system_data/priv/mms/app.db')
        for i in range(32 - len(GAMES)):
            title, name = f'PPSA3{i:04d}', f'{GAMES[i][0].split()[0]} {GAMES[-1 - i][0].split()[1]}'
            db.execute('INSERT OR REPLACE INTO tbl_contentinfo VALUES (?,?)', (title, name))
            put(f'/user/appmeta/{title}/param.json', param(title, name, '01.000.000'))
            put(f'/user/appmeta/{title}/icon0.png', art(GAMES[i][0]))
        db.commit()
        db.close()
        for i in range(110):
            title = f'PPSA4{i:04d}'
            put(f'/user/home/1a2b3c4d/savedata_prospero/{title}/sdimg_SAVE00', ns['save'](title, 'SAVE00', f'Old Game {i}', 0x4f1c0a77d2e6b913, 0x1a2b3c4d, {'a': b'1'}, size=1 << 16), (3 + i % 40) * MB, now - i * 86400)

    # ── Save ──
    user, account = '1a2b3c4d', 0x4f1c0a77d2e6b913
    for i, (name, title, *_r) in enumerate(GAMES[1:9]):
        folder = 'savedata' if title.startswith('CUSA') else 'savedata_prospero'
        size = (12 + i * 17) * MB
        at = now - (i * 19 + 3) * 3600
        base = f'/user/home/{user}/{folder}/{title}/'
        ps4 = title.startswith('CUSA')
        put(base + 'sdimg_SAVE00', ns['save'](title, 'SAVE00', name, account, 0x1a2b3c4d, {'progress.dat': b'level=7\n' * 40}, ps4=ps4, size=1 << 20), size, at)
        if ps4:
            put(base + 'SAVE00.bin', b'pfsSKKey' + os.urandom(88))

    # ── Cheat: bộ nhớ game giả là tệp (host_cheats.c) ──
    rnd = random.Random(7)
    code = bytes(rnd.randrange(1, 255) for _ in range(0x20000))
    for _n, title, *_r in GAMES[:5]:
        put(f'/sim/{title}/modules', f'0 400000 20000 /mnt/sandbox/{title}_000/app0/eboot.bin\n- 2000000 4000 heap\n'.encode())
        put(f'/sim/{title}/400000.bin', code)
        put(f'/sim/{title}/2000000.bin', bytes(0x4000))
    spot = [0x1000]

    def place(n=2):
        spot[0] += 0x40
        return [{'offset': f'{spot[0]:X}', 'on': '90' * n, 'off': code[spot[0]:spot[0] + n].hex().upper()}]

    def mods(rows):
        return [{'name': r[0], 'type': 'button' if len(r) > 2 and r[2] else 'checkbox', 'hint': r[1], 'memory': place()} for r in rows]

    def cheats(title, name, version, rows, where='/data/psviethoa/helper/cheats/json', file=None):
        put(f'{where}/{file or title + "_" + version}.json', json.dumps({'name': name, 'id': title, 'version': version, 'process': 'eboot.bin', 'credits': ['orchardkeeper'], 'mods': mods(rows)}, ensure_ascii=False).encode())

    cheats('PPSA01234', 'Astro Garden', '01.004.000', [
        ('Infinite Health', ''), ('Infinite Water', 'Watering can never runs dry'), ('Max Seeds', 'Open the seed bag once after switching it on'), ('Fast Growth', ''),
        ('Fly Through the Greenhouse', ''), ('Freeze Time of Day', 'The clock stands still, day and night'), ('60 FPS', ''), ('Unlock All Planets', 'Save before you use it. It cannot be taken back in the same run', True), ('Add 10,000 Stardust', '', True),
        ('One Hit Harvest', ''), ('No Weeds', ''), ('Super Jump', '')])
    cheats('PPSA01234', 'Astro Garden', '01.003.000', [('Infinite Health', ''), ('Max Seeds', '')])
    cheats('PPSA02110', 'Hollow Coast', '01.012.000', [('Infinite Stamina', ''), ('Infinite Arrows', ''), ('Calm Sea', 'No storms while sailing')])
    cheats('PPSA03381', 'Chrome Alley', '01.000.000', [('Infinite Money', ''), ('No Police', '')], '/data/etaHEN/cheats/json')
    cheats('CUSA07714', 'Iron Orchard', '01.50', [('Infinite Apples', ''), ('Walk Through Walls', '')], '/data/GoldHEN/cheats/json')
    cheats('PPSA05530', 'Copper Canyon', '01.031.000', [('Infinite Ammo', ''), ('No Reload', ''), ('Slow Motion', '')], '/mnt/usb0/cheats')
    cheats('PPSA06612', 'Night Ferry', '01.000.000', [('Infinite Fuel', '')], '/mnt/usb0/cheats')


if __name__ == '__main__':
    main()
