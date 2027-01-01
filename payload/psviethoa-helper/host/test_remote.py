"""Remote Play trên máy giả (make test): mã PIN, ghép xong, sai mã, hết hạn, huỷ, máy chưa bật, firmware cũ.

SPDX-License-Identifier: GPL-3.0-or-later"""
from freeports import free_ports
import os,socket,subprocess,sys,tempfile,threading,time
here=os.path.dirname(os.path.abspath(__file__)); binary=sys.argv[1] if len(sys.argv)>1 else os.path.join(here,'../build/host/psviethoa-helper-host')
U1,HOME='1a2b3c4d','/data/psviethoa/helper'; ports=free_ports(); lock=threading.Lock(); failures=[]

class Helper:
    def __init__(self,**env):
        with lock: self.port=next(ports)
        self.dir=tempfile.TemporaryDirectory(prefix='psvh-remote-'); self.root=self.dir.name
        subprocess.run([sys.executable,os.path.join(here,'fixture.py'),self.root],check=True)
        os.makedirs(self.root+HOME,exist_ok=True); open(self.root+HOME+'/page.json','wb').write(b'{"tile":false,"lan":false}\n')
        self.p=subprocess.Popen([binary],env={**os.environ,'PSVH_ROOT':self.root,'PSVH_PORT':str(self.port),'PSVH_FTP_PORT':str(self.port+1),**env},stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        for _ in range(100):
            try: self('HELLO'); return
            except OSError: time.sleep(.05)
        raise RuntimeError('helper not up')
    def __call__(self,*fields):
        with socket.create_connection(('127.0.0.1',self.port),timeout=20) as s:
            s.sendall(('\t'.join(fields)+'\n').encode()); data=b''
            while (b:=s.recv(65536)): data+=b
        return data.decode()
    def ok(self,*f): r=self(*f); assert r.startswith('OK'),(f,r); return r
    def err(self,code,*f): r=self(*f); assert r.startswith('ERR\terror='+code+'\t') or r.startswith('ERR\terror='+code+'\n'),(code,f,r); return r
    def path(self,p): return self.root+p
    def read(self,p): return open(self.path(p),'rb').read()
    def write(self,p,b): open(self.path(p),'wb').write(b)
    def close(self):
        if self.p.poll() is None: self.p.kill()
        self.p.wait(); self.dir.cleanup()

ACCOUNT='4f1c0a77d2e6b913'
def fields(text): return dict(x.split('=',1) for x in text.strip().split('\t')[1:])
def until(h,state,seconds=8):
    end=time.time()+seconds
    while time.time()<end:
        f=fields(h.ok('REMOTEPLAY'))
        if f['state']==state: return f
        time.sleep(.2)
    raise AssertionError((state,f))
def sim(h,text):
    os.makedirs(h.path('/sim'),exist_ok=True); h.write('/sim/remoteplay',text.encode())
def dropped(h):
    p=h.path('/sim/remoteplay.dropped'); return os.path.getsize(p) if os.path.exists(p) else 0

def pairs():
    'Bật dịch vụ rồi tạo mã: đủ tám số, đếm lùi, và báo ghép xong khi máy nói xong'
    h=yield
    os.makedirs(h.path('/sim'),exist_ok=True); f=fields(h.ok('REMOTEPLAY')); assert f['supported']=='1' and f['on']=='0' and f['allowed']=='0' and f['state']=='idle' and f['uid']==U1 and f['account']==ACCOUNT and f['devices']=='0' and 'pin' not in f,f
    h.err('remote_off','REMOTEPLAY','pin'); f=fields(h.ok('REMOTEPLAY','on')); assert f['on']=='1' and f['allowed']=='1',f
    f=fields(h.ok('REMOTEPLAY','pin')); assert f['state']=='waiting' and f['pin']=='04071985' and 298<=int(f['left'])<=300,f
    time.sleep(2); assert fields(h.ok('REMOTEPLAY'))['state']=='waiting'; sim(h,'2 0'); f=until(h,'paired'); assert 'pin' not in f and 'why' not in f
    log=h.read(HOME+'/helper.log').decode(); assert 'remoteplay: paired' in log and '04071985' not in log and '4071985' not in log and ACCOUNT not in log

def again():
    'Mã mới thay mã cũ: lần hai thư viện báo đã khởi tạo, mã cũ được bỏ trên máy'
    h=yield
    h.ok('REMOTEPLAY','on'); os.makedirs(h.path('/sim'),exist_ok=True); a=fields(h.ok('REMOTEPLAY','pin')); n=dropped(h); b=fields(h.ok('REMOTEPLAY','pin')); assert a['pin']!=b['pin'] and b['state']=='waiting' and dropped(h)==n+1

def grown_table():
    'Máy không nói đã ghép nhưng bảng thiết bị dài thêm: vẫn là ghép xong'
    h=yield
    h.ok('REMOTEPLAY','on'); h.ok('REMOTEPLAY','pin'); sim(h,'device'); assert until(h,'paired')['devices']=='1'

def refused():
    'Sai mã PIN, sai tài khoản, đứt mạng, máy ngừng, lỗi khác: nói đúng lý do, mã bị bỏ'
    h=yield
    h.ok('REMOTEPLAY','on')
    for line,why in (('3 80fc1047','pin'),('3 80fc1040','account'),('3 80fc1045','network'),('3 80fc1046','network'),('4 0','stopped'),('3 80fc1012','0x80fc1012')):
        sim(h,'0 0'); h.ok('REMOTEPLAY','pin'); n=dropped(h); sim(h,line); f=until(h,'failed'); assert f['why']==why and 'pin' not in f,(line,f); time.sleep(2); assert dropped(h)==n+1,line

def session():
    'Đang chơi từ xa hay không chỉ được hỏi sau khi thư viện đã khởi tạo cho một mã: mở trang ra xem thì không gọi gì của Sony'
    h=yield
    assert fields(h.ok('REMOTEPLAY'))['session']=='-1'; h.ok('REMOTEPLAY','on'); os.makedirs(h.path('/sim'),exist_ok=True); assert fields(h.ok('REMOTEPLAY'))['session']=='-1'
    assert fields(h.ok('REMOTEPLAY','pin'))['session']=='0'; h.ok('REMOTEPLAY','cancel'); h.write('/sim/remoteplay.session',b'1'); assert fields(h.ok('REMOTEPLAY'))['session']=='1'; os.remove(h.path('/sim/remoteplay.session')); assert fields(h.ok('REMOTEPLAY'))['session']=='0'

def runs_out():
    'Hết hạn: mã tự được bỏ trên máy dù không ai hỏi helper nữa'
    h=yield {'PSVH_PIN_MS':'1200'}
    h.ok('REMOTEPLAY','on'); os.makedirs(h.path('/sim'),exist_ok=True); h.ok('REMOTEPLAY','pin'); n=dropped(h); time.sleep(4); assert dropped(h)==n+1 and fields(h.ok('REMOTEPLAY'))['state']=='expired'

def cancelled():
    'Huỷ và tắt: mã mất ngay, câu trả lời đến sau không đổi được kết quả'
    h=yield
    h.ok('REMOTEPLAY','on'); os.makedirs(h.path('/sim'),exist_ok=True)
    for how in ('cancel','off'):
        if how=='off': sim(h,'0 0')
        h.ok('REMOTEPLAY','pin'); n=dropped(h); sim(h,'2 0'); f=fields(h.ok('REMOTEPLAY',how)); assert f['state']=='idle' and 'pin' not in f and dropped(h)==n+1,(how,f); time.sleep(2); assert fields(h.ok('REMOTEPLAY'))['state']=='idle'; sim(h,'0 0')
    assert fields(h.ok('REMOTEPLAY'))['on']=='0'; h.err('remote_off','REMOTEPLAY','pin'); h.err('bad_request','REMOTEPLAY','now')

def not_for_this_user():
    'Máy bật Remote Play nhưng người dùng chưa được phép (từ 10.00): coi như đang tắt, bật thì cho phép luôn'
    h=yield {'PSVH_REMOTE_ON':'1'}
    f=fields(h.ok('REMOTEPLAY')); assert f['on']=='1' and f['allowed']=='0',f
    h.err('remote_off','REMOTEPLAY','pin'); assert fields(h.ok('REMOTEPLAY','on'))['allowed']=='1'; h.ok('REMOTEPLAY','pin')

def older_firmware():
    'Trước 10.00 không có quyền theo từng người: không ghi vào mục đó'
    h=yield {'PSVH_FW':'0x09600000'}
    f=fields(h.ok('REMOTEPLAY','on')); assert f['on']=='1' and f['allowed']=='-1',f

def nobody_in_front():
    'Ở màn hình chính, không ai ở phía trước: lấy người đang đăng nhập'
    h=yield {'PSVH_NO_FRONT':'1'}
    h.ok('REMOTEPLAY','on'); f=fields(h.ok('REMOTEPLAY','pin')); assert f['uid']==U1 and f['account']==ACCOUNT and f['state']=='waiting',f

def nobody_has_an_account():
    'Không ai đang đăng nhập có mã tài khoản: nói riêng, không tạo mã'
    h=yield {'PSVH_NO_ACCOUNT':'1'}
    h.ok('REMOTEPLAY','on'); f=fields(h.ok('REMOTEPLAY')); assert int(f['account'],16)==0 and int(f['uid'],16)==0,f; h.err('remote_no_account','REMOTEPLAY','pin')

def sony_says_no():
    'Máy không tạo được mã: có mã lỗi của Sony, trạng thái vẫn rảnh; đang có phiên Remote Play thì nói riêng'
    for code,name in (('80fc1001','remote_pin'),('80fc0101','remote_in_use')):
        h=yield {'PSVH_PIN_FAIL':code}
        h.ok('REMOTEPLAY','on'); r=h.err(name,'REMOTEPLAY','pin'); assert '0x'+code in r and fields(h.ok('REMOTEPLAY'))['state']=='idle'

def stops_with_a_pin():
    'Helper dừng hay bị thay khi còn một mã: mã bị bỏ trước khi nó đi'
    h=yield
    h.ok('REMOTEPLAY','on'); os.makedirs(h.path('/sim'),exist_ok=True); h.ok('REMOTEPLAY','pin'); n=dropped(h); h.ok('STOP'); assert h.p.wait(10)==0 and dropped(h)==n+1

def run(test):
    g=test(); env=next(g); h=None; t=time.time()
    try:
        while True:
            h=Helper(**(env or {}))
            try: env=g.send(h)
            finally: h.close()
    except StopIteration: print(f'ok    {test.__name__} ({time.time()-t:.1f}s) {test.__doc__}')
    except BaseException as e:
        import traceback; failures.append(test.__name__); print(f'FAIL  {test.__name__}: {e!r}'); traceback.print_exc()
tests=[pairs,again,grown_table,refused,session,runs_out,cancelled,not_for_this_user,older_firmware,nobody_in_front,nobody_has_an_account,sony_says_no,stops_with_a_pin]
only=sys.argv[2:]; tests=[t for t in tests if not only or t.__name__ in only]
from concurrent.futures import ThreadPoolExecutor
with ThreadPoolExecutor(6) as pool: list(pool.map(run,tests))
print('FAILED: '+', '.join(failures) if failures else f'{len(tests)} tests passed'); sys.exit(bool(failures))
