/* Những hàm nhỏ mà cả trang dựa vào: chữ, số, mã hoá tên tệp, câu trả lời cũ và mới. Chỉ cần Node: node page/tests/unit.mjs
 * SPDX-License-Identifier: GPL-3.0-or-later */
import fs from 'fs';
import vm from 'vm';
import assert from 'assert';
const read = f => fs.readFileSync(new URL('../' + f, import.meta.url), 'utf8');
const attrs = {};
const box = { PAGE_EN: JSON.parse(read('text/en.json')), document: { documentElement: { get dir() { return attrs.dir || ''; }, set dir(v) { attrs.dir = v; }, removeAttribute(k) { delete attrs[k]; }, hasAttribute(k) { return k in attrs; } } }, navigator: { language: 'ko-KR' }, localStorage: undefined, setTimeout, clearTimeout, AbortController, console };
vm.createContext(box);
const data = read('js/data.js'), from = data.indexOf('function noop'), to = data.indexOf('/* fresh:');
vm.runInContext(read('js/core.js') + '\n' + data.slice(from, to) + '\nthis.all = { t, Text, Net, loadLanguage, rtl, encode, decode, fields, version, size, span, newest, keepOld, firstLanguage, Store, why, Fail };', box);
const { t, Text, Net, loadLanguage, rtl, encode, decode, fields, version, size, span, newest, keepOld, firstLanguage, Store, why, Fail } = box.all;
const plain = x => JSON.parse(JSON.stringify(x));

/* Số ít: tiếng có dạng .one thì dùng nó; tiếng không có thì dùng câu thường của chính tiếng đó, không rơi về tiếng Anh. */
assert.equal(t('page.games.count', 1), '1 game'); assert.equal(t('page.games.count', 2), '2 games');
Text.table = { 'page.games.count': '게임 {0}개' };
assert.equal(t('page.games.count', 1), '게임 1개');
assert.equal(t('page.cancel'), 'Cancel'); /* câu chưa dịch thì tiếng Anh, không bao giờ là tên khoá */
Text.table = { 'page.install.go': 'Установить ({0})', 'page.install.go.one': 'Установить' };
assert.equal(t('page.install.go', 1), 'Установить'); assert.equal(t('page.install.go', 5), 'Установить (5)');
Text.table = box.PAGE_EN;
/* Tên tệp: tab, %, xuống dòng, và byte không phải UTF-8 đi tới trang rồi về lại y như cũ. */
for (const s of ['bình thường', 'a%b', 'x\ty\nz', 'dấu 😀 lạ', '100%25']) assert.equal(decode(encode(s)), s);
const raw = 'caf%E9 %FF%FE.txt'; assert.equal(encode(decode(raw)), raw);
assert.equal(encode(decode('%F0%9F%98%80')), '😀');
assert.deepEqual(plain(fields('ENTRY\tname=a=b\tsize=5')), { _: 'ENTRY', name: 'a=b', size: '5' });
assert.equal(version('01.004.000'), '1.004'); assert.equal(version('01.50'), '1.50'); assert.equal(version('02.003.010'), '2.003.010'); assert.equal(version('01.000.000'), '1.000'); assert.equal(version('01.010.000'), '1.010'); assert.equal(version('01.110.000'), '1.110');
assert.equal(size(1073741824 * 41.2).replace('\u00a0', ' '), '41.2 GB'); assert.equal(size(0).replace('\u00a0', ' '), '0 B');
assert.equal(span(59), '1 min'); assert.equal(span(4320), '1 h 12 min'); assert.equal(span(90000), '1 day 1 h');
/* Chưa chọn gì thì tiếng Anh, dù máy đang dùng tiếng khác; đã chọn thì nhớ; mã lạ thì tiếng Anh. */
assert.equal(firstLanguage(), 'en'); Store.set('lang', 'vi'); assert.equal(firstLanguage(), 'vi'); Store.set('lang', 'ar'); assert.equal(firstLanguage(), 'ar'); Store.set('lang', 'xx'); assert.equal(firstLanguage(), 'en'); Store.set('lang', 'en');
/* Tiếng Ả Rập gắn dir="rtl" và lang="ar"; đổi sang tiếng khác thì gỡ dir ngay. */
Net.text = async c => JSON.parse(read(`text/${c}.json`));
await loadLanguage('ar');
assert.equal(box.document.documentElement.lang, 'ar'); assert.equal(box.document.documentElement.dir, 'rtl'); assert.equal(rtl(), true);
await loadLanguage('en');
assert.equal(box.document.documentElement.lang, 'en'); assert.equal(box.document.documentElement.hasAttribute('dir'), false); assert.equal(rtl(), false);
/* Không có localStorage thì lựa chọn vẫn giữ tới khi đóng trang. */
Store.set('look', 'light'); assert.equal(Store.get('look', 'dark'), 'light');
/* Lượt hỏi trước trả lời sau thì bị bỏ; vừa đổi gì trên máy thì mọi câu còn trên đường đều bị bỏ. */
const wait = ms => new Promise(r => setTimeout(r, ms)); let got = [];
const ask = newest(async (v, ms) => { await wait(ms); return v; }, v => got.push(v));
await Promise.all([ask('cũ', 40), ask('mới', 5)]); assert.deepEqual(got, ['mới']);
got = []; const late = ask('trước khi đổi', 20); ask.stale(); await late; assert.deepEqual(got, []);
await ask('sau khi đổi', 1); assert.deepEqual(got, ['sau khi đổi']);
/* Mục không đổi giữ đúng đối tượng cũ. */
const a = [{ id: 1, n: 'x' }, { id: 2, n: 'y' }], b = keepOld(a, [{ id: 1, n: 'x' }, { id: 2, n: 'z' }, { id: 3, n: 'w' }], 'id');
assert.ok(b[0] === a[0] && b[1] !== a[1] && b.length === 3);
/* Lỗi: mã của Sony, mã có tham số, mã lạ. */
assert.match(why(new Fail('sony', '', '80a30002')), /space/); assert.match(why(new Fail('khong_co_ma_nay', '')), /khong_co_ma_nay/); assert.match(why(new Error('x')), /x/);

/* Tải thư mục: đường dẫn cho phép, làm sạch tên, lọc tệp rác, rút gọn thư mục lá, lập kế hoạch. */
box.Nav = { pad: false };
box.Blob = Blob;
box.window = { addEventListener() {}, removeEventListener() {} };
box.document.addEventListener = () => {};
box.Places = { files: {} };
vm.runInContext(read('js/upload.js') + '\nthis.Up = Up;', box);
const { Up } = box;
assert.equal(Up.can('/data'), true); assert.equal(Up.can('/data/sub'), true); assert.equal(Up.can('/user/data/a'), true);
assert.equal(Up.can('/mnt/usb0'), true); assert.equal(Up.can('/mnt/ext1/Game'), true);
assert.equal(Up.can('/'), false); assert.equal(Up.can('/system'), false); assert.equal(Up.can('/user'), false); assert.equal(Up.can('/mnt'), false);
box.Nav.pad = true; assert.equal(Up.can('/data'), false); box.Nav.pad = false;
assert.equal(Up.name('Tie\u0302\u0301ng:Vie\u0323\u0302t*?."<>|  '), 'Tiếng_Việt__.____');
assert.equal(Up.name('...   '), 'file');
assert.equal(Up.junk('.DS_Store'), true); assert.equal(Up.junk('._abc'), true); assert.equal(Up.junk('Thumbs.db'), true); assert.equal(Up.junk('DESKTOP.INI'), true); assert.equal(Up.junk('readme.txt'), false);
assert.deepEqual(plain(Up.cleanParts(['', '.', 'Thư:mục?', '..', 'tệp*.txt'])), ['Thư_mục_', 'tệp_.txt']);
assert.deepEqual(plain(Up.leafDirs(['a', 'a/b', 'a/b/c', 'a/d', 'a/b'])).sort(), ['a/b/c', 'a/d']);
assert.equal(Up.num(42), '42'); assert.match(Up.num(1234), /1[.,\u00a0 ]234/);
const treePlan = Up.planFiles([
  { name: '.DS_Store', webkitRelativePath: 'G/.DS_Store', size: 10, lastModified: 1000 },
  { name: '._x', webkitRelativePath: 'G/sub/._x', size: 10, lastModified: 1000 },
  { name: 'Thumbs.db', webkitRelativePath: 'G/Thumbs.db', size: 10, lastModified: 1000 },
  { name: 'desktop.ini', webkitRelativePath: 'G/sub/desktop.ini', size: 10, lastModified: 1000 },
  { name: 'a.txt', webkitRelativePath: 'G/sub/deep/a.txt', size: 50, lastModified: 2000 },
  { name: 'b.txt', webkitRelativePath: 'G/b.txt', size: 70, lastModified: 3000 }
], true);
assert.equal(treePlan.tree, true); assert.equal(treePlan.files.length, 2); assert.equal(treePlan.total, 120);
assert.deepEqual(plain(treePlan.dirs), ['G/sub/deep']); assert.deepEqual(plain(treePlan.topFolders), ['G']);
const flatPlan = Up.planFiles([{ name: 'plain.bin', webkitRelativePath: '', size: 42, lastModified: 1000 }], true);
assert.equal(flatPlan.tree, false); assert.equal(flatPlan.files.length, 1); assert.deepEqual(plain(flatPlan.dirs), []);
/* Kéo thả: thư mục trống và đọc nhiều đợt (readEntries trả từng nhóm 100). */
const bigBatch = Array.from({ length: 120 }, (_, i) => ({ isDirectory: false, isFile: true, name: `f${i}.txt`, file(ok) { ok({ name: `f${i}.txt`, size: 1, lastModified: 1000 }); } }));
const dropPlan = await Up.readDrop([{
  isDirectory: true, isFile: false, name: 'Root',
  createReader() {
    let pos = 0;
    const all = [{ isDirectory: true, isFile: false, name: 'Empty', createReader() { return { readEntries(ok) { ok([]); } }; } }, { isDirectory: false, isFile: true, name: '.DS_Store', file(ok) { ok({ name: '.DS_Store', size: 5, lastModified: 1000 }); } }, ...bigBatch];
    return { readEntries(ok) { const part = all.slice(pos, pos + 50); pos += 50; ok(part); } };
  }
}], []);
assert.equal(dropPlan.tree, true); assert.equal(dropPlan.files.length, 120); assert.deepEqual(plain(dropPlan.dirs).sort(), ['Root/Empty']);
console.log('unit: ok');
