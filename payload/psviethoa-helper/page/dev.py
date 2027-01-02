"""Cầu nối để làm trang mà không cần phần HTTP trong C: phục vụ trang và chuyển POST /api tới cổng điều khiển của helper chạy trên máy tính.

    make host
    python3 page/tests/tree.py /tmp/ps5-page
    PSVH_ROOT=/tmp/ps5-page PSVH_PORT=20300 PSVH_FTP_PORT=20301 build/host/psviethoa-helper-host &
    python3 page/dev.py --root /tmp/ps5-page --helper 20300 --port 20310      → http://127.0.0.1:20310/

Trang được ghép lại ở mỗi lần mở (build.py). Lệnh nào helper chưa có (PAGE, PAYLOAD_RUN, PAGE_LOG, PKG_INFO, running_for) thì trả lời thay, theo đúng
hợp đồng. POST /dev {"down": true} giả làm helper đã tắt, {"delay": ms} làm chậm, {"reply": {"INFO": "OK\\t…"}} trả lời thay cho một lệnh,
{"hold": {"CHEAT_LIST": [1500]}} làm câu trả lời kế tiếp của lệnh đó tới muộn.
SPDX-License-Identifier: GPL-3.0-or-later"""
import argparse, gzip, json, os, re, socket, struct, sys, threading, time, urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

here = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, here)
sys.dont_write_bytecode = True
import build  # noqa: E402

ALLOWED = set('HELLO INFO VOLUMES PROCESSES DU TITLES TITLE GAMES GAME_CHECK GAME_PLACE GAME_ADD GAME_CONNECT GAME_REMOVE GAME_SOURCE LAUNCH CLOSE UNINSTALL USERS SAVES JUNK '
              'ACCOUNT REMOTEPLAY SIGNIN DUMP_CHECK DUMP_START DUMP_STATUS DUMP_CANCEL '
              'JUNK_DELETE LIST STAT MKDIR RENAME CHMOD FS_STAT EXISTING JOB_NEW JOB_ADD JOB_PATHS JOB_GO JOB_START JOB_STATUS JOB_CANCEL JOB_RESULTS JOB_DROP '
              'LOCAL_INSTALL LOCAL_STATUS LOCAL_CANCEL FAN POWER TOAST STOP PAGE PAYLOAD_RUN PAGE_LOG PKG_INFO'.split())
state = {'down': False, 'delay': 0, 'reply': {}, 'hold': {}, 'lan': 0, 'tile': 1, 'started': {}, 'log': []}
A = None


def enc(s):
    return ''.join('%%%02X' % ord(c) if c < ' ' or c == '%' else c for c in str(s))


def pairs(head, **kv):
    return head + ''.join(f'\t{k}={enc(v)}' for k, v in kv.items())


def helper(body):
    with socket.create_connection(('127.0.0.1', A.helper), timeout=5) as s:
        s.settimeout(60)
        s.sendall(body + (b'' if body.endswith(b'\n') else b'\n'))
        while True:
            b = s.recv(65536)
            if not b:
                return
            yield b


def disk(path):
    return A.root + os.path.normpath('/' + path)


def package(path):
    """Loại, tên, phiên bản và chỗ của ảnh trong một gói: bản Python của PKG_INFO."""
    with open(disk(path), 'rb') as f:
        head, at = f.read(0x80), 0
        if head[:4] in (b'\x7fFIH', b'\x7fLIH'):
            at = struct.unpack_from('<Q', head, 0x58 if head[1:2] == b'F' else 0x30)[0]
            f.seek(at)
            head = f.read(0x80)
        if head[:4] != b'\x7fCNT':
            raise ValueError
        content = head[0x40:0x64].decode()
        kind, flags = struct.unpack_from('>II', head, 0x74)
        count, table = struct.unpack_from('>I', head, 0x10)[0], struct.unpack_from('>I', head, 0x18)[0]
        out = {'kind': 'addon' if kind in (0x1B, 0x1C, 0x21) else 'patch' if kind == 0x1E or flags & 0x40100000 else 'app', 'platform': 'ps4' if kind < 0x20 else 'ps5', 'title': content[7:16],
               'content_id': content, 'name': '', 'version': '', 'size': os.path.getsize(disk(path)), 'icon': 0}
        if out['kind'] == 'addon':
            out['label'] = content[20:]
        picture = None
        for i in range(min(count, 64)):
            f.seek(at + table + i * 32)
            ident, _a, _b, _c, start, size = struct.unpack('>IIIIII', f.read(24))
            f.seek(at + start)
            if ident == 0x1200:
                picture, out['icon'] = f.read(size), 1
            elif ident == 0x2000:
                p = json.loads(f.read(size))
                out['version'], out['name'] = p['contentVersion'], p['localizedParameters']['en-US']['titleName']
            elif ident == 0x1000:
                b = f.read(size)
                keys, data, n = struct.unpack_from('<III', b, 8)
                for k in range(n):
                    ko, _t, ln, _m, do = struct.unpack_from('<HHIII', b, 20 + k * 16)
                    key = b[keys + ko:b.index(b'\0', keys + ko)].decode()
                    if key in ('TITLE', 'APP_VER'):
                        out['name' if key == 'TITLE' else 'version'] = b[data + do:data + do + ln].rstrip(b'\0').decode()
        return out, picture


def own(args):
    """Lệnh mới trong hợp đồng mà bản helper này chưa có. None: để helper trả lời."""
    c = args[0]
    if c == 'PAGE':
        if len(args) > 2:
            state[args[1]] = int(args[2] == 'on')
        return pairs('OK', port=9144, lan=state['lan'], address='http://192.168.1.23:9144' if state['lan'] else '', tile=state['tile'], tile_state='shown' if state['tile'] else 'off', tile_error='')
    if c == 'PAGE_LOG':
        state['log'].append(args[1] if len(args) > 1 else '')
        return 'OK'
    if c == 'PAYLOAD_RUN':
        try:
            size = os.path.getsize(disk(args[1]))
            ok = open(disk(args[1]), 'rb').read(4) == b'\x7fELF'
        except OSError:
            return pairs('ERR', error='missing', detail=args[1])
        return pairs('OK', bytes=size) if ok else pairs('ERR', error='not_elf', detail=args[1])
    if c == 'PKG_INFO':
        try:
            return pairs('OK', **package(args[1])[0])
        except OSError:
            return pairs('ERR', error='missing', detail=args[1])
        except Exception:
            return pairs('ERR', error='bad_package', detail=args[1])
    return None


SLOTS = threading.Semaphore(8)  # như PAGE_CONNECTIONS trong page.c


class Handler(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.0'

    def log_message(self, *a):
        pass

    def handle_one_request(self):
        if not SLOTS.acquire(blocking=False):
            self.raw_requestline = self.rfile.readline(65537)
            if self.raw_requestline and self.parse_request():
                self.rfile.read(int(self.headers.get('Content-Length') or 0))
                self.send(503)
            self.close_connection = True
            return
        try:
            super().handle_one_request()
        finally:
            SLOTS.release()

    def send(self, code, body=b'', kind='text/plain; charset=utf-8', cache='no-store', zipped=False):
        self.send_response(code)
        self.send_header('Content-Type', kind)
        self.send_header('Cache-Control', cache)
        if zipped:
            body = gzip.compress(body, 9)
            self.send_header('Content-Encoding', 'gzip')
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def picture(self, data):
        self.send(200, data, 'image/png' if data[:4] == b'\x89PNG' else 'image/jpeg', 'max-age=86400') if data else self.send(404)

    def do_GET(self):
        if state['down']:
            return self.connection.close()
        url = urllib.parse.urlparse(self.path)
        try:
            if url.path == '/':
                return self.send(200, build.page().encode(), 'text/html; charset=utf-8', zipped=True)
            m = re.fullmatch(r'/text/([a-z]{2})\.json', url.path)
            if m:
                return self.send(200, open(next(p for p in (os.path.join(here, 'text', m[1] + '.json'), os.path.join(A.texts, m[1] + '.json')) if os.path.exists(p)), 'rb').read(), 'application/json; charset=utf-8', zipped=True)
            if url.path == '/mark.png':
                return self.picture(open(os.path.join(here, 'icon0.png'), 'rb').read())
            if url.path == '/icon/pkg':
                return self.picture(package(urllib.parse.parse_qs(url.query)['path'][0])[1])
            m = re.fullmatch(r'/icon/([A-Z]{4}[0-9]{5})', url.path)
            if m:
                return self.picture(open(disk(f'/user/appmeta/{m[1]}/icon0.png'), 'rb').read())
        except (OSError, ValueError, KeyError, StopIteration):
            pass
        self.send(404)

    def do_POST(self):
        body = self.rfile.read(int(self.headers.get('Content-Length') or 0))
        if self.path == '/dev':
            state.update(json.loads(body))
            return self.send(200, json.dumps({'log': state['log']}).encode())
        if state['down']:
            return self.connection.close()
        host = self.headers.get('Host', '')
        if self.headers.get('X-PSVH') != '1' or self.headers.get('Origin', 'http://' + host) != 'http://' + host:
            return self.send(403)
        if len(body) > (4 << 20 if self.path.startswith('/inbox/') else 64 << 10):
            return self.send(413)
        if state['delay']:
            time.sleep(state['delay'] / 1000)
        if self.path.startswith('/inbox/'):
            name = os.path.basename(urllib.parse.unquote(self.path[7:]))
            path = '/data/psviethoa/helper/inbox/' + name
            os.makedirs(os.path.dirname(disk(path)), exist_ok=True)
            open(disk(path), 'wb').write(body)
            return self.send(200, (pairs('OK', path=path) + '\n').encode())
        if self.path != '/api':
            return self.send(404)
        args = [urllib.parse.unquote(x) for x in body.split(b'\n')[0].decode().rstrip('\r').split('\t')]
        if args[0] not in ALLOWED and not args[0].startswith('CHEAT') or args[:2] == ['STOP', 'force']:
            return self.send(200, b'ERR\terror=not_here\n')
        if args[0] == 'CHEAT_IMPORT' and len(args) > 3 and args[2].startswith(('/mnt/usb', '/mnt/ext', '/data/')) and '/helper/inbox/' not in args[2]:
            # đề nghị cho hợp đồng: helper tự đọc tệp trên ổ, giữ bản riêng, không đụng tới bản gốc
            try:
                data = open(disk(args[2]), 'rb').read(4 << 20)
            except OSError:
                return self.send(200, b'ERR\terror=cheat_missing\n')
            args[2] = '/data/psviethoa/helper/inbox/' + os.path.basename(args[3])
            open(disk(args[2]), 'wb').write(data)
            body = '\t'.join(enc(a) for a in args).encode() + b'\n'
        late = (state['hold'].get(args[0]) or [0]).pop(0) / 1000 if state['hold'].get(args[0]) else 0
        if late:  # câu trả lời được lấy ngay nhưng tới muộn: thử hai câu trả lời vượt nhau
            data = (state['reply'].get(args[0]) or own(args) or '').encode() or b''.join(helper(body))
            time.sleep(late)
            return self.send(200, data if data.endswith(b'\n') else data + b'\n')
        reply = state['reply'].get(args[0]) or own(args)
        if reply:
            return self.send(200, reply.encode() + b'\n')
        try:
            chunks = helper(body)
            first = next(chunks, b'')
        except OSError:
            return self.connection.close()
        if args[0] in ('INFO', 'HELLO', 'LAUNCH', 'CLOSE'):
            text = (first + b''.join(chunks)).decode().rstrip('\n')
            if args[0] == 'HELLO' and '\tbuild=' not in text:
                text += '\tbuild=0badc0de\tpage=9144'
            if A.model:
                text = re.sub(r'\tmodel=[^\t]*', '\tmodel=' + A.model, text)
            if args[0] == 'LAUNCH' and text.startswith('OK'):
                state['started'][args[1]] = time.time()
            m = re.search(r'\trunning=([A-Z0-9]+)', text)
            if args[0] == 'INFO' and m and 'running_for' not in text:
                text += '\trunning_for=%d' % (time.time() - state['started'].setdefault(m[1], time.time() - 4320))
            return self.send(200, text.encode() + b'\n')
        self.send_response(200)
        self.send_header('Content-Type', 'text/plain; charset=utf-8')
        self.send_header('Cache-Control', 'no-store')
        self.end_headers()
        try:
            self.wfile.write(first)
            for b in chunks:
                self.wfile.write(b)
        except (BrokenPipeError, ConnectionResetError):
            pass


class Server(ThreadingHTTPServer):
    daemon_threads = True
    request_queue_size = 64

    def handle_error(self, request, client):
        if not isinstance(sys.exc_info()[1], (ConnectionError, ValueError, OSError)):
            super().handle_error(request, client)


if __name__ == '__main__':
    ap = argparse.ArgumentParser()
    ap.add_argument('--root', required=True)
    ap.add_argument('--helper', type=int, default=20300)
    ap.add_argument('--port', type=int, default=20310)
    ap.add_argument('--texts', default='', help='thư mục chữ thử cho tiếng chưa có trong text/')
    ap.add_argument('--model', default='')
    A = ap.parse_args()
    A.root = os.path.realpath(A.root)
    print(f'http://127.0.0.1:{A.port}/', flush=True)
    Server(('127.0.0.1', A.port), Handler).serve_forever()
