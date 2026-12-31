"""Kiểm thử toàn bộ vòng đời ô PSVIETHOA trên máy giả.

SPDX-License-Identifier: GPL-3.0-or-later
"""
from freeports import free_ports
import concurrent.futures
import json
import os
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time

here = os.path.dirname(os.path.abspath(__file__))
binary = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else os.path.join(here, '../build/host/psviethoa-helper-host'))
HOME = '/data/psviethoa/helper'
APP = '/user/app/PSVH00001'
SYS = APP + '/sce_sys'
PARAM = SYS + '/param.json'
ICON = SYS + '/icon0.png'
MARK = HOME + '/tile.marker'
PENDING = HOME + '/tile.pending'
APPDB = '/system_data/priv/mms/app.db'
ports = free_ports(4)
port_lock = threading.Lock()
failures = []


class Helper:
    def __init__(self, tile=True, root=None, start_now=True, **env):
        with port_lock:
            self.port = next(ports)
        self.page_port = self.port + 2
        self.dir = None if root else tempfile.TemporaryDirectory(prefix='psvh-tile-')
        self.root = os.path.realpath(root or self.dir.name)
        if root is None:
            subprocess.run([sys.executable, os.path.join(here, 'fixture.py'), self.root], check=True)
        os.makedirs(self.root + HOME, exist_ok=True)
        if root is None:
            self.write(HOME + '/page.json', json.dumps({'tile': tile, 'lan': False}).encode() + b'\n')
        if start_now:
            self.start(**env)

    def start(self, **env):
        base = {
            'PSVH_ROOT': self.root,
            'PSVH_PORT': str(self.port),
            'PSVH_FTP_PORT': str(self.port + 1),
            'PSVH_PAGE_PORT': str(self.page_port),
        }
        base.update(env)
        self.p = subprocess.Popen([binary], env={**os.environ, **base}, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(160):
            if self.p.poll() is not None:
                if env.get('PSVH_TILE_DIE'):
                    return
                raise RuntimeError(f'helper exited during startup: {self.p.returncode}')
            try:
                self('HELLO', timeout=2)
                return
            except (OSError, ConnectionError):
                time.sleep(.05)
        if env.get('PSVH_TILE_DIE') and self.p.poll() is not None:
            return
        raise RuntimeError('helper did not start')

    def __call__(self, *fields, timeout=20):
        encode = lambda text: ''.join('%%%02X' % ord(ch) if ch == '%' or ord(ch) < 32 else ch for ch in text)
        with socket.create_connection(('127.0.0.1', self.port), timeout=timeout) as sock:
            sock.sendall(('\t'.join(encode(x) for x in fields) + '\n').encode())
            out = bytearray()
            while True:
                chunk = sock.recv(65536)
                if not chunk:
                    return bytes(out).decode()
                out.extend(chunk)

    def status(self):
        response = self('PAGE')
        rows = response.rstrip('\n').split('\t')
        values = {'': rows[0]}
        for item in rows[1:]:
            key, value = item.split('=', 1)
            values[key] = value
        return values

    def wait_state(self, state, timeout=15):
        end = time.time() + timeout
        last = None
        while time.time() < end:
            if self.p.poll() is not None:
                raise AssertionError(f'helper exited while waiting for {state}: {self.p.returncode}')
            last = self.status()
            if last.get('tile_state') == state:
                return last
            time.sleep(.05)
        raise AssertionError(f'tile state {state}, got {last}')

    def path(self, path):
        return self.root + path

    def write(self, path, data):
        target = self.path(path)
        os.makedirs(os.path.dirname(target), exist_ok=True)
        with open(target, 'wb') as stream:
            stream.write(data)

    def calls(self, operation=None):
        path = self.path(HOME + '/tile_calls')
        if not os.path.exists(path):
            return []
        rows = [line.rstrip('\n').split('\t') for line in open(path, encoding='utf-8')]
        return [row for row in rows if operation is None or row[0] == operation]

    def row(self):
        db = sqlite3.connect(self.path(APPDB))
        try:
            return db.execute('SELECT 1 FROM tbl_contentinfo WHERE titleId = ?', ('PSVH00001',)).fetchone() is not None
        finally:
            db.close()

    def stop(self):
        if self.p.poll() is None:
            response = self('STOP', timeout=15)
            assert response.startswith('OK'), response
            self.p.wait(timeout=15)

    def kill(self):
        if self.p.poll() is None:
            self.p.kill()
            self.p.wait(timeout=5)

    def close(self):
        self.kill()
        if self.dir:
            self.dir.cleanup()


def wait_for(predicate, timeout=15, message='condition'):
    end = time.time() + timeout
    while time.time() < end:
        value = predicate()
        if value:
            return value
        time.sleep(.05)
    raise AssertionError('timeout waiting for ' + message)


def test_first_start():
    """Lần chạy đầu dựng đủ tệp, đăng ký đúng ô và ghi đúng tham số."""
    h = Helper()
    try:
        status = h.wait_state('shown')
        assert h.row() and len(h.calls('register')) == 1
        param = json.load(open(h.path(PARAM), encoding='utf-8'))
        assert param['applicationCategoryType'] == 66048
        assert param['titleId'] == 'PSVH00001'
        assert param['deeplinkUri'] == f'http://127.0.0.1:{h.page_port}/'
        assert param['localizedParameters']['en-US']['titleName'] == 'PSVIETHOA HELPER'
        assert status['tile'] == '1'
        blob = open(h.path(ICON), 'rb').read()
        assert blob[:8] == b'\x89PNG\r\n\x1a\n' and int.from_bytes(blob[16:20], 'big') == 512 and int.from_bytes(blob[20:24], 'big') == 512
    finally:
        h.close()


def test_unchanged_restart():
    """Chạy lại với dữ liệu nguyên vẹn không gọi Sony và không đụng mtime."""
    h = Helper()
    try:
        h.wait_state('shown')
        before = {path: os.stat(h.path(path)).st_mtime_ns for path in (PARAM, ICON, MARK)}
        calls = h.calls()
        h.stop()
        h.start()
        h.wait_state('shown')
        assert h.calls() == calls
        assert {path: os.stat(h.path(path)).st_mtime_ns for path in (PARAM, ICON, MARK)} == before
    finally:
        h.close()


def test_changed_param_registers_once():
    """Tham số đổi thì gỡ và đăng ký lại đúng một lượt."""
    h = Helper()
    try:
        h.wait_state('shown')
        h.stop()
        param = json.load(open(h.path(PARAM), encoding='utf-8'))
        param['deeplinkUri'] = 'http://127.0.0.1:1/'
        param['localizedParameters']['en-US']['titleName'] = 'OTHER'
        param['contentVersion'] = '99.99.99'
        h.write(PARAM, json.dumps(param).encode() + b'\n')
        before = len(h.calls())
        h.start()
        h.wait_state('shown')
        assert len(h.calls('uninstall')) == 1
        assert len(h.calls('register')) == 2
        assert len(h.calls()) == before + 2
    finally:
        h.close()


def test_late_and_never_listed():
    """Ô xuất hiện muộn thì chờ, không xuất hiện thì lỗi và lượt sau thử lại."""
    h = Helper(PSVH_TILE_ROW_LATE_MS='3000')
    try:
        h.wait_state('shown', 8)
        assert h.row()
    finally:
        h.close()
    h = Helper(PSVH_TILE_ROW_NEVER='1')
    try:
        h.wait_state('failed', 13)
        assert not h.row() and len(h.calls('register')) == 1
        h.stop()
        h.start(PSVH_TILE_ROW_NEVER='1')
        h.wait_state('failed', 13)
        assert len(h.calls('register')) == 2
    finally:
        h.close()


def test_turning_off_and_failures():
    """Tắt ô dọn sạch, còn hàng hoặc thiếu hàm thì giữ tệp và báo lỗi."""
    h = Helper()
    try:
        h.wait_state('shown')
        response = h('PAGE', 'tile', 'off')
        assert response.startswith('OK')
        h.wait_state('off')
        assert not h.row() and not any(os.path.exists(h.path(path)) for path in (APP, HOME + '/tile.marker', PENDING))
        assert len(h.calls('uninstall')) == 1
    finally:
        h.close()
    h = Helper(PSVH_TILE_UNINSTALL_KEEP_ROW='1')
    try:
        h.wait_state('shown')
        h('PAGE', 'tile', 'off')
        h.wait_state('failed', 25)
        assert h.row() and os.path.isdir(h.path(APP)) and os.path.exists(h.path(MARK))
        assert len(h.calls('uninstall')) == 2
    finally:
        h.close()
    h = Helper(PSVH_MISSING='sceAppInstUtilAppUnInstall')
    try:
        h.wait_state('shown')
        h('PAGE', 'tile', 'off')
        h.wait_state('failed')
        assert h.row() and os.path.isdir(h.path(APP)) and len(h.calls('uninstall')) == 0
    finally:
        h.close()


def test_database_unreadable_and_locked():
    """Không đọc được app.db thì không gọi Sony, không xoá gì và sẽ thử lại."""
    for switch in ('PSVH_DB_UNREADABLE', 'PSVH_DB_LOCKED'):
        h = Helper(**{switch: '1'})
        try:
            time.sleep(1.5)
            assert not h.calls() and not os.path.exists(h.path(APP))
            h.stop()
            h.start()
            h.wait_state('shown')
            assert len(h.calls('register')) == 1
            h.stop()
            h.start(**{switch: '1'})
            h('PAGE', 'tile', 'off')
            time.sleep(1.5)
            assert h.row() and os.path.isdir(h.path(APP)) and len(h.calls('uninstall')) == 0
            h.stop()
            h.start()
            h.wait_state('off')
            assert not h.row() and not os.path.exists(h.path(APP)) and len(h.calls('uninstall')) == 1
        finally:
            h.close()


def test_owner_deletion_disables_setting():
    """Chủ máy xoá ô thì tắt cài đặt, không tự mọc lại và bật lại được."""
    h = Helper()
    try:
        h.wait_state('shown')
        db = sqlite3.connect(h.path(APPDB))
        db.execute('DELETE FROM tbl_contentinfo WHERE titleId = ?', ('PSVH00001',))
        db.commit()
        db.close()
        h('PAGE', 'tile', 'on')
        wait_for(lambda: h.status().get('tile') == '0', message='automatic tile disable')
        wait_for(lambda: not os.path.exists(h.path(APP)), message='owner deletion cleanup')
        assert not os.path.exists(h.path(MARK)) and not h.row()
        h.stop()
        h.start()
        time.sleep(.5)
        assert h.status().get('tile') == '0' and len(h.calls('register')) == 1
        h('PAGE', 'tile', 'on')
        h.wait_state('shown')
        assert len(h.calls('register')) == 2 and h.row()
    finally:
        h.close()


def test_setting_off_never_calls_sony():
    """Tắt từ đầu thì chạy lại bao nhiêu lần cũng không gọi Sony."""
    h = Helper(tile=False)
    try:
        time.sleep(.8)
        assert h.status().get('tile') == '0' and not h.calls() and not os.path.exists(h.path(APP))
        h.stop()
        h.start()
        time.sleep(.8)
        assert not h.calls() and not os.path.exists(h.path(APP))
    finally:
        h.close()


def test_killed_at_each_tile_step():
    """Helper chết giữa các bước thì lượt sau dọn dở dang và không để hàng không có tệp."""
    for stage in ('after-stage', 'after-call', 'before-marker'):
        h = Helper(PSVH_TILE_DIE=stage)
        try:
            wait_for(lambda: h.p.poll() is not None, 8, 'helper death at ' + stage)
            assert h.p.returncode == 9
            h.start()
            h.wait_state('shown')
            assert h.row() and os.path.exists(h.path(PARAM)) and os.path.exists(h.path(ICON)) and not os.path.exists(h.path(PENDING))
        finally:
            h.close()


def test_stop_concurrent_page_and_foreign_folder():
    """Chờ trình cài vẫn dừng được, PAGE không khoá nhau và tệp của người khác không bị đụng."""
    h = Helper(PSVH_INSTALL_DELAY_MS='5000')
    try:
        started = time.monotonic()
        response = h('STOP', 'force', timeout=12)
        assert response.startswith('OK') and time.monotonic() - started < 10
        h.p.wait(timeout=12)
    finally:
        h.close()
    h = Helper()
    try:
        h.wait_state('shown')
        with concurrent.futures.ThreadPoolExecutor(2) as pool:
            replies = list(pool.map(lambda value: h('PAGE', 'tile', value), ('off', 'on')))
        assert all(reply.startswith('OK') for reply in replies)
        h('PAGE', 'tile', 'on')
        h.wait_state('shown')
    finally:
        h.close()
    root = tempfile.mkdtemp(prefix='psvh-tile-foreign-')
    subprocess.run([sys.executable, os.path.join(here, 'fixture.py'), root], check=True)
    os.makedirs(root + HOME, exist_ok=True)
    with open(root + HOME + '/page.json', 'wb') as stream:
        stream.write(b'{"tile":true,"lan":false}\n')
    h = Helper(root=root, start_now=False)
    try:
        foreign = json.dumps({'titleId': 'PSVH00001', 'contentVersion': 'other', 'localizedParameters': {'en-US': {'titleName': 'Other app'}}}).encode()
        h.write(PARAM, foreign)
        h.write(ICON, b'foreign-icon')
        before = {path: open(h.path(path), 'rb').read() for path in (PARAM, ICON)}
        h.start()
        h.wait_state('failed')
        assert h.status().get('tile_error') == 'foreign_files' and not h.calls()
        assert {path: open(h.path(path), 'rb').read() for path in (PARAM, ICON)} == before
    finally:
        h.close()
        shutil.rmtree(root, ignore_errors=True)


def test_page_answers_while_installer_waits():
    """PAGE trả lời nhanh khi luồng ô đang chờ trình cài."""
    h = Helper(PSVH_INSTALL_DELAY_MS='5000')
    try:
        started = time.monotonic()
        response = h('PAGE', timeout=2)
        assert response.startswith('OK') and time.monotonic() - started < 1
    finally:
        h.kill()
        if h.dir:
            h.dir.cleanup()


def run(test):
    started = time.time()
    try:
        test()
        print(f'ok    {test.__name__} ({time.time() - started:.1f}s)', flush=True)
    except BaseException:
        failures.append(test.__name__)
        import traceback
        traceback.print_exc()


tests = [
    test_first_start,
    test_unchanged_restart,
    test_changed_param_registers_once,
    test_late_and_never_listed,
    test_turning_off_and_failures,
    test_database_unreadable_and_locked,
    test_owner_deletion_disables_setting,
    test_setting_off_never_calls_sony,
    test_killed_at_each_tile_step,
    test_stop_concurrent_page_and_foreign_folder,
    test_page_answers_while_installer_waits,
]
selected = [test for test in tests if not sys.argv[2:] or test.__name__ in sys.argv[2:]]
with concurrent.futures.ThreadPoolExecutor(min(8, len(selected))) as pool:
    list(pool.map(run, selected))
print('FAILED: ' + ', '.join(failures) if failures else f'{len(selected)} tile tests passed')
sys.exit(bool(failures))
