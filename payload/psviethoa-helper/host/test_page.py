"""Kiểm thử HTTP page của helper trên máy giả lập.

SPDX-License-Identifier: GPL-3.0-or-later
"""
from freeports import free_ports
import concurrent.futures
import gzip
import http.client
import json
import os
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.parse

here = os.path.dirname(os.path.abspath(__file__))
binary = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else os.path.join(here, '../build/host/psviethoa-helper-host'))
ports = free_ports(4)


class Helper:
    def __init__(self, settings=b'{"tile":false,"lan":false}\n', env=None):
        self.env = env or {}
        self.port = next(ports)
        self.page = self.port + 2
        self.loader = self.port + 3
        self.dir = tempfile.TemporaryDirectory(prefix='psvh-page-test-')
        self.root = self.dir.name
        subprocess.run([sys.executable, os.path.join(here, 'fixture.py'), self.root], check=True)
        os.makedirs(self.root + '/data/psviethoa/helper', exist_ok=True)
        # Các bài tile tự kiểm thử đăng ký riêng. Bài HTTP chỉ cần cổng trang ổn định.
        with open(self.root + '/data/psviethoa/helper/page.json', 'wb') as f:
            f.write(settings)
        self.loader_socket = socket.socket()
        self.loader_socket.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.loader_socket.bind(('127.0.0.1', self.loader))
        self.loader_socket.listen(1)
        self.start()

    def start(self):
        self.p = subprocess.Popen([binary], env={**os.environ, **self.env, 'PSVH_ROOT': self.root, 'PSVH_PORT': str(self.port),
                                                  'PSVH_FTP_PORT': str(self.port + 1), 'PSVH_PAGE_PORT': str(self.page),
                                                  'PSVH_LOADER_PORT': str(self.loader)},
                                  stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(100):
            try:
                self.control('HELLO')
                return
            except OSError:
                time.sleep(.05)
        raise RuntimeError('helper not up')

    def control(self, *fields):
        encode = lambda text: ''.join('%%%02X' % ord(ch) if ch == '%' or ord(ch) < 32 else ch for ch in text)
        with socket.create_connection(('127.0.0.1', self.port), timeout=5) as sock:
            sock.sendall(('	'.join(encode(x) for x in fields) + '\n').encode())
            out = bytearray()
            while True:
                chunk = sock.recv(65536)
                if not chunk:
                    return bytes(out).decode()
                out.extend(chunk)

    def request(self, method, target, body=b'', headers=None, timeout=5):
        headers = dict(headers or {})
        headers.setdefault('Host', f'127.0.0.1:{self.page}')
        conn = http.client.HTTPConnection('127.0.0.1', self.page, timeout=timeout)
        conn.request(method, target, body=body, headers=headers)
        response = conn.getresponse()
        result = response.status, dict(response.getheaders()), response.read()
        conn.close()
        return result

    def close(self):
        self.loader_socket.close()
        if self.p.poll() is None:
            self.p.kill()
            self.p.wait(timeout=5)
        self.dir.cleanup()


def test_http():
    h = Helper()
    try:
        status, headers, body = h.request('GET', '/')
        assert status == 200 and headers.get('Content-Encoding') == 'gzip' and headers.get('Cache-Control') == 'no-store'
        assert b'PSVIETHOA' in gzip.decompress(body)

        # Mọi thứ tiếng của trang đều phải nằm trong helper (tiếng Anh nằm sẵn trong mã). Tiếng Ả Rập từng bị quên.
        texts = os.path.join(os.path.dirname(os.path.abspath(__file__)), '../page/text')
        for name in sorted(os.listdir(texts)):
            if name == 'en.json' or not name.endswith('.json'):
                continue
            status, headers, body = h.request('GET', '/text/' + name)
            assert status == 200 and headers.get('Content-Encoding') == 'gzip', name
            assert json.loads(gzip.decompress(body)) == json.load(open(os.path.join(texts, name), encoding='utf-8')), name
        status, headers, body = h.request('GET', '/mark.png')
        assert status == 200 and headers.get('Content-Type') == 'image/png' and body.startswith(b'\x89PNG')
        assert h.request('GET', '/icon/NOPE')[0] == 404
        assert h.request('GET', '/missing')[0] == 404

        status, headers, body = h.request('POST', '/api', b'HELLO', {'X-PSVH': '1'})
        assert status == 200 and body.startswith(b'OK\tname=psviethoa-helper')
        status, headers, body = h.request('POST', '/api', b'LIST\t/data', {'X-PSVH': '1'})
        assert status == 200 and 'Content-Length' not in headers and body.startswith(b'OK\nENTRY')
        open(h.root + '/data/first', 'wb').close()
        open(h.root + '/data/second', 'wb').close()
        status, headers, body = h.request('POST', '/api', b'EXISTING\t/data\t2\r\nfirst\r\nsecond\r\n', {'X-PSVH': '1'})
        assert status == 200 and b'NAME\tname=first' in body and b'NAME\tname=second' in body and b'\x00' not in body
        with open(h.root + '/data/test.elf', 'wb') as f:
            f.write(b'\x7fELFloader-test')
        received = []
        def loader():
            conn, _ = h.loader_socket.accept()
            with conn:
                while True:
                    part = conn.recv(4096)
                    if not part:
                        return
                    received.append(part)
        loader_thread = threading.Thread(target=loader, daemon=True)
        loader_thread.start()
        assert h.control('PAYLOAD_RUN', '/data/test.elf').startswith('OK\tbytes=15')
        loader_thread.join(timeout=2)
        assert b''.join(received) == b'\x7fELFloader-test'
        assert h.request('POST', '/api', b'INFO')[0] == 403
        assert h.request('POST', '/api', b'HELLO', {'X-PSVH': '1', 'Origin': 'http://evil.invalid'})[0] == 403
        assert h.request('POST', '/api', b'HELLO', {'X-PSVH': '1', 'Host': 'evil.invalid'})[0] == 403
        assert h.request('OPTIONS', '/', headers={'Host': f'127.0.0.1:{h.page}'})[0] == 405
        status, _, body = h.request('POST', '/api', b'STOP\tforce', {'X-PSVH': '1'})
        assert status == 200 and b'error=not_here' in body

        assert '\tlan=0' in h.control('PAGE')
        assert '\tlan=1' in h.control('PAGE', 'lan', 'on')
        for _ in range(20):
            if h.request('GET', '/', headers={'Host': f'10.0.0.9:{h.page}'})[0] == 200:
                break
            time.sleep(.05)
        else:
            raise AssertionError('LAN listener did not accept a console host')
        assert '\tlan=0' in h.control('PAGE', 'lan', 'off')
        assert h.request('GET', '/', headers={'Host': f'10.0.0.9:{h.page}'})[0] == 403

        assert h.request('POST', '/api', b'', {'X-PSVH': '1', 'Content-Length': str(64 * 1024 + 1)})[0] == 413
        assert h.request('POST', '/inbox/a', b'', {'X-PSVH': '1', 'Content-Length': str(4 * 1024 * 1024 + 1)})[0] == 413
        def inbox_request(index):
            body = bytes([65 + index]) * 4096
            return h.request('POST', '/inbox/race.bin', body, {'X-PSVH': '1'})
        with concurrent.futures.ThreadPoolExecutor(8) as pool:
            assert all(pool.map(lambda index: inbox_request(index)[0], range(8)))
        inbox = open(h.root + '/data/psviethoa/helper/inbox/race.bin', 'rb').read()
        assert len(inbox) == 4096 and inbox in [bytes([65 + index]) * 4096 for index in range(8)]

        held = []
        partial = ('GET / HTTP/1.1\r\nHost: 127.0.0.1:%d\r\n' % h.page).encode()
        for _ in range(8):
            sock = socket.create_connection(('127.0.0.1', h.page), timeout=2)
            sock.sendall(partial)
            held.append(sock)
        ninth = {}
        def ninth_request():
            ninth['status'] = h.request('GET', '/')[0]
        thread = threading.Thread(target=ninth_request)
        thread.start()
        time.sleep(.2)
        assert thread.is_alive()
        held.pop().close()
        thread.join(timeout=3)
        assert ninth.get('status') == 200
        for sock in held:
            sock.close()

        def quick_request(_):
            return h.request('GET', '/text/vi.json')[0]
        with concurrent.futures.ThreadPoolExecutor(8) as pool:
            assert list(pool.map(quick_request, range(40))) == [200] * 40

        # Hạn chót đọc thân yêu cầu phải kết thúc máy khách đứng yên, không chiếm luồng mãi.
        sock = socket.create_connection(('127.0.0.1', h.page), timeout=2)
        sock.sendall(('POST /api HTTP/1.1\r\nHost: 127.0.0.1:%d\r\nX-PSVH: 1\r\nContent-Length: 10\r\n\r\n' % h.page).encode())
        sock.settimeout(12)
        result = sock.recv(128)
        sock.close()
        assert b'408 Request Timeout' in result

        # Đang chờ thân yêu cầu không được ngăn STOP đưa helper xuống.
        sock = socket.create_connection(('127.0.0.1', h.page), timeout=2)
        sock.sendall(('POST /api HTTP/1.1\r\nHost: 127.0.0.1:%d\r\nX-PSVH: 1\r\nContent-Length: 10\r\n\r\nX' % h.page).encode())
        assert h.control('STOP').startswith('OK')
        assert h.p.wait(timeout=8) == 0
        sock.close()
    finally:
        h.close()


def fields(body):
    head = body.decode().split('\n')[0].split('\t')
    return {'': head[0], **dict(x.split('=', 1) for x in head[1:])}


class Phone:
    """Một điện thoại tải tệp lên theo đoạn, như page/js/files.js."""
    def __init__(self, helper, name):
        self.h, self.id = helper, name

    def ask(self, op, path, size, at=0, body=b'', mtime=1700000000, how='keep', headers=None):
        query = urllib.parse.urlencode(dict(op=op, path=path, size=size, mtime=mtime, id=self.id, at=at, how=how), quote_via=urllib.parse.quote)
        status, _, out = self.h.request('POST', '/upload?' + query, body, {'X-PSVH': '1'} if headers is None else headers, timeout=30)
        return fields(out) if status == 200 else status

    def cut(self, path, size, at, body, claimed, mtime=1700000000):
        """Gửi dở một đoạn rồi đứt mạng."""
        query = urllib.parse.urlencode(dict(op='put', path=path, size=size, mtime=mtime, id=self.id, at=at), quote_via=urllib.parse.quote)
        sock = socket.create_connection(('127.0.0.1', self.h.page), timeout=5)
        sock.sendall(('POST /upload?%s HTTP/1.1\r\nHost: 127.0.0.1:%d\r\nX-PSVH: 1\r\nContent-Length: %d\r\n\r\n' % (query, self.h.page, claimed)).encode() + body)
        return sock


def leftovers(folder):
    return [n for n in os.listdir(folder) if 'psvh-part' in n]


def test_upload():
    h = Helper(env={'PSVH_USB_FAT32': '1', 'PSVH_USB_DEV': '1', 'PSVH_USB_FREE': str(5 << 30), 'PSVH_DATA_FREE': str(200 << 20)})
    try:
        a, b, folder = Phone(h, 'phone-a'), Phone(h, 'phone-b'), h.root + '/data/up'
        os.makedirs(folder)
        os.makedirs(h.root + '/mnt/usb0', exist_ok=True)
        data = os.urandom(3 * 1024 * 1024 + 123)
        size, name = len(data), 'Phim mới (1) 100%.mkv'
        path = '/data/up/' + name

        # Đủ một lượt, tên có dấu và dấu phần trăm; ngày của tệp gốc được giữ.
        assert a.ask('where', path, size) == {'': 'OK', 'got': '0', 'exists': '0'}
        assert a.ask('put', path, size, 0, data[:1 << 20]) == {'': 'OK', 'got': str(1 << 20)}
        assert leftovers(folder) and not os.path.exists(folder + '/' + name)
        # Sai vị trí: không ghi gì, trả lại vị trí đúng.
        for wrong in (0, (1 << 20) - 1, (1 << 20) + 5):
            got = a.ask('put', path, size, wrong, b'x' * 100)
            assert got['error'] == 'wrong_offset' and got['got'] == str(1 << 20), got
        assert a.ask('put', path, size, 1 << 20, b'x' * (size + 1))['error'] == 'bad_request'

        # Đứt giữa chừng: phần đã tới vẫn còn, nối tiếp từ đúng chỗ đó.
        sock = a.cut(path, size, 1 << 20, data[1 << 20:(1 << 20) + 700000], 1 << 20)
        time.sleep(.3)
        sock.close()
        got = int(a.ask('where', path, size)['got'])
        assert got == (1 << 20) + 700000, got
        # Kết nối cũ còn treo (máy khách mất mạng không báo): yêu cầu mới của cùng máy thay chỗ ngay, không đợi hết hạn.
        sock = a.cut(path, size, got, data[got:got + 1000], 1 << 20)
        time.sleep(.3)
        started = time.time()
        got = int(a.ask('where', path, size)['got'])
        assert time.time() - started < 3 and got == (1 << 20) + 701000, got
        sock.close()
        done = a.ask('put', path, size, got, data[got:])
        assert done['done'] == '1' and done['got'] == str(size)
        assert open(folder + '/' + name, 'rb').read() == data and int(os.stat(folder + '/' + name).st_mtime) == 1700000000 and not leftovers(folder)

        # Trùng tên: mặc định thêm số, chỉ thay khi được bảo thay.
        assert a.ask('where', path, 5)['exists'] == '1'
        assert urllib.parse.unquote(a.ask('put', path, 5, 0, b'hello')['path']).endswith('100% (2).mkv')
        assert open(folder + '/' + name, 'rb').read() == data
        assert a.ask('put', path, 5, 0, b'world', how='replace')['done'] == '1' and open(folder + '/' + name, 'rb').read() == b'world'
        assert a.ask('put', '/data/up/empty', 0)['done'] == '1' and os.path.getsize(folder + '/empty') == 0

        # Hai điện thoại, cùng một tệp: máy sau bị từ chối, tệp của máy trước không hề hấn.
        assert a.ask('put', '/data/up/two', 2000, 0, b'A' * 1000)['got'] == '1000'
        for op in ('where', 'put', 'drop'):
            assert b.ask(op, '/data/up/two', 2000, 1000, b'B' * 1000 if op == 'put' else b'')['error'] == 'upload_busy'
        assert a.ask('put', '/data/up/two', 2000, 1000, b'A' * 1000)['done'] == '1' and open(folder + '/two', 'rb').read() == b'A' * 2000
        # Hai điện thoại, hai tệp khác nhau cùng tên, xong cùng lúc: còn đủ cả hai.
        first = [(p, bytes([65 + i]) * (3000 + i)) for i, p in enumerate((a, b))]
        with concurrent.futures.ThreadPoolExecutor(2) as pool:
            assert all(x['done'] == '1' for x in pool.map(lambda x: x[0].ask('put', '/data/up/same', len(x[1]), 0, x[1]), first))
        assert sorted(open(folder + '/' + n, 'rb').read() for n in ('same', 'same (2)')) == sorted(x[1] for x in first)

        # Bỏ: tệp dở mất.
        assert a.ask('put', '/data/up/no', 2000, 0, b'A' * 1000)['got'] == '1000' and leftovers(folder)
        assert a.ask('drop', '/data/up/no', 2000)[''] == 'OK' and not leftovers(folder)

        # Đường dẫn xấu, thư mục của helper, liên kết trỏ ra ngoài.
        os.symlink('/system_data', h.root + '/data/up/out')
        os.makedirs(h.root + '/data/up/dir')
        for bad, code in (('/data/../system/x', 'bad_path'), ('data/x', 'bad_path'), ('/data/up/a\nb', 'bad_path'), ('/system/x', 'protected'), ('/user/app/x', 'protected'), ('/mnt/x', 'protected'), ('/mnt/usbx/y', 'protected'), ('/mnt/usb0', 'protected'),
                          ('/data', 'protected'), ('/data/psviethoa/helper/page.json', 'protected'), ('/data/up/out/x', 'protected'), ('/data/nowhere/x', 'missing'), ('/data/up/dir', 'is_dir')):
            for op in ('where', 'put'):
                got = a.ask(op, bad, 3, 0, b'abc' if op == 'put' else b'')
                assert got.get('error') == code, (bad, op, got)
        assert not os.path.exists(h.root + '/system_data/x') and open(h.root + '/data/psviethoa/helper/page.json', 'rb').read().startswith(b'{')

        # Ổ đầy, và FAT32 với tệp từ 4 GB: từ chối trước khi nhận byte nào.
        full = a.ask('where', '/data/up/big', 1 << 30)
        assert full['error'] == 'no_space' and int(full['missing']) == (1 << 30) - (200 << 20), full
        assert a.ask('put', '/data/up/big', 1 << 30, 0, b'x' * 100000)['error'] == 'no_space' and not leftovers(folder)
        assert a.ask('where', '/mnt/usb0/big', 1 << 32)['error'] == 'fat32_limit'
        assert a.ask('where', '/mnt/usb0/big', (1 << 32) - 1)[''] == 'OK'

        # Luật an toàn chung.
        assert a.ask('put', '/data/up/x', 1, 0, b'x', headers={}) == 403
        assert a.ask('put', '/data/up/x', 1, 0, b'x', headers={'X-PSVH': '1', 'Origin': 'http://evil.invalid'}) == 403
        assert a.ask('put', '/data/up/x', 1, 0, b'x', headers={'X-PSVH': '1', 'Host': 'evil.invalid'}) == 403
        assert h.request('GET', '/upload?op=where&path=/data/up/x&size=1&id=a')[0] == 404
        assert h.request('POST', '/upload?op=put&path=/data/up/x&size=99999999&id=a', b'', {'X-PSVH': '1', 'Content-Length': str((64 << 20) + 1)})[0] == 413

        # Helper khởi động lại giữa chừng: phần chưa chắc đã xuống đĩa thì nhận lại, tệp cuối vẫn đúng từng byte.
        big = os.urandom(70 << 20)
        assert a.ask('put', '/data/up/big', len(big), 0, big[:40 << 20])['got'] == str(40 << 20)
        assert a.ask('put', '/data/up/big', len(big), 40 << 20, big[40 << 20:69 << 20])['got'] == str(69 << 20)
        h.p.kill(); h.p.wait(timeout=5); h.start()
        got = int(a.ask('where', '/data/up/big', len(big))['got'])
        assert got == 5 << 20, got
        assert a.ask('put', '/data/up/big', len(big), got, big[got:got + (64 << 20)])['got'] == str(69 << 20)
        assert a.ask('put', '/data/up/big', len(big), 69 << 20, big[69 << 20:])['done'] == '1'
        assert open(folder + '/big', 'rb').read() == big

        # Tải về bằng vé: không có vé thì không đọc được gì.
        status, _, out = h.request('POST', '/ticket?path=' + urllib.parse.quote(path), b'', {'X-PSVH': '1'})
        ticket = fields(out)['ticket']
        assert status == 200 and len(ticket) == 32
        status, headers, out = h.request('GET', f'/file/{ticket}/x')
        assert status == 200 and out == b'world' and headers['Content-Disposition'] == "attachment; filename*=UTF-8''" + urllib.parse.quote(name, safe='') 
        status, headers, out = h.request('GET', f'/file/{ticket}/x', headers={'Range': 'bytes=2-'})
        assert status == 206 and out == b'rld' and headers['Content-Range'] == 'bytes 2-4/5'
        assert h.request('GET', '/file/' + '0' * 32 + '/x')[0] == 404 and h.request('GET', '/file/')[0] == 404
        assert h.request('POST', '/ticket?path=/data/up', b'', {'X-PSVH': '1'})[2].startswith(b'ERR\terror=not_file')
        assert h.request('POST', '/ticket?path=' + urllib.parse.quote(path), b'')[0] == 403
    finally:
        h.close()


def test_phone_is_on_by_default():
    # Chưa ai chọn gì về điện thoại: trang mở được từ máy khác trong mạng.
    h = Helper(b'{"tile":false}\n')
    try:
        assert '\tlan=1' in h.control('PAGE')
        assert h.request('GET', '/', headers={'Host': f'10.0.0.9:{h.page}'})[0] == 200
    finally:
        h.close()


if __name__ == '__main__':
    started = time.time()
    try:
        test_http()
        test_phone_is_on_by_default()
        test_upload()
    except BaseException:
        import traceback
        traceback.print_exc()
        sys.exit(1)
    print(f'ok    test_http ({time.time() - started:.1f}s) HTTP page, limits, security and shutdown')
