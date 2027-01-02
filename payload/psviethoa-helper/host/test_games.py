"""Test cài gói có sẵn trên máy và game từ thư mục / ảnh đĩa, trên máy giả: hỏng ở từng bước, helper chết giữa chừng, máy khởi động lại, rút ổ, công cụ khác.

    python3 host/test_games.py [build/host/psviethoa-helper-host] [tên test...]

Sau mỗi lần hỏng, toàn bộ ổ đĩa giả phải giống hệt trước khi làm. SPDX-License-Identifier: GPL-3.0-or-later"""
from freeports import free_ports
import hashlib,json,os,random,shutil,socket,sqlite3,struct,subprocess,sys,tempfile,threading,time
from concurrent.futures import ThreadPoolExecutor
here=os.path.dirname(os.path.abspath(__file__)); binary=os.path.abspath(sys.argv[1] if len(sys.argv)>1 else os.path.join(here,'../build/host/psviethoa-helper-host'))
HOME='/data/psviethoa/helper'; ID='PPSA55501'; GAME='/data/homebrew/Vườn thử'; APPDB='/system_data/priv/mms/app.db'; SLOW=float(os.environ.get('PSVH_TEST_SLOW','1'))
ports=free_ports(4); lock=threading.Lock(); failures=[]; busy=set()

class Helper:
    def __init__(self,**env):
        with lock: self.port=next(ports); busy.add(self.port)
        self.root=os.path.realpath(tempfile.mkdtemp(prefix='psvh-games-'))
        subprocess.run([sys.executable,os.path.join(here,'fixture.py'),self.root],check=True); os.makedirs(self.root+'/system_ex/app'); self.write(HOME+'/page.json',b'{"tile":false,"lan":false}\n'); self.game(); self.start(**env)
    def start(self,**env):
        self.p=subprocess.Popen([binary],env={**os.environ,'PSVH_ROOT':self.root,'PSVH_PORT':str(self.port),'PSVH_FTP_PORT':str(self.port+1),'PSVH_PAGE_PORT':str(self.port+3),'PSVH_GAMES_MS':'300','PSVH_KRAKEN_PORT':str(self.port+2),**env},stdout=subprocess.DEVNULL,stderr=open(self.root+'/../'+os.path.basename(self.root)+'.err','ab'))
        for _ in range(int(200*SLOW)):
            try: self('HELLO'); return
            except OSError: time.sleep(.05)
        raise RuntimeError('helper not up')
    def __call__(self,*f,timeout=40):
        enc=lambda s:''.join('%%%02X'%ord(c) if c<' ' or c=='%' else c for c in s)
        with socket.create_connection(('127.0.0.1',self.port),timeout=timeout*SLOW) as s:
            s.sendall(('\t'.join(map(enc,f))+'\n').encode()); data=b''
            while (b:=s.recv(65536)): data+=b
        return data.decode()
    def ok(self,*f,**k):
        r=self(*f,**k); assert r.startswith('OK'),(f,r); return rows(r)
    def err(self,code,*f,**k):
        r=self(*f,**k); assert r.startswith('ERR\terror='+code+'\t'),(code,f,r); return r
    def path(self,p): return self.root+p
    def read(self,p): return open(self.path(p),'rb').read()
    def write(self,p,b): os.makedirs(os.path.dirname(self.path(p)),exist_ok=True); open(self.path(p),'wb').write(b)
    def log(self): return self.read(HOME+'/helper.log').decode(errors='replace')
    def game(self,at=GAME,id=ID,**param):
        self.write(at+'/eboot.bin',b'\x54\x14\xf5\xee'+b'game'*5000); os.chmod(self.path(at+'/eboot.bin'),0o777); self.write(at+'/data/level.bin',b'L'*70000)
        for n,b in sce_sys(id,**param).items(): self.write(at+'/'+n,b)
    def titles(self):
        db=sqlite3.connect(self.path(APPDB))
        try: return sorted(x for x,in db.execute('select titleId from tbl_contentinfo'))
        finally: db.close()
    def tile(self,id,there=True):
        db=sqlite3.connect(self.path(APPDB)); db.execute('insert or ignore into tbl_contentinfo values (?,?)' if there else 'delete from tbl_contentinfo where titleId=? or titleName=?',(id,id)); db.commit(); db.close()
    def mounts(self):
        try: return [tuple(l.split('\t')[:3]) for l in open(self.path('/.mounts')).read().splitlines()]
        except FileNotFoundError: return []
    def processes(self,*names): self.write('/.processes','\n'.join(names).encode())
    def book(self): return sorted(x for x in os.listdir(self.path(HOME+'/games')) if not x.endswith('.tmp')) if os.path.isdir(self.path(HOME+'/games')) else []
    def snapshot(self):
        'Mọi tệp và thư mục của máy (trừ nơi riêng của helper), danh sách game và bảng gắn'
        out={}
        for d,ds,fs in os.walk(self.root):
            rel=d[len(self.root):]
            if rel.startswith('/data/psviethoa') or rel=='/system_data/priv/mms': ds[:]=[]; continue
            out[rel]=None
            for f in fs:
                if f not in ('.mounts','.processes'): st=os.lstat(d+'/'+f); out[rel+'/'+f]=(st.st_size,st.st_mtime_ns,hashlib.md5(open(d+'/'+f,'rb').read()).hexdigest())
        out.pop('/dev',None); return out,self.titles(),self.mounts()
    def kill(self): self.p.kill(); self.p.wait()
    def reboot(self,**env):
        if self.p.poll() is None: self.kill()
        for f in ['.mounts']+['dev/'+x for x in (os.listdir(self.path('/dev')) if os.path.isdir(self.path('/dev')) else [])]:
            if os.path.exists(self.path('/'+f)): os.unlink(self.path('/'+f))
        shutil.rmtree(self.path('/mnt/psviethoa'),ignore_errors=True); self.start(**env)
    def state(self,id=ID): return {g['id']:g['state'] for g in self.ok('GAMES')[1:]}.get(id)
    def close(self):
        code=self.p.poll(); self.kill(); err=self.root+'/../'+os.path.basename(self.root)+'.err'
        bad=[l for f in (err,self.path(HOME+'/helper.log')) if os.path.exists(f) for l in open(f,errors='replace') if 'Sanitizer' in l or 'runtime error' in l or 'PANIC' in l]
        if bad: shutil.copy(self.path(HOME+'/helper.log'),'/tmp/psvh-games-last.log') if os.environ.get('PSVH_KEEP') else None
        os.path.exists(err) and os.unlink(err); shutil.rmtree(self.root,ignore_errors=True)
        with lock: busy.discard(self.port)
        assert code not in (13,-6,-11,-10),f'helper died: {code}'; assert not bad,bad[:5]

def same(a,b):
    'Hai ảnh chụp giống nhau; khác thì nêu đúng chỗ khác'
    d=[k for k in {**a[0],**b[0]} if a[0].get(k,0)!=b[0].get(k,0)]; assert a==b,(d[:12],a[1:],b[1:]); return True

def rows(r):
    out=[]
    for l in r.rstrip('\n').split('\n'):
        k=l.split('\t'); d={'':k[0]}
        for x in k[1:]:
            a,b=x.split('=',1); d[a]=__import__('urllib.parse').parse.unquote(b)
        out.append(d)
    return out
def wait(f,s=12,what=''):
    until=time.time()+s*SLOW
    while time.time()<until:
        if (v:=f()): return v
        time.sleep(.05)
    raise AssertionError('timeout '+what)
def sce_sys(id,name='Vườn thử nghiệm',**param):
    p={'titleId':id,'contentVersion':'01.002.000','applicationDrmType':'standard','requiredSystemSoftwareVersion':'0x0500000000000000','localizedParameters':{'ar-AE':{'titleName':'حديقة'},'defaultLanguage':'en-US','en-US':{'titleName':name}},**param}
    return {'sce_sys/param.json':json.dumps(p,ensure_ascii=False,indent=2).encode(),'sce_sys/icon0.png':b'\x89PNG'+b'i'*300,'sce_sys/snd0.at9':b'at9','sce_sys/trophy2/trophy00.ucp':b'u'*99,'sce_sys/._icon0.png':b'mac'}
def package(id='UP9000-PPSA66601_00-ABCDEFGHIJKLMNOP',size=(9<<20)+77,type=0x20,flags=0,icon=True):
    at=0x10000; b=bytearray(random.Random(size).randbytes(1<<16)*(size//(1<<16)+1))[:size]; b[:0x100]=b'\0'*0x100; b[:4]=b'\x7fFIH'; b[0x58:0x60]=struct.pack('<Q',at)
    c=bytearray(0x5000); c[:4]=b'\x7fCNT'; c[0x40:0x64]=id.encode(); struct.pack_into('>II',c,0x74,type,flags); struct.pack_into('>I',c,0x10,2); struct.pack_into('>I',c,0x18,0x1000)
    p=sce_sys(id[7:16])['sce_sys/param.json']
    for i,(e,d) in enumerate([(0x2000,p)]+([(0x1200,b'\x89PNG'+b'x'*500)] if icon else [])): struct.pack_into('>IIIIII',c,0x1000+i*32,e,0,0,0,0x2000+i*0x1000,len(d)); c[0x2000+i*0x1000:0x2000+i*0x1000+len(d)]=d
    b[at:at+len(c)]=c; return bytes(b)
def package4(id='UP9000-CUSA66602_00-ABCDEFGHIJKLMNOP',size=(5<<20)+33,type=0x1A,flags=0):
    'Gói PS4: CNT ngay đầu tệp, param.sfo ở mục 0x1000'
    b=bytearray(random.Random(size).randbytes(1<<16)*(size//(1<<16)+1))[:size]; c=bytearray(0x5000); c[:4]=b'\x7fCNT'; c[0x40:0x64]=id.encode(); struct.pack_into('>II',c,0x74,type,flags); struct.pack_into('>I',c,0x10,2); struct.pack_into('>I',c,0x18,0x1000)
    for i,(e,d) in enumerate([(0x1000,b'\0PSF'+b's'*300),(0x1200,b'\x89PNG'+b'x'*500)]): struct.pack_into('>IIIIII',c,0x1000+i*32,e,0,0,0,0x2000+i*0x1000,len(d)); c[0x2000+i*0x1000:0x2000+i*0x1000+len(d)]=d
    b[:len(c)]=c; return bytes(b)
def exfat(files,shift=9):
    'Ảnh exFAT nhỏ nhất đúng chuẩn: cụm 4 KiB, thư mục một cấp, chuỗi cụm ghi trong FAT'
    C=4096; fat=[0xFFFFFFF8,0xFFFFFFFF]; heap=bytearray()
    def put(b):
        first=len(fat); n=max(1,-(-len(b)//C)); fat.extend(range(first+1,first+n)); fat.append(0xFFFFFFFF); heap.extend(b.ljust(n*C,b'\0')); return first
    def entry(name,first,size,folder):
        u=name.encode('utf-16-le'); parts=[u[i:i+30].ljust(30,b'\0') for i in range(0,len(u),30)]
        return struct.pack('<BBHHHIIIBBBBB7x',0x85,1+len(parts),0,0x10 if folder else 0x20,0,0,0,0,0,0,0,0,0)+struct.pack('<BBBBHHQIIQ',0xC0,1,0,len(name),0,0,size,0,first,size)+b''.join(b'\xC1\0'+x for x in parts)
    top=b'\x83\x04'+'TEST'.encode('utf-16-le').ljust(30,b'\0'); dirs={}
    for n,b in files.items():
        d,_,f=n.rpartition('/')
        if d.count('/'): continue
        dirs[d]=dirs.get(d,b'')+entry(f,put(b),len(b),False)
    for d,b in dirs.items():
        if d: b=b.ljust(-(-len(b)//C)*C,b'\0'); top+=entry(d,put(b),len(b),True)
    root=put(top+dirs.get('',b'')); table=b''.join(struct.pack('<I',x) for x in fat); fl=-(-len(table)//512); hs=(24+fl+7)//8*8; vol=hs+len(heap)//512
    boot=bytearray(512); boot[:11]=b'\xeb\x76\x90EXFAT   '; struct.pack_into('<QIIIII',boot,72,vol,24,fl,hs,len(heap)//C,root); boot[108]=shift; boot[109]=3; boot[110]=1; boot[510:]=b'\x55\xaa'
    return bytes(boot).ljust(24*512,b'\0')+table.ljust((hs-24)*512,b'\0')+bytes(heap)
def image(h,at='/data/homebrew/Vườn.exfat',id=ID,**param):
    f={'eboot.bin':b'\x54\x14\xf5\xee'+b'game'*5000,**sce_sys(id,**param)}; h.write(at,exfat(f))
    for n,b in f.items(): h.write(at+'.d/'+n,b)
    return at

# ── Gói có sẵn trên máy ──────────────────────────────────────────────────────
PKG='/mnt/usb0/dump/Trò chơi [v1].pkg'
def status(h,id): return h.ok('LOCAL_STATUS',id)[1]
def finished(h,id,s=20): return wait(lambda:(x:=status(h,id))['state'] in ('done','failed') and x,s,'install')
def install(h,*a): return h.ok('LOCAL_INSTALL',*a)[0]['id']

def package_from_usb():
    'Cài gói từ ổ USB: đúng từng byte, ảnh bìa lấy trong gói, gói còn nguyên; yêu cầu xoá thì xoá sau khi máy xác nhận'
    h=yield
    b=package(); h.write(PKG,b); r=finished(h,install(h,PKG,'Tên game','keep')); assert r['state']=='done' and r['verified']=='1' and r['deleted']=='0' and r['bytes']==r['total']==str(len(b)),r
    assert h.read('/user/app/PPSA66601/app.pkg')==b==h.read(PKG) and '[sony] icon -> 200' in h.log() and 'Tên game' in h.log()
    for id,type,flags,at in (('UP9000-PPSA66601_00-UPDATE0000000000',0x20,0x40000000,'patch/PPSA66601/patch.pkg'),('UP9000-PPSA66601_00-DLC0000000000001',0x21,0,'addcont/PPSA66601/DLC0000000000001/ac.pkg')):
        b=package(id,3<<20,type,flags,icon=False); h.write('/data/pkg/x.pkg',b); r=finished(h,install(h,'/data/pkg/x.pkg','','delete')); assert r['verified']==r['deleted']=='1' and h.read('/user/'+at)==b and not os.path.exists(h.path('/data/pkg/x.pkg')),r
    assert [x['content_id'][20:23] for x in h.ok('LOCAL_STATUS')[1:]]==['DLC','UPD','ABC']; h.ok('STOP'); assert h.p.wait(10)==0

def package_ps4():
    'Gói PS4 trên USB: game gốc, bản update, DLC đều cài được như gói PS5; gói PS5 bị cắt mất phần đầu thì không được tưởng là gói PS4'
    h=yield
    for id,type,flags,at in (('UP9000-CUSA66602_00-ABCDEFGHIJKLMNOP',0x1A,0,'app/CUSA66602/app.pkg'),('UP9000-CUSA66602_00-ABCDEFGHIJKLMNOP',0x1A,0x40000000,'patch/CUSA66602/patch.pkg'),('UP9000-CUSA66602_00-DLC0000000000001',0x1B,0,'addcont/CUSA66602/DLC0000000000001/ac.pkg')):
        b=package4(id,type=type,flags=flags,size=(3<<20)+type+(flags>>28)); h.write(PKG,b); r=finished(h,install(h,PKG,'','keep')); assert r['state']=='done' and r['verified']=='1',r; assert h.read('/user/'+at)==b
    h.write(PKG,package()[0x10000:]); h.err('pkg_invalid','LOCAL_INSTALL',PKG,'x','keep')

def package_drive_pulled():
    'Rút ổ USB, xoá hoặc thay tệp giữa chừng: lỗi rõ ràng ngay, không treo, không cài bản hỏng'
    h=yield {'PSVH_RATE':'4'}
    b=package(size=30<<20)
    for how in ('pull','replace','delete'):
        h.write(PKG,b); id=install(h,PKG,'x','delete'); wait(lambda:int(status(h,id)['bytes'])>1<<20,what=how); t=time.time()
        if how=='pull': os.rename(h.path('/mnt/usb0'),h.path('/pulled'))
        elif how=='delete': os.unlink(h.path(PKG))
        else: h.write(PKG+'2',b[::-1]); os.replace(h.path(PKG+'2'),h.path(PKG))
        r=finished(h,id,6); assert r['state']=='failed' and r['error']=='pkg_gone' and time.time()-t<5*SLOW,(how,r); assert not os.path.exists(h.path('/user/app/PPSA66601/app.pkg')); h.ok('HELLO')
        if how=='pull': os.rename(h.path('/pulled'),h.path('/mnt/usb0'))

def package_computer_leaves():
    'Máy tính đi mất: cài vẫn xong; hỏi lại cùng gói thì nối vào lượt đang chạy; dừng helper bị từ chối; huỷ thì dừng thật'
    h=yield {'PSVH_RATE':'6'}
    h.write(PKG,package(size=12<<20)); id=install(h,PKG,'x','keep'); a=h.ok('LOCAL_INSTALL',PKG,'x','keep')[0]; assert a=={'':'OK','id':id,'resumed':'1'}; h.err('busy','STOP'); time.sleep(4); assert finished(h,id)['verified']=='1'
    id=install(h,PKG,'x','delete'); time.sleep(.5); h.ok('LOCAL_CANCEL',id); r=finished(h,id,5); assert r['error']=='pkg_cancelled' and os.path.exists(h.path(PKG)); h.err('no_install','LOCAL_CANCEL',id); h.err('no_install','LOCAL_STATUS','zz')

def package_refused():
    'Gói hỏng, tệp của Sony, lỗi của Sony, quá nhiều lượt: từ chối kèm lý do'
    h=yield {'PSVH_FAIL':'80A30002','PSVH_FAIL_TIMES':'1'}
    b=package(); h.write(PKG,b); r=finished(h,install(h,PKG,'x','delete')); assert r['error']=='sony' and r['code']=='80a30002' and os.path.exists(h.path(PKG)),r
    h.write('/data/a.pkg',b'x'*9000); h.err('pkg_invalid','LOCAL_INSTALL','/data/a.pkg','x','keep'); h.write('/data/a.pkg',b[:0x100]); h.err('pkg_invalid','LOCAL_INSTALL','/data/a.pkg','x','keep'); h.write('/data/a.pkg',b[0x10000:]); h.err('pkg_invalid','LOCAL_INSTALL','/data/a.pkg','x','keep')
    h.err('missing','LOCAL_INSTALL','/data/none.pkg','x','keep'); h.err('bad_path','LOCAL_INSTALL','a/../b','x','keep'); h.err('pkg_invalid','LOCAL_INSTALL','/data/homebrew','x','keep'); h.err('pkg_kept','LOCAL_INSTALL','/user/app/PPSA01234/app.pkg','x','delete'); h.write('/mnt/ext1/user/app/PPSA66601/app.pkg',b); h.err('pkg_kept','LOCAL_INSTALL','/mnt/ext1/user/app/PPSA66601/app.pkg','x','delete')
    h=yield {'PSVH_SLOW_MS':'1500'}
    for i in range(5): h.write(f'/data/p{i}.pkg',package(f'UP9000-PPSA7770{i}_00-ABCDEFGHIJKLMNOP',2<<20))
    ids=[install(h,f'/data/p{i}.pkg','x','delete') for i in range(4)]; h.err('pkg_busy','LOCAL_INSTALL','/data/p4.pkg','x','keep'); assert all(finished(h,i,40)['deleted']=='1' for i in ids); assert finished(h,install(h,'/data/p4.pkg','x','keep'))['verified']=='1'

def package_given_up():
    'Lượt tải bị xoá trên máy, máy bỏ cuộc giữa chừng, máy báo lỗi sau khi đã đọc đủ: nói ngay lý do, không đợi mãi'
    for env,error,code in (({'PSVH_DROP_AT':'9000000','PSVH_RATE':'8'},'pkg_dropped',None),({'PSVH_BREAK_AT':'9000000','PSVH_RATE':'8'},'sony','80431068'),({'PSVH_LATE_FAIL':'80B21605'},'sony','80b21605')):
        h=yield {**env,'PSVH_STALL_MS':'1500'}
        b=package(size=40<<20 if 'PSVH_LATE_FAIL' not in env else 3<<20); h.write(PKG,b); r=finished(h,install(h,PKG,'x','delete'),15); assert r['state']=='failed' and r['error']==error and r.get('code')==code,(env,r)
        assert h.read(PKG)==b and not os.path.exists(h.path('/user/app/PPSA66601/app.pkg')); h.ok('STOP')

def package_server():
    'Cổng phục vụ gói chỉ ở 127.0.0.1, chỉ đúng tệp đó, đúng Range; mở lại đúng cổng sau chế độ nghỉ; cài lại bản đang có vẫn chờ bản mới'
    h=yield {'PSVH_RATE':'3'}
    b=package(size=16<<20); h.write(PKG,b); id=install(h,PKG,'x','keep'); url=wait(lambda:[l for l in h.log().splitlines() if '[sony] accepted' in l],what='url')[0].split(' from http://')[1]; host,path=url.split('/',1); port=int(host.split(':')[1])
    def ask(target,*head,method='GET',n=1<<30):
        s=socket.create_connection(('127.0.0.1',port),timeout=9); s.sendall((f'{method} {target} HTTP/1.1\r\nHost: x\r\nConnection: close\r\n'+''.join(x+'\r\n' for x in head)+'\r\n').encode()); d=b''
        while len(d)<n and (x:=s.recv(1<<16)): d+=x
        s.close(); a,_,c=d.partition(b'\r\n\r\n'); return int(a.split()[1]),a.decode(),c
    p='/'+path; assert ask(p,'Range: bytes=5-9')[::2]==(206,b[5:10]) and ask(p,'Range: bytes=-7')[::2]==(206,b[-7:]) and ask(p+'?a=b',f'Range: bytes={len(b)-3}-')[::2]==(206,b[-3:]) and ask(p,'Range: bytes=0-99999999999999')[1].count(f'0-{len(b)-1}/{len(b)}')==1
    assert ask(p,f'Range: bytes={len(b)}-')[0]==416 and ask(p,'Range: bytes=9-5')[0]==416 and ask(p,'Range: bytes=x-')[0]==416 and ask(p,'Range: bytes=-0')[0]==416
    r=ask(p,method='HEAD'); assert r[0]==200 and f'Content-Length: {len(b)}' in r[1] and r[2]==b''; assert ask('/'+PKG)[0]==404 and ask('/x/../'+path)[0]==404 and ask('/data/etaHEN/config.ini')[0]==404
    mine=[a for a in {i[4][0] for i in socket.getaddrinfo(socket.gethostname(),None,socket.AF_INET)} if not a.startswith('127.')]
    for a in mine:
        try: socket.create_connection((a,port),timeout=1).close(); assert False,'reachable from the network'
        except OSError: pass
    open(h.path('/accept-broken'),'w').close(); knock=socket.create_connection(('127.0.0.1',port)); wait(lambda:f'port {port} reopened' in h.log(),what='reopen'); os.unlink(h.path('/accept-broken')); assert wait(lambda:finished(h,id),20)['verified']=='1'
    old=os.stat(h.path('/user/app/PPSA66601/app.pkg')).st_ino; r=finished(h,install(h,PKG,'x','delete')); assert r['verified']==r['deleted']=='1' and os.stat(h.path('/user/app/PPSA66601/app.pkg')).st_ino!=old

# ── Game từ thư mục ──────────────────────────────────────────────────────────
def problems(h,p): return {x['code']:(x['blocks'],x['detail']) for x in h.ok('GAME_CHECK',p)[1:]}

def check_folder():
    'Kiểm tra thư mục: đọc đúng game, nêu đúng thứ thiếu, không đổi gì trên máy'
    h=yield
    before=h.snapshot(); r=h.ok('GAME_CHECK',GAME+'/'); assert len(r)==1 and {k:r[0][k] for k in ('path','source','id','name','version','required','fw')}=={'path':GAME,'source':'folder','id':ID,'name':'Vườn thử nghiệm','version':'01.002.000','required':'5.00','fw':'10.20'} and 'tool' not in r[0],r
    assert problems(h,'/data/homebrew')=={'game_inside':('1',GAME)} and 'game_none' in problems(h,'/mnt/ext1'); h.err('missing','GAME_CHECK','/data/none'); h.err('bad_path','GAME_CHECK','data/x'); h.err('bad_path','GAME_CHECK','/data/../x')
    for p in ('/user/app/PPSA01234','/system_data/priv','/data/psviethoa/helper'): assert 'game_place' in problems(h,p),p
    assert same(h.snapshot(),before); os.symlink(h.path(GAME),h.path('/data/link')); assert h.ok('GAME_CHECK','/data/link')[0]['path']==GAME
    os.chmod(h.path(GAME+'/eboot.bin'),0o644); assert problems(h,GAME)=={'game_mode':('0','644')}; os.chmod(h.path(GAME+'/eboot.bin'),0o777); h.game('/data/g1',ID,requiredSystemSoftwareVersion='0x1240000000000000',applicationDrmType='PSN'); assert problems(h,'/data/g1')=={'game_firmware':('0','12.40'),'game_drm':('0','PSN')}
    os.unlink(h.path('/data/g1/eboot.bin')); os.unlink(h.path('/data/g1/sce_sys/icon0.png')); x=problems(h,'/data/g1'); assert x['game_file'][1] in ('eboot.bin','sce_sys/icon0.png'); h.err('game_file','GAME_ADD','/data/g1')
    h.write('/data/g1/eboot.bin',b''); h.err('game_file','GAME_ADD','/data/g1'); h.write('/data/g1/eboot.bin',b'x'); os.unlink(h.path('/data/g1/sce_sys/param.json')); assert problems(h,'/data/g1')=={'game_file':('1','sce_sys/param.json')}
    for bad in (b'',b'{',b'{"titleId":"../../etc"}',b'{"titleId":"NPXS20001"}',b'\xff'*5000): h.write('/data/g1/sce_sys/param.json',bad); assert 'game_param' in problems(h,'/data/g1'),bad
    h.game('/data/g2','CUSA12345'); assert problems(h,'/data/g2')=={'game_ps4':('1','CUSA12345')}; os.unlink(h.path('/data/g2/sce_sys/param.json')); h.write('/data/g2/sce_sys/param.sfo',b'\0PSF'); assert problems(h,'/data/g2')=={'game_ps4':('1','param.sfo')}
    h.game('/data/g3','PPSA01234'); assert problems(h,'/data/g3')=={'game_installed':('1','/user/app/PPSA01234/app.pkg')}; h.game('/data/g4','PPSA00999'); h.tile('PPSA00999'); assert problems(h,'/data/g4')=={'game_installed':('1','')}
    h.game('/mnt/usb0/g5'); assert problems(h,'/mnt/usb0/g5')=={'game_usb':('0','/mnt/usb0/g5')}; os.rename(h.path(APPDB),h.path('/x.db')); assert 'game_unknown' in problems(h,GAME); h.err('game_unknown','GAME_ADD',GAME)

def add_play_remove():
    'Thêm, chơi, gỡ: ô game có tên và ảnh, game đang chạy thì không gỡ; gỡ xong máy y như cũ và thư mục không đổi một byte'
    h=yield
    before=h.snapshot(); r=h.ok('GAME_ADD',GAME)[0]; assert (r['id'],r['name'],r['path'],r['state'],r['running'])==(ID,'Vườn thử nghiệm',GAME,'ready','0'),r
    assert ID in h.titles() and h.mounts()==[('/system_ex/app/'+ID,GAME,'nullfs')] and h.read(f'/user/app/{ID}/mount.lnk').decode()==GAME and h.read(f'/user/appmeta/{ID}/icon0.png')==h.read(GAME+'/sce_sys/icon0.png')
    assert not os.path.exists(h.path(f'/user/app/{ID}/sce_sys/._icon0.png')) and os.path.exists(h.path(f'/user/app/{ID}/sce_sys/trophy2/trophy00.ucp')) and not os.path.exists(h.path(f'/user/appmeta/{ID}/trophy2'))
    assert h.ok('GAME_ADD',GAME)[0]['state']=='ready' and len(h.mounts())==1 and problems(h,GAME)=={'game_added':('1',GAME)}; h.game('/data/other'); h.err('game_added','GAME_ADD','/data/other')
    t={x['id']:x for x in h.ok('TITLES')[1:]}; assert t[ID]['origin']=='folder' and t[ID]['path']==GAME and t['PPSA01234']['origin']=='package' and int(t['PPSA01234']['size'])>5000 and t['CUSA00999']['origin']=='none' and h.ok('TITLE',ID)[0]['folder']==GAME and 'folder' not in h.ok('TITLE','PPSA01234')[0]
    # Tên game PS4 nằm trong /system_data/priv/appmeta; ô web của công cụ khác có tên nhưng không phải game.
    h.write('/user/app/PLDM00001/sce_sys/param.json',json.dumps({'titleId':'PLDM00001','applicationCategoryType':65536,'deeplinkUri':'http://127.0.0.1:8084/','localizedParameters':{'defaultLanguage':'en-US','en-US':{'titleName':'Payload Manager'}}}).encode()); h.tile('PLDM00001')
    t={x['id']:x for x in h.ok('TITLES')[1:]}; assert (t['PLDM00001']['name'],t['PLDM00001']['origin'])==('Payload Manager','web'),t
    p=h.ok('TITLE','CUSA00123')[0]; assert (p['name'],p.get('version'))==('Paper Racer','01.50'),p
    h.tile('PLDM00001',False); shutil.rmtree(h.path('/user/app/PLDM00001'))
    h.ok('LAUNCH',ID); assert h.ok('GAMES')[1]['running']=='1'; h.err('running','GAME_REMOVE',ID); h.err('running','UNINSTALL','app',ID); assert h.state()=='ready'; h.ok('CLOSE')
    b=package(f'UP9000-{ID}_00-ABCDEFGHIJKLMNOP',2<<20); h.write('/data/x.pkg',b); h.err('game_folder','LOCAL_INSTALL','/data/x.pkg','x','keep'); h.write('/data/x.pkg',package(f'UP9000-{ID}_00-DLC0000000000001',2<<20,0x21)); assert finished(h,install(h,'/data/x.pkg','x','keep'))['verified']=='1'; h.ok('UNINSTALL','addon',ID,'DLC0000000000001'); shutil.rmtree(h.path('/user/addcont')); shutil.rmtree(h.path('/user/bgft'))
    shutil.rmtree(h.path('/data/other')); os.unlink(h.path('/data/x.pkg')); assert h.ok('GAME_REMOVE',ID)[0]['gone']=='1'; assert same(h.snapshot(),before) and h.book()==[]; h.err('not_installed','GAME_REMOVE',ID); h.err('not_installed','GAME_REMOVE','../x')
    h.ok('GAME_ADD',GAME); assert h.ok('UNINSTALL','app',ID)[0]['gone']=='1' and same(h.snapshot(),before)

def every_step_fails():
    'Hỏng ở từng bước khi thêm: không còn ô game, mối nối hay thư mục nào sót lại'
    for step,code in (('nmount','game_connect'),('silent','game_connect'),('empty','game_connect'),('register','game_register'),('unlisted','game_register')):
        h=yield {'PSVH_GAME':step}
        before=h.snapshot(); h.err(code,'GAME_ADD',GAME); assert same(h.snapshot(),before) and h.book()==[],step
    h=yield
    before=h.snapshot(); p=h.path(GAME+'/sce_sys/snd0.at9'); os.chmod(p,0); h.err('game_stage','GAME_ADD',GAME); os.chmod(p,0o644); assert same(h.snapshot(),before) and h.book()==[]
    os.chmod(h.path('/user/app'),0o555); h.err('game_stage','GAME_ADD',GAME); os.chmod(h.path('/user/app'),0o755); assert same(h.snapshot(),before) and h.book()==[]
    os.chmod(h.path(HOME+'/games'),0o555); h.err('write_failed','GAME_ADD',GAME); os.chmod(h.path(HOME+'/games'),0o755); assert same(h.snapshot(),before); h.ok('GAME_ADD',GAME)
    h=yield {'PSVH_MISSING':'sceAppInstUtilAppInstallTitleDir,sceAppInstUtilAppInstallAll'}
    before=h.snapshot(); h.err('unsupported','GAME_ADD',GAME); assert same(h.snapshot(),before)
    h=yield {'PSVH_NO_APPS':'1'}
    before=h.snapshot(); h.err('running','GAME_ADD',GAME); assert same(h.snapshot(),before)

def firmware_13():
    'FW 13: /system_ex chỉ đọc và chỉ còn lệnh đăng ký tất cả'
    h=yield {'PSVH_GAME':'erofs','PSVH_MISSING':'sceAppInstUtilAppInstallTitleDir'}
    before=h.snapshot(); assert h.ok('GAME_ADD',GAME)[0]['state']=='ready'; h.ok('LAUNCH',ID); h.ok('CLOSE'); h.ok('GAME_REMOVE',ID); assert same(h.snapshot(),before)
    # bảng gắn của máy cắt đường dẫn ở 87 byte
    far='/data/homebrew/'+'một thư mục có tên rất dài '*4+'/game'; h.game(far,'PPSA55509'); before=h.snapshot(); assert h.ok('GAME_ADD',far)[0]['state']=='ready' and h.state('PPSA55509')=='ready'; h.ok('GAME_REMOVE','PPSA55509'); assert same(h.snapshot(),before)

def helper_dies():
    'Helper chết ở từng bước khi thêm hoặc gỡ: lần chạy sau dọn sạch, thư mục của người dùng còn nguyên'
    for step in ('die-stage','die-nmount','die-register','die-registered','die-unregister'):
        h=yield {'PSVH_GAME':step}
        before=h.snapshot()
        try: r=h('GAME_ADD',GAME); r.startswith('OK') and h('GAME_REMOVE',ID)
        except OSError: pass
        assert h.p.wait(9)==9 and h.book()==[ID],step; h.start(); wait(lambda:h.book()==[],what=step); assert same(h.snapshot(),before),step
    h=yield {'PSVH_GAME':'die-registered'}
    before=h.snapshot()
    try: h('GAME_ADD',GAME)
    except OSError: pass
    h.p.wait(9); h.reboot(); wait(lambda:h.book()==[],what='reboot'); assert same(h.snapshot(),before)

def cannot_unmount():
    'Mối nối đang bị giữ: không bao giờ ép; gỡ thì báo bận và game còn chơi được, hoàn tác dở thì làm nốt sau'
    h=yield {'PSVH_GAME':'busy'}
    h.ok('GAME_ADD',GAME); h.err('game_in_use','GAME_REMOVE',ID); assert h.state()=='ready' and ID in h.titles(); h.kill(); h.start(); assert h.ok('GAME_REMOVE',ID)
    h=yield {'PSVH_GAME':'busy,register'}
    before=h.snapshot(); h.err('game_register','GAME_ADD',GAME); assert h.book()==[ID] and h.mounts() and h.read(GAME+'/data/level.bin'); h.kill(); h.start(); wait(lambda:h.book()==[],what='later'); assert same(h.snapshot(),before)

def removal_refused():
    'Sony không cho bỏ ô game: game vẫn chơi được; Sony đã nhận mà chưa làm xong: không bao giờ nối lại vào'
    h=yield {'PSVH_GAME':'unregister'}
    h.ok('GAME_ADD',GAME); r=h.err('game_unregister','GAME_REMOVE',ID); assert '0x80b21106' in r and h.state()=='ready' and h.read(f'/user/app/{ID}/mount.lnk'); h.ok('LAUNCH',ID); h.ok('CLOSE')
    h=yield {'PSVH_GAME':'slowgone'}
    before=h.snapshot(); h.ok('GAME_ADD',GAME); h.err('game_listed','GAME_REMOVE',ID); assert h.mounts()==[]; time.sleep(1); assert h.mounts()==[] and h.book()==[ID]; h.kill(); h.start(); wait(lambda:h.book()==[],what='finish'); assert same(h.snapshot(),before)

def after_restart():
    'Khởi động lại máy: nối lại game của mình và chỉ của mình; thư mục mất thì chờ; ổ USB đổi số vẫn tìm ra; đã cài gói thì nhường'
    h=yield
    h.ok('GAME_ADD',GAME); h.game('/mnt/usb0/games/B','PPSA55502'); h.ok('GAME_ADD','/mnt/usb0/games/B'); h.write('/user/app/PPSA88888/mount.lnk',GAME.encode()); h.tile('PPSA88888')
    h.kill(); os.rename(h.path(GAME),h.path('/data/away')); os.rename(h.path('/mnt/usb0'),h.path('/mnt/usb3')); h.reboot(); wait(lambda:h.state('PPSA55502')=='ready',what='usb'); assert h.state()=='missing' and h.ok('GAMES')[2]['path']=='/mnt/usb3/games/B' and h.read('/user/app/PPSA55502/mount.lnk')==b'/mnt/usb3/games/B'; h.err('game_missing','GAME_CONNECT',ID)
    os.rename(h.path('/data/away'),h.path(GAME)); wait(lambda:h.state()=='ready',what='back'); assert all('PPSA88888' not in m[0] for m in h.mounts()) and len(h.mounts())==2; h.ok('LAUNCH',ID); h.ok('CLOSE')
    h.kill(); h.write(f'/user/app/{ID}/app.pkg',package(f'UP9000-{ID}_00-ABCDEFGHIJKLMNOP',1<<20)); h.reboot(); wait(lambda:h.state() is None and h.state('PPSA55502')=='ready',what='package'); assert h.read(f'/user/app/{ID}/app.pkg') and ID in h.titles() and not os.path.exists(h.path(f'/user/app/{ID}/mount.lnk')) and len(h.mounts())==1
    h.kill(); h.write('/user/app/PPSA55502/app.pkg',package('UP9000-PPSA55502_00-ABCDEFGHIJKLMNOP',1<<20)); h.start(PSVH_GAMES_MS='90000'); assert h.ok('UNINSTALL','app','PPSA55502')[0]['gone']=='1' and not os.path.exists(h.path('/user/app/PPSA55502')) and h.mounts()==[] and h.book()==[] and h.read('/mnt/usb3/games/B/eboot.bin')

def restore_guard():
    'Lần nối lại trước làm sập máy: không tự làm lại, người dùng bấm thì mới nối'
    h=yield
    h.ok('GAME_ADD',GAME); h.kill(); h.write(HOME+'/games_restoring',ID.encode()); h.reboot(); time.sleep(1.2); assert h.state()=='disconnected' and h.mounts()==[]; assert h.ok('GAME_CONNECT',ID)[0]['state']=='ready' and not os.path.exists(h.path(HOME+'/games_restoring'))
    h.reboot(PSVH_GAME='nmount'); time.sleep(2.5); assert 3<=h.log().count('after a restart: /system_ex')<=4 and h.mounts()==[] and h.state()=='disconnected'
    h.reboot(); wait(lambda:h.state()=='ready',what='again'); assert not os.path.exists(h.path(HOME+'/games_restoring'))

def repairs():
    'Nối lại sửa được ô game bị xoá trên máy, phần mô tả bị dọn, và mối nối chết sau khi rút ổ'
    h=yield
    h.ok('GAME_ADD',GAME); h.tile(ID,False); shutil.rmtree(h.path('/user/app/'+ID)); assert h.state()=='disconnected'; assert h.ok('GAME_CONNECT',ID)[0]['state']=='ready' and ID in h.titles() and os.path.exists(h.path(f'/user/app/{ID}/sce_sys/param.json'))
    os.rename(h.path(GAME),h.path('/data/away')); assert h.state()=='missing'; os.rename(h.path('/data/away'),h.path(GAME)); assert h.state()=='ready'; h.tile(ID,False); assert h.ok('GAME_REMOVE',ID) and h.book()==[]

def other_tools():
    'ShadowMount+ / Kraken Mount đang chạy hoặc đang giữ game: từ chối và nói rõ là ai, theo dõi thư mục nào; không nối lại khi chúng chạy'
    h=yield
    assert h.ok('GAME_PLACE',GAME)==[{'':'OK'}]
    os.makedirs(h.path('/data/shadowmount')); r=h.ok('GAME_CHECK',GAME); assert r[0]['tool']=='ShadowMount+' and r[0]['tool_running']=='0' and r[0]['tool_watches']=='1' and len(r)==1; f=r[0]['tool_folders'].split('|'); assert f[0]=='/data/homebrew' and '/mnt/usb0/homebrew' in f and '/mnt/usb1' not in f
    h.ok('GAME_ADD',GAME); h.processes('ShadowMountPlus.elf'); assert h.state()=='ready'; h.reboot(); time.sleep(.8); assert h.mounts()==[] and h.state()=='tool'; h.err('game_tool','GAME_CONNECT',ID); assert h.ok('GAME_REMOVE',ID); before=h.snapshot(); r=h.ok('GAME_CHECK',GAME); assert {x['code'] for x in r[1:]}=={'game_tool'} and r[1]['detail']=='ShadowMount+'; h.err('game_tool','GAME_ADD',GAME); assert same(h.snapshot(),before)
    r=h.ok('GAME_PLACE','/data/homebrew/chưa có/')[0]; assert (r['tool'],r['tool_running'],r['tool_watches'])==('ShadowMount+','1','1'),r; assert h.ok('GAME_PLACE','/data/nơi khác/x')[0]['tool_watches']=='0'; h.err('bad_path','GAME_PLACE','x')
    h.write('/data/shadowmount/config.ini',b'# scanpath=/data/no\nscan_depth = 2\nscanpath = "/mnt/usb0/PS5/" ; mine\r\n[x]\nscanpath=/data/pack\n'); r=h.ok('GAME_CHECK',GAME)[0]; assert r['tool_folders']=='/mnt/usb0/PS5|/data/pack' and r['tool_watches']=='0'; h.game('/data/pack/a/b'); assert h.ok('GAME_CHECK','/data/pack/a/b')[0]['tool_watches']=='1'; h.game('/data/pack/a/b/c'); assert h.ok('GAME_CHECK','/data/pack/a/b/c')[0]['tool_watches']=='0'
    h.processes(); shutil.rmtree(h.path('/data/shadowmount')); h.write(f'/user/app/{ID}/mount.lnk',b'/mnt/shadowmnt/X_1234\n'); h.tile(ID); r=h.ok('GAME_CHECK',GAME); assert r[1]['code']=='game_tool' and r[1]['detail']=='/mnt/shadowmnt/X_1234'; assert {x['id']:x['origin'] for x in h.ok('TITLES')[1:]}[ID]=='tool'; assert h.ok('TITLE',ID)[0]['folder_held']=='0'
    h.write('/.mounts',f'/system_ex/app/{ID}\t/mnt/shadowmnt/X\tnullfs\t{GAME}\n'.encode()); h.kill(); h.start(); assert h.ok('UNINSTALL','app',ID)[0]['gone']=='1' and h.mounts()==[] and h.read(GAME+'/eboot.bin')
    os.makedirs(h.path('/data/krakenmount')); h.write('/data/krakenmount/config.toml',b'scanpath = ["/data/a", \'/data/b\']\n'); r=h.ok('GAME_CHECK',GAME)[0]; assert (r['tool'],r['tool_running'],r['tool_folders'])==('Kraken Mount','0','/data/a|/data/b')
    s=socket.socket(); s.bind(('',h.port+2)); s.listen(); h.err('game_tool','GAME_ADD',GAME); s.close()

def remove_tool_game():
    'Gỡ game do công cụ khác nối: công cụ còn chạy và tệp còn nguyên thì từ chối; tắt rồi, hoặc tệp đã xoá, thì gỡ mối nối trước. Không bao giờ mất thư mục của người dùng'
    h=yield
    def held(source=GAME,top=False):
        h.write(f'/user/app/{ID}/mount.lnk',source.encode()+b'\n'); h.write(f'/user/app/{ID}/sce_sys/param.json',b'{}'); h.tile(ID); h.write('/.mounts',(f'/system_ex/app/{ID}\t{source[:87]}\tnullfs\t{source}\n'+(f'/system_ex/app/{ID}\t/data/backports/{ID}\tunionfs\t{source}\n' if top else '')).encode()); h.kill(); h.start()
    def delete(path):
        j=h.ok('JOB_START','delete',path)[0]['id']; wait(lambda:h.ok('JOB_STATUS',j)[0]['state']=='done',what='delete')
    held(); files=h.read(GAME+'/eboot.bin'); g=h.ok('GAME_SOURCE',ID)[0]; assert (g['origin'],g['source'],g['path'],g['blocked'],g['connected'],g['held'],g['running'])==('tool','folder',GAME,'','1','0','0') and int(g['bytes'])>90000,g
    h.processes('ShadowMountPlus.elf'); g=h.ok('GAME_SOURCE',ID)[0]; assert (g['tool'],g['tool_running'],g['held'])==('ShadowMount+','1','1'),g; before=h.snapshot(); e=h.err('game_tool','UNINSTALL','app',ID); assert 'ShadowMount+' in e and same(h.snapshot(),before)
    h.ok('LAUNCH',ID); assert h.ok('GAME_SOURCE',ID)[0]['running']=='1'; h.processes(); h.err('running','UNINSTALL','app',ID); h.ok('CLOSE'); assert same(h.snapshot(),before)
    h.processes('ShadowMountPlus.elf'); delete(GAME); g=h.ok('GAME_SOURCE',ID)[0]; assert (g['blocked'],g['held'])==('missing','0'),g; assert h.ok('UNINSTALL','app',ID)[0]['gone']=='1' and h.mounts()==[] and ID not in h.titles()
    h.processes(); h.game(); held(top=True); assert h.ok('UNINSTALL','app',ID)[0]['gone']=='1' and h.mounts()==[] and h.read(GAME+'/eboot.bin')==files and h.read(GAME+'/data/level.bin')
    long='/data/homebrew/'+'Tên rất dài '*6+'hết'; h.game(long); assert len(long.encode())>90; cut=long.encode()[:87].decode(errors='ignore'); held(long); h.write('/.mounts',f'/system_ex/app/{ID}\t{long}\tnullfs\t{long}\n'.encode()); g=h.ok('GAME_SOURCE',ID)[0]; assert (g['path'],g['blocked'])==(long,''),g
    os.unlink(h.path(f'/user/app/{ID}/mount.lnk')); g=h.ok('GAME_SOURCE',ID)[0]; assert (g['path'],g['blocked'])==(long,''),g; h.processes('shadowmountplus.elf'); assert h.ok('GAME_SOURCE',ID)[0]['held']=='1'; h.err('game_tool','UNINSTALL','app',ID); h.processes(); assert h.ok('UNINSTALL','app',ID)[0]['gone']=='1' and h.read(long+'/eboot.bin')==files
    # Chỉ biết 87 byte đầu, và có một thư mục KHÁC tên đúng bằng đoạn đó: không bao giờ được mời xoá nó, cũng không bao giờ nối nhầm nó.
    near='/data/homebrew/'+'x'*72; assert len(near)==87; h.game(near,'PPSA55509'); held(); h.write('/.mounts',f'/system_ex/app/{ID}\t{near}\tnullfs\t{GAME}\n'.encode()); os.unlink(h.path(f'/user/app/{ID}/mount.lnk')); h.kill(); h.start(); g=h.ok('GAME_SOURCE',ID)[0]; assert (g['path'],g['blocked'])==(near,'protected'),g
    h.kill(); h.start(PSVH_GAME='unregister'); h.err('sony','UNINSTALL','app',ID); assert h.mounts()==[] and h.read(near+'/eboot.bin') and h.read(GAME+'/eboot.bin')==files; h.kill(); h.start(); assert h.ok('UNINSTALL','app',ID)[0]['gone']=='1'
    h.write('/data/homebrew/Game.ffpkg',b'UFS'*9000); held('/mnt/shadowmnt/Game_1a2b'); h.write(f'/user/app/{ID}/mount_img.lnk',b'/data/homebrew/Game.ffpkg\n'); h.game('/mnt/shadowmnt/Game_1a2b'); g=h.ok('GAME_SOURCE',ID)[0]; assert (g['source'],g['path'],g['bytes'],g['blocked'],g['held'])==('image','/data/homebrew/Game.ffpkg','27000','','0'),g
    h.processes('shadowmountplus.elf'); assert h.ok('GAME_SOURCE',ID)[0]['held']=='1'; h.err('game_tool','UNINSTALL','app',ID); delete('/data/homebrew/Game.ffpkg'); assert h.ok('UNINSTALL','app',ID)[0]['gone']=='1' and h.mounts()==[]
    h=yield {'PSVH_GAME':'unregister'}
    h.write(f'/user/app/{ID}/mount.lnk',GAME.encode()+b'\n'); h.tile(ID); h.write('/.mounts',f'/system_ex/app/{ID}\t{GAME}\tnullfs\t{GAME}\n'.encode()); os.makedirs(h.path('/system_ex/app/'+ID)); h.kill(); h.start(PSVH_GAME='unregister'); before=h.snapshot(); h.err('sony','UNINSTALL','app',ID); assert same(h.snapshot(),before)
    h=yield {'PSVH_GAME':'busy'}
    h.write(f'/user/app/{ID}/mount.lnk',GAME.encode()+b'\n'); h.tile(ID); h.write('/.mounts',f'/system_ex/app/{ID}\t{GAME}\tnullfs\t{GAME}\n'.encode()); os.makedirs(h.path('/system_ex/app/'+ID)); h.kill(); h.start(PSVH_GAME='busy'); before=h.snapshot(); h.err('game_in_use','UNINSTALL','app',ID); assert same(h.snapshot(),before)

def disk_image():
    'Ảnh .exfat: nhận ra game mà không gắn, gắn chỉ đọc, chơi, khởi động lại, gỡ sạch; ảnh hỏng, ảnh trên USB và loại khác bị từ chối'
    h=yield
    img=image(h); before=h.snapshot(); r=h.ok('GAME_CHECK',img); assert len(r)==1 and r[0]['source']=='image' and r[0]['id']==ID and r[0]['name']=='Vườn thử nghiệm' and same(h.snapshot(),before),r
    r=h.ok('GAME_ADD',img)[0]; assert r['state']=='ready' and r['source']=='image' and r['path']==img and h.mounts()==[('/mnt/psviethoa/'+ID,'/dev/lvd0','exfatfs'),('/system_ex/app/'+ID,'/mnt/psviethoa/'+ID,'nullfs')]; h.ok('LAUNCH',ID); h.err('running','GAME_REMOVE',ID); h.ok('CLOSE')
    assert {x['id']:x['origin'] for x in h.ok('TITLES')[1:]}[ID]=='image'; h.kill(); h.start(); assert h.ok('GAME_CONNECT',ID)[0]['state']=='ready' and len(h.mounts())==2; h.reboot(); wait(lambda:h.state()=='ready',what='image back'); h.ok('GAME_REMOVE',ID); assert h.mounts()==[] and os.listdir(h.path('/dev'))==[]; shutil.rmtree(h.path('/mnt/psviethoa')); assert same(h.snapshot(),before)
    b=h.read(img); h.write('/data/cut.exfat',b[:-5000]); assert 'image_damaged' in problems(h,'/data/cut.exfat'); h.err('image_damaged','GAME_ADD','/data/cut.exfat'); h.write('/data/s.exfat',exfat(sce_sys(ID),12)); assert 'image_format' in problems(h,'/data/s.exfat'); h.write('/data/a.ffpkg',b); assert problems(h,'/data/a.ffpkg')=={'image_format':('1','.ffpkg')}; h.write('/data/a.txt',b); assert 'game_none' in problems(h,'/data/a.txt'); h.write('/data/e.exfat',exfat({'a/b':b'x'})); assert 'game_none' in problems(h,'/data/e.exfat'); h.write('/mnt/usb0/a.exfat',b); assert problems(h,'/mnt/usb0/a.exfat')=={'image_usb':('1','/mnt/usb0/a.exfat')}
    h.ok('GAME_ADD',img); h.kill(); h.write(img,b[:-5000]); h.reboot(); time.sleep(.8); assert h.mounts()==[] and h.state()=='disconnected' and os.listdir(h.path('/dev'))==[]
    for step,code in (('lvd','image_refused'),('image','image_refused'),('nmount','game_connect'),('register','game_register')):
        h=yield {'PSVH_GAME':step}
        img=image(h); before=h.snapshot(); h.err(code,'GAME_ADD',img); shutil.rmtree(h.path('/mnt/psviethoa'),ignore_errors=True); assert same(h.snapshot(),before) and h.book()==[] and (not os.path.isdir(h.path('/dev')) or os.listdir(h.path('/dev'))==[]),step

def launch_error_but_open():
    'Máy báo lỗi mở game mà game vẫn chạy: trả OK; mở lần nữa khi đang chạy thì lỗi vẫn là lỗi'
    h=yield {'PSVH_LAUNCH_ERR':'1'}
    h.ok('GAME_ADD',GAME); r=h.ok('LAUNCH',ID)[0]; assert int(r['app_id'])>0 and h.ok('GAMES')[1]['running']=='1',r
    assert '816b000d' in h.err('sony','LAUNCH',ID); h.ok('CLOSE'); h.ok('GAME_REMOVE',ID)

def broken_images():
    'Ảnh đĩa bị xáo trộn ngẫu nhiên: helper chỉ trả lời, không bao giờ chết hay lặp mãi'
    h=yield
    b=h.read(image(h)); rnd=random.Random(5)
    for i in range(int(os.environ.get('PSVH_FUZZ','250'))):
        x=bytearray(b)
        for _ in range(rnd.choice((1,2,8,60))):
            at=rnd.choice((rnd.randrange(60,120),rnd.randrange(24*512,24*512+400),rnd.randrange(len(x)-3*4096,len(x)),rnd.randrange(len(x)))); x[at]=rnd.choice((0,1,255,rnd.randrange(256)))
        h.write('/data/f.exfat',bytes(x[:rnd.choice((len(x),len(x),rnd.randrange(len(x))))])); t=time.time(); r=h('GAME_CHECK','/data/f.exfat'); assert r.startswith('OK') and time.time()-t<5*SLOW,(i,r)

def all_at_once():
    'Nhiều máy tính cùng ra lệnh: mỗi game đúng một mối nối, không khoá chết, không để sót'
    h=yield
    before=h.snapshot(); ids=[f'PPSA5560{i}' for i in range(4)]
    for i in ids: h.game('/data/m/'+i,i)
    h.write('/data/z.pkg',package(size=3<<20)); start=h.snapshot(); stop=time.time()+4
    def spin(k):
        r=random.Random(k)
        while time.time()<stop:
            i=r.choice(ids); c=r.choice([('GAME_ADD','/data/m/'+i),('GAME_REMOVE',i),('GAME_CONNECT',i),('GAMES',),('TITLES',),('GAME_CHECK','/data/m/'+i),('LAUNCH',i),('CLOSE',),('TITLE',i),('LOCAL_INSTALL','/data/z.pkg','z','keep'),('LOCAL_STATUS',),('INFO',)]); assert h(*c)[:3] in ('OK\n','OK\t','ERR'),c
    with ThreadPoolExecutor(8) as p: list(p.map(spin,range(8)))
    h('CLOSE'); on=[m[0] for m in h.mounts()]; assert len(on)==len(set(on)),on
    for i in ids: h('GAME_REMOVE',i)
    assert h.mounts()==[] and h.book()==[]; wait(lambda:all(x['state'] in ('done','failed') for x in h.ok('LOCAL_STATUS')[1:]),30,'installs'); shutil.rmtree(h.path('/user/app/PPSA66601'),ignore_errors=True); h.tile('PPSA66601',False); shutil.rmtree(h.path('/user/bgft'),ignore_errors=True); assert same(h.snapshot(),start)

def remove_random():
    'Thử ngẫu nhiên việc gỡ game (gói, helper, ShadowMount+ nullfs/unionfs/mount.lnk/mount_img.lnk, đường dẫn dài >87 byte, USB, dùng chung/lồng nhau, công cụ/game đang chạy)'
    rnd=random.Random(int(os.environ.get('PSVH_TEST_SEED','140'))); TID2='PPSA55502'
    # Bảo đảm mọi nhánh chính đều xuất hiện ít nhất một lần, sau đó trộn thêm các vòng ngẫu nhiên hoàn toàn.
    plan=[
        ('package','/data/homebrew','short',False,False,False,False,'none',''),
        ('helper','/data/homebrew','vi_space',False,True,False,False,'none',''),
        ('helper','/mnt/usb0/homebrew','long87',False,True,True,False,'inside',''),
        ('helper','/data/homebrew','short',False,True,False,True,'shared',''),
        ('tool_folder','/data/homebrew','short',False,True,False,False,'none',''),
        ('tool_folder','/data/homebrew','vi_space',True,True,True,False,'none',''),
        ('tool_folder','/data/homebrew','short',True,False,True,False,'none',''),
        ('tool_folder','/mnt/usb0/homebrew','long87',False,False,True,False,'none',''),
        ('tool_folder','/mnt/usb0/homebrew','long87',False,False,False,False,'none','unregister'),
        ('tool_folder','/data/homebrew','vi_space',True,True,False,False,'none','unregister'),
        ('tool_folder','/data/homebrew','short',False,True,False,False,'none','busy'),
        ('tool_image','/data/homebrew','vi_space',False,True,True,False,'none',''),
        ('tool_image','/mnt/usb0/homebrew','long87',True,True,False,False,'shared',''),
        ('tool_image','/data/homebrew','short',False,True,False,True,'none',''),
    ]
    for _ in range(18):
        kind=rnd.choice(('package','helper','tool_folder','tool_folder','tool_image'))
        base=rnd.choice(('/data/homebrew','/mnt/usb0/homebrew'))
        pstyle=rnd.choice(('short','vi_space','long87'))
        unionfs=rnd.choice((False,True)) if kind in ('tool_folder','tool_image') else False
        has_lnk=rnd.choice((False,True)) if kind=='tool_folder' else True
        tool_run=rnd.choice((False,True))
        game_run=rnd.random()<0.25
        other=rnd.choice(('none','none','shared','inside')) if kind in ('helper','tool_folder') else (rnd.choice(('none','shared')) if kind=='tool_image' else 'none')
        fault='unregister' if (not game_run and rnd.random()<0.2) else ''
        plan.append((kind,base,pstyle,unionfs,has_lnk,tool_run,game_run,other,fault))
    def user_hashes(h):
        out={}
        for top in ('/data/homebrew','/mnt/usb0/homebrew'):
            p=h.path(top)
            if not os.path.isdir(p): continue
            for d,_,fs in os.walk(p):
                rel=d[len(h.root):]
                for f in fs: out[rel+'/'+f]=hashlib.md5(open(d+'/'+f,'rb').read()).hexdigest()
        return out
    def check_user(h,before_u,deleted):
        for rel,dig in before_u.items():
            if deleted and (rel==deleted or rel.startswith(deleted+'/')): continue
            p=h.path(rel); assert os.path.isfile(p) and hashlib.md5(open(p,'rb').read()).hexdigest()==dig,f'mất hoặc đổi tệp người dùng {rel} (deleted={deleted})'
    round_errs=[]
    for idx,(kind,base,pstyle,unionfs,has_lnk,tool_run,game_run,other,fault) in enumerate(plan):
        cfg=f'r{idx}({kind},base={base},path={pstyle},unionfs={unionfs},lnk={has_lnk},tool={tool_run},run={game_run},other={other},fault={fault})'
        h=yield {'PSVH_GAMES_MS':'90000','PSVH_USB_DEV':'1'}
        try:
            shutil.rmtree(h.path(GAME),ignore_errors=True)
            if kind=='tool_image':
                src=f'{base}/Img{idx}.ffpkg' if pstyle=='short' else (f'{base}/Ảnh đĩa có dấu {idx}.ffpkg' if pstyle=='vi_space' else f'{base}/'+'Ảnh đĩa dài có dấu '*4+f'i{idx}.ffpkg')
            else:
                src=f'{base}/G{idx}' if pstyle=='short' else (f'{base}/Vườn thử nghiệm {idx}' if pstyle=='vi_space' else f'{base}/'+'Thư mục dài có dấu '*4+f'g{idx}')
            inner=None
            if kind=='package':
                h.write(f'/user/app/{ID}/app.pkg',package(f'UP9000-{ID}_00-ABCDEFGHIJKLMNOP',1<<20)); h.tile(ID)
                if fault: h.kill(); h.start(PSVH_GAMES_MS='90000',PSVH_USB_DEV='1',PSVH_GAME=fault)
            elif kind=='helper':
                h.game(src,ID); h.ok('GAME_ADD',src)
                if other=='inside': inner=src+'/sub/Game lồng'; h.game(inner,TID2)
                elif other=='shared': h.write(f'/user/app/{TID2}/mount.lnk',src.encode()+b'\n'); h.write(f'/user/app/{TID2}/sce_sys/param.json',b'{}'); h.tile(TID2)
                if fault: h.kill(); h.start(PSVH_GAMES_MS='90000',PSVH_USB_DEV='1',PSVH_GAME=fault)
            elif kind=='tool_folder':
                h.game(src,ID)
                if other=='inside': inner=src+'/sub/Game lồng'; h.game(inner,TID2)
                elif other=='shared': h.write(f'/user/app/{TID2}/mount.lnk',src.encode()+b'\n'); h.write(f'/user/app/{TID2}/sce_sys/param.json',b'{}'); h.tile(TID2)
                h.write(f'/user/app/{ID}/sce_sys/param.json',b'{}')
                if has_lnk: h.write(f'/user/app/{ID}/mount.lnk',src.encode()+b'\n')
                h.tile(ID); os.makedirs(h.path('/system_ex/app/'+ID),exist_ok=True)
                mlines=f'/system_ex/app/{ID}\t{src}\tnullfs\t{src}\n'+(f'/system_ex/app/{ID}\t/data/backports/{ID}\tunionfs\t{src}\n' if unionfs else '')
                h.write('/.mounts',mlines.encode()); h.kill(); h.start(PSVH_GAMES_MS='90000',PSVH_USB_DEV='1',**({'PSVH_GAME':fault} if fault else {}))
            elif kind=='tool_image':
                mp=f'/mnt/shadowmnt/Img_{idx}'; h.write(src,b'UFS'*4000); h.game(mp,ID)
                h.write(f'/user/app/{ID}/sce_sys/param.json',b'{}'); h.write(f'/user/app/{ID}/mount_img.lnk',src.encode()+b'\n')
                if has_lnk: h.write(f'/user/app/{ID}/mount.lnk',mp.encode()+b'\n')
                h.tile(ID); os.makedirs(h.path('/system_ex/app/'+ID),exist_ok=True)
                if other=='shared':
                    mp2=f'/mnt/shadowmnt/Other_{idx}'; h.game(mp2,TID2); h.write(f'/user/app/{TID2}/mount.lnk',mp2.encode()+b'\n'); h.write(f'/user/app/{TID2}/mount_img.lnk',src.encode()+b'\n'); h.write(f'/user/app/{TID2}/sce_sys/param.json',b'{}'); h.tile(TID2)
                mlines=f'/system_ex/app/{ID}\t{mp}\tnullfs\t{mp}\n'+(f'/system_ex/app/{ID}\t/data/backports/{ID}\tunionfs\t{mp}\n' if unionfs else '')
                h.write('/.mounts',mlines.encode()); h.kill(); h.start(PSVH_GAMES_MS='90000',PSVH_USB_DEV='1',**({'PSVH_GAME':fault} if fault else {}))
            h.processes('ShadowMountPlus.elf') if tool_run else h.processes()
            if game_run: h.ok('LAUNCH',ID)
            ufiles=user_hashes(h)
            # (d) GAME_SOURCE không đổi gì trên máy
            snap0=h.snapshot(); g=h.ok('GAME_SOURCE',ID)[0]; assert same(h.snapshot(),snap0),'GAME_SOURCE đổi trạng thái'
            assert g['running']==('1' if game_run else '0'),g
            # (e) blocked khác rỗng thì có lý do đúng (và ngược lại)
            if kind=='package':
                assert g['origin']=='package' and g['path'].endswith('/app.pkg'),g
            elif kind=='helper':
                exp_b='shared' if other=='shared' else ('inside' if other=='inside' else '')
                assert (g['origin'],g['source'],g['path'],g['blocked'])==('folder','folder',src,exp_b),g
                # Công cụ gắn đang chạy và theo dõi thư mục này: nó sẽ đưa game trở lại, và có thể nối lại đúng lúc Sony đang xoá.
                assert g.get('held','0')==('1' if tool_run else '0'),g
                if exp_b=='shared': assert g['other']==TID2,g
                if exp_b=='inside': assert g['other']==inner,g
            elif kind=='tool_folder':
                assert g['origin']=='tool' and g['source']=='folder' and g['connected']=='1',g
                # Đường dẫn dài bị bảng gắn cắt ở 87 byte, không có mount.lnk: helper tìm lại đủ đường dẫn theo số inode.
                exp_b='shared' if other=='shared' else ('inside' if other=='inside' else '')
                assert g['path']==src and g['blocked']==exp_b,g
                if exp_b=='shared': assert g['other']==TID2,g
                if exp_b=='inside': assert g['other']==inner,g
                assert g['held']==('1' if tool_run else '0'),g
            elif kind=='tool_image':
                exp_b='shared' if other=='shared' else ''
                assert (g['origin'],g['source'],g['connected'],g['path'],g['blocked'])==('tool','image','1',src,exp_b),g
                if exp_b=='shared': assert g['other']==TID2,g
                assert g['held']==('1' if tool_run else '0'),g
            want_delete=(kind!='package' and g.get('blocked','')=='')
            deleted=None
            if game_run:
                before_u=h.snapshot(); r=h('UNINSTALL','app',ID); assert h.p.poll()!=13,'exit 13'
                assert r.startswith('ERR\terror=running\t'),r; assert same(h.snapshot(),before_u),'lỗi running đổi trạng thái'
                check_user(h,ufiles,None); h.ok('CLOSE')
            elif want_delete and g.get('held')=='1':
                j=h.ok('JOB_START','delete',g['path'])[0]['id']; wait(lambda:h.ok('JOB_STATUS',j)[0]['state'] in ('done','failed'),what='delete')
                assert h.ok('JOB_STATUS',j)[0]['state']=='done'; deleted=g['path']; check_user(h,ufiles,deleted)
                before_u=h.snapshot(); r=h('UNINSTALL','app',ID); assert h.p.poll()!=13,'exit 13'
                if fault: assert r.startswith('ERR\t'),r; assert same(h.snapshot(),before_u),'lỗi UNINSTALL đổi trạng thái'
                else: assert r.startswith('OK\t') and rows(r)[0]['gone']=='1' and ID not in h.titles() and all(ID not in m[0] for m in h.mounts()),r
            else:
                before_u=h.snapshot(); r=h('UNINSTALL','app',ID); assert h.p.poll()!=13,'exit 13'
                if kind in ('helper','tool_folder','tool_image') and tool_run:
                    assert r.startswith('ERR\terror=game_tool\t'),r; assert same(h.snapshot(),before_u),'lỗi game_tool đổi trạng thái'
                elif fault:
                    assert r.startswith('ERR\t'),r; assert same(h.snapshot(),before_u),'lỗi UNINSTALL đổi trạng thái'
                else:
                    assert r.startswith('OK\t') and rows(r)[0]['gone']=='1' and ID not in h.titles() and all(ID not in m[0] for m in h.mounts()),r
                    check_user(h,ufiles,None)
                    if want_delete:
                        j=h.ok('JOB_START','delete',g['path'])[0]['id']; wait(lambda:h.ok('JOB_STATUS',j)[0]['state'] in ('done','failed'),what='delete')
                        assert h.ok('JOB_STATUS',j)[0]['state']=='done'; deleted=g['path']
            check_user(h,ufiles,deleted)
            assert h.p.poll()!=13,'exit 13'
        except BaseException as e:
            round_errs.append(f'{cfg}: {e}')
    assert not round_errs,f'{len(round_errs)}/{len(plan)} rounds failed:\n'+'\n'.join(round_errs[:12])

def remove_edge_cases():
    'Lệnh lạ khi gỡ: mã game sai, ứng dụng homebrew BREW00001, ô trang web'
    h=yield {'PSVH_GAMES_MS':'90000'}
    for bad in ('','PPSA','ppsa12345','PPSA123456','../PPSA01','123456789'):
        h.err('bad_title','GAME_SOURCE',bad); h.err('bad_title','UNINSTALL','app',bad)
    h.err('bad_title','UNINSTALL','app','NPXS20001')
    # Homebrew BREW00001
    h.write('/user/app/BREW00001/app.pkg',package('UP9000-BREW00001_00-0000000000000001',1<<20))
    h.write('/user/appmeta/BREW00001/param.json',json.dumps({'titleId':'BREW00001','contentVersion':'01.000.000','localizedParameters':{'defaultLanguage':'en-US','en-US':{'titleName':'Homebrew Store'}}}).encode())
    h.tile('BREW00001'); t={x['id']:x for x in h.ok('TITLES')[1:]}; assert (t['BREW00001']['origin'],t['BREW00001']['game'])==('package','0')
    g=h.ok('GAME_SOURCE','BREW00001')[0]; assert g['origin']=='package' and g['path']=='/user/app/BREW00001/app.pkg',g
    assert h.ok('UNINSTALL','app','BREW00001')[0]['gone']=='1' and not os.path.exists(h.path('/user/app/BREW00001'))
    # Ô trang web: TITLES và GAME_SOURCE phải cùng origin=web
    h.write('/user/app/PLDM00001/sce_sys/param.json',json.dumps({'titleId':'PLDM00001','applicationCategoryType':65536,'deeplinkUri':'http://127.0.0.1:8084/','localizedParameters':{'defaultLanguage':'en-US','en-US':{'titleName':'Payload Manager'}}}).encode())
    h.tile('PLDM00001'); assert {x['id']:x['origin'] for x in h.ok('TITLES')[1:]}['PLDM00001']=='web'
    assert h.ok('GAME_SOURCE','PLDM00001')[0]['origin']=='web'

def remove_package_and_mount():
    'Game có cả gói (app.pkg) lẫn mối nối (nullfs và nullfs+unionfs): phải gỡ mối nối trước khi trình cài của Sony chạy, không bao giờ thoát mã 13'
    h=yield {'PSVH_GAMES_MS':'90000'}
    h.write(f'/user/app/{ID}/app.pkg',package(f'UP9000-{ID}_00-ABCDEFGHIJKLMNOP',1<<20)); h.write(f'/user/app/{ID}/mount.lnk',GAME.encode()+b'\n'); h.tile(ID); os.makedirs(h.path('/system_ex/app/'+ID),exist_ok=True)
    h.write('/.mounts',f'/system_ex/app/{ID}\t{GAME}\tnullfs\t{GAME}\n'.encode()); h.kill(); h.start(PSVH_GAMES_MS='90000')
    r=h.ok('UNINSTALL','app',ID)[0]; assert r['gone']=='1' and h.mounts()==[] and h.read(GAME+'/eboot.bin')
    # Có thêm lớp unionfs đè lên nullfs cùng lúc với app.pkg
    h=yield {'PSVH_GAMES_MS':'90000'}
    h.write(f'/user/app/{ID}/app.pkg',package(f'UP9000-{ID}_00-ABCDEFGHIJKLMNOP',1<<20)); h.write(f'/user/app/{ID}/mount.lnk',GAME.encode()+b'\n'); h.tile(ID); os.makedirs(h.path('/system_ex/app/'+ID),exist_ok=True)
    h.write('/.mounts',f'/system_ex/app/{ID}\t{GAME}\tnullfs\t{GAME}\n/system_ex/app/{ID}\t/data/backports/{ID}\tunionfs\t{GAME}\n'.encode()); h.kill(); h.start(PSVH_GAMES_MS='90000')
    r=h.ok('UNINSTALL','app',ID)[0]; assert r['gone']=='1' and h.mounts()==[] and h.read(GAME+'/eboot.bin')

def run(test):
    g=test(); env=next(g); h=None; t=time.time()
    try:
        while True:
            h=Helper(**(env or {}))
            try: env=g.send(h)
            finally: h.close()
    except StopIteration: print(f'ok    {test.__name__} ({time.time()-t:.1f}s) {test.__doc__}',flush=True)
    except BaseException as e:
        import traceback; failures.append(test.__name__); print(f'FAIL  {test.__name__}: {e!r}'); traceback.print_exc()
tests=[package_from_usb,package_ps4,package_drive_pulled,package_computer_leaves,package_refused,package_given_up,package_server,check_folder,add_play_remove,every_step_fails,firmware_13,helper_dies,cannot_unmount,removal_refused,after_restart,restore_guard,repairs,other_tools,remove_tool_game,disk_image,launch_error_but_open,broken_images,all_at_once,remove_random,remove_edge_cases,remove_package_and_mount]
only=sys.argv[2:]; tests=[t for t in tests if not only or t.__name__ in only]
with ThreadPoolExecutor(8) as pool: list(pool.map(run,tests))
print('FAILED: '+', '.join(failures) if failures else f'{len(tests)} game tests passed'); sys.exit(bool(failures))
