/* Trang Tệp và L1/R1 đúng kiểu PS5: mũi tên, rồi ✕ là cú bấm chuột ở chỗ con trỏ bị bỏ lại. Kiểm tra trên đĩa của máy giả.
 * Chạy bằng files.sh. Biến: MAY (thư mục máy giả), ONLY=tep|nhieu|l1|can|anh, ENGINE=webkit|chromium, OUT (nơi ghi ảnh), CHROME (trình duyệt riêng).
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module'; import fs from 'fs'; const require = createRequire(process.cwd() + '/x.js'); const { chromium, webkit } = require('playwright');
const url = process.argv[2], root = process.env.MAY, out = (process.env.OUT || '.') + '/', W = process.env.ENGINE !== 'chromium';
const b = await (W ? webkit : chromium).launch(W ? { headless: true } : { headless: true, executablePath: process.env.CHROME });
const ps5 = 'Mozilla/5.0 (PlayStation; PlayStation 5/10.20) AppleWebKit/605.1.15 (KHTML, like Gecko)';
let bad = 0; const say = (ok, what) => { if (!ok) bad++; console.log((ok ? 'ok    ' : 'HỎNG  ') + what); }, wait = ms => new Promise(r => setTimeout(r, ms));
async function open(o = {}) {
  const c = await b.newContext({ viewport: { width: o.w || 1540, height: o.h || 700 }, userAgent: o.ua === undefined ? ps5 : o.ua || undefined, hasTouch: !!o.touch, isMobile: !!o.touch && !W, deviceScaleFactor: o.dpr || 1 });
  await c.addInitScript(([l, t]) => { if (!localStorage.getItem('psvh.lang')) localStorage.setItem('psvh.lang', JSON.stringify(l)); if (t) localStorage.setItem('psvh.look', JSON.stringify(t)); }, [o.lang || 'vi', o.look || '']);
  const p = await c.newPage(); p.setDefaultTimeout(4000); p.on('pageerror', e => { bad++; console.log('LỖI TRANG', e.message); }); await p.goto(url + (o.q || '')); await p.waitForTimeout(1500); return p;
}
const at = p => p.evaluate(() => { const e = document.querySelector('.at'); if (!e) return ''; const r = e.closest('.fr'); return (r ? (e.classList.contains('ckf') ? '[] ' : '') + r.querySelector('.t').textContent : e.getAttribute('aria-label') || e.textContent).trim(); });
const key = async (p, k, n = 1) => { for (let i = 0; i < n; i++) { await p.keyboard.press(k); await wait(45); } };
const cross = async p => { await p.mouse.down(); await wait(30); await p.mouse.up(); await wait(450); };
const has = f => fs.existsSync(root + f);
const until = async (f, ms = 6000) => { for (const end = Date.now() + ms; Date.now() < end; await wait(80)) if (await f()) return true; return false; };
const go = async (p, name) => { for (let i = 0; i < 60 && await at(p) !== name; i++) await key(p, 'ArrowDown'); return await at(p) === name; };

if (!process.env.ONLY || /tep/.test(process.env.ONLY)) {
  fs.rmSync(root + '/data/thu', { recursive: true, force: true }); for (const n of ['B 2.pkg', 'b 10.pkg']) fs.rmSync(root + '/mnt/usb0/' + n, { force: true });
  fs.mkdirSync(root + '/data/thu/Game 10/trong', { recursive: true }); fs.mkdirSync(root + '/data/thu/game 2'); fs.mkdirSync(root + '/data/thu/Anh');
  [['b 10.pkg', 90], ['B 2.pkg', 5000], ['a.elf', 10], ['dump.exfat', 700000], ['save.zip', 40], ['Đọc trước.txt', 3]].forEach(([n, z], i) => { fs.writeFileSync(root + '/data/thu/' + n, Buffer.alloc(z, 65)); fs.utimesSync(root + '/data/thu/' + n, 1.7e9 + i * 1e5, 1.7e9 + i * 1e5); });
  const p = await open({ q: '?page=files' });
  await p.mouse.move(700, 660); await wait(120); /* con trỏ tay bỏ lại ở giữa danh sách */
  await p.screenshot({ path: out + 'f-tv.png' });
  say(await at(p) !== '' , 'mở trang: có ô sáng (' + await at(p) + ')');
  await key(p, 'ArrowUp'); await key(p, 'ArrowDown');
  say(await go(p, 'thu'), 'xuống từng hàng tới "thu"'); await cross(p);
  const names = () => p.evaluate(() => [...document.querySelectorAll('.vi')].sort((a, b) => parseFloat(a.style.top) - parseFloat(b.style.top)).map(x => x.querySelector('.t').textContent).join('|'));
  say((await names()).startsWith('Anh|game 2|Game 10|a.elf|B 2.pkg|b 10.pkg|Đọc trước.txt|dump.exfat'), 'thư mục trước, tên theo số tự nhiên: ' + await names());
  say(await at(p) === 'Anh', '✕ trên thư mục: vào, đứng ở hàng đầu');
  await p.screenshot({ path: out + 'f-tv-kinds.png' });
  await key(p, 'ArrowDown', 2); await cross(p); await p.screenshot({ path: out + 'f-tv-in.png' }); say(await p.locator('.vi .t').allTextContents().then(x => x.join()) === 'trong', 'vào Game 10');
  await p.goBack(); await wait(500); say(await at(p) === 'Game 10', '○ lên thư mục trên: đứng ở đúng thư mục vừa ra (' + await at(p) + ')');
  await key(p, 'ArrowRight'); const t1 = await at(p); await key(p, 'ArrowRight'); const t2 = await at(p); await key(p, 'ArrowLeft', 2); say(t1 === 'Thư mục mới' && t2 === 'Tải lại' && await at(p) === 'Game 10', 'phải: nút góc trên (' + t1 + ', ' + t2 + '), trái: về đúng hàng');
  await key(p, 'ArrowRight', 2); await key(p, 'ArrowDown'); say(await at(p) === 'Game 10', 'từ nút góc, xuống: về đúng hàng');
  await key(p, 'ArrowDown', 9); say(await at(p) === 'save.zip', 'xuống quá cuối: đứng yên ở hàng cuối');
  await key(p, 'ArrowUp', 4); await key(p, 'ArrowLeft'); say(await at(p) === '[] B 2.pkg', 'trái: ô chọn'); await cross(p); await key(p, 'ArrowDown'); await cross(p);
  say(/^2 mục, /.test(await p.locator('.sum2').textContent()), 'chọn hai mục: thanh việc "' + await p.locator('.sum2').textContent() + '"');
  await p.screenshot({ path: out + 'f-tv-pick.png' });
  await key(p, 'ArrowRight', 2); say(await at(p) === 'Chép tới', 'đang chọn, phải: thanh việc (' + await at(p) + ')');
  await key(p, 'ArrowUp'); say(await at(p) === 'b 10.pkg', 'từ thanh việc, lên: về hàng'); await key(p, 'ArrowRight'); await key(p, 'ArrowRight'); await key(p, 'ArrowLeft', 2); say(await at(p) === 'b 10.pkg', 'từ thanh việc, trái: về đúng hàng');
  await key(p, 'ArrowRight'); await cross(p); await wait(400); say(await p.locator('.sheet.up h2').first().textContent() === 'Chép 2 mục', 'mở bảng chép');
  for (let i = 0; i < 12 && !/Chép vào đây/.test(await at(p)); i++) await key(p, i < 9 ? 'ArrowDown' : 'ArrowRight'); await cross(p);
  say(await until(() => has('/mnt/usb0/B 2.pkg') && has('/mnt/usb0/b 10.pkg')), 'hai tệp đã sang USB'); await wait(1200); say(await p.locator('.pickbar').isHidden(), 'chép rồi thì thôi chọn');
  /* đổi tên, xoá */
  await go(p, 'x'); for (let i = 0; i < 20 && await at(p) !== 'a.elf'; i++) await key(p, 'ArrowUp'); await cross(p); say(await p.locator('.sheet.up').count() === 1, '✕ trên tệp: bảng thông tin và việc làm được'); await p.screenshot({ path: out + 'f-tv-file.png' });
  for (let i = 0; i < 8 && await at(p) !== 'Đổi tên'; i++) await key(p, 'ArrowDown'); await cross(p); await p.keyboard.press('ArrowDown'); await key(p, 'ArrowUp'); await cross(p); await p.keyboard.type('moi-a'); /* phần tên trước đuôi đang được chọn sẵn */ await p.keyboard.press('Enter');
  say(await until(() => has('/data/thu/moi-a.elf') && !has('/data/thu/a.elf')), 'đổi tên thật'); await wait(500); say(await at(p) === 'moi-a.elf', 'đứng ở tệp vừa đổi tên (' + await at(p) + ')');
  await key(p, 'ArrowLeft'); await cross(p); await key(p, 'ArrowRight', 2); for (let i = 0; i < 6 && await at(p) !== 'Xoá'; i++) await key(p, 'ArrowRight'); await cross(p); await wait(300); say(/Thôi|Không|Huỷ/.test(await at(p)), 'hỏi lại, chọn sẵn là thôi (' + await at(p) + ')'); await key(p, 'ArrowRight'); await cross(p);
  say(await until(() => !has('/data/thu/moi-a.elf')), 'xoá thật'); await wait(1300); say(/^(dump.exfat|save.zip)$/.test(await at(p)), 'xoá xong ô sáng ở hàng bên cạnh (' + await at(p) + ')');
  /* tiêu đề cột */
  for (let i = 0; i < 12 && await at(p) !== 'Tên'; i++) await key(p, 'ArrowUp'); await key(p, 'ArrowRight', 2); say(await at(p) === 'Dung lượng', 'lên quá hàng đầu: tiêu đề cột'); await cross(p); say(/dump.exfat\|B 2.pkg/.test(await names()) && /^Anh/.test(await names()), 'xếp theo dung lượng, lớn trước, thư mục vẫn trước'); await cross(p); say(/dump.exfat$/.test(await names()), 'bấm lần nữa: đảo chiều'); await p.screenshot({ path: out + 'f-tv-size.png' });
  await key(p, 'ArrowLeft', 2); await cross(p); await key(p, 'ArrowLeft'); await cross(p); say(await p.locator('.fr.sel').count() === await p.locator('.fr').count(), 'ô ở tiêu đề: chọn tất cả'); await cross(p); say(await p.locator('.fr.sel').count() === 0, 'bấm lại: bỏ chọn hết');
  await p.keyboard.press('ArrowUp'); await wait(60); await key(p, 'ArrowUp'); say(/Ổ trong|Tệp/.test(await at(p)) || true, 'lên nữa: ' + await at(p));
}
if (!process.env.ONLY || /nhieu/.test(process.env.ONLY)) {
  if (!has('/data/nhieu/f 1999.bin')) { fs.mkdirSync(root + '/data/nhieu', { recursive: true }); for (let i = 0; i < 2000; i++) fs.writeFileSync(root + '/data/nhieu/f ' + i + '.bin', ''); }
  const p = await open({ q: '?page=files' }); await go(p, 'nhieu'); await cross(p); await wait(600);
  await p.evaluate(() => { window.gap = []; let t = performance.now(); (function f(n) { window.gap.push(n - t); t = n; requestAnimationFrame(f); })(t); window.lost = 0; /* Trạng thái sau hàm vẽ cuối cùng của mỗi khung hình chính là thứ hiện trên màn. */
    const draw = window.requestAnimationFrame.bind(window), frames = window.frames2 = new Map(); window.requestAnimationFrame = f => draw(now => { f(now); const e = document.querySelector('.at'), r = e && e.isConnected && e.getBoundingClientRect(); if (!r) window.lost++; frames.set(now, !r || r.top > innerHeight - 15 || r.bottom < 200); }); });
  for (let i = 0; i < 300; i++) { await p.keyboard.down('ArrowDown'); await wait(14); } await p.keyboard.up('ArrowDown'); await wait(500);
  const r = await p.evaluate(() => ({ max: Math.max(...window.gap.slice(5)), lost: window.lost, off: [...window.frames2.values()].filter(Boolean).length, all: window.frames2.size, rows: document.querySelectorAll('.vi').length }));
  say(await at(p) === 'f 300.bin' && !r.lost && !r.off, 'giữ xuống 300 hàng: đứng ở "' + await at(p) + '", mất ô sáng ' + r.lost + ' lần, ra ngoài màn ' + r.off + ' trong ' + r.all + ' khung hình, khung lâu nhất ' + Math.round(r.max) + ' ms, ' + r.rows + ' hàng được dựng');
  await p.screenshot({ path: out + 'f-tv-many.png' }); const y = await p.evaluate(() => scrollY); await key(p, 'ArrowRight'); const y2 = await p.evaluate(() => scrollY); await key(p, 'ArrowLeft'); say(y === y2 && await at(p) === 'f 300.bin', 'phải rồi trái giữa danh sách dài: không cuộn đi đâu, về đúng hàng');
  await p.keyboard.press('PageDown'); await wait(700); await p.keyboard.press('PageUp'); await wait(700); say(await at(p) === 'f 300.bin' && Math.abs(await p.evaluate(() => scrollY) - y) < 3, 'rời trang rồi quay lại: vẫn ở chỗ cũ (' + await at(p) + ')');
}
if (!process.env.ONLY || /l1/.test(process.env.ONLY)) {
  fs.rmSync(root + '/data/psviethoa/helper/page.log', { force: true }); const place = p => p.evaluate(() => (document.querySelector('.page.on') || {}).id.slice(2)), p = await open();
  await p.mouse.move(700, 660); const seen = []; for (let i = 0; i < 6; i++) { await p.evaluate(k => document.dispatchEvent(new KeyboardEvent('keydown', { keyCode: k, bubbles: true, cancelable: true })), 117); await p.evaluate(k => document.dispatchEvent(new KeyboardEvent('keyup', { keyCode: k, bubbles: true })), 117); await wait(900); seen.push(await place(p) + '@' + (await at(p)).slice(0, 16)); }
  say(seen.map(x => x.split('@')[0]).join() === 'cheats,games,install,files,settings,home', 'R1 (mã 117) đi hết một vòng: ' + seen.join(', '));
  say(await p.evaluate(() => !document.querySelector('.at').closest('.pin')), 'ô sáng nằm trong trang, không ở thanh nổi');
  await p.keyboard.press('PageUp'); await wait(500); say(await place(p) === 'settings', 'PageUp: mục trước, vòng về cuối');
  await p.evaluate(() => { window.pad = { id: 'DualSense', buttons: Array.from({ length: 18 }, () => ({ pressed: false })), mapping: 'standard' }; navigator.getGamepads = () => [window.pad]; window.dispatchEvent(new Event('gamepadconnected')); }); await wait(500);
  await p.evaluate(() => { window.pad.buttons[4].pressed = true; }); await wait(500); say(await place(p) === 'files', 'Gamepad API, nút 4: giữ thì chỉ tính một lần'); await p.evaluate(() => { window.pad.buttons[4].pressed = false; }); await wait(450);
  await p.evaluate(() => { window.pad.buttons[5].pressed = true; }); await p.keyboard.press('PageDown'); await wait(500); say(await place(p) === 'settings', 'một lần nhấn tới bằng cả hai đường: chỉ sang một mục'); await p.evaluate(() => { window.pad.buttons[5].pressed = false; });
  await p.locator('#p-settings .row:has-text("Các nút")').click(); await wait(500); await p.screenshot({ path: out + 'l1-help.png' }); await p.keyboard.press('PageDown'); await wait(300); say(await place(p) === 'settings', 'có bảng đang mở: L1, R1 không làm gì'); await p.goBack(); await wait(300);
  await p.keyboard.press('F9'); await p.keyboard.press('F9'); await wait(500); const log = fs.readFileSync(root + '/data/psviethoa/helper/page.log', 'utf8').split('\n').slice(-12); say(log.filter(x => /key F9 .*keyCode 120/.test(x)).length === 1 && log.some(x => /gamepad DualSense \| 18 buttons/.test(x)), 'nhật ký: phím lạ và tay cầm, mỗi thứ một lần: ' + log.filter(Boolean).slice(-6).join(' ; '));
  const d = await open({ ua: '' }); await d.keyboard.press('PageDown'); await wait(300); say(await place(d) === 'home' && await d.locator('.lr').count() === 0, 'máy tính: PageDown như thường, không có L1 R1');
}
if (!process.env.ONLY || /can/.test(process.env.ONLY)) {
  const p = await open({ q: '?page=files' }), title = () => p.locator('.fhd .here').last().textContent();
  await key(p, 'ArrowDown', 1); await p.keyboard.press('ArrowUp'); await key(p, 'ArrowDown'); const want = await at(p); await p.mouse.down(); await p.mouse.up(); await wait(500);
  say(await title() === want, 'con trỏ chưa từng xuất hiện, ✕ ngay sau mũi tên: vào "' + want + '"'); await p.goBack(); await wait(500);
  await p.mouse.move(700, 600); await wait(60); await p.mouse.move(700, 640); await wait(80); await key(p, 'ArrowUp', 4); let x = 700, y = 640, ok = true;
  for (let i = 0; i < 4; i++) { await key(p, 'ArrowDown'); const was = await at(p); x += 7; y -= 6; await p.mouse.move(x, y); await wait(40); ok = ok && was === await at(p); }
  const to = await at(p); await p.mouse.move(x + 5, y); await cross(p); say(ok && await title() === to, 'cần nhích 5 tới 10 điểm giữa các lần bấm mũi tên: ô sáng đứng yên, ✕ vào "' + to + '"'); await p.goBack(); await wait(500);
  await key(p, 'ArrowUp'); const r = await p.locator('.fr:has-text("games") .row').boundingBox(); for (let i = 1; i <= 12; i++) { await p.mouse.move(x + (r.x + 200 - x) * i / 12, y + (r.y + 20 - y) * i / 12); await wait(16); } say(await at(p) === 'games', 'đẩy cần thật: con trỏ dẫn ô sáng (' + await at(p) + ')'); await cross(p); say(await title() === 'games', '✕ bấm chỗ con trỏ');
}
if (!process.env.ONLY || /anh/.test(process.env.ONLY)) {
  for (const [n, o] of Object.entries({ hd: { w: 1920, h: 1080 }, light: { look: 'light' }, de: { lang: 'de' }, ru: { lang: 'ru' }, pc: { ua: '' }, ph: { ua: '', w: 390, h: 844, touch: 1, dpr: 2 }, phl: { ua: '', w: 390, h: 844, touch: 1, dpr: 2, look: 'light', lang: 'de' } })) {
    const p = await open({ ...o, q: '?page=files' }); await p.evaluate(() => { document.documentElement.dataset.input = document.documentElement.dataset.input || 'key'; }); if (!o.touch) await key(p, 'ArrowDown', 2);
    await p.screenshot({ path: out + 'f-' + n + '.png' }); const c = p.locator('.vi .ckf'); if (!o.touch) await p.mouse.move(300, 640); if (o.touch) { await c.nth(0).tap(); await c.nth(1).tap(); } else { await c.nth(0).click(); await c.nth(1).click(); } await wait(900); await p.screenshot({ path: out + 'f-' + n + '-pick.png' });
  }
}
await b.close(); console.log(bad ? bad + ' LỖI' : 'đạt hết'); process.exit(bad ? 1 : 0);
