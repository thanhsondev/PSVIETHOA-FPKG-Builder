"""Test engine cheat trên máy giả (make test): chạy các bài tự kiểm tra của ps5upload, rồi bật tắt cheat trên một game giả mà bộ nhớ là tệp (host_cheats.c).

SPDX-License-Identifier: GPL-3.0-or-later"""
from freeports import free_ports
import base64,json,os,random,shutil,signal,socket,subprocess,sys,tempfile,threading,time
here=os.path.dirname(os.path.abspath(__file__)); helper=os.path.dirname(here); binary=os.path.abspath(sys.argv[1]) if len(sys.argv)>1 else os.path.join(helper,'build/host/psviethoa-helper-host')
G='PPSA01234'; V='01.004.000'; EXE=0x400000; LIB=0x900000; PRX=0xa00000; HEAP=0x2000000
OURS='/data/psviethoa/helper/cheats'; INBOX='/data/psviethoa/helper/inbox'; STATE=OURS+'/state'
ports=free_ports(); lock=threading.Lock(); failures=[]
rnd=random.Random(7); CODE=bytes(rnd.randrange(1,255) for _ in range(0x20000))
CODE=CODE[:0x8000]+b'\xcc'*0x400+CODE[0x8400:0x9000]+b'\0'*0x400+CODE[0x9400:]

class Game:
    def __init__(self,**env):
        with lock: self.port=next(ports)
        self.dir=tempfile.mkdtemp(prefix='psvh-cheats-'); self.root=self.dir+'/ps5'; self.env=env; self.p=None
        subprocess.run([sys.executable, os.path.join(here, 'fixture.py'), self.root], check=True)
        os.makedirs(self.root + '/data/psviethoa/helper', exist_ok=True)
        open(self.root + '/data/psviethoa/helper/page.json', 'wb').write(b'{"tile":false,"lan":false}\n')
        self.load()
        self.start()
    def start(self,**env):
        self.p=subprocess.Popen([binary],env={**os.environ,'PSVH_ROOT':self.root,'PSVH_PORT':str(self.port),'PSVH_FTP_PORT':str(self.port+1),**self.env,**env},stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        for _ in range(200):
            try: self('HELLO'); return
            except OSError: time.sleep(.03)
        raise RuntimeError('helper not up')
    def raw(self,*fields,timeout=25):
        enc=lambda s:''.join('%%%02X'%ord(c) if c<' ' or c=='%' else c for c in s)
        with socket.create_connection(('127.0.0.1',self.port),timeout=timeout) as s:
            s.sendall(('\t'.join(map(enc,fields))+'\n').encode()); data=b''
            while (b:=s.recv(65536)): data+=b
        return data.decode()
    def __call__(self,c,*a): return self.raw(c,'vi',*a) if c.startswith('CHEAT') else self.raw(c,*a)
    @staticmethod
    def fields(line):
        import urllib.parse
        return {k:urllib.parse.unquote(v) for k,v in (x.split('=',1) for x in line.split('\t')[1:])}
    def ok(self,*f):
        r=self(*f); assert r.startswith('OK'),(f,r); lines=r.rstrip('\n').split('\n'); h=self.fields(lines[0]); h['rows']=[self.fields(x) for x in lines[1:]]; return h
    def err(self,code,*f):
        r=self(*f); assert r.startswith('ERR'),(f,r); e=self.fields(r.strip('\n')); assert e['error']=='cheat_'+code,(code,f,r); return e['detail']
    def path(self,p): return self.root+p
    def write(self,p,b):
        os.makedirs(os.path.dirname(self.path(p)),exist_ok=True); open(self.path(p),'wb').write(b if isinstance(b,bytes) else b.encode())
    # Bộ nhớ của game giả.
    def mem(self,base): return self.path(f'/sim/{G}/{base:x}.bin')
    def load(self,lib=b'\x11'*0x4000):
        self.write(f'/sim/{G}/modules',f'0 {EXE:x} 20000 /mnt/sandbox/{G}_000/app0/eboot.bin\n5 {LIB:x} 4000 /system/common/lib/libkernel_sys.sprx\n7 {PRX:x} 4000 /mnt/sandbox/{G}_000/app0/sce_module/game.prx\n- {PRX+0x4000:x} 1000 next\n- {HEAP:x} 4000 heap\n')
        for base,data in ((EXE,CODE),(LIB,lib),(PRX,b'\x22'*0x4000),(PRX+0x4000,bytes(0x1000)),(HEAP,bytes(0x4000))): self.write(f'/sim/{G}/{base:x}.bin',data)
    def peek(self,at,n,base=EXE):
        with open(self.mem(base),'rb') as f: f.seek(at); return f.read(n)
    def poke(self,at,b,base=EXE):
        with open(self.mem(base),'r+b') as f: f.seek(at); f.write(b)
    def clean(self): return open(self.mem(EXE),'rb').read()==CODE
    def run(self,fresh=True):
        self.ok('CLOSE'); 
        if fresh: self.load()
        self.ok('LAUNCH',G)
    # Cheat.
    def json(self,mods,name=f'{G}_{V}.json',folder=OURS+'/json',**top): self.write(f'{folder}/{name}',json.dumps({'name':'Astro Garden','id':G,'version':V,'process':'eboot.bin','mods':mods,**top}))
    def cheats(self): return {c['name']:c for c in self.ok('CHEAT_LIST',G)['rows'] if 'cheat' in c}
    def id(self,name): return self.cheats()[name]['cheat']
    def set(self,name,on=True): return self.ok('CHEAT_SET',G,self.id(name),'on' if on else 'off')['rows'][0]
    def auto(self,name,on=True): return self.ok('CHEAT_AUTO',G,self.id(name),'on' if on else 'off')['rows'][0]
    def until(self,test,why,limit=12):
        end=time.time()+limit
        while time.time()<end:
            if test(): return
            time.sleep(.05)
        raise AssertionError(why+'\n'+open(self.path('/data/psviethoa/helper/helper.log')).read()[-2500:])
    def log(self): return open(self.path('/data/psviethoa/helper/helper.log')).read()
    def kill(self):
        if self.p and self.p.poll() is None: self.p.send_signal(signal.SIGKILL)
        if self.p: self.p.wait()
    def close(self): self.kill(); shutil.rmtree(self.dir,ignore_errors=True)

def place(at,on,**k): return {'offset':f'{at:X}','on':on,'off':CODE[at:at+len(bytes.fromhex(on.replace('-','')))].hex().upper(),**k}
def mod(name,*places,**k): return {'name':name,'type':'checkbox','memory':list(places),**k}
HP=mod('Infinite Health',place(0x1000,'9090909090')); AMMO=mod('Ammo',place(0x2000,'90-90 90'),place(0x2100,'EB'))

def switch_on_and_off():
    'Bật ghi đúng byte, tắt trả đúng byte gốc; sai game, sai phiên bản, game không chạy, cheat lạ đều bị từ chối và không ghi gì'
    g=yield
    g.json([HP,AMMO]); g.json([mod('Old one',place(0x3000,'90'))],name=f'{G}_01.003.000.json',version='01.003.000'); g.json([HP],name='PPSA07777_01.000.000.json')
    i=g.id('Infinite Health'); g.err('not_running','CHEAT_SET',G,i,'on'); g.run()
    c=g.set('Infinite Health'); assert c['on']=='1' and c['state']=='applied' and g.peek(0x1000,5)==b'\x90'*5; g.set('Ammo'); assert g.peek(0x2000,3)==b'\x90'*3 and g.peek(0x2100,1)==b'\xeb'
    assert g.err('wrong_version','CHEAT_SET',G,g.id('Old one'),'on')==f'01.003.000|{V}' and g.cheats()['Old one']['fits']=='0'
    g.err('unknown_cheat','CHEAT_SET',G,'00000000000000aa','on'); g.err('bad_request','CHEAT_SET',G,'xyz','on'); g.err('bad_request','CHEAT_SET','../../x',i,'on')
    other=[x for x in g.ok('CHEAT_LIST','PPSA07777')['rows'] if 'cheat' in x][0]; assert g.err('other_game','CHEAT_SET','PPSA07777',other['cheat'],'on')==G
    c=g.set('Infinite Health',False); assert c['on']=='0' and g.peek(0x1000,5)==CODE[0x1000:0x1005]; assert g.ok('CHEAT_OFF')['off']=='1' and g.clean()

def every_format():
    'JSON, SHN (thuộc tính, thẻ con, UTF-16), MC4 và XML đều đọc và ghi đúng'
    g=yield
    h=lambda at,n:CODE[at:at+n].hex('-').upper()
    shn=f'''<?xml version="1.0" encoding="utf-16"?><Trainer Game="Astro &amp; Garden" Moder="Someone" Cusa="{G}" Version="{V}"><Cheat Text="Shn child" Description="&#x1F600; note"><Cheatline><Offset>1000</Offset><Section>0</Section><ValueOn>
      90-90-90</ValueOn><ValueOff>{h(0x1000,3)}</ValueOff></Cheatline></Cheat><Cheat Text="Shn attribute"><Cheatline Offset="1100" ValueOn="9090" ValueOff="{h(0x1100,2)}" Absolute="false"/></Cheat></Trainer>'''
    g.write(f'/data/GoldHEN/cheats/shn/{G}_{V}.shn',b'\xff\xfe'+shn.encode('utf-16-le'))
    plain=shn.replace('Shn','Mc4').replace('1000','1200').replace(h(0x1000,3),h(0x1200,3)).replace('1100','1300').replace(h(0x1100,2),h(0x1300,2)).replace('utf-16','utf-8').replace('<','&lt;').replace('>','&gt;').replace('"','\\&quot;').encode()
    plain+=bytes([16-len(plain)%16])*(16-len(plain)%16); ssl=shutil.which('openssl'); names=['Shn child','Shn attribute']
    if ssl:
        enc=subprocess.run([ssl,'enc','-aes-256-cbc','-nopad','-K',b'304c6528f659c766110239a51cl5dd9c'.hex(),'-iv',b'u@}kzW2u[u(8DWar'.hex()],input=plain,capture_output=True,check=True).stdout
        g.write(f'/data/etaHEN/cheats/mc4/{G}_{V}.mc4',base64.b64encode(enc)); names+=['Mc4 child','Mc4 attribute']
    pat=lambda at,n:' '.join('%02x'%b for b in CODE[at:at+n])
    call=0x5000; target=0x5400; code=bytearray(CODE); code[call:call+5]=b'\xe8'+(target-call-5).to_bytes(4,'little')
    g.write(f'/data/GoldHEN/patches/xml/{G}.xml',f'''<Patch><TitleID><ID>{G}</ID></TitleID>
      <Metadata Title="Astro Garden" Name="60 FPS" Note="Smooth" Author="Someone" PatchVer="1.0" AppVer="{V}" ImageBase="0x10000" AppElf="eboot.bin"><PatchList><!-- <Line Type="bytes" Address="0x0" Value="ff"/> -->
        <Line Type="bytes" Address="0x{0x10000+0x4000:x}" Value="c3"/><Line Type="mask" Address="{pat(0x4100,6)} ?? {pat(0x4107,4)}" Value="9090" Offset="+2"/><Line Type="mask_jump32" Address="{pat(0x4200,8)}" Target="{pat(0x4300,8)}" Size="6" Value="909090"/><Line Type="patchCall" Address="0x{0x10000+call:x}" Value="c390"/></PatchList></Metadata>
      <Metadata Title="Astro Garden" Name="Other build" Author="x" AppVer="01.000.000" ImageBase="0x0" AppElf="eboot.bin"><PatchList><Line Type="bytes" Address="0x4000" Value="c3"/></PatchList></Metadata>
      <Metadata Title="Astro Garden" Name="No version" Author="x" ImageBase="0x0" AppElf="eboot.bin"><PatchList><Line Type="bytes" Address="0x4000" Value="c3"/></PatchList></Metadata>
      <Metadata Title="Astro Garden" Name="No match" Author="x" AppVer="mask" AppElf="eboot.bin"><PatchList><Line Type="mask" Address="01 02 03 04 05 06 07 08 09" Value="c3"/></PatchList></Metadata></Patch>''')
    g.run(); g.poke(0,bytes(code)); before=g.peek(0,0x20000); l=g.ok('CHEAT_LIST',G); c={x['name']:x for x in l['rows'] if 'cheat' in x}; assert c['Shn child']['hint'].endswith('note') and '\U0001f600' in c['Shn child']['hint']
    assert [x for x in l['rows'] if x.get('format')=='shn' and 'cheat' not in x][0]['author']=='Someone' and c['60 FPS']['made_for']==V and c['Other build']['fits']=='0' and c['No match']['fits']=='-1'
    for n in names: assert g.set(n)['state']=='applied',n
    assert g.peek(0x1000,3)==b'\x90'*3 and g.peek(0x1100,2)==b'\x90'*2 and (not ssl or g.peek(0x1200,3)==b'\x90'*3)
    g.err('wrong_version','CHEAT_SET',G,c['Other build']['cheat'],'on'); assert g.err('pattern_missing','CHEAT_SET',G,c['No match']['cheat'],'on')=='1' and g.err('bad_cheat','CHEAT_SET',G,c['No version']['cheat'],'on')=='version|0'
    assert g.set('60 FPS')['state']=='applied'; assert g.peek(0x4000,1)==b'\xc3' and g.peek(0x4102,2)==b'\x90\x90' and g.peek(target,2)==b'\xc3\x90'
    assert g.peek(0x4200,6)==b'\xe9'+(0x4300-0x4205).to_bytes(4,'little')+b'\x90' and g.peek(0x4300,8)==b'\x90\x90\x90\xe9'+(0x4206-0x4308).to_bytes(4,'little',signed=True)
    for n in names+['60 FPS']: g.set(n,False)
    assert g.peek(0,0x20000)==before

def nothing_half_written():
    'Byte không khớp, module hệ thống, ghi hỏng giữa chừng: game vẫn y nguyên'
    g=yield
    bad=place(0x2200,'90'); bad['off']='%02X'%(CODE[0x2200]^1)
    g.json([mod('Mismatch',place(0x1000,'90'),bad),mod('System',{'offset':'10','on':'90','off':'11','section':5}),mod('Edge',{'offset':'%X'%(PRX+0x3fff),'on':'9090','off':'2200','absolute':True}),mod('Prx',{'offset':'20','on':'9090','off':'2222'},module_name='game.prx'),
        mod('Heap',{'offset':'%X'%(HEAP+0x40),'on':'FF','off':'00','absolute':True}),mod('Three',place(0x1000,'90'),place(0x1100,'90'),place(0x1200,'90')),mod('Lengths',{'offset':'1000','on':'90','off':'9090'}),mod('Empty'),mod('Gone',{'offset':'20','on':'90','off':'22'},module_name='late.prx')]); g.run()
    c=g.cheats(); on=lambda n:('CHEAT_SET',G,c[n]['cheat'],'on')
    assert g.err('mismatch',*on('Mismatch'))=='2'; assert g.err('not_game_memory',*on('System'))=='1|libkernel_sys.sprx'; assert g.peek(0x10,1,LIB)==b'\x11'; assert g.err('not_game_memory',*on('Edge'))=='1|game.prx'
    assert g.set('Prx')['state']=='applied' and g.peek(0x20,2,PRX)==b'\x90\x90'; assert g.set('Heap')['state']=='applied' and g.peek(0x40,1,HEAP)==b'\xff'; g.ok('CHEAT_OFF'); assert g.peek(0x20,2,PRX)==b'\x22\x22' and g.peek(0x40,1,HEAP)==b'\0'
    assert g.err('bad_cheat',*on('Lengths'))=='length|1' and g.err('bad_cheat',*on('Empty'))=='empty|0' and c['Lengths']['reason']=='bad_cheat'
    g.write(f'/sim/{G}/writes','2'); g.err('write_broken',*on('Three')); os.unlink(g.path(f'/sim/{G}/writes')); g.load()
    w=g.set('Gone'); assert w['state']=='waiting' and w['reason']=='module_missing'; g.set('Gone',False); assert g.clean() and g.cheats()['Gone']['on']=='0'

def shared_cave():
    'Hai cheat dùng chung một chỗ trống: tắt cheat này không phá cheat kia'
    g=yield
    cave=place(0x8010,'AABBCCDD'); g.json([mod('One',cave,place(0x1000,'E9')),mod('Two',cave,place(0x1100,'E9'))]); g.run(); g.set('One'); g.set('Two'); g.set('One',False)
    assert g.peek(0x8010,4)==b'\xaa\xbb\xcc\xdd' and g.peek(0x1000,1)==CODE[0x1000:0x1001]; g.set('Two',False); assert g.clean()

def comes_on_by_itself():
    'Tự bật khi mở game: đợi mã nạp xong, ghi một lần, báo mất bao lâu; tắt bằng tay thì lần chạy này không bật lại'
    g=yield
    g.json([HP,AMMO]); assert g.auto('Infinite Health')['auto']=='1' and g.cheats()['Infinite Health']['on']=='0'; g.load(); os.rename(g.mem(EXE),g.mem(EXE)+'.x'); g.ok('LAUNCH',G); time.sleep(.6)
    assert g.cheats()['Infinite Health']['state']=='waiting'; os.rename(g.mem(EXE)+'.x',g.mem(EXE)); g.until(lambda:g.peek(0x1000,5)==b'\x90'*5,'not applied'); g.until(lambda:g.cheats()['Infinite Health']['state']=='applied','no status')
    c=g.cheats()['Infinite Health']; assert 500<=int(c['after_ms'])<5000 and c['late']=='0',c; o=[x for x in g.ok('CHEATS')['rows'] if x['title']==G][0]; assert o['auto']=='1' and o['on']=='1' and o['running']=='1' and o['fits']=='1' and o['installed']=='1'
    g.set('Infinite Health',False); time.sleep(3.5); assert g.clean(); assert g.auto('Infinite Health',False)['auto']=='0' and not [x for x in os.listdir(g.path(STATE)) if x.endswith('.auto')]
    g.run(); time.sleep(1); assert g.clean()

def zero_page():
    'Trang mã còn toàn số 0 là chưa nạp: đợi, không coi là sai phiên bản'
    g=yield
    g.json([HP]); g.auto('Infinite Health'); g.load(); g.poke(0x1000,bytes(16)); g.ok('LAUNCH',G); time.sleep(.5); assert g.peek(0x1000,16)==bytes(16) and g.cheats()['Infinite Health']['state']=='waiting'
    g.poke(0x1000,CODE[0x1000:0x1010]); g.until(lambda:g.peek(0x1000,5)==b'\x90'*5,'not applied')

def switched_on_while_starting():
    'Bật tay lúc eboot.bin chưa nạp: đợi rồi áp dụng, không kết luận sai phiên bản'
    g=yield
    g.json([HP,AMMO]); i=g.id('Infinite Health'); g.auto('Ammo'); time.sleep(.3); g.load(); m=g.path(f'/sim/{G}/modules'); real=open(m).read(); open(m,'w').write(real.replace('app0/eboot.bin','system/loader.elf')); g.ok('LAUNCH',G); time.sleep(.2)
    assert g.ok('CHEAT_SET',G,i,'on')['rows'][0]['state']=='waiting' and g.clean(); open(m,'w').write(real); g.until(lambda:g.peek(0x1000,5)==b'\x90'*5 and g.peek(0x2000,3)==b'\x90'*3,'not applied'); g.until(lambda:g.cheats()['Infinite Health']['state']=='applied','no status')

def game_reloads_its_code():
    'Game nạp lại mã: cheat được đặt lại; game cứ trả lại mãi thì dừng; game đổi thành thứ khác thì để yên'
    g=yield
    g.json([HP,AMMO]); g.run(); g.set('Infinite Health'); g.set('Ammo'); g.poke(0x2000,b'\x01\x02\x03')
    for _ in range(5): g.poke(0x1000,CODE[0x1000:0x1005]); g.until(lambda:g.peek(0x1000,5)==b'\x90'*5,'not put back',15)
    g.poke(0x1000,CODE[0x1000:0x1005]); g.until(lambda:g.cheats()['Infinite Health']['state']=='failed','kept fighting',15); c=g.cheats(); assert c['Infinite Health']['reason']=='keeps_undoing' and g.peek(0x1000,5)==CODE[0x1000:0x1005]
    assert c['Ammo']['state']=='changed' and g.peek(0x2000,3)==b'\x01\x02\x03'; assert g.set('Infinite Health')['state']=='applied'

def crash_guard():
    'Game tắt ngay sau khi cheat tự bật, hai lần liền: ngừng tự bật tới khi người dùng cho chạy lại'
    g=yield
    g.json([HP,AMMO]); g.auto('Infinite Health')
    for _ in range(2): g.run(); g.until(lambda:g.peek(0x1000,5)==b'\x90'*5,'not applied'); time.sleep(.2); g.ok('CLOSE'); time.sleep(.3)
    g.until(lambda:g.ok('CHEAT_LIST',G)['paused']=='1','not paused'); g.run(); time.sleep(1); assert g.clean(); assert g.set('Ammo')['state']=='applied' and g.ok('CHEAT_LIST',G)['paused']=='1'
    g.ok('CHEAT_RESUME',G); g.run(); g.until(lambda:g.peek(0x1000,5)==b'\x90'*5,'not applied after resume')

def died_right_after():
    'Máy hoặc helper chết ngay sau khi cheat tự bật: lần sau không tự bật; dừng theo lệnh thì không bị hiểu nhầm'
    g=yield
    g.json([HP]); g.auto('Infinite Health'); g.run(); g.until(lambda:g.peek(0x1000,5)==b'\x90'*5,'not applied'); time.sleep(.2); g.ok('STOP','force'); g.p.wait(5); g.start(); assert g.ok('CHEAT_LIST',G)['paused']=='0'
    g.run(); g.until(lambda:g.peek(0x1000,5)==b'\x90'*5,'not applied'); time.sleep(.2); g.kill(); g.start(); assert g.ok('CHEAT_LIST',G)['paused']=='1'; g.run(); time.sleep(1); assert g.clean()

def helper_restarted():
    'Helper khởi động lại giữa game: cheat đang bật vẫn hiện là bật và tắt được; bản vá XML thì nói rõ phải đóng game'
    g=yield
    g.json([HP]); g.write(f'/data/GoldHEN/patches/xml/{G}.xml',f'<Patch><Metadata Name="P" AppVer="{V}" ImageBase="0x0" AppElf="eboot.bin"><PatchList><Line Type="bytes" Address="0x4000" Value="c3"/></PatchList></Metadata></Patch>')
    g.run(); g.set('Infinite Health'); g.set('P'); g.kill()
    for f in ('applying',):
        if os.path.exists(g.path(OURS+'/'+f)): os.unlink(g.path(OURS+'/'+f))
    # Bản giả quên game nào đang chạy khi khởi động lại; mở lại mà giữ nguyên bộ nhớ.
    g.start(); g.run(fresh=False); assert g.cheats()['Infinite Health']['state']=='applied'; g.set('P'); g.err('stays_until_closed','CHEAT_SET',G,g.id('P'),'off'); g.set('Infinite Health',False); assert g.peek(0x1000,5)==CODE[0x1000:0x1005]

def sleeps_when_idle():
    'Không có gì đang bật: luồng theo dõi không thức dậy lần nào, kể cả khi mở trang và khi game chạy'
    g=yield
    g.json([HP]); g.run(); w=lambda:int(g.ok('CHEATS')['wakes']); a=w(); g.cheats(); time.sleep(2.5); assert w()==a==0
    g.set('Infinite Health'); time.sleep(.5); assert w()>0; g.set('Infinite Health',False); time.sleep(4); a=w(); time.sleep(4); assert w()==a,'still awake'

def other_engines():
    'ps5upload đang giữ cheat của game: từ chối và không tự bật; etaHEN chỉ được nêu tên'
    g=yield
    g.json([HP]); g.run(); g.write('/sim/processes','etaHEN Utility\n'); l=g.ok('CHEAT_LIST',G); assert l['other']=='etahen' and l['other_active']=='0'; g.set('Infinite Health'); g.set('Infinite Health',False)
    g.write('/sim/processes','etaHEN Utility\nps5upload.elf\n'); g.write('/data/ps5upload/cheats/engine.json','{"enabled":true}'); g.set('Infinite Health'); g.set('Infinite Health',False)
    g.write(f'/data/ps5upload/cheats/state/{G}.json','{"0":true}'); assert g.err('other_engine','CHEAT_SET',G,g.id('Infinite Health'),'on')=='ps5upload' and g.ok('CHEATS')['other_active']=='1'; g.auto('Infinite Health'); g.run(); time.sleep(1); assert g.clean()

def files_and_folders():
    'Tệp cùng tên chỉ hiện một lần, bản của ta trước; nhập, thay, xoá chỉ trong thư mục của ta; công tắc không nhảy khi thêm tệp'
    g=yield
    g.json([HP],folder='/data/etaHEN/cheats/json'); g.json([HP],folder='/data/ps5upload/cheats/json'); theirs=open(g.path(f'/data/etaHEN/cheats/json/{G}_{V}.json'),'rb').read(); l=[x for x in g.ok('CHEAT_LIST',G)['rows'] if 'cheat' not in x]; assert len(l)==1 and l[0]['ours']=='0' and '/etaHEN/' in l[0]['file']
    g.err('not_ours','CHEAT_DELETE',l[0]['file']); g.err('not_ours','CHEAT_DELETE',OURS+'/../inbox/'+G+'_1.0.json'); g.auto('Infinite Health'); key=g.id('Infinite Health')
    def put(name,body,*a): g.write(INBOX+'/up',body); return ('CHEAT_IMPORT',INBOX+'/up',name,*a)
    good=json.dumps({'name':'X','id':G,'version':V,'mods':[AMMO]}); r=g.ok(*put('my cheat (1).json',good)); assert r['title']==G and r['name']==f'{G}_{V}_my_cheat__1_.json' and r['fits']=='1' and r['replaced']=='0' and not os.path.exists(g.path(INBOX+'/up'))
    assert g.ok(*put(r['name'],good))['replaced']=='1'; g.json([mod('Aaa',place(0x3000,'90'))],name=f'{G}_{V}_0.json'); assert g.id('Infinite Health')==key and g.cheats()['Infinite Health']['auto']=='1' and g.cheats()['Aaa']['auto']=='0'
    for name,body,code in (('a.json','{}','bad_file'),('a.txt',good,'bad_file'),('a.json','{"mods":[]}','empty_file'),('a.json',json.dumps({'mods':[AMMO]}),'no_title'),('a.mc4','!!!','bad_file'),('a.shn','<x/>','bad_file')): g.err(code,*put(name,body)); assert not os.path.exists(g.path(INBOX+'/up'))
    assert g.err('other_title',*put(f'PPSA07777_01.000.json',good,G))==f'PPSA07777|{G}'; assert g.ok(*put('a.json',json.dumps({'mods':[AMMO]}),G))['made_for']==''
    external='/data/etaHEN/config.ini'; original=open(g.path(external),'rb').read(); g.err('bad_file','CHEAT_IMPORT',external,'a.json'); assert open(g.path(external),'rb').read()==original
    g.write(external,good.encode()); assert g.ok('CHEAT_IMPORT',external,'external.json')['title']==G and open(g.path(external),'rb').read()==good.encode()
    g.run(); g.set('Aaa'); g.err('in_use','CHEAT_DELETE',f'{OURS}/json/{G}_{V}_0.json'); g.set('Aaa',False); g.auto('Aaa'); g.ok('CHEAT_DELETE',f'{OURS}/json/{G}_{V}_0.json'); assert 'Aaa' not in g.cheats() and 'Aaa' not in open(g.path(f'{STATE}/{G}.auto')).read()
    assert open(g.path(f'/data/etaHEN/cheats/json/{G}_{V}.json'),'rb').read()==theirs and sorted(os.listdir(g.path('/data/etaHEN/cheats')))==['json']

def same_cheat_twice():
    'Cùng một cheat ở hai tệp: tắt một bên thì cả hai tắt, không còn byte nào sót lại'
    g=yield
    both=mod('Same',place(0x8010,'AABB'),place(0x1000,'E9')); g.json([both]); g.json([{**both,'name':'Same too'}],name=f'{G}_{V}_2.json'); g.run(); g.set('Same'); assert g.cheats()['Same too']['on']=='1'; g.set('Same',False); assert g.clean() and g.cheats()['Same too']['on']=='0'

def buttons_and_locks():
    'Nút bấm ghi một lần rồi thôi; tệp khoá phiên bản không dùng được khi không biết phiên bản'
    g=yield
    g.json([mod('Money',{'offset':'%X'%(HEAP+8),'on':'FFFF','off':'0000','absolute':True},type='button')]); g.json([HP],name='PPSA07777.json',version='01.002.000',_version_lock=True); g.run(); r=g.set('Money'); assert r['kind']=='button' and r['on']=='0' and g.peek(8,2,HEAP)==b'\xff\xff'
    g.poke(8,b'\0\0',HEAP); time.sleep(3.5); assert g.peek(8,2,HEAP)==b'\0\0'; g.err('bad_cheat','CHEAT_AUTO',G,g.id('Money'),'on'); c=[x for x in g.ok('CHEAT_LIST','PPSA07777')['rows'] if 'cheat' in x][0]; assert c['fits']=='0' and g.err('wrong_version','CHEAT_AUTO','PPSA07777',c['cheat'],'on')=='01.002.000|01.000.000'

def firmware_14():
    'Firmware 14: mã chương trình không bị đọc hay ghi khi chưa cho phép'
    g=yield {'PSVH_FW':'14200000'}
    g.json([HP,mod('Data',{'offset':'%X'%(HEAP+8),'on':'01','off':'00','absolute':True})]); g.run(); assert g.ok('CHEATS')['code']=='0'; g.err('code_locked','CHEAT_SET',G,g.id('Infinite Health'),'on'); assert g.set('Data')['state']=='applied' and g.clean()
    g.ok('CHEAT_OPTION','code','on'); assert g.set('Infinite Health')['state']=='applied' and not g.clean(); g.ok('CHEAT_OPTION','code','off'); g.err('stays_until_closed','CHEAT_SET',G,g.id('Infinite Health'),'off'); assert not os.path.exists(g.path(OURS+'/applying'))

def firmware_8():
    'Firmware 8.20 trở xuống đi đường gỡ lỗi; không có thiết lập mã chương trình'
    g=yield {'PSVH_FW':'08000000'}
    g.json([HP]); g.run(); assert g.set('Infinite Health')['state']=='applied'; g.set('Infinite Health',False); assert g.clean() and 'code' not in g.ok('CHEATS'); g.err('unsupported','CHEAT_OPTION','code','on')

def without_launch_events():
    'Không nghe được lúc game mở: tự nhìn mỗi giây, cheat vẫn tự bật'
    g=yield {'PSVH_NO_WATCH':'1'}
    g.json([HP]); g.auto('Infinite Health'); time.sleep(1.2); g.run(); g.until(lambda:g.peek(0x1000,5)==b'\x90'*5,'not applied')

def hostile_files():
    'Tệp rác, tệp cắt cụt, giá trị khổng lồ: helper vẫn sống và không ghi gì'
    g=yield
    good=json.dumps({'id':G,'version':V,'mods':[HP,AMMO]}).encode(); r=random.Random(3); xml=f'<Patch><Metadata Name="P" AppVer="{V}" ImageBase="0x0"><PatchList><Line Type="mask" Address="?? ??" Value="c3" Offset="-999999999"/><Line Type="bytes" Address="0xffffffffffffffff" Value="c3"/></PatchList></Metadata></Patch>'.encode(); shn=f'<Trainer Game="x"><Cheat Text="a"><Cheatline><Offset>FFFFFFFFFFFFFFFF</Offset><ValueOn>90</ValueOn><ValueOff>00</ValueOff></Cheatline></Cheat></Trainer>'.encode()
    for i in range(60):
        src=(good,xml,shn)[i%3]; b=bytearray(src[:r.randrange(1,len(src)+1)])
        for _ in range(r.randrange(0,6)): b[r.randrange(len(b))]=r.randrange(256)
        g.write(f'{OURS}/{("json","xml","shn")[i%3]}/{G}_{i}.{("json","xml","shn")[i%3]}',bytes(b))
    g.write(f'{OURS}/mc4/{G}_9.9.mc4',base64.b64encode(bytes(160))); g.write(f'{OURS}/json/{G}_big.json','{"mods":[{"name":"big","memory":['+','.join(['{"offset":"1000","on":"%s","off":"%s"}'%('90'*3000,'00'*3000)]*50)+']}]}'); g.write(f'{OURS}/json/{G}_deep.json','{"mods":['+'{"a":'*20000)
    g.run(); l=g.ok('CHEAT_LIST',G); before=open(g.mem(EXE),'rb').read()
    for c in [x for x in l['rows'] if 'cheat' in x]: g('CHEAT_SET',G,c['cheat'],'on'); g('CHEAT_SET',G,c['cheat'],'off')
    assert g.p.poll() is None; g.ok('CHEATS'); g.ok('CHEAT_OFF')
    for bad in (('CHEAT_LIST',),('CHEAT_SET',G),('CHEAT_NOPE',),('CHEAT_IMPORT','x')): g.err('bad_request',*bad)
    assert g.raw('CHEATS').startswith('ERR') and before==CODE

def self_tests():
    'Các bài tự kiểm tra của ps5upload cho phần tính toán'
    base=os.path.join(helper,'third_party/ps5upload-cheats'); out=tempfile.mkdtemp(prefix='psvh-self-')
    try:
        for f in sorted(os.listdir(base+'/tests')):
            exe=os.path.join(out,f[:-2]); subprocess.run([os.environ.get('CC','cc'),'-std=gnu11','-D_GNU_SOURCE','-I'+base+'/include','-o',exe,base+'/tests/'+f],check=True); subprocess.run([exe],check=True,stdout=subprocess.DEVNULL,cwd=out)
    finally: shutil.rmtree(out)

def run(test):
    t=time.time(); g=None
    try:
        s=test()
        if s is not None:
            try:
                g=Game(**(next(s) or {})); s.send(g)
            except StopIteration: pass
        print(f'ok    {test.__name__} ({time.time()-t:.1f}s) {test.__doc__}')
    except BaseException as e:
        import traceback; failures.append(test.__name__); print(f'FAIL  {test.__name__}: {e!r}'); traceback.print_exc()
    finally:
        if g: g.close()
tests=[self_tests,switch_on_and_off,every_format,nothing_half_written,shared_cave,comes_on_by_itself,zero_page,switched_on_while_starting,game_reloads_its_code,crash_guard,died_right_after,helper_restarted,sleeps_when_idle,other_engines,files_and_folders,same_cheat_twice,buttons_and_locks,firmware_14,firmware_8,without_launch_events,hostile_files]
if len(sys.argv)>2: tests=[t for t in tests if t.__name__ in sys.argv[2:]]
workers=[threading.Thread(target=run,args=(t,)) for t in tests]; [w.start() for w in workers]; [w.join() for w in workers]
print('FAILED: '+', '.join(failures) if failures else f'{len(tests)} tests passed'); sys.exit(bool(failures))
