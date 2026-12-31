/* Trang Tệp trên điện thoại: chạm thật, tải lên và về, so từng byte trên đĩa của máy giả. Chạy bằng files.sh.
 * ONLY=len (tải lên) | viec (chọn, đổi tên, chép, chuyển, xoá, tải về) | lon (tệp 6 GB và bộ nhớ của helper; HPID là số tiến trình của nó).
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module'; import fs from 'fs'; import crypto from 'crypto'; import { execSync } from 'child_process'; const require = createRequire(process.cwd() + '/x.js'); const { chromium, webkit } = require('playwright');
const url = process.argv[2], root = process.env.MAY, out = (process.env.OUT || '.') + '/', S = out, W = process.env.ENGINE !== 'chromium', part = process.env.ONLY;
const b = await (W ? webkit : chromium).launch(W ? { headless: true } : { headless: true, executablePath: process.env.CHROME });
let bad = 0; const say = (ok, what) => { if (!ok) bad++; console.log((ok ? 'ok    ' : 'HỎNG  ') + what); }, wait = ms => new Promise(r => setTimeout(r, ms));
const until = async (f, ms = 8000) => { for (const end = Date.now() + ms; Date.now() < end; await wait(60)) if (await f()) return true; return false; };
const has = f => fs.existsSync(root + f), sum = f => crypto.createHash('md5').update(fs.readFileSync(f)).digest('hex'), parts = d => fs.readdirSync(root + d).filter(n => /psvh-part/.test(n)).length;
async function open(o = {}) {
  const c = await b.newContext({ viewport: { width: o.w || 390, height: o.h || 844 }, userAgent: o.ua, hasTouch: !o.mouse, isMobile: !o.mouse && !W, deviceScaleFactor: 2, acceptDownloads: true });
  await c.addInitScript(l => { if (!localStorage.getItem('psvh.lang')) localStorage.setItem('psvh.lang', JSON.stringify(l)); }, o.lang || 'vi');
  const p = await c.newPage(); p.setDefaultTimeout(5000); p.on('pageerror', e => { bad++; console.log('LỖI TRANG', e.message); }); await p.goto(url + '?page=files'); await p.locator('.vi').first().waitFor(); return p;
}
const row = (p, n) => p.locator('.vi').filter({ has: p.locator('.t', { hasText: new RegExp('^' + n.replace(/[.()]/g, '\\$&') + '$') }) }), into = async (p, n) => { await row(p, n).locator('.row').tap(); await until(async () => await p.locator('.fhd .here').last().textContent() === n); await wait(150); };
const pickFiles = async (p, list) => { const [f] = await Promise.all([p.waitForEvent('filechooser'), (async () => { await p.locator('.fab').tap(); await p.locator('.sheet.up .row:has-text("Tải tệp lên")').tap(); })()]); await f.setFiles(list); };
const slow = async (p, mb) => { const c = await p.context().newCDPSession(p); await c.send('Network.enable'); await c.send('Network.emulateNetworkConditions', { offline: false, latency: 0, downloadThroughput: -1, uploadThroughput: mb * 1048576 }); return on => c.send('Network.emulateNetworkConditions', { offline: !on, latency: 0, downloadThroughput: -1, uploadThroughput: mb * 1048576 }); };
fs.rmSync(root + '/data/dt', { recursive: true, force: true }); fs.mkdirSync(root + '/data/dt/Phim', { recursive: true }); fs.writeFileSync(root + '/data/dt/a.txt', 'cũ'); fs.writeFileSync(root + '/data/dt/b.txt', 'bê'); fs.writeFileSync(root + '/data/dt/c.pkg', 'xê');
const src = S + 'nguon/'; fs.mkdirSync(src + 'moi', { recursive: true }); if (!fs.existsSync(src + 'Phim hay (1).mkv')) fs.writeFileSync(src + 'Phim hay (1).mkv', crypto.randomBytes(90 << 20)); fs.writeFileSync(src + 'a.txt', 'mới'); fs.writeFileSync(src + 'rong.bin', '');

if (part === 'len') {
  const p = await open(); await into(p, 'dt'); await p.screenshot({ path: out + 'd-list.png' });
  await p.locator('.fab').tap(); await wait(450); await p.screenshot({ path: out + 'd-plus.png' }); await p.locator('.sheet.up .shut').tap(); await wait(400);
  const net = W ? null : await slow(p, 16);
  await pickFiles(p, [src + 'Phim hay (1).mkv', src + 'rong.bin']); if (net) { await p.locator('.upcard').waitFor(); await wait(2600); await p.screenshot({ path: out + 'd-up.png' });
  say(/MB\/giây/.test(await p.locator('.upcard .s').textContent()), 'thẻ tiến độ: ' + (await p.locator('.upcard').innerText()).replace(/\n/g, ' | '));
  await p.locator('.upcard').tap(); await wait(450); await p.screenshot({ path: out + 'd-up-sheet.png' }); await p.locator('.sheet.up footer .btn').tap(); }
  if (net) { await net(false); await wait(2600); say(/mất|Mất/.test(await p.locator('.upcard .s').textContent()), 'mất mạng: "' + await p.locator('.upcard .s').textContent() + '"'); await p.screenshot({ path: out + 'd-up-lost.png' }); const held = fs.statSync(root + '/data/dt/' + fs.readdirSync(root + '/data/dt').find(n => /psvh-part/.test(n))).size; say(held > 1 << 20 && held < 90 << 20, 'phần đã tới vẫn nằm trên PS5: ' + (held >> 20) + ' MB'); await net(true); }
  say(await until(() => has('/data/dt/Phim hay (1).mkv') && has('/data/dt/rong.bin'), 20000), 'tới đủ hai tệp'); say(sum(root + '/data/dt/Phim hay (1).mkv') === sum(src + 'Phim hay (1).mkv'), 'đúng từng byte sau khi nối tiếp'); say(!parts('/data/dt'), 'không còn tệp dở');
  say(await until(async () => await row(p, 'Phim hay (1).mkv').count() === 1, 3000), 'tệp hiện ra ngay trong danh sách'); say(await until(async () => await p.locator('.upcard').count() === 0, 3000), 'thẻ tiến độ tự đi');
  /* trùng tên */
  const clash = async (say2, n) => { await pickFiles(p, [src + 'a.txt']); await p.locator('.sheet.up .row:has-text("' + n + '")').tap(); await wait(900); };
  await clash('', 'Giữ cả hai'); say(fs.readFileSync(root + '/data/dt/a (2).txt', 'utf8') === 'mới' && fs.readFileSync(root + '/data/dt/a.txt', 'utf8') === 'cũ', 'trùng tên, giữ cả hai');
  await clash('', 'Bỏ qua'); say(fs.readFileSync(root + '/data/dt/a.txt', 'utf8') === 'cũ' && !has('/data/dt/a (3).txt'), 'trùng tên, bỏ qua');
  await clash('', 'Thay bằng'); say(fs.readFileSync(root + '/data/dt/a.txt', 'utf8') === 'mới', 'trùng tên, thay');
  /* dừng */
  if (net) await pickFiles(p, [{ name: 'dung.bin', mimeType: 'application/octet-stream', buffer: Buffer.alloc(45 << 20, 7) }]); else await pickFiles(p, [src + 'Phim hay (1).mkv']).catch(() => {});
  if (net) { await p.locator('.upcard').waitFor(); await wait(700); await p.locator('.upcard').tap(); await p.locator('.sheet.up .job-row .btn:has-text("Dừng")').tap(); await wait(900); say(!has('/data/dt/dung.bin') && !parts('/data/dt'), 'dừng: không để lại gì trên PS5'); await p.locator('.sheet.up footer .btn').tap(); await wait(400); say(await p.locator('.upcard').count() === 0, 'dừng xong thẻ tự đi'); }
  else { await p.locator('.sheet.up footer .btn').tap(); await wait(300); }
  /* ổ đầy: nói thiếu bao nhiêu (PSVH_USB_FREE = 1 MB) */
  await p.locator('#p-files .chip:has-text("USB")').tap(); await wait(500); await pickFiles(p, [{ name: 'to.bin', mimeType: 'x/x', buffer: Buffer.alloc(6 << 20, 7) }]); await until(async () => await p.locator('.upcard.bad').count() === 1); await p.locator('.upcard').tap(); await wait(450); await p.screenshot({ path: out + 'd-up-full.png' }); say(/thiếu|cần thêm|MB/.test(await p.locator('.sheet.up .job-row .s').textContent()), 'ổ đầy: "' + await p.locator('.sheet.up .job-row .s').textContent() + '"'); await p.locator('.sheet.up footer .btn').tap(); await wait(300);
  const t = await open({ ua: 'Mozilla/5.0 (PlayStation; PlayStation 5/10.20)', mouse: 1, w: 1540, h: 700 }); say(await t.locator('.fab, .upl').count() === 0, 'trên chính PS5: không có nút tải lên');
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
  await p.locator('.row:has-text("dt")').first().click(); await wait(400); const [f] = await Promise.all([p.waitForEvent('filechooser'), p.locator('.upl').click()]); await f.setFiles(big); const was = rss(); await wait(1500); await p.screenshot({ path: out + 'd-pc-up.png' });
  say(await until(() => { top = Math.max(top, rss()); return has('/data/dt/to.bin'); }, 70000), 'tệp 6 GB tới đủ trong ' + Math.round((Date.now() - t) / 1000) + ' giây'); say(has('/data/dt/to.bin') && fs.statSync(root + '/data/dt/to.bin').size === 6 * 2 ** 30, 'đúng cỡ'); say(top < was + 30, 'bộ nhớ của helper: ' + Math.round(was) + ' MB lúc đầu, cao nhất ' + Math.round(top) + ' MB'); fs.rmSync(root + '/data/dt/to.bin', { force: true }); fs.rmSync(big, { force: true });
}
await b.close(); console.log(bad ? bad + ' LỖI' : 'đạt hết'); process.exit(bad ? 1 : 0);
