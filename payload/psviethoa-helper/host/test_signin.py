"""Đăng nhập PSN giả trên máy giả (make test). Các giá trị mong đợi là những gì np-fake-signin ghi trên PS5, đọc từ mã máy của bản 1.5.

SPDX-License-Identifier: GPL-3.0-or-later"""
from freeports import free_ports
import hashlib,os,random,socket,struct,subprocess,sys,tempfile,threading,time
here=os.path.dirname(os.path.abspath(__file__)); binary=sys.argv[1] if len(sys.argv)>1 else os.path.join(here,'../build/host/psviethoa-helper-host')
U1,U2,HOME='1a2b3c4d','2b3c4d5e','/data/psviethoa/helper'; ACCOUNT='4f1c0a77d2e6b913'; KEEP=HOME+'/signin/'; SENT=HOME+'/inbox/session.dat'; PRIV='/system_data/priv/home/'
MAIL='{0}@a8.{1}.np.playstation.net'; HASH='c671869772769bf7c63617e7c1110e6acc48b4ff06af1eddcebf7372e6ffb7ed'
# mục: (chỗ trong config.dat, bề rộng, giá trị)
STR={125830656:(0x108,65,MAIL),125874188:(0x1AD,17,'{0}'),125874183:(0x177,17,'np'),125874190:(0x1BE,3,'{1}'),125874191:(0x1C1,6,'{2}'),125874192:(0x1C7,36,'{3}'),125874189:(0x1100,65,MAIL),125874193:(0x1141,11,'1983-04-12'),125874195:(0x114C,65,HASH)}
INT={125830144:(0x48,0),125831424:(0x4C,943),125831168:(0x50,6),125832960:(0x5C,2),125874194:(0x1F4,38),125874185:(0x1F8,2),125874186:(0x1FC,0),125830912:(0xA4,-1537),125831936:(0xB4,136),125832704:(0xD0,-1),125882625:(0xD4,2),125854723:(0xDC,51),125833216:(0xF4,-1)}
AUTO,ONLINE,DAY,ADDRESS=125830144,125874188,125874193,125830656
SESSION=bytearray(1200); SESSION[0]=SESSION[0x488]=1; SESSION[0x44:0x84]=b'T'*64; SESSION[0x490:]=b'0123456789ABCDEF'*2; SESSION=bytes(SESSION); assert len(SESSION)==1200; SUM=hashlib.sha256(SESSION).hexdigest()
ports=free_ports(); lock=threading.Lock(); failures=[]

class Helper:
    def __init__(self,config=16384,**env):
        with lock: self.port=next(ports)
        self.dir=tempfile.TemporaryDirectory(prefix='psvh-signin-'); self.root=self.dir.name; self.env=env; rnd=random.Random(7)
        subprocess.run([sys.executable,os.path.join(here,'fixture.py'),self.root],check=True)
        for d in (HOME+'/inbox','/sim/reg',PRIV+U1,PRIV+U2): os.makedirs(self.root+d,exist_ok=True)
        self.write(HOME+'/page.json',b'{"tile":false,"lan":false}\n'); self.config={u:rnd.randbytes(config) for u in (U1,U2)}
        for u in (U1,U2):
            if config: self.write(PRIV+u+'/config.dat',self.config[u])
        for slot in (1,2):
            for k in STR: self.reg(k,slot,'np' if k==125874183 else '')
            for k in INT: self.reg(k,slot,k%7*slot)
        os.unlink(self.path(f'/sim/reg/{AUTO}')); self.write(f'/sim/reg/{AUTO}.locked',b'') # như nhiều máy thật: không cho đọc, không cho ghi
        self.start()
    def start(self,**more):
        self.p=subprocess.Popen([binary],env={**os.environ,'PSVH_ROOT':self.root,'PSVH_PORT':str(self.port),'PSVH_FTP_PORT':str(self.port+1),'PSVH_SESSION_HASH':SUM,**self.env,**more},stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        for _ in range(200):
            try: self('HELLO'); return
            except OSError: time.sleep(.02)
        raise RuntimeError('helper not up')
    def again(self,**more):
        'Helper bị thay hoặc chạy lại; máy không khởi động lại'
        if self.p.poll() is None: self.p.kill()
        self.p.wait(); self.start(**more)
    def reg(self,key,slot=1,value=None):
        p=self.path(f'/sim/reg/{key+(slot-1)*65536}')
        if value is None: return open(p).read() if os.path.exists(p) else None
        open(p,'w').write(str(value))
    def __call__(self,*fields):
        with socket.create_connection(('127.0.0.1',self.port),timeout=45) as s:
            s.sendall(('\t'.join(fields)+'\n').encode()); data=b''
            while (b:=s.recv(65536)): data+=b
        return data.decode()
    def ok(self,*f): r=self(*f); assert r.startswith('OK'),(f,r); return dict(x.split('=',1) for x in r.strip().split('\t')[1:])
    def err(self,code,*f): r=self(*f); assert r.startswith('ERR\terror='+code+'\t'),(code,f,r); return r
    def path(self,p): return self.root+p
    def read(self,p): return open(self.path(p),'rb').read()
    def write(self,p,b): os.makedirs(os.path.dirname(self.path(p)),exist_ok=True); open(self.path(p),'wb').write(b)
    def there(self,p): return os.path.exists(self.path(p))
    def remove(self,p): os.unlink(self.path(p))
    def on(self,uid=U1): self.write(SENT,SESSION); return self.ok('SIGNIN',uid,'on',SENT)
    def on_err(self,code,uid=U1,session=SESSION): self.write(SENT,session); r=self.err(code,'SIGNIN',uid,'on',SENT); assert not self.there(SENT); return r
    def undo(self,uid=U1): return self.ok('SIGNIN',uid,'undo')
    def state(self,uid=U1): return self.ok('SIGNIN',uid)['state']
    def mark(self,uid=U1,**change):
        'Dấu: việc, đang dùng, giờ khởi động, máy chạy được bao lâu, lượt chạy của helper, tổng kiểm của auth.dat, online ID'
        names=('what','live','boot','uptime','run','auth','id'); w=dict(zip(names,self.read(KEEP+uid+'.run').decode().split())); w.update({k:str(v(int(w[k])) if callable(v) else v) for k,v in change.items()})
        if change: self.write(KEEP+uid+'.run',(' '.join(w[n] for n in names)+'\n').encode())
        return w
    def reboot(self,uid=U1): self.mark(uid,boot=lambda v:v-9000,run=1)
    def console(self):
        'Registry và thư mục riêng của mọi người dùng'
        r={}
        for base in ('/sim/reg',PRIV):
            for d,_,fs in os.walk(self.path(base)):
                for f in fs: p=os.path.join(d,f); r[p[len(self.root):].replace('//','/')]=open(p,'rb').read()
        return r
    def same(self,was): now=self.console(); d=[k for k in {*was,*now} if was.get(k)!=now.get(k)]; assert not d,d
    def real(self,slot=1,uid=U1):
        'Người này có tài khoản PSN thật'
        self.reg(ONLINE,slot,'RealName'); self.reg(DAY,slot,'1999-02-03'); self.reg(ADDRESS,slot,'someone@example.com'); self.reg(125874195,slot,'a'*64)
        self.write(PRIV+uid+'/np/auth.dat',b'real session')
    def close(self):
        if self.p.poll() is None: self.p.kill()
        self.p.wait(); self.dir.cleanup()

NONE=lambda uid=U1,**m: {'state':'none','uid':uid,'backup':'0','linked':'0',**m}
WAITS=lambda uid=U1,**m: {'state':'restart','uid':uid,'backup':'1','linked':'0','undone':'0',**m}

def fits(h,uid,slot,name,country='us',language='en',locale='en-US',account=int(ACCOUNT,16),fresh=None):
    'Registry, config.dat và auth.dat đúng như một lượt đăng nhập; config.dat chỉ khác ở đúng các trường đó'
    want=bytearray(16384) if fresh else bytearray(h.config[uid]); w=(name,country,language,locale)
    if fresh: want[:4]=bytes.fromhex(uid)[::-1]; want[4:21]=fresh.encode().ljust(17,b'\0')
    want[0x100:0x108]=struct.pack('<Q',account)
    for k,(at,width,text) in STR.items():
        v=text.format(*w); want[at:at+width]=v.encode().ljust(width,b'\0'); assert h.reg(k,slot)==v,(k,h.reg(k,slot),v)
    for k,(at,v) in INT.items():
        want[at:at+4]=struct.pack('<i',v)
        if k!=AUTO or slot!=1: assert h.reg(k,slot)==str(v),(k,h.reg(k,slot))
    got=h.read(PRIV+uid+'/config.dat'); assert got==bytes(want),[hex(i) for i in range(len(want)) if i>=len(got) or got[i]!=want[i]][:8]; assert h.read(PRIV+uid+'/np/auth.dat')==SESSION

def whole_way():
    'Đăng nhập, khởi động lại, hoàn tác: cuối cùng từng mục và từng byte lại y như trước, không có mã tài khoản trong nhật ký'
    h=yield
    was=h.console(); assert h.ok('SIGNIN',U1)==NONE(); assert h.on()==WAITS() and not h.there(SENT); fits(h,U1,1,'PSVIETHOA'); assert oct(os.stat(h.path(KEEP+U1+'.bak')).st_mode&0o777)=='0o600'
    h.reboot(); assert h.ok('SIGNIN',U1)==NONE(state='on',backup='1'); assert h.undo()==WAITS(backup='0',undone='1'); h.same(was)
    h.reboot(); assert h.ok('SIGNIN',U1)==NONE() and not h.there(KEEP+U1+'.run'); h.err('signin_no_backup','SIGNIN',U1,'undo')
    log=h.read(HOME+'/helper.log').decode(); assert 'waits for a restart' in log and 'put back' in log and ACCOUNT not in log and 'PSVIETHOA@' not in log
    h.on(); assert h.undo()==NONE(); h.same(was) # chưa khởi động lại thì coi như chưa từng có

def when_restarted():
    'Chế độ nghỉ và helper chạy lại không phải là khởi động lại; khởi động lại ngay sau khi bật máy thì có'
    h=yield
    h.on(); h.mark(boot=lambda v:v+30000); assert h.state()=='restart' # ngủ tám tiếng, vẫn là helper đó
    h.undo(); h.on(); h.again(); assert h.state()=='restart'; h.mark(boot=lambda v:v-45,run=1); assert h.state()=='on'
    h.on(); assert h.state()=='restart'; f=h.undo(); assert f['state']=='restart' and f['undone']=='1',f # đang chạy cùng lượt trước nên hoàn tác rồi vẫn phải khởi động lại
    h.on(); h.undo(); assert h.state()=='restart'; h.reboot(); assert h.state()=='none'

def another_user():
    'Người ở ô 2, không đang dùng máy, máy tiếng Việt, tên có dấu cách: chỉ ô của họ đổi, ô và tệp của người kia nguyên từng byte'
    h=yield {'PSVH_LANG':'28'}
    a=int(h.ok('ACCOUNT',U2,'auto')['account'],16); was=h.console(); assert h.on(U2)==WAITS(U2); fits(h,U2,2,'Player_2','vn','vi','vi-VN',a)
    now=h.console(); mine={f'/sim/reg/{k+65536}' for k in {**STR,**INT}}|{PRIV+U2+'/config.dat',PRIV+U2+'/np/auth.dat'}; assert {k for k in {*was,*now} if was.get(k)!=now.get(k)}<=mine; assert h.state(U1)=='none'
    h.reboot(U2); h.undo(U2); h.same(was)

def same_name():
    'Hai người trùng tên: nhận ra ô qua mã người dùng; máy không cho đọc mã thì từ chối, không đoán'
    h=yield {'PSVH_SAME_NAME':'1'}
    h.real(1,U1); a=int(ACCOUNT,16); was=h.console(); h.on_err('signin_no_account',U2); h.same(was); assert h.state(U2)=='none' and h.state(U1)=='real'
    h=yield {'PSVH_SAME_NAME':'1','PSVH_NO_USER_ID':'1'}
    was=h.console()
    for u in (U1,U2): assert 'PSVIETHOA' in h.on_err('same_name',u); h.err('same_name','SIGNIN',u,'undo'); h.err('same_name','SIGNIN',u)
    h.same(was)
    h=yield {'PSVH_NO_USER_ID':'1'}
    was=h.console(); h.on(); fits(h,U1,1,'PSVIETHOA'); h.undo(); h.same(was)

def odd_files():
    'Chưa có config.dat, tệp rỗng, tệp quá ngắn: hoàn tác vẫn về đúng như trước'
    h=yield {'config':0}
    was=h.console(); h.on(); fits(h,U1,1,'PSVIETHOA',fresh='PSVIETHOA'); h.undo(); h.same(was)
    for auth,config in ((b'',b''),(None,b'x'*100),(b'old',b'')):
        if auth is not None: h.write(PRIV+U1+'/np/auth.dat',auth)
        h.write(PRIV+U1+'/config.dat',config); was=h.console(); h.on(); h.undo(); h.same(was)
    os.rename(h.path(PRIV+U1),h.path(PRIV+U1+'.gone')); assert h.on()['state']=='restart' and h.there(PRIV+U1+'/np/auth.dat')

def settings_changed_since():
    'Cài đặt khác trong config.dat đổi sau ngày đăng nhập thì hoàn tác giữ nguyên chúng'
    h=yield
    h.on(); h.reboot(); c=bytearray(h.read(PRIV+U1+'/config.dat')); c[0x800:0x810]=b'new settings now'; h.write(PRIV+U1+'/config.dat',bytes(c)); h.undo(); want=bytearray(h.config[U1]); want[0x800:0x810]=b'new settings now'; assert h.read(PRIV+U1+'/config.dat')==bytes(want)

def unset_items():
    'Mục máy chưa từng đặt thì sau khi hoàn tác là rỗng, không còn giá trị giả; riêng online ID không đọc được thì không làm gì'
    h=yield
    for k in (DAY,125831168,125874195): h.remove(f'/sim/reg/{k}')
    h.on(); h.undo(); assert (h.reg(DAY),h.reg(125831168),h.reg(125874195))==('','0','') and h.state()=='none'
    h.remove(f'/sim/reg/{ONLINE}'); was=h.console(); h.on_err('signin_backup'); h.same(was)

def refused_by_console():
    'Máy từ chối một mục: trả lại hết ngay, nói mục nào; mục trả không được thì nói là chưa xong và làm tiếp khi được'
    h=yield
    was=h.console(); lock=lambda k: h.write(f'/sim/reg/{k}.locked',b''); free=lambda k: h.remove(f'/sim/reg/{k}.locked')
    lock(125874185); assert '125874185: 0x800d0203' in h.on_err('signin_failed'); free(125874185); h.same(was); assert h.ok('SIGNIN',U1)==NONE()
    h.on(); h.reboot(); lock(ONLINE); assert '125874188: 0x800d0203' in h.err('signin_partly','SIGNIN',U1,'undo'); assert h.ok('SIGNIN',U1)==NONE(state='partly',backup='1'); h.err('signin_partly','SIGNIN',U1,'undo')
    free(ONLINE); assert h.undo()==WAITS(backup='0',undone='1'); h.same(was); h.reboot(); assert h.ok('SIGNIN',U1)==NONE()
    h.on(); h.reboot(); lock(ONLINE); h.err('signin_partly','SIGNIN',U1,'undo'); free(ONLINE); assert h.ok('SIGNIN',U1)==WAITS(backup='0',undone='1'); h.same(was) # chỉ mở trang cũng làm nốt

def real_account():
    'Tài khoản PSN thật đang đăng nhập thì không đụng tới, kể cả khi còn bản sao cũ; đã đăng xuất thì nói trước, và hoàn tác trả lại đúng nó'
    h=yield
    clean=h.console(); h.on(); h.reboot(); h.real(); was=h.console(); assert h.ok('SIGNIN',U1)==NONE(state='real'); assert 'for real' in h.on_err('signin_already'); h.err('signin_already','SIGNIN',U1,'undo'); h.same(was)
    h.remove(PRIV+U1+'/np/auth.dat'); was=h.console(); assert h.ok('SIGNIN',U1)==NONE(linked='1'); h.err('signin_already','SIGNIN',U1,'undo'); h.same(was)
    assert h.on()['backup']=='1' and h.there(KEEP+U1+'.old'); assert h.reg(ONLINE)=='PSVIETHOA'; h.reboot(); assert h.undo()['linked']=='1'; h.same(was)

def real_account_after_trouble():
    'Lượt trước còn dở (máy từ chối một mục) mà người dùng đã có tài khoản thật từ đó: chỉ hỏi, làm lại hay hoàn tác cũng không đụng tới nó'
    for act in (('SIGNIN',U1),('SIGNIN',U1,'undo'),('SIGNIN',U1,'on',SENT)):
        h=yield
        lock=f'/sim/reg/125833216.locked'; h.on(); h.reboot(); h.write(lock,b''); h.err('signin_partly','SIGNIN',U1,'undo'); h.remove(lock); h.reboot(); h.real(); was=h.console(); h.write(SENT,SESSION); h(*act); h.same(was); assert h.ok('SIGNIN',U1)==NONE(state='real')
        h.remove(PRIV+U1+'/np/auth.dat'); was=h.console(); assert h.ok('SIGNIN',U1)==NONE(linked='1'); h.same(was)

def real_account_looks_alike():
    'Tài khoản thật trùng ngày sinh hay còn sót mã băm của tệp mẫu vẫn là thật; đăng nhập rồi đăng xuất thật cũng không để lại dấu cũ'
    for key,value in ((DAY,'1983-04-12'),(125874195,HASH)):
        h=yield
        h.on(); h.reboot(); h.real(); h.reg(key,1,value); was=h.console(); assert h.ok('SIGNIN',U1)==NONE(state='real'); h.on_err('signin_already'); h.err('signin_already','SIGNIN',U1,'undo'); h.same(was)
    for restarted in (False,True):
        h=yield
        h.on(); restarted and h.reboot(); h.real(); h.remove(PRIV+U1+'/np/auth.dat'); was=h.console(); assert h.ok('SIGNIN',U1)==NONE(linked='1'); assert h.on()==WAITS(); assert h.undo()==NONE(linked='1'); h.same(was)

def real_account_named_like_the_user():
    'Tài khoản thật có online ID trùng tên trên máy, đã đăng xuất: không còn auth.dat để so, vẫn phải nhận ra'
    for partly in (False,True):
        for act in (('SIGNIN',U1),('SIGNIN',U1,'undo')):
            h=yield
            h.on(); h.reboot()
            if partly: lock='/sim/reg/125833216.locked'; h.write(lock,b''); h.err('signin_partly','SIGNIN',U1,'undo'); h.remove(lock); h.reboot()
            h.real(); h.reg(ONLINE,1,'PSVIETHOA'); h.remove(PRIV+U1+'/np/auth.dat') if h.there(PRIV+U1+'/np/auth.dat') else None; was=h.console(); h(*act); h.same(was); assert h.ok('SIGNIN',U1)==NONE(linked='1'); h.same(was)

def refusals(which):
    h=yield
    was=h.console(); worst=0
    for step in range(1,32):
        if which: h.on(); h.reboot()
        h.again(PSVH_FAIL_STEP=str(step)); h.write(SENT,SESSION); r=h('SIGNIN',U1,'undo') if which else h('SIGNIN',U1,'on',SENT)
        if not which and r.startswith('ERR'): assert 'signin_partly' not in r,(step,r); h.same(was) # trả lại ngay, không đợi lần hỏi sau
        h.again(); f=h.ok('SIGNIN',U1)
        if r.startswith('OK'):
            if f['state'] in ('on','restart') and f.get('undone')!='1': assert not which,(step,r,f); h.undo()
        else: worst=step; assert f['state']!='partly' and (which or f['state']=='none'),(step,r,f)
        if f['state']=='on': h.undo()
        h.same(was)
        if h.there(KEEP+U1+'.run'): h.reboot()
        assert h.ok('SIGNIN',U1)==NONE(),(step,r); h.same(was)
    assert worst>=(1 if which else 25),worst

def one_refusal_while_signing_in():
    'Đúng một bước bất kỳ bị từ chối khi đăng nhập: hoặc vẫn xong, hoặc mọi thứ về như trước ngay lúc đó'
    yield from refusals(0)

def one_refusal_while_undoing():
    'Đúng một bước bất kỳ bị từ chối khi hoàn tác: lần hỏi sau làm nốt'
    yield from refusals(1)

def disk_fills_up():
    'Ổ của PS5 đầy từ một lúc nào đó khi đang đăng nhập: hoặc xong, hoặc mọi thứ về như trước ngay lúc đó'
    h=yield
    was=h.console(); seen=set()
    for step in range(1,6):
        h.again(PSVH_FULL_STEP=str(step)); h.write(SENT,SESSION); r=h('SIGNIN',U1,'on',SENT); seen.add(r.split('\t')[0]+r.split('\t')[1])
        if r.startswith('ERR'): h.same(was)
        h.again()
        if r.startswith('OK'): h.undo()
        h.same(was); assert h.ok('SIGNIN',U1)==NONE(),(step,r)
    assert seen=={'ERRerror=signin_backup','ERRerror=signin_failed','OKstate=restart'},seen

def console_changed_things():
    'PS5 tự đổi mục "tự đăng nhập" sau đó: hoàn tác không kẹt ở mục helper không được ghi'
    h=yield
    was=h.console(); h.on(); h.reboot(); h.reg(AUTO,1,1); assert h.undo()==WAITS(backup='0',undone='1'); h.remove(f'/sim/reg/{AUTO}'); h.same(was)

def no_room_for_notes():
    'Không ghi được dấu thì không bắt đầu: không đổi gì, lần sau làm được'
    h=yield
    clean=h.console(); h.on(); h.reboot(); was=h.console(); os.chmod(h.path(KEEP),0o500); h.err('signin_backup','SIGNIN',U1,'undo'); h.on_err('signin_backup'); h.same(was); os.chmod(h.path(KEEP),0o700); assert h.state()=='on'; h.undo(); h.same(clean)
    h.reboot(); h.state(); os.chmod(h.path(KEEP),0o500); h.on_err('signin_backup'); os.chmod(h.path(KEEP),0o700); h.same(clean); assert h.ok('SIGNIN',U1)==NONE()

def orphan_copy():
    'Bản sao còn lại mà chưa từng đổi gì (mất điện ngay sau khi giữ nó) thì không bao giờ được dùng lại'
    h=yield
    h.on(); bak=h.read(KEEP+U1+'.bak'); h.undo(); h.write(KEEP+U1+'.bak',bak); c=bytearray(h.read(PRIV+U1+'/config.dat')); c[0x100:0x108]=b'NEW ID !'; h.write(PRIV+U1+'/config.dat',bytes(c)); was=h.console()
    assert h.ok('SIGNIN',U1)==NONE(); h.on(); h.undo(); h.same(was)

def other_tool():
    'Đăng nhập giả do công cụ khác làm: nhận ra, không có gì để hoàn tác, không ghi đè'
    h=yield
    h.write(PRIV+U1+'/np/auth.dat',b'x'); h.reg(ONLINE,1,'Someone'); h.reg(DAY,1,'1983-04-12'); h.reg(125874195,1,HASH); was=h.console(); assert h.ok('SIGNIN',U1)==NONE(state='on'); assert 'another tool' in h.on_err('signin_already'); h.same(was)

def refuses():
    'Không có mã tài khoản, người lạ, tệp sai, tệp ngoài inbox, ống FIFO: không đổi gì, không treo'
    h=yield
    was=h.console()
    for uid in ('deadbeef','zz','00000000'): h.on_err('no_user',uid)
    for bad in (b'',b'x'*1200,SESSION[:-1],SESSION+b'x',b'\1'+b'\0'*1199): h.on_err('signin_file',session=bad)
    for args in ((U1,'on','/data/x.dat'),(U1,'on',HOME+'/inbox/../x.dat'),(U1,'on',HOME+'/inbox/a/b'),(U1,'what'),()): h.err('bad_request','SIGNIN',*args)
    os.mkfifo(h.path(SENT)); start=time.time(); h.err('signin_file','SIGNIN',U1,'on',SENT); assert time.time()-start<5
    h.err('signin_file','SIGNIN',U1,'on',HOME+'/inbox/none.dat'); h.err('signin_no_backup','SIGNIN',U1,'undo'); h.on_err('signin_no_account',U2); h.same(was); assert not h.there(KEEP+U1+'.bak')

def kept_session():
    'Tệp phiên đúng mã băm thì giữ lại, lần sau không phải gửi nữa; tệp khác thì không dùng, không giữ'
    h=yield
    was=h.console(); h.err('signin_no_session','SIGNIN',U1,'on'); other=bytearray(SESSION); other[0x50]^=1; h.on_err('signin_file',session=bytes(other)); h.err('signin_no_session','SIGNIN',U1,'on'); h.same(was)
    h.on(); h.undo(); assert h.ok('SIGNIN',U1,'on')==WAITS(); fits(h,U1,1,'PSVIETHOA'); h.undo(); h.same(was); h.write(KEEP+'session.dat',bytes(other)); h.err('signin_file','SIGNIN',U1,'on'); h.same(was)
    h=yield {'PSVH_SESSION_HASH':'7c31d24af6aa7682325c091087fe78db75f1debed2fd15494a872e33b4b73ca8'}
    h.on_err('signin_file') # mã băm thật: tệp bịa ra bị từ chối

def not_kept():
    'Máy khởi động lại mà không giữ: nói riêng, làm lại được, bản sao vẫn là lúc ban đầu'
    h=yield
    was=h.console(); h.on(); h.reboot(); bak=h.read(KEEP+U1+'.bak'); h.remove(PRIV+U1+'/np/auth.dat'); assert h.ok('SIGNIN',U1)==NONE(state='lost',backup='1')
    h.reg(ONLINE,1,''); h.reg(DAY,1,''); h.reg(125874195,1,''); assert h.state()=='lost'; assert h.on()==WAITS() and h.read(KEEP+U1+'.bak')==bak; h.reboot(); h.undo(); h.same(was)

def damaged_copy():
    'Bản sao bị cắt cụt, bị rỗng ở giữa, bị sửa hay của người khác thì không trả lại một phần'
    h=yield
    clean=h.console(); h.on(); h.reboot(); bak=h.read(KEEP+U1+'.bak'); run=h.read(KEEP+U1+'.run'); was=h.console(); mid=len(bak)//2
    for bad in (bak[:-20],bak[:200],b'',bak[:60]+bak[-21:],bak[:mid]+b'\0'*50+bak[mid+50:],bak.replace(b'i 1 125831424 1 ',b'i 1 125831424 1 9'),bak.replace(U1.encode(),U2.encode(),1)):
        assert bad!=bak; h.write(KEEP+U1+'.bak',bad); assert h.ok('SIGNIN',U1)==NONE(state='on'); assert 'damaged' in h.err('signin_no_backup','SIGNIN',U1,'undo'); h.on_err('signin_already'); h.same(was)
    h.write(KEEP+U1+'.bak',b'x'); h.write(KEEP+U1+'.run',run.replace(b'on ',b'busy ')); assert h.state()=='on' and 'no copy to put back' in h.read(HOME+'/helper.log').decode(); h.write(KEEP+U1+'.bak',bak); assert h.ok('SIGNIN',U1)==NONE(state='on',backup='1') # chỉ dấu bị mất: bản sao vẫn dùng được
    h.undo(); h.same(clean); assert h.ok('SIGNIN',U1)==NONE()

def power_cuts(reboots,linked='0'):
    h=yield
    if linked=='1': h.real(); h.remove(PRIV+U1+'/np/auth.dat')
    was=h.console(); steps=[0,0]
    for which in (0,1):
        for step in range(1,80):
            if which: assert h.on()['state']=='restart'; h.reboot()
            h.again(PSVH_DIE_STEP=str(step)); h.write(SENT,SESSION)
            try: r=h('SIGNIN',U1,'undo') if which else h('SIGNIN',U1,'on',SENT)
            except ConnectionError: r=''
            if r: break
            h.p.wait(); cut=h.there(KEEP+U1+'.run')
            if reboots and cut: h.reboot()
            h.again(); f=h.ok('SIGNIN',U1); steps[which]=step
            if which and f['state']=='on': f=h.undo() # cắt trước khi kịp ghi gì
            assert f['state'] in ('none','restart') and f.get('undone','1')=='1',(which,step,f); h.same(was)
            assert f['backup']=='0',(which,step,f)
            if h.there(KEEP+U1+'.run'): h.reboot()
            assert h.ok('SIGNIN',U1)==NONE(linked=linked),(which,step)
        assert r.startswith('OK'),r; h.again()
        if not which: h.undo(); h.same(was)
    assert steps[0]>=26 and steps[1]>=20,steps

def power_cut_then_helper_again():
    'Dừng ở từng bước của đăng nhập và hoàn tác, helper chạy lại: lần hỏi sau làm nốt, không mất gì'
    yield from power_cuts(False)

def power_cut_then_restart():
    'Mất điện ở từng bước của đăng nhập và hoàn tác, PS5 khởi động lại: lần hỏi sau làm nốt, không mất gì'
    yield from power_cuts(True)

def power_cut_with_real_account():
    'Như trên, với người có tài khoản PSN thật đã đăng xuất: ở bước nào cũng trả lại đúng tài khoản đó'
    yield from power_cuts(True,linked='1')

def at_the_same_time():
    'Nhiều lệnh cùng lúc: từng lệnh một, không lẫn vào nhau'
    h=yield
    h.ok('ACCOUNT',U2,'auto'); was=h.console(); bad=[]
    def work(i):
        uid=(U1,U2)[i%2]; path=HOME+f'/inbox/s{i}'
        for _ in range(3):
            h.write(path,SESSION)
            for r in (h('SIGNIN',uid,'on',path),h('SIGNIN',uid),h('SIGNIN',uid,'undo'),h('USERS')):
                if not r.startswith(('OK','ERR\terror=signin_no_backup')): bad.append(r)
    threads=[threading.Thread(target=work,args=(i,)) for i in range(4)]; [t.start() for t in threads]; [t.join() for t in threads]; assert not bad,bad[:2]
    for u in (U1,U2): h('SIGNIN',u,'undo'); assert h.state(u)=='none'
    h.same(was); assert not os.listdir(h.path(HOME+'/inbox'))

def run(test):
    start=time.time(); g=test()
    try:
        env=next(g)
        while True:
            h=Helper(**(env or {}))
            try: env=g.send(h)
            finally: h.close()
    except StopIteration: print(f'ok    {test.__name__} ({time.time()-start:.1f}s) {test.__doc__}',flush=True)
    except BaseException as e:
        failures.append(test.__name__); t=e.__traceback__; lines=[]
        while t: lines.append(t.tb_lineno); t=t.tb_next
        print(f'FAIL  {test.__name__} {lines[1:]}: {type(e).__name__} {str(e)[:600]}',flush=True)
tests=[whole_way,when_restarted,another_user,same_name,odd_files,settings_changed_since,unset_items,refused_by_console,real_account,real_account_after_trouble,real_account_looks_alike,real_account_named_like_the_user,one_refusal_while_signing_in,one_refusal_while_undoing,disk_fills_up,console_changed_things,no_room_for_notes,orphan_copy,other_tool,refuses,kept_session,not_kept,damaged_copy,power_cut_then_helper_again,power_cut_then_restart,power_cut_with_real_account,at_the_same_time]
only=sys.argv[2:]; tests=[t for t in tests if not only or t.__name__ in only]
from concurrent.futures import ThreadPoolExecutor
with ThreadPoolExecutor(6) as pool: list(pool.map(run,tests))
print('FAILED: '+', '.join(failures) if failures else f'{len(tests)} tests passed'); sys.exit(bool(failures))
