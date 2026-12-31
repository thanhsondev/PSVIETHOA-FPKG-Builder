"""Test helper trên máy giả (make test): chạy bản make host với một ổ đĩa giả và gửi lệnh như ứng dụng, gồm cả các tình huống hỏng giữa chừng.

SPDX-License-Identifier: GPL-3.0-or-later"""
from freeports import free_ports
import ftplib,io,os,socket,sqlite3,struct,subprocess,sys,tempfile,threading,time
here=os.path.dirname(os.path.abspath(__file__)); binary=sys.argv[1] if len(sys.argv)>1 else os.path.join(here,'../build/host/psviethoa-helper-host')
U1,U2='1a2b3c4d','2b3c4d5e'
S1=f'/user/home/{U1}/savedata_prospero/PPSA01234/sdimg_SLOT0'; S2=f'/user/home/{U2}/savedata_prospero/PPSA01234/sdimg_SLOT0'
HOME='/data/psviethoa/helper'; MOUNT=HOME+'/save_mount'; OPEN=HOME+'/save_open'; KEPT=U1+'-PPSA01234-sdimg_SLOT0.unsaved'
P4=f'/user/home/{U1}/savedata/CUSA00123/sdimg_GAME'; K4=f'/user/home/{U1}/savedata/CUSA00123/GAME.bin'
ports=free_ports(); lock=threading.Lock(); failures=[]

class Helper:
    def __init__(self,**env):
        with lock: self.port=next(ports)
        self.dir=tempfile.TemporaryDirectory(prefix='psvh-test-',ignore_cleanup_errors=True) if sys.version_info>=(3,10) else tempfile.TemporaryDirectory(prefix='psvh-test-')
        self.root=self.dir.name; self.env=env
        subprocess.run([sys.executable,os.path.join(here,'fixture.py'),self.root],check=True)
        os.makedirs(self.root+HOME,exist_ok=True); open(self.root+HOME+'/page.json','wb').write(b'{"tile":false,"lan":false}\n')
        self.start(**env)
    def start(self,**env):
        self.p=subprocess.Popen([binary],env={**os.environ,'PSVH_ROOT':self.root,'PSVH_PORT':str(self.port),'PSVH_FTP_PORT':str(self.port+1),**env},stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        for _ in range(100):
            try: self('HELLO'); return
            except OSError: time.sleep(.05)
        raise RuntimeError('helper not up')
    def __call__(self,*fields,timeout=20):
        enc=lambda s:''.join('%%%02X'%ord(c) if c<' ' or c=='%' else c for c in s)
        with socket.create_connection(('127.0.0.1',self.port),timeout=timeout) as s:
            s.sendall(('\t'.join(map(enc,fields))+'\n').encode()); data=b''
            while (b:=s.recv(65536)): data+=b
        return data.decode()
    def ok(self,*f,**k):
        r=self(*f,**k); assert r.startswith('OK'),(f,r); return r
    def err(self,code,*f,**k):
        r=self(*f,**k); assert r.startswith('ERR\terror='+code+'\t') or r.startswith('ERR\terror='+code+'\n'),(code,f,r); return r
    def path(self,p): return self.root+p
    def read(self,p): return open(self.path(p),'rb').read()
    def write(self,p,b): open(self.path(p),'wb').write(b)
    def owner(self,p):
        r=self.ok('SAVE_OWNER','info',p); return dict(x.split('=',1) for x in r.strip().split('\t')[1:])
    def put(self,src,dest,*key):
        size=lambda p:str(os.path.getsize(self.path(p)))
        return ('SAVE_PUT',src,dest,size(src),*((*key,size(key[0])) if key else ()))
    def rows(self,u,kind='savedata_prospero'):
        db=sqlite3.connect(self.path(f'/system_data/{kind}/{u}/db/user/savedata.db'))
        try: return db.execute('select title_id,dir_name from savedata').fetchall()
        finally: db.close()
    def close(self):
        if self.p.poll() is None: self.p.kill()
        self.p.wait(); self.dir.cleanup()

def same_second_change():
    'Game lưu trong đúng giây save đang mở: bản mới của game phải còn, bản sửa được giữ riêng'
    h=yield
    h.ok('SAVE_OPEN',S1,'rw'); h.write(MOUNT+'/progress.dat',b'edited'); st=os.stat(h.path(S1)); d=bytearray(h.read(S1)); d[0x2000]^=0xff; h.write(S1,d); os.utime(h.path(S1),ns=(st.st_atime_ns,st.st_mtime_ns))
    h.err('save_changed','SAVE_CLOSE'); assert h.read(S1)==bytes(d) and os.listdir(h.path(OPEN))==[KEPT]
    j=h.ok('JUNK'); assert 'kind=unsaved' in j and 'kind=temp' not in j
    h.err('not_allowed','JUNK_DELETE','temp',OPEN+'/'+KEPT); h.ok('JUNK_DELETE','unsaved',OPEN+'/'+KEPT); assert not os.listdir(h.path(OPEN))

def owner_all_or_nothing():
    'Đổi chủ hỏng ở bước cuối: save nguyên vẹn; làm lại thì được và máy có đúng một dòng'
    h=yield
    h.ok('ACCOUNT',U2,'auto'); before=h.read(S2); db=h.path(f'/system_data/savedata_prospero/{U2}/db/user/savedata.db'); os.rename(db,db+'.x')
    h.err('database','SAVE_OWNER','set',S2); assert h.read(S2)==before
    os.rename(db+'.x',db); h.ok('SAVE_OWNER','set',S2); assert h.owner(S2)['user']==U2 and h.owner(S2)['account']!='1111111111111111' and h.rows(U2)==[('PPSA01234','SLOT0')]
    h.err('wrong_user','SAVE_OWNER','set',S1,'1111111111111111',U2)
    h.write(HOME+'/inbox/moved',h.read(S1)); h.ok(*h.put(HOME+'/inbox/moved',S1[:-1]+'1')); before=h.read(S1[:-1]+'1'); h.err('name_mismatch','SAVE_OWNER','set',S1[:-1]+'1'); assert h.read(S1[:-1]+'1')==before and ('PPSA01234','SLOT0') not in h.rows(U1)
    assert not [x for x in os.listdir(h.path(HOME)) if x.startswith('owner_')]

def running_game():
    'Game đang chạy: không sửa, không đặt đè, không đổi chủ, không gỡ'
    h=yield {'PSVH_LAUNCH_MS':'700'}
    t=threading.Thread(target=lambda:h.ok('LAUNCH','PPSA01234')); t.start(); time.sleep(.25)
    h.err('running','UNINSTALL','app','PPSA01234'); t.join(); assert 'version=01.004.000' in h.ok('TITLE','PPSA01234') and 'base=' in h.ok('TITLE','PPSA01234')
    h.err('running','SAVE_OPEN',S1,'rw'); h.ok('SAVE_OPEN',S1,'ro'); h.ok('SAVE_CLOSE'); h.write(HOME+'/inbox/a',h.read(S1)); h.err('running',*h.put(HOME+'/inbox/a',S1)); h.err('running','SAVE_OWNER','set',S1)
    h.ok('CLOSE'); h.ok('SAVE_OPEN',S1,'rw'); h.write(MOUNT+'/progress.dat',b'x'); h.ok('LAUNCH','PPSA01234'); before=h.read(S1); h.err('running','SAVE_CLOSE'); assert h.read(S1)==before
    h.ok('SAVE_CLOSE','discard'); assert h.read(S1)==before and 'open=0' in h.ok('SAVE_STATUS'); h.ok('CLOSE'); assert 'gone=1' in h.ok('UNINSTALL','app','PPSA01234')

def account_rolls_back():
    'Kích hoạt tài khoản hỏng giữa chừng: người dùng vẫn như cũ'
    for step in ('type','flags'):
        h=yield {'PSVH_FAIL_REG':step}
        h.err('registry','ACCOUNT',U2,'auto'); assert f'uid={U2}\tname=Player 2\taccount=0000000000000000' in h.ok('USERS')

def broken_listener():
    'accept hỏng sau chế độ nghỉ: cổng nghe tự mở lại'
    h=yield
    open(h.path('/accept-broken'),'w').close()
    try: h('HELLO',timeout=1.5); assert False,'accept should fail'
    except (OSError,AssertionError) as e: assert not isinstance(e,AssertionError),e
    for _ in range(80):
        if 'reopening' in open(h.path(HOME+'/helper.log')).read(): break
        time.sleep(.1)
    else: assert False,'listener not reopened'
    os.unlink(h.path('/accept-broken')); time.sleep(.6); h.ok('HELLO')

def died_while_writing():
    'Helper tắt đúng lúc ghi lại save: save cũ còn nguyên, bản sửa được giữ, tệp tạm được dọn'
    h=yield {'PSVH_DIE_AT':'rename'}
    before=h.read(S1); h.ok('SAVE_OPEN',S1,'rw'); h.write(MOUNT+'/progress.dat',b'edited')
    try: h('SAVE_CLOSE')
    except OSError: pass
    assert h.p.wait(5)==9 and h.read(S1)==before and os.path.exists(h.path(S1+'.psvh-tmp')); h.start()
    assert os.listdir(h.path(OPEN))==[KEPT]; r=h.ok('SAVES',U1); assert 'psvh-tmp' not in r and not os.path.exists(h.path(S1+'.psvh-tmp'))
    h.ok('SAVE_OPEN',S1,'ro'); h.p.kill(); h.p.wait(); h.start(); h.ok('SAVE_OPEN',S1,'ro'); h.ok('SAVE_CLOSE'); assert os.listdir(h.path(OPEN))==[KEPT] and not os.listdir(h.path(HOME+'/save_view'))

def write_back_retry():
    'Ghi lại hỏng một lần: báo còn nợ, đóng lại thì xong; xem rồi chuyển sang sửa cũng ghi được'
    h=yield
    folder=os.path.dirname(h.path(S1)); h.ok('SAVE_OPEN',S1,'ro'); assert 'read_only=0' in h.ok('SAVE_OPEN',S1,'rw'); assert 'read_only=0' in h.ok('SAVE_OPEN',S1,'ro'); h.write(MOUNT+'/progress.dat',b'edited')
    os.chmod(folder,0o555); h.err('save_write_failed','SAVE_CLOSE'); s=h.ok('SAVE_STATUS'); assert 'open=0\tpending=1' in s; h.err('save_open','STOP'); os.chmod(folder,0o755)
    assert 'written=1' in h.ok('SAVE_CLOSE') and b'edited' in h.read(S1) and s!=h.ok('SAVE_STATUS'); h.ok('SAVE_OPEN',S1,'rw'); assert 'written=0' in h.ok('SAVE_CLOSE')
    h.write(HOME+'/inbox/r',h.read(S1)); h.ok('SAVE_OPEN',HOME+'/inbox/r','rw'); h.err('save_open',*h.put(HOME+'/inbox/r',S1)); h.ok('SAVE_CLOSE'); h.ok(*h.put(HOME+'/inbox/r',S1))

def cleanup_rules():
    'Dọn dẹp: chỉ xoá thứ đã tìm ra; game trên ổ đang rút không bị coi là đã gỡ; tệp đang tải lên không bị xoá'
    h=yield
    old=lambda p:os.utime(h.path(p),(1e9,1e9)); os.symlink(h.path('/user/app/PPSA01234'),h.path('/data/games/link')); os.makedirs(h.path('/mnt/usb0/._mine')); h.write('/mnt/usb0/._mine/keep.txt',b'x'); h.write('/data/games/uploading.pkg',b'x'); old('/data/games/Old Game.pkg'); old('/mnt/usb0/dump/Big.pkg'); old('/user/app/PPSA01234/app.pkg')
    h.write(HOME+'/inbox/new',b'x'); h.write(HOME+'/inbox/old',b'x'); os.utime(h.path(HOME+'/inbox/old'),(1e9,1e9)); j=h.ok('JUNK')
    assert 'PPSA09999' in j and 'CUSA00999' not in j and 'inbox/old' in j and 'inbox/new' not in j and 'keep.pkg' not in j and 'uploading' not in j and 'link' not in j
    h.err('uploading','JUNK_DELETE','pkg','/data/games/uploading.pkg'); h.err('not_allowed','JUNK_DELETE','pkg','/data/games/link/app.pkg')
    for k,p in [('patch','/user/patch/CUSA00999/patch.pkg'),('patch','/user/patch/PPSA01234/patch.pkg'),('temp',HOME+'/inbox/new'),('pkg','/data/homebrew/keep.pkg'),('pkg','/data/games/../../user/app/PPSA01234/app.pkg'),('pkg','/data/etaHEN/config.ini'),('unsaved',S1),('download','/user/download/PPSA01234/download0.dat'),('temp',HOME+'/helper.log'),('system','/user')]: h.err('not_allowed','JUNK_DELETE',k,p)
    os.rename(h.path('/system_data/priv/mms/app.db'),h.path('/x.db')); assert 'PPSA09999' not in h.ok('JUNK'); os.rename(h.path('/x.db'),h.path('/system_data/priv/mms/app.db'))
    task=h.path('/user/bgft/task/00000001'); os.makedirs(task)
    for body in (b'\0\1http://x/Old Game.pkg\0',b'http://x/Old%20Game.pkg',b'z'*65530+b'Old Game.pkg'): open(task+'/d0.pdb','wb').write(body); h.err('busy','JUNK_DELETE','pkg','/data/games/Old Game.pkg')
    open(task+'/d0.pdb','wb').write(b'other'); h.ok('JUNK_DELETE','pkg','/data/games/Old Game.pkg')
    h.ok('JUNK_DELETE','temp',HOME+'/inbox/old'); h.ok('JUNK_DELETE','patch','/user/patch/PPSA09999/patch.pkg'); h.ok('JUNK_DELETE','system','/mnt/usb0'); assert h.ok('JUNK').count('JUNK\t')==1 and os.path.exists(h.path('/mnt/usb0/dump/Big.pkg')) and os.path.exists(h.path('/mnt/usb0/._mine/keep.txt')) and not os.path.exists(h.path('/mnt/usb0/.DS_Store'))

def save_list():
    'Danh sách save: game đã gỡ vẫn có tên ghi trong save và ảnh; chép cho người dùng chưa kích hoạt thì ghi mã 0, thêm dòng và ảnh'
    h=yield
    r=[l for l in h.ok('SAVES',U1).splitlines() if 'PPSA04444' in l][0]; assert 'name=\t' in r and 'label=Harbor Lights' in r and r.endswith('/PPSA04444/SAVEDATA0_icon0.png'),r
    h.write(HOME+'/inbox/c',h.read(f'/user/home/{U1}/savedata_prospero/PPSA04444/sdimg_SAVEDATA0')); to=f'/user/home/{U2}/savedata_prospero/PPSA04444/sdimg_SAVEDATA0'; h.ok(*h.put(HOME+'/inbox/c',to)); r=h.ok('SAVE_OWNER','set',to)
    assert 'account=0000000000000000\tuser='+U2 in r and 'database=added' in r and os.path.exists(h.path(f'/user/home/{U2}/savedata_prospero_meta/user/PPSA04444/SAVEDATA0_icon0.png')),r

def second_app():
    'Ứng dụng nghe nhạc chạy cùng game: game vẫn được nhận ra; máy không cho biết thì từ chối ghi'
    h=yield {'PSVH_MUSIC':'1'}
    h.ok('LAUNCH','PPSA01234'); assert 'running=PPSA01234' in h.ok('INFO'); h.err('running','SAVE_OPEN',S1,'rw'); h.err('running','UNINSTALL','app','PPSA01234'); h.ok('CLOSE'); assert 'running=PPSA01650' in h.ok('INFO'); h.ok('SAVE_OPEN',S1,'rw'); h.ok('SAVE_CLOSE')
    h=yield {'PSVH_NO_APPS':'1'}
    h.err('running','SAVE_OPEN',S1,'rw'); h.err('running','UNINSTALL','app','PPSA01234'); h.ok('SAVE_OPEN',S1,'ro'); h.ok('SAVE_CLOSE'); assert 'running=\t' in h.ok('INFO')+'\t'

def game_starts_meanwhile():
    'Game được mở đúng lúc đang thay save: save của game đang chạy không bị thay'
    h=yield {'PSVH_LAUNCH_MS':'900'}
    before=h.read(S1); h.write(HOME+'/inbox/a',before[:-1]+b'!'); t=threading.Thread(target=lambda:h.ok('LAUNCH','PPSA01234')); t.start(); time.sleep(.3); h.err('running',*h.put(HOME+'/inbox/a',S1)); t.join(); assert h.read(S1)==before and not [f for f in os.listdir(os.path.dirname(h.path(S1))) if f.endswith('-tmp')]
    h.ok('CLOSE'); h.ok(*h.put(HOME+'/inbox/a',S1)); assert h.read(S1)!=before

def cut_uploads():
    'Tệp tải lên bị cụt, sai loại, thiếu khoá: save cũ còn nguyên'
    h=yield
    before,k=h.read(S1),h.read(K4); I=HOME+'/inbox/'
    h.write(I+'cut',before[:100000]); h.err('cut_upload','SAVE_PUT',I+'cut',S1,str(len(before))); h.write(I+'cut',b''); h.err('cut_upload','SAVE_PUT',I+'cut',S1,'0'); h.write(I+'cut',b'hello'*999); h.err('not_a_save',*h.put(I+'cut',S1))
    h.write(I+'g',h.read(P4)); h.write(I+'g.bin',b'k'*96); h.err('not_a_save',*h.put(I+'g',S1)); h.err('key_missing',*h.put(I+'g',P4)); h.err('bad_path',*h.put(I+'g.bin',K4)); h.err('key_missing','SAVE_PUT',I+'g',P4,str(len(h.read(P4))),I+'g.bin',K4+'x','96')
    assert h.read(S1)==before and h.read(K4)==k; h.ok('SAVE_OPEN',P4,'rw'); h.err('save_open',*h.put(I+'g',P4,I+'g.bin',K4)); h.ok('SAVE_CLOSE'); h.ok(*h.put(I+'g',P4,I+'g.bin',K4)); assert h.read(K4)==b'k'*96 and not os.path.exists(h.path(I+'g'))

def ps4_pair_interrupted():
    'Lượt thay cặp ảnh + khoá PS4 đứt ở bất kỳ bước nào: luôn còn một cặp trọn vẹn'
    h=yield
    old,new=(b'1'*4000,b'a'*96),(b'2'*4000,b'b'*96); ip,kp=h.path(P4),h.path(K4); I,K=ip+'.psvh-old',kp+'.psvh-old'
    def state(**f):
        for x in (ip,kp,I,K):
            if os.path.exists(x): os.unlink(x)
        for x,b in f.items(): open({'i':ip,'k':kp,'oi':I,'ok':K}[x],'wb').write(b)
        r=[l for l in h.ok('SAVES',U1).splitlines() if 'CUSA00123' in l]; assert len(r)==1 and 'count=1\tparts=GAME' in r[0] and not os.path.exists(I) and not os.path.exists(K),(f.keys(),r); return open(ip,'rb').read(),open(kp,'rb').read()
    assert state(oi=old[0],k=old[1])==old and state(oi=old[0],ok=old[1])==old and state(oi=old[0],ok=old[1],k=new[1])==old and state(oi=old[0],ok=old[1],k=new[1],i=new[0])==new and state(ok=old[1],k=new[1],i=new[0])==new

def ps4_owner():
    'Save PS4: đổi chủ như PS5, thêm vào danh sách riêng của PS4, ảnh trong inbox cần khoá nằm cạnh'
    h=yield
    assert h.owner(P4)['user']==U1; to,tk=P4.replace(U1,U2),K4.replace(U1,U2); I=HOME+'/inbox/'; h.write(I+'sdimg_GAME',h.read(P4)); h.err('key_missing','SAVE_OWNER','set',I+'sdimg_GAME','2222222222222222',U2); h.write(I+'GAME.bin',h.read(K4)); h.ok('SAVE_OWNER','set',I+'sdimg_GAME','2222222222222222',U2); assert h.owner(I+'sdimg_GAME')=={**h.owner(P4),'account':'2222222222222222','user':U2}
    h.ok(*h.put(I+'sdimg_GAME',to,I+'GAME.bin',tk)); r=h.ok('SAVE_OWNER','set',to); assert 'database=added' in r and h.owner(to)['account']=='0'*16 and h.rows(U2,'savedata')==[('CUSA00123','GAME')] and h.rows(U2)==[]; assert 'rows=1' in h.ok('SAVE_OWNER','forget',to)

def owner_interrupted():
    'Helper tắt giữa lúc đổi chủ: save thật là bản cũ hoặc bản mới đã ghi nhận đủ, không bao giờ mất'
    h=yield
    before=h.read(S1); H=h.path(HOME); w=lambda n,b:open(H+'/'+n,'wb').write(b); new=before[:-1]+b'!'
    for now,want,kept in ((new,before,0),(before,before,0),(before[:-1]+b'?',before[:-1]+b'?',1)):
        h.p.kill(); h.p.wait(); w('owner_undo',before); w('owner_work',new); w('owner_save',S1.encode()); h.write(S1,now); h.start(); d=os.listdir(h.path(OPEN)) if os.path.isdir(h.path(OPEN)) else []
        assert h.read(S1)==want and len(d)==kept and not [x for x in os.listdir(H) if x.startswith('owner_')],(kept,d)

def lists_and_late_files():
    'Game có 150 phần save: danh sách đủ cả; tệp tải lên sau khi đóng save bị từ chối; không sửa gì thì không ghi'
    h=yield
    b=h.read(S1); folder=S1.rsplit('/',1)[0]
    for i in range(150): h.write(f'{folder}/sdimg_a-rather-long-slot-name-{i:03}',b[:2000]+b'\0'*200)
    r=[l for l in h.ok('SAVES',U1).splitlines() if 'PPSA01234' in l][0]; parts=[x for x in r.split('\t') if x.startswith('parts=')][0][6:].split('|'); assert len(parts)==152==len(set(parts)) and 'count=152' in r
    ino=os.stat(h.path(S1)).st_ino; h.ok('SAVE_OPEN',S1,'rw'); time.sleep(1.1); assert 'written=0' in h.ok('SAVE_CLOSE') and os.stat(h.path(S1)).st_ino==ino
    f=ftplib.FTP(); f.connect('127.0.0.1',h.port+1,timeout=5); f.login()
    try: f.storbinary('STOR '+MOUNT+'/late.dat',io.BytesIO(b'x')); assert False,'late upload accepted'
    except ftplib.error_perm: pass

def web_page_to_ftp():
    'Yêu cầu HTTP tới cổng FTP bị ngắt trước khi dòng nào thành lệnh; KILL chỉ đóng phiên của nó'
    h=yield
    s=socket.create_connection(('127.0.0.1',h.port+1),timeout=3); s.sendall(b'POST / HTTP/1.1\r\nHost: x\r\n\r\nDELE /data/games/Old Game.pkg\r\n'); time.sleep(.5); s.close(); assert os.path.exists(h.path('/data/games/Old Game.pkg'))
    s=socket.create_connection(('127.0.0.1',h.port+1),timeout=3); s.recv(400); s.sendall(b'KILL\r\n'); time.sleep(.4); h.ok('HELLO'); assert h.p.poll() is None

def stop_waits():
    'STOP giữa lúc mở game: đợi lệnh đó xong rồi mới thoát'
    h=yield {'PSVH_LAUNCH_MS':'900'}
    r=[]; t=threading.Thread(target=lambda:r.append(h('LAUNCH','PPSA01234'))); t.start(); time.sleep(.3); h.ok('STOP'); t.join(); assert r[0].startswith('OK') and h.p.wait(8)==0

def strict_numbers():
    'Số viết sai bị từ chối thay vì hiểu thành số khác'
    h=yield
    for f in (('ACCOUNT',U2,'0x4f1c0a77d2e6b9'),('ACCOUNT',U2,'-000000000000001'),('ACCOUNT','2b3c4d5','auto'),('SAVES','zzzz'),('REACH','80x'),('INSTALL','http://127.0.0.1:80@10.0.0.9/x.pkg','a','','1')): assert h(*f).startswith('ERR'),f
    h.err('bad_value','FAN','50xyz'); h.err('bad_value','FAN','44'); h.err('bad_value','FAN','70'); h.ok('FAN','60'); h.p.kill(); h.p.wait(); h.start(); assert 'fan_default=69' in h.ok('INFO'); h.ok('FAN','default'); assert 'fan_target=69' in h.ok('INFO')

def garbage():
    'Kết nối hỏng, lệnh rác, quá nhiều kết nối: helper vẫn trả lời'
    h=yield
    for b in (b'',b'\n',b'\0\1\2\n',b'HEL',os.urandom(9000)+b'\n',b'SAVE_OPEN\n',b'TITLE\t../../etc\n',b'INSTALL\thttp://10.0.0.1/x.pkg\ta\t\t1\n',b'%\t%%\t%zz\n'):
        s=socket.create_connection(('127.0.0.1',h.port)); s.sendall(b); s.close()
    idle=[socket.create_connection(('127.0.0.1',h.port)) for _ in range(30)]; time.sleep(.3); r=[]
    for s in idle:
        s.settimeout(.05)
        try: r.append(s.recv(99))
        except OSError: pass
    assert any(b'too_many' in x for x in r); [s.close() for s in idle]; time.sleep(.3); h.ok('HELLO'); f=ftplib.FTP(); f.connect('127.0.0.1',h.port+1,timeout=5); f.login(); f.storbinary('STOR /data/t.bin',io.BytesIO(b'abc'*999)); b=io.BytesIO(); f.retrbinary('RETR /data/t.bin',b.write); assert b.getvalue()==b'abc'*999; f.close(); h.ok('STOP'); assert h.p.wait(5)==0

def newer_takes_over():
    'Mở hai helper: bản mới thay bản cũ, bản cũ hơn hoặc đúng bản đó thì thôi, đang mở save thì không bị thay'
    def second(h,version,seconds=8):
        q=subprocess.Popen([binary],env={**os.environ,'PSVH_ROOT':h.root,'PSVH_PORT':str(h.port),'PSVH_FTP_PORT':str(h.port+1),'PSVH_VERSION_AS':version},stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        try: q.wait(1)
        except subprocess.TimeoutExpired: pass
        return q
    h=yield {'PSVH_VERSION_AS':'1.0.0-test9'}
    for v in ('1.0.0-test8','0.9.9','1.0.0-test9','3.5.0-test14','4.0.0'): assert second(h,v).wait(8)==0 and h.p.poll() is None and 'version=1.0.0-test9\t' in h.ok('HELLO'),v
    h.ok('SAVE_OPEN',S1,'rw'); assert second(h,'1.0.0').wait(8)==0 and h.p.poll() is None and 'open=1' in h.ok('SAVE_STATUS'); h.ok('SAVE_CLOSE')
    threading.Thread(target=h.p.wait,daemon=True).start(); q=second(h,'1.0.0-test10')
    try:
        assert q.poll() is None and h.p.wait(5)==0 and 'version=1.0.0-test10\t' in h.ok('HELLO'); f=ftplib.FTP(); f.connect('127.0.0.1',h.port+1,timeout=5); f.login(); f.quit()
        log=open(h.path(HOME+'/helper.log'),errors='replace').read(); assert log.index('taking over from 1.0.0-test9')<log.rindex('helper: stopped')<len(log)
    finally: q.kill(); q.wait()

def own_number_beats_app_number():
    'Bản thử cũ mang số của ứng dụng (3.5.0-test14, 4.0.0) phải nhường cho helper 1.0.0'
    h=yield {'PSVH_VERSION_AS':'3.5.0-test14'}
    threading.Thread(target=h.p.wait,daemon=True).start()
    q=subprocess.Popen([binary],env={**os.environ,'PSVH_ROOT':h.root,'PSVH_PORT':str(h.port),'PSVH_FTP_PORT':str(h.port+1),'PSVH_VERSION_AS':'1.0.0'},stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    try:
        for _ in range(60):
            if h.p.poll() is not None: break
            time.sleep(.1)
        time.sleep(.5); assert h.p.poll()==0 and q.poll() is None and 'version=1.0.0\t' in h.ok('HELLO')
    finally: q.kill(); q.wait()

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
tests=[same_second_change,owner_all_or_nothing,running_game,account_rolls_back,broken_listener,died_while_writing,write_back_retry,cleanup_rules,save_list,second_app,game_starts_meanwhile,cut_uploads,ps4_pair_interrupted,ps4_owner,owner_interrupted,lists_and_late_files,web_page_to_ftp,stop_waits,strict_numbers,garbage,newer_takes_over,own_number_beats_app_number]
only=sys.argv[2:]; tests=[t for t in tests if not only or t.__name__ in only]
from concurrent.futures import ThreadPoolExecutor
with ThreadPoolExecutor(8) as pool: list(pool.map(run,tests))
print('FAILED: '+', '.join(failures) if failures else f'{len(tests)} tests passed'); sys.exit(bool(failures))
