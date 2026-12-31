"""Dựng một ổ đĩa PS5 giả cho bản chạy trên máy tính của helper (make host): người dùng, save, game đã cài, tệp thừa.

    python3 host/fixture.py /tmp/ps5-sim && PSVH_ROOT=/tmp/ps5-sim build/host/psviethoa-helper-host

Mọi dữ liệu đều tự tạo. SPDX-License-Identifier: GPL-3.0-or-later"""
import os,struct,sys,json,time,shutil
root=sys.argv[1]
shutil.rmtree(root,ignore_errors=True)
def w(p,b):
    p=root+p; os.makedirs(os.path.dirname(p),exist_ok=True); open(p,'wb').write(b)
def sfo(fields):
    keys=b'';data=b'';ent=b''
    for k,(t,v,cap) in sorted(fields.items()):
        ent+=struct.pack('<HHIII',len(keys),t,len(v),cap,len(data)); keys+=k.encode()+b'\0'; data+=v.ljust(cap,b'\0')
    while len(keys)%4: keys+=b'\0'
    ko=20+len(ent); return b'\0PSF'+struct.pack('<IIII',0x101,ko,ko+len(keys),len(fields))+ent+keys+data
def save(title,dirn,main,acc,uid,files,ps4=False,size=3<<20):
    params=struct.pack('<II',0,uid)+bytes(range(1,33))+b'\0'*984
    s=sfo({'ACCOUNT_ID':(4,struct.pack('<Q',acc),8),'MAINTITLE':(0x204,main.encode()+b'\0',128),'SUBTITLE':(0x204,b'Chapter 3\0',128),'DETAIL':(0x204,b'\0',1024),
      'PARAMS':(4,params,1024),'SAVEDATA_BLOCKS':(4,struct.pack('<Q',48),8),'SAVEDATA_DIRECTORY':(0x204,dirn.encode()+b'\0',64),'TITLE_ID':(0x204,title.encode()+b'\0',12)})
    files=dict(files); files['sce_sys/param.sfo']=s
    b=bytearray(0x1000); b[0]=1 if ps4 else 2
    if not ps4: b[0x800:0x808]=b'pfsSKKey' # khoá niêm phong nằm trong ảnh; save PS4 có khoá ở tệp .bin
    b+=b'PSVHSAVE'+struct.pack('<I',len(files))
    for n,d in sorted(files.items()): b+=struct.pack('<II',len(n),len(d))+n.encode()+d
    return bytes(b.ljust(size,b'\0'))
U1,U2='1a2b3c4d','2b3c4d5e'; A=0x4f1c0a77d2e6b913
def meta(t,name,ver='01.000.000'):
    if t.startswith('CUSA'): w(f'/system_data/priv/appmeta/{t}/param.sfo',sfo({'TITLE':(0x204,name.encode()+b'\0',128),'APP_VER':(0x204,b'01.50\0',8)}))
    else: w(f'/user/appmeta/{t}/param.json',json.dumps({'titleId':t,'contentVersion':ver,'localizedParameters':{'ar-AE':{'titleName':'عنوان'},'defaultLanguage':'en-US','en-US':{'titleName':name}}},ensure_ascii=False).encode())
meta('PPSA01234','Astro Garden','01.004.000'); meta('PPSA07777','Night Harbor: Director’s Cut'); meta('CUSA00123','Paper Racer')
w(f'/user/home/{U1}/savedata_prospero/PPSA01234/sdimg_SLOT0',save('PPSA01234','SLOT0','Astro Garden',A,0x1a2b3c4d,{'progress.dat':b'level=7\n'*400}))
w(f'/user/home/{U1}/savedata_prospero/PPSA01234/sdimg_sce_sdmemory',save('PPSA01234','sce_sdmemory','Astro Garden',A,0x1a2b3c4d,{'memory.bin':os.urandom(9000)}))
w(f'/user/home/{U1}/savedata_prospero/PPSA01234/sdimg_sce_bu_SLOT0',b'\2'+b'\0'*4095)
w(f'/user/home/{U1}/savedata_prospero/PPSA07777/sdimg_AUTOSAVE',save('PPSA07777','AUTOSAVE','Night Harbor',A,0x1a2b3c4d,{'save.bin':os.urandom(20000)},size=9<<20))
w(f'/user/home/{U1}/savedata/CUSA00123/sdimg_GAME',save('CUSA00123','GAME','Paper Racer',A,0x1a2b3c4d,{'race.sav':b'lap'*99},ps4=True)); w(f'/user/home/{U1}/savedata/CUSA00123/GAME.bin',b'pfsSKKey'+os.urandom(88))
PNG=b'\x89PNG\r\n\x1a\n'+b'\0'*40; w(f'/user/home/{U1}/savedata_prospero_meta/user/PPSA04444/SAVEDATA0_icon0.png',PNG)
w(f'/user/home/{U1}/savedata_prospero/PPSA04444/sdimg_sce_sdmemory',save('PPSA04444','sce_sdmemory','Saved data',A,0x1a2b3c4d,{'m':b'1'})); w(f'/user/home/{U1}/savedata_prospero/PPSA04444/sdimg_SAVEDATA0',save('PPSA04444','SAVEDATA0','Harbor Lights',A,0x1a2b3c4d,{'a':b'1','sce_sys/icon0.png':PNG}))
w(f'/user/home/{U2}/savedata_prospero/PPSA01234/sdimg_SLOT0',save('PPSA01234','SLOT0','Astro Garden',0x1111111111111111,0x2b3c4d5e,{'progress.dat':b'level=1\n'}))
w('/user/app/PPSA01234/app.pkg',b'\x7fCNT'+b'\0'*0x3c+b'UP0001-PPSA01234_00-ASTROGARDEN00000'+b'\0'*5000)
w('/data/games/Old Game.pkg',b'\x7fCNT'+b'\0'*(6<<20)); w('/data/homebrew/keep.pkg',b'x'); w('/mnt/usb0/dump/Big.pkg',b'\0'*(3<<20)); w('/mnt/usb0/._Big.pkg',b'\0'*4096); w('/mnt/usb0/.DS_Store',b'\0'*6148); w('/mnt/usb0/dump/._x',b'\0'*4096)
os.makedirs(root+'/mnt/ext1',exist_ok=True); w('/user/patch/PPSA09999/patch.pkg',b'\0'*(2<<20)); w('/data/etaHEN/config.ini',b'[x]\n')
# Danh sách game và danh sách save của máy. CUSA00999 nằm trên một ổ rời đang rút ra: không còn thư mục nhưng máy vẫn ghi nhận.
import sqlite3
os.makedirs(root+'/system_data/priv/mms',exist_ok=True); db=sqlite3.connect(root+'/system_data/priv/mms/app.db')
db.execute('CREATE TABLE tbl_contentinfo (titleId TEXT NOT NULL, titleName TEXT, PRIMARY KEY(titleId))'); db.executemany('INSERT INTO tbl_contentinfo VALUES (?,?)',[('PPSA01234','Astro Garden'),('CUSA00999','Unplugged')]); db.commit(); db.close()
w('/user/patch/CUSA00999/patch.pkg',b'\0'*(1<<20))
for u,kind in [(u,k) for u in (U1,U2) for k in ('savedata_prospero','savedata')]:
    os.makedirs(root+f'/system_data/{kind}/{u}/db/user',exist_ok=True); db=sqlite3.connect(root+f'/system_data/{kind}/{u}/db/user/savedata.db')
    db.execute('CREATE TABLE savedata (id INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL,title_id NOT NULL, dir_name NOT NULL, main_title NOT NULL,sub_title, detail, tmp_dir_name, is_broken, user_param,blocks, free_blocks, size_kib, mtime NOT NULL,fake_broken, account_id, user_id, faked_owner,cloud_icon_url, cloud_revision, game_title_id NOT NULL, system_blocks)')
    if u==U1 and kind=='savedata_prospero': db.executemany('INSERT INTO savedata (title_id,dir_name,main_title,mtime,game_title_id) VALUES (?,?,?,?,?)',[(t,d,m,'2026-12-01T10:00:00.00Z',t) for t,d,m in [('PPSA04444','sce_sdmemory','Saved data'),('PPSA04444','SAVEDATA0','Harbor Lights'),('PPSA05555','sce_sdmemory','Saved data'),('PPSA06666','sce_sdmemory','Saved data')]])
    db.commit(); db.close()
