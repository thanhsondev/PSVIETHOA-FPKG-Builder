/* Trang Tệp trên điện thoại và máy tính: chạm thật, tải tệp và cả thư mục lên, tải về, kéo thả, so từng byte trên đĩa của máy giả. Chạy bằng files.sh.
 * ONLY=len (tải tệp và thư mục lên) | thumuc (chỉ bài tải thư mục) | viec (chọn, đổi tên, chép, chuyển, xoá, tải về) | lon (tệp 6 GB và bộ nhớ của helper; HPID là số tiến trình của nó).
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module'; import fs from 'fs'; import path from 'path'; import crypto from 'crypto'; import { execSync } from 'child_process'; const require = createRequire(process.cwd() + '/x.js'); const { chromium, webkit } = require('playwright');
const url = process.argv[2], root = process.env.MAY, out = (process.env.OUT || '.') + '/', S = out, W = process.env.ENGINE !== 'chromium', part = process.env.ONLY;
const b = await (W ? webkit : chromium).launch(W ? { headless: true } : { headless: true, executablePath: process.env.CHROME });
let bad = 0; const say = (ok, what) => { if (!ok) bad++; console.log((ok ? 'ok    ' : 'HỎNG  ') + what); }, wait = ms => new Promise(r => setTimeout(r, ms));
const until = async (f, ms = 8000) => { for (const end = Date.now() + ms; Date.now() < end; await wait(60)) if (await f()) return true; return false; };
const has = f => fs.existsSync(root + f), sum = f => crypto.createHash('md5').update(fs.readFileSync(f)).digest('hex');
const parts = d => {
  const walk = p => {
    if (!fs.existsSync(p)) return 0;
    let n = 0;
    for (const e of fs.readdirSync(p, { withFileTypes: true })) {
      if (e.isDirectory()) n += walk(path.join(p, e.name));
      else if (/psvh-part/.test(e.name)) n++;
    }
    return n;
  };
  return walk(root + d);
};
async function open(o = {}) {
  const c = await b.newContext({ viewport: { width: o.w || 390, height: o.h || 844 }, userAgent: o.ua, hasTouch: !o.mouse, isMobile: !o.mouse && !W, deviceScaleFactor: 2, acceptDownloads: true });
  await c.addInitScript(l => { if (!localStorage.getItem('psvh.lang')) localStorage.setItem('psvh.lang', JSON.stringify(l)); }, o.lang || 'vi');
  const p = await c.newPage(); p.setDefaultTimeout(5000); p.on('pageerror', e => { bad++; console.log('LỖI TRANG', e.message); }); await p.goto(url + '?page=files'); await p.locator('.vi').first().waitFor(); return p;
}
const row = (p, n) => p.locator('.vi').filter({ has: p.locator('.t', { hasText: new RegExp('^' + n.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + '$') }) }), into = async (p, n) => { await row(p, n).locator('.row').tap(); await until(async () => await p.locator('.fhd .here').last().textContent() === n); await wait(150); };
const tapOrClick = (loc, mouse) => mouse ? loc.click() : loc.tap();
const confirmUp = async (p, mouse) => { await p.locator('.sheet.up footer .pri').waitFor(); await tapOrClick(p.locator('.sheet.up footer .pri'), mouse); };
const pickFiles = async (p, list, keepOpen) => {
  const [f] = await Promise.all([p.waitForEvent('filechooser'), (async () => { await p.locator('.fab').tap(); await p.locator('.sheet.up .row:has-text("Tải tệp lên")').tap(); })()]);
  await f.setFiles(list);
  if (!keepOpen) await confirmUp(p, false);
};
/* Đưa danh sách tệp có webkitRelativePath vào chính thẻ <input webkitdirectory> mà nút "Tải thư mục lên…" vừa mở.
 * Dùng cách này để thử được trên cả WebKit (vốn không nhận đường dẫn thư mục trong setFiles) và tên có ký tự exFAT cấm trên macOS. */
async function feedFolder(p, entries, o = {}) {
  const openMenu = o.desktop ? async () => { await p.locator('.upl').click(); } : async () => { await p.locator('.fab').tap(); };
  await p.evaluate(() => {
    window.__origInputClick = HTMLInputElement.prototype.click;
    HTMLInputElement.prototype.click = function () { if (this.type === 'file') { window.__lastFileInput = this; return; } return window.__origInputClick.apply(this, arguments); };
  });
  await openMenu();
  const folderRow = p.locator('.sheet.up .row:has-text("Tải thư mục lên")');
  await folderRow.waitFor();
  await tapOrClick(folderRow, !!o.desktop);
  await until(() => p.evaluate(() => !!window.__lastFileInput), 3000);
  const okAttr = await p.evaluate(() => {
    HTMLInputElement.prototype.click = window.__origInputClick;
    return !!(window.__lastFileInput && (window.__lastFileInput.webkitdirectory || window.__lastFileInput.hasAttribute('webkitdirectory')));
  });
  await p.evaluate(items => {
    const inp = window.__lastFileInput;
    const files = items.map(it => {
      let bytes;
      if (it.fill !== undefined) {
        bytes = new Uint8Array(it.size);
        for (let i = 0; i < bytes.length; i += 4096) bytes[i] = (it.fill + (i >> 12)) & 255;
      } else {
        bytes = new TextEncoder().encode(it.text || '');
      }
      const f = new File([bytes], it.name || it.rel.split('/').pop(), { lastModified: it.mtime || 1700000000000 });
      Object.defineProperty(f, 'webkitRelativePath', { value: it.noRel ? '' : it.rel });
      return f;
    });
    Object.defineProperty(inp, 'files', { value: files, configurable: true });
    inp.dispatchEvent(new Event('change', { bubbles: true }));
    window.__lastFileInput = null;
  }, entries);
  if (!o.keepOpen) await confirmUp(p, !!o.desktop);
  return okAttr;
}
const slow = async (p, mb) => { const c = await p.context().newCDPSession(p); await c.send('Network.enable'); const set = (on, rate) => c.send('Network.emulateNetworkConditions', { offline: !on, latency: 0, downloadThroughput: -1, uploadThroughput: rate < 0 ? -1 : rate * 1048576 }); await set(true, mb); const f = on => set(on, mb); f.rate = r => { mb = r; return set(true, mb); }; return f; };
fs.rmSync(root + '/data/dt', { recursive: true, force: true }); fs.mkdirSync(root + '/data/dt/Phim', { recursive: true }); fs.writeFileSync(root + '/data/dt/a.txt', 'cũ'); fs.writeFileSync(root + '/data/dt/b.txt', 'bê'); fs.writeFileSync(root + '/data/dt/c.pkg', 'xê');
const src = S + 'nguon/'; fs.mkdirSync(src + 'moi', { recursive: true }); if (!fs.existsSync(src + 'Phim hay (1).mkv')) fs.writeFileSync(src + 'Phim hay (1).mkv', crypto.randomBytes(90 << 20)); fs.writeFileSync(src + 'a.txt', 'mới'); fs.writeFileSync(src + 'rong.bin', '');

if (part === 'len') {
  const p = await open(); await into(p, 'dt'); await p.screenshot({ path: out + 'd-list.png' });
  await p.locator('.fab').tap(); await wait(450); await p.screenshot({ path: out + 'd-plus.png' });
  say(await p.locator('.sheet.up .row:has-text("Tải thư mục lên")').count() === 1 && await p.locator('.sheet.up .row:has-text("Tải tệp lên")').count() === 1, 'nút + có cả tải tệp và tải thư mục');
  await p.locator('.sheet.up .shut').tap(); await wait(400);
  const net = W ? null : await slow(p, 16);
  await pickFiles(p, [src + 'Phim hay (1).mkv', src + 'rong.bin']); if (net) { await p.locator('.upcard').waitFor(); await wait(2600); await p.screenshot({ path: out + 'd-up.png' });
  say(/MB\/giây/.test(await p.locator('.upcard .s').textContent()), 'thẻ tiến độ: ' + (await p.locator('.upcard').innerText()).replace(/\n/g, ' | '));
  await p.locator('.upcard').tap(); await wait(450); await p.screenshot({ path: out + 'd-up-sheet.png' }); await p.locator('.sheet.up footer .btn').tap(); }
  if (net) { await net(false); await wait(2600); say(/mất|Mất/.test(await p.locator('.upcard .s').textContent()), 'mất mạng: "' + await p.locator('.upcard .s').textContent() + '"'); await p.screenshot({ path: out + 'd-up-lost.png' }); const held = fs.statSync(root + '/data/dt/' + fs.readdirSync(root + '/data/dt').find(n => /psvh-part/.test(n))).size; say(held > 1 << 20 && held < 90 << 20, 'phần đã tới vẫn nằm trên PS5: ' + (held >> 20) + ' MB'); await net(true); }
  say(await until(() => has('/data/dt/Phim hay (1).mkv') && has('/data/dt/rong.bin'), 20000), 'tới đủ hai tệp'); say(sum(root + '/data/dt/Phim hay (1).mkv') === sum(src + 'Phim hay (1).mkv'), 'đúng từng byte sau khi nối tiếp'); say(!parts('/data/dt'), 'không còn tệp dở');
  say(await until(async () => await row(p, 'Phim hay (1).mkv').count() === 1, 3000), 'tệp hiện ra ngay trong danh sách'); say(await until(async () => await p.locator('.upcard').count() === 0, 3000), 'thẻ tiến độ tự đi');
  /* trùng tên tệp lẻ */
  const clash = async (say2, n) => { await pickFiles(p, [src + 'a.txt']); await p.locator('.sheet.up .row:has-text("' + n + '")').tap(); await wait(900); };
  await clash('', 'Giữ cả hai'); say(fs.readFileSync(root + '/data/dt/a (2).txt', 'utf8') === 'mới' && fs.readFileSync(root + '/data/dt/a.txt', 'utf8') === 'cũ', 'trùng tên, giữ cả hai');
  await clash('', 'Bỏ qua'); say(fs.readFileSync(root + '/data/dt/a.txt', 'utf8') === 'cũ' && !has('/data/dt/a (3).txt'), 'trùng tên, bỏ qua');
  await clash('', 'Thay bằng'); say(fs.readFileSync(root + '/data/dt/a.txt', 'utf8') === 'mới', 'trùng tên, thay');
  /* dừng tệp lẻ */
  if (net) await pickFiles(p, [{ name: 'dung.bin', mimeType: 'application/octet-stream', buffer: Buffer.alloc(45 << 20, 7) }]); else await pickFiles(p, [src + 'Phim hay (1).mkv']).catch(() => {});
  if (net) { await p.locator('.upcard').waitFor(); await wait(700); await p.locator('.upcard').tap(); await p.locator('.sheet.up .job-row .btn:has-text("Dừng")').tap(); await wait(900); say(!has('/data/dt/dung.bin') && !parts('/data/dt'), 'dừng: không để lại gì trên PS5'); await p.locator('.sheet.up footer .btn').tap(); await wait(400); say(await p.locator('.upcard').count() === 0, 'dừng xong thẻ tự đi'); }
  else { await p.locator('.sheet.up footer .btn').tap(); await wait(300); }
  /* ổ đầy: nói thiếu bao nhiêu (PSVH_USB_FREE = 1 MB) */
  await p.locator('#p-files .chip:has-text("USB")').tap(); await wait(500); await pickFiles(p, [{ name: 'to.bin', mimeType: 'x/x', buffer: Buffer.alloc(6 << 20, 7) }]); await until(async () => await p.locator('.upcard.bad').count() === 1); await p.locator('.upcard').tap(); await wait(450); await p.screenshot({ path: out + 'd-up-full.png' }); say(/thiếu|cần thêm|MB/.test(await p.locator('.sheet.up .job-row .s').textContent()), 'ổ đầy: "' + await p.locator('.sheet.up .job-row .s').textContent() + '"'); await p.locator('.sheet.up footer .btn').tap(); await wait(300);
  const t = await open({ ua: 'Mozilla/5.0 (PlayStation; PlayStation 5/10.20)', mouse: 1, w: 1540, h: 700 }); say(await t.locator('.fab, .upl').count() === 0, 'trên chính PS5: không có nút tải lên');
}

if (part === 'len' || part === 'thumuc') {
  fs.rmSync(root + '/data/a-tm', { recursive: true, force: true }); fs.mkdirSync(root + '/data/a-tm/Dich', { recursive: true });
  fs.rmSync(root + '/mnt/ext1/DoiNoi', { recursive: true, force: true });
  const p = await open(); await into(p, 'a-tm');

  /* 1. Thư mục ba tầng có 300 tệp nhỏ + 1 tệp 40 MB + tệp rác -> so từng byte trên máy giả */
  const smallEntries = [];
  const expected = new Map();
  for (let i = 0; i < 300; i++) {
    const l1 = 'tang' + (i % 5), l2 = 'nhanh' + (i % 3);
    const rel = `BoGame/${l1}/${l2}/f${String(i).padStart(3, '0')}.txt`;
    const body = `noi-dung-${i}-` + 'x'.repeat((i * 37) % 1200);
    smallEntries.push({ rel, text: body, mtime: 1700000000000 + i * 1000 });
    expected.set('/data/a-tm/' + rel, Buffer.from(body, 'utf8'));
  }
  const bigSize = 40 * 1024 * 1024;
  const bigBuf = Buffer.alloc(bigSize);
  for (let i = 0; i < bigSize; i += 4096) bigBuf[i] = (19 + (i >> 12)) & 255;
  const bigMd5 = crypto.createHash('md5').update(bigBuf).digest('hex');
  smallEntries.push({ rel: 'BoGame/tang0/nhanh0/lon40m.bin', size: bigSize, fill: 19, mtime: 1700100000000 });
  smallEntries.push({ rel: 'BoGame/.DS_Store', text: 'rac1' }, { rel: 'BoGame/tang0/._an', text: 'rac2' }, { rel: 'BoGame/Thumbs.db', text: 'rac3' }, { rel: 'BoGame/tang1/desktop.ini', text: 'rac4' });

  const netTm = W ? null : await slow(p, 22);
  const hasWebkitDir = await feedFolder(p, smallEntries, { keepOpen: true });
  say(hasWebkitDir, 'thư mục: dùng input webkitdirectory');
  await p.locator('.sheet.up').last().locator('footer .pri').waitFor();
  say(/BoGame/.test(await p.locator('.sheet.up').last().innerText()) && /301/.test(await p.locator('.sheet.up').last().innerText()), 'bảng xác nhận hiện tên thư mục và 301 tệp (đã bỏ 4 tệp rác)');
  await p.locator('.sheet.up').last().locator('footer .pri').tap();
  await p.locator('.upcard').waitFor();
  await p.locator('.upcard').tap(); await wait(250);
  const rowCount = await p.locator('.sheet.up').last().locator('.job-row').count();
  const rowLine = await p.locator('.sheet.up').last().locator('.job-row .s').first().textContent();
  const barCount = await p.locator('.sheet.up').last().locator('.job-row .bar').count();
  say(rowCount === 1 && barCount === 1 && (W ? /(\/301 tệp|Đã xong)/.test(rowLine || '') : /\/301 tệp/.test(rowLine || '')), 'bảng tiến độ chỉ hiện MỘT dòng cho cả thư mục: "' + rowLine + '"');
  await p.locator('.sheet.up').last().locator('footer .btn').tap();
  if (netTm) await netTm.rate(-1);
  say(await until(() => has('/data/a-tm/BoGame/tang0/nhanh0/lon40m.bin') && has('/data/a-tm/BoGame/tang4/nhanh2/f299.txt'), 45000), 'tải xong thư mục 3 tầng (300 tệp nhỏ + 40 MB)');
  await until(async () => await p.locator('.upcard').count() === 0, 10000);
  let allMatch = true;
  for (const [fp, buf] of expected) {
    if (!has(fp) || !fs.readFileSync(root + fp).equals(buf)) { allMatch = false; break; }
  }
  say(allMatch, 'so từng byte cả 300 tệp nhỏ trên máy giả');
  say(has('/data/a-tm/BoGame/tang0/nhanh0/lon40m.bin') && sum(root + '/data/a-tm/BoGame/tang0/nhanh0/lon40m.bin') === bigMd5, 'so từng byte tệp 40 MB trong thư mục');
  say(!has('/data/a-tm/BoGame/.DS_Store') && !has('/data/a-tm/BoGame/tang0/._an') && !has('/data/a-tm/BoGame/Thumbs.db') && !has('/data/a-tm/BoGame/tang1/desktop.ini'), 'đã bỏ .DS_Store, ._*, Thumbs.db, desktop.ini');
  say(!parts('/data/a-tm/BoGame'), 'không còn tệp dở trong BoGame');

  /* 2. Tên có dấu (cả dạng tách NFD) và ký tự exFAT không nhận */
  const nfdDir = 'Thư:mục*Tiê\u0301ng?Vie\u0323\u0302t.';
  const nfdSub = 'Tầng<2>|"a" ';
  const nfdFile = 'Tệp:1*2?.txt';
  await feedFolder(p, [{ rel: `${nfdDir}/${nfdSub}/${nfdFile}`, text: 'co-dau-exfat' }]);
  const cleanDir = 'Thư_mục_Tiếng_Việt', cleanSub = 'Tầng_2___a_', cleanFile = 'Tệp_1_2_.txt';
  say(await until(() => has(`/data/a-tm/${cleanDir}/${cleanSub}/${cleanFile}`), 8000), 'tên có dấu NFC và làm sạch ký tự exFAT cho mọi tầng');
  say(has(`/data/a-tm/${cleanDir}/${cleanSub}/${cleanFile}`) && fs.readFileSync(root + `/data/a-tm/${cleanDir}/${cleanSub}/${cleanFile}`, 'utf8') === 'co-dau-exfat', 'đúng nội dung tệp có dấu và ký tự exFAT');
  await until(async () => await p.locator('.upcard').count() === 0, 5000);

  /* 2b. Trình duyệt không đưa ra webkitRelativePath: coi như tệp thường */
  await feedFolder(p, [{ name: 'khong-duong-dan.txt', rel: '', noRel: true, text: 'tep-thuong' }]);
  say(await until(() => has('/data/a-tm/khong-duong-dan.txt') && fs.readFileSync(root + '/data/a-tm/khong-duong-dan.txt', 'utf8') === 'tep-thuong', 8000), 'không có webkitRelativePath: coi như tệp thường');
  await until(async () => await p.locator('.upcard').count() === 0, 5000);

  /* 3. Trùng tên thư mục đủ ba cách: giữ cả hai, bỏ qua, thay */
  fs.mkdirSync(root + '/data/a-tm/Trung/con', { recursive: true });
  fs.writeFileSync(root + '/data/a-tm/Trung/trung.txt', 'cu-1');
  fs.writeFileSync(root + '/data/a-tm/Trung/giu-nguyen.txt', 'khong-xoa');
  const dupEntries = [
    { rel: 'Trung/trung.txt', text: 'moi-2' },
    { rel: 'Trung/con/them.txt', text: 'them-moi' }
  ];
  /* 3a. Giữ cả hai -> thư mục mới có số phía sau */
  await feedFolder(p, dupEntries);
  await p.locator('.sheet.up .row:has-text("Giữ cả hai")').tap();
  say(await until(() => has('/data/a-tm/Trung (2)/trung.txt') && has('/data/a-tm/Trung (2)/con/them.txt'), 8000), 'trùng thư mục, giữ cả hai: tạo Trung (2)');
  say(fs.readFileSync(root + '/data/a-tm/Trung/trung.txt', 'utf8') === 'cu-1' && fs.readFileSync(root + '/data/a-tm/Trung (2)/trung.txt', 'utf8') === 'moi-2', 'trùng thư mục, giữ cả hai: giữ nguyên bản cũ và ghi đủ bản mới');
  await until(async () => await p.locator('.upcard').count() === 0, 5000);
  /* 3b. Bỏ qua -> bỏ tệp đã có, tải tệp chưa có */
  await feedFolder(p, dupEntries);
  await p.locator('.sheet.up .row:has-text("Bỏ qua")').tap();
  say(await until(() => has('/data/a-tm/Trung/con/them.txt'), 8000), 'trùng thư mục, bỏ qua: tải tệp chưa có');
  await until(async () => await p.locator('.upcard').count() === 0, 5000);
  say(fs.readFileSync(root + '/data/a-tm/Trung/trung.txt', 'utf8') === 'cu-1' && fs.readFileSync(root + '/data/a-tm/Trung/giu-nguyen.txt', 'utf8') === 'khong-xoa', 'trùng thư mục, bỏ qua: không đè tệp đã có');
  /* 3c. Thay -> ghi đè tệp trùng, không xoá tệp khác trong thư mục */
  await feedFolder(p, [{ rel: 'Trung/trung.txt', text: 'thay-3' }, { rel: 'Trung/con/them2.txt', text: 'them-3' }]);
  await p.locator('.sheet.up .row:has-text("Thay bằng")').tap();
  say(await until(() => has('/data/a-tm/Trung/con/them2.txt') && fs.readFileSync(root + '/data/a-tm/Trung/trung.txt', 'utf8') === 'thay-3', 8000), 'trùng thư mục, thay: ghi đè tệp trùng');
  await until(async () => await p.locator('.upcard').count() === 0, 5000);
  say(fs.readFileSync(root + '/data/a-tm/Trung/giu-nguyen.txt', 'utf8') === 'khong-xoa', 'trùng thư mục, thay: không xoá tệp khác trong thư mục');

  /* 4. Đổi nơi lưu bằng Picker.ask (từ Ổ trong/a-tm sang Ổ M.2) */
  await feedFolder(p, [{ rel: 'DoiNoi/x.txt', text: 'sang-m2' }], { keepOpen: true });
  await p.locator('.sheet.up').last().locator('.row:has-text("Lưu vào")').tap();
  await p.locator('.sheet.up').last().locator('.chip:has-text("M.2")').waitFor();
  await p.locator('.sheet.up').last().locator('.chip:has-text("M.2")').tap(); await wait(300);
  await p.locator('.sheet.up').last().locator('footer .pri').tap(); await wait(350);
  say(/M\.2/.test(await p.locator('.sheet.up').last().locator('.row:has-text("Lưu vào")').innerText()), 'đổi nơi lưu: bảng xác nhận cập nhật sang Ổ M.2');
  await p.locator('.sheet.up').last().locator('footer .pri').tap();
  say(await until(() => has('/mnt/ext1/DoiNoi/x.txt') && !has('/data/a-tm/DoiNoi/x.txt'), 8000), 'đổi nơi lưu: thư mục đi đúng vào Ổ M.2');
  await until(async () => await p.locator('.upcard').count() === 0, 5000);

  /* 5. Mất mạng giữa chừng rồi nối tiếp + dừng giữa chừng (Chromium hỗ trợ cắt mạng CDP) */
  if (!W) {
    await netTm.rate(10);
    const netEntries = [];
    for (let i = 0; i < 12; i++) netEntries.push({ rel: `MatMang/nho${i}.txt`, text: 'n' + i });
    netEntries.push({ rel: 'MatMang/lon40m.bin', size: bigSize, fill: 19, mtime: 1700200000000 });
    await feedFolder(p, netEntries);
    await p.locator('.upcard').waitFor();
    await wait(1200);
    await netTm(false);
    await until(async () => /mất|Mất/.test((await p.locator('.upcard .s').textContent().catch(() => '')) || ''), 6000);
    say(/mất|Mất/.test(await p.locator('.upcard .s').textContent()), 'thư mục mất mạng giữa chừng: "' + await p.locator('.upcard .s').textContent() + '"');
    await netTm.rate(30);
    say(await until(() => has('/data/a-tm/MatMang/lon40m.bin') && has('/data/a-tm/MatMang/nho11.txt'), 30000), 'thư mục nối tiếp xong sau khi có mạng lại');
    say(has('/data/a-tm/MatMang/lon40m.bin') && sum(root + '/data/a-tm/MatMang/lon40m.bin') === bigMd5 && !parts('/data/a-tm/MatMang'), 'thư mục nối tiếp: đúng từng byte và không còn tệp dở');
    await until(async () => await p.locator('.upcard').count() === 0, 6000);

    /* Dừng giữa chừng cả thư mục */
    await netTm.rate(10);
    const stopEntries = [];
    for (let i = 0; i < 10; i++) stopEntries.push({ rel: `DungLai/s${i}.txt`, text: 's' + i });
    stopEntries.push({ rel: 'DungLai/to40m.bin', size: bigSize, fill: 33, mtime: 1700300000000 });
    await feedFolder(p, stopEntries);
    await p.locator('.upcard').waitFor();
    await wait(700);
    await p.locator('.upcard').tap();
    await p.locator('.sheet.up').last().locator('.job-row .btn:has-text("Dừng")').tap();
    await wait(900);
    say(!has('/data/a-tm/DungLai/to40m.bin') && !parts('/data/a-tm/DungLai'), 'dừng thư mục giữa chừng: dừng cả lượt, không để lại tệp dở');
    await p.locator('.sheet.up').last().locator('footer .btn').tap(); await wait(400);
    say(await p.locator('.upcard').count() === 0, 'dừng thư mục xong thẻ tiến độ tự đi');
    await netTm.rate(-1);
  }

  /* 6. Kéo thả trên máy tính (Chromium): thả thư mục vào trang + thả trúng một dòng thư mục + chặn ổ hệ thống */
  if (!W) {
    const pc = await open({ mouse: 1, w: 1540, h: 700 });
    await pc.locator('.row:has-text("a-tm")').first().click();
    await until(async () => await pc.locator('.fhd .here').last().textContent() === 'a-tm');
    await wait(300);

    /* Nút tải lên trên máy tính có cả tệp và thư mục */
    await pc.locator('.upl').click(); await wait(250);
    say(await pc.locator('.sheet.up .row:has-text("Tải thư mục lên")').count() === 1 && await pc.locator('.sheet.up .row:has-text("Tải tệp lên")').count() === 1, 'máy tính: nút tải lên có cả tải tệp và tải thư mục');
    await pc.locator('.sheet.up .shut').click(); await wait(300);

    /* 6a. Kéo thả thư mục có thư mục trống và tệp rác vào trang đang mở */
    const cardLit = await pc.evaluate(() => {
      const makeEntry = node => node.dir ? {
        isDirectory: true, isFile: false, name: node.name,
        createReader() {
          let sent = false;
          return { readEntries(ok) { ok(sent ? [] : (sent = true, node.children.map(makeEntry))); } };
        }
      } : {
        isDirectory: false, isFile: true, name: node.name,
        file(ok) { ok(new File([new TextEncoder().encode(node.text || '')], node.name, { lastModified: 1700400000000 })); }
      };
      const dt = { types: ['Files'], dropEffect: 'none', items: [{ kind: 'file', webkitGetAsEntry: () => makeEntry({ dir: true, name: 'KeoTha', children: [
        { dir: false, name: 'a.txt', text: 'tu-keo-tha' },
        { dir: false, name: '.DS_Store', text: 'rac' },
        { dir: true, name: 'ThuMucRong', children: [] },
        { dir: true, name: 'Con', children: [{ dir: false, name: 'b.txt', text: 'ben-trong' }] }
      ] }) }] };
      const card = document.querySelector('#p-files .tbl');
      const ev1 = new Event('dragover', { bubbles: true, cancelable: true }); Object.defineProperty(ev1, 'dataTransfer', { value: dt });
      card.dispatchEvent(ev1);
      const lit = card.classList.contains('drop-on') && document.querySelector('.dropbar.up') !== null;
      const ev2 = new Event('drop', { bubbles: true, cancelable: true }); Object.defineProperty(ev2, 'dataTransfer', { value: dt });
      card.dispatchEvent(ev2);
      return lit;
    });
    say(cardLit, 'kéo thả: hiện dấu hiệu kéo vào trang');
    await confirmUp(pc, true);
    say(await until(() => has('/data/a-tm/KeoTha/Con/b.txt') && has('/data/a-tm/KeoTha/ThuMucRong'), 8000), 'kéo thả thư mục: tới đủ tệp và tạo cả thư mục trống');
    say(fs.statSync(root + '/data/a-tm/KeoTha/ThuMucRong').isDirectory() && fs.readFileSync(root + '/data/a-tm/KeoTha/a.txt', 'utf8') === 'tu-keo-tha' && !has('/data/a-tm/KeoTha/.DS_Store'), 'kéo thả thư mục: đúng nội dung và bỏ tệp rác');
    await until(async () => await pc.locator('.upcard').count() === 0, 5000);

    /* 6b. Kéo thả trúng một dòng thư mục ("Dich") -> lưu vào /data/a-tm/Dich */
    const rowLit = await pc.evaluate(() => {
      const targetRow = [...document.querySelectorAll('.vi')].find(x => x.item && x.item.name === 'Dich');
      const makeFile = (name, text) => ({ isDirectory: false, isFile: true, name, file(ok) { ok(new File([new TextEncoder().encode(text)], name, { lastModified: 1700400000000 })); } });
      const dt = { types: ['Files'], dropEffect: 'none', items: [{ kind: 'file', webkitGetAsEntry: () => makeFile('vao-dich.txt', 'dung-dong') }] };
      const ev1 = new Event('dragover', { bubbles: true, cancelable: true }); Object.defineProperty(ev1, 'dataTransfer', { value: dt });
      targetRow.firstChild.dispatchEvent(ev1);
      const lit = targetRow.firstChild.classList.contains('drop-row') && /Dich/.test((document.querySelector('.dropbar') || {}).textContent || '');
      const ev2 = new Event('drop', { bubbles: true, cancelable: true }); Object.defineProperty(ev2, 'dataTransfer', { value: dt });
      targetRow.firstChild.dispatchEvent(ev2);
      return lit;
    });
    say(rowLit, 'kéo thả trúng dòng thư mục: sáng đúng dòng đích');
    await confirmUp(pc, true);
    say(await until(() => has('/data/a-tm/Dich/vao-dich.txt'), 8000), 'kéo thả trúng dòng thư mục: tệp vào đúng thư mục đó');
    say(fs.readFileSync(root + '/data/a-tm/Dich/vao-dich.txt', 'utf8') === 'dung-dong', 'kéo thả trúng dòng: đúng nội dung');
    await until(async () => await pc.locator('.upcard').count() === 0, 5000);

    /* 6c. Ổ hệ thống: không có nút tải lên, không nhận kéo thả */
    await pc.locator('#p-files .chip:has-text("Hệ thống")').click();
    await wait(500);
    say(await pc.locator('.upl').isHidden(), 'ổ hệ thống: ẩn nút tải lên');
    const sysBlocked = await pc.evaluate(() => {
      const dt = { types: ['Files'], dropEffect: 'none', items: [] };
      const card = document.querySelector('#p-files .tbl');
      const ev = new Event('dragover', { bubbles: true, cancelable: true }); Object.defineProperty(ev, 'dataTransfer', { value: dt });
      card.dispatchEvent(ev);
      return !card.classList.contains('drop-on');
    });
    say(sysBlocked, 'ổ hệ thống: chặn kéo thả');
  }
}

if (part === 'viec') {
  const p = await open(), press = async (n, ms) => { const r = await row(p, n).locator('.row').boundingBox(), x = r.x + 90, y = r.y + r.height / 2;
    if (W) { await p.evaluate(([x, y, ms]) => { const e = document.elementFromPoint(x, y), T = k => { const ev = new Event(k, { bubbles: true, cancelable: true }); ev.touches = k === 'touchend' ? [] : [{ clientX: x, clientY: y }]; e.dispatchEvent(ev); }; T('touchstart'); return new Promise(d => setTimeout(() => { T('touchend'); e.closest('button').click(); d(); }, ms)); }, [x, y, ms]); return; }
    const c = await p.context().newCDPSession(p); await c.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x, y }] }); await wait(ms); await c.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] }); await wait(250); };
  await into(p, 'dt'); await press('b.txt', 620); say(await p.locator('.fr.sel').count() === 1 && await p.locator('.sheet.up').count() === 0, 'giữ lâu: chọn, không mở bảng');
  await row(p, 'c.pkg').locator('.row').tap(); await wait(250); say(await p.locator('.fr.sel').count() === 2, 'đang chọn: chạm là chọn thêm'); await p.screenshot({ path: out + 'd-pick.png' }); await row(p, 'c.pkg').locator('.row').tap(); await wait(300); await p.screenshot({ path: out + 'd-pick1.png' });
  await p.locator('.pickbar [data-a=name]').tap(); await p.locator('.sheet.up input').fill('đổi.txt'); await p.locator('.sheet.up footer .pri').tap(); say(await until(() => has('/data/dt/đổi.txt') && !has('/data/dt/b.txt')), 'đổi tên');
  await wait(400); await press('đổi.txt', 620); await p.locator('.pickbar [data-a=copy]').tap(); await wait(500); await p.locator('.sheet.up .chip:has-text("M.2")').tap(); await wait(400); await p.locator('.sheet.up footer .pri').tap(); say(await until(() => has('/mnt/ext1/đổi.txt')), 'chép sang ổ M.2'); fs.rmSync(root + '/mnt/ext1/đổi.txt', { force: true });
  await wait(900); await press('đổi.txt', 620); await p.locator('.pickbar [data-a=move]').tap(); await wait(500); await p.locator('.sheet.up .chip:has-text("M.2")').tap(); await wait(400); await p.locator('.sheet.up footer .pri').tap(); say(await until(() => has('/mnt/ext1/đổi.txt') && !has('/data/dt/đổi.txt')), 'chuyển sang ổ M.2'); fs.rmSync(root + '/mnt/ext1/đổi.txt', { force: true });
  await wait(900); await press('c.pkg', 620); const [d] = await Promise.all([p.waitForEvent('download'), p.locator('.pickbar [data-a=down]').tap()]); say(d.suggestedFilename() === 'c.pkg' && fs.readFileSync(await d.path(), 'utf8') === 'xê', 'tải về điện thoại: ' + d.suggestedFilename());
  await p.locator('.pickbar [data-a=del]').tap(); await wait(400); await p.locator('.sheet.up .red').tap(); say(await until(() => !has('/data/dt/c.pkg')), 'xoá');
  await wait(900); await p.locator('.fab').tap(); await p.locator('.sheet.up .row:has-text("Thư mục mới")').tap(); await wait(300); await p.locator('.sheet.up input').fill('Mới tạo'); await p.locator('.sheet.up footer .pri').tap(); say(await until(() => has('/data/dt/Mới tạo')), 'thư mục mới'); await wait(500);
  await p.locator('.more').tap(); await wait(400); await p.screenshot({ path: out + 'd-sort.png' }); await p.locator('.sheet.up .row:has-text("Chọn tất cả")').tap(); await wait(400); say(await p.locator('.fr.sel').count() === await p.locator('.fr').count(), 'chọn tất cả'); await p.locator('.pickbar [data-a=none]').tap(); await wait(200); say(await p.locator('.fr.sel').count() === 0, 'bỏ chọn');
  await press('Phim', 60); say(await until(async () => await p.locator('.fhd .here').last().textContent() === 'Phim'), 'chạm nhanh: vào thư mục'); await p.goBack(); await wait(400); say(await p.locator('.fhd .here').last().textContent() === 'dt', 'nút lùi: ra thư mục trên');
}
if (part === 'lon') {
  const big = S + 'nguon/to.bin'; if (!fs.existsSync(big)) execSync('mkfile -n 6g ' + big); const pid = process.env.HPID, rss = () => Number(execSync('ps -o rss= -p ' + pid)) / 1024, p = await open({ mouse: 1, w: 1540, h: 700 }), t = Date.now(); let top = 0;
  await p.locator('.row:has-text("dt")').first().click(); await wait(400);
  const [f] = await Promise.all([p.waitForEvent('filechooser'), (async () => { await p.locator('.upl').click(); await p.locator('.sheet.up .row:has-text("Tải tệp lên")').click(); })()]);
  await f.setFiles(big); await confirmUp(p, true); const was = rss(); await wait(1500); await p.screenshot({ path: out + 'd-pc-up.png' });
  say(await until(() => { top = Math.max(top, rss()); return has('/data/dt/to.bin'); }, 70000), 'tệp 6 GB tới đủ trong ' + Math.round((Date.now() - t) / 1000) + ' giây'); say(has('/data/dt/to.bin') && fs.statSync(root + '/data/dt/to.bin').size === 6 * 2 ** 30, 'đúng cỡ'); say(top < was + 30, 'bộ nhớ của helper: ' + Math.round(was) + ' MB lúc đầu, cao nhất ' + Math.round(top) + ' MB'); fs.rmSync(root + '/data/dt/to.bin', { force: true }); fs.rmSync(big, { force: true });
}
await b.close(); console.log(bad ? bad + ' LỖI' : 'đạt hết'); process.exit(bad ? 1 : 0);
