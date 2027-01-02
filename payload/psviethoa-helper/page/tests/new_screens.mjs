/* Thử kỹ các màn hình mới của PSVIETHOA Helper bằng tay cầm (kiểu PS5: mũi tên + bấm chuột không rê con trỏ + ○/Back)
 * và chạm (điện thoại 390x844, 360x640, 844x390 nằm ngang), dùng máy giả may.py và phần HTTP thật trong C.
 *
 *   PLAYWRIGHT_BROWSERS_PATH=... MAY=<thư mục gốc may.py> SHOTS=<thư mục ảnh> node page/tests/new_screens.mjs http://127.0.0.1:21673/
 *
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module';
import { pathToFileURL } from 'url';
import fs from 'fs';
import path from 'path';
import crypto from 'crypto';

const require = createRequire(process.cwd() + '/x.js');
const { webkit } = await import(pathToFileURL(require.resolve('playwright')).href).then(m => m.default || m);

const [, , url = 'http://127.0.0.1:21673/'] = process.argv;
const root = process.env.MAY || '';
const shots = process.env.SHOTS || '';
const AUTH_BYTES = (() => {
  const b = Buffer.alloc(1200, 0);
  b[0] = 1; b[0x488] = 1;
  b.fill('T', 0x44, 0x84);
  Buffer.from('0123456789ABCDEF0123456789ABCDEF').copy(b, 0x490);
  return b;
})();
const PS5_UA = 'Mozilla/5.0 (PlayStation; PlayStation 5/10.20) AppleWebKit/605.1.15 (KHTML, like Gecko)';
const wait = ms => new Promise(r => setTimeout(r, ms));
/* ShadowMount+ đang chạy hay không, trên máy giả. */
const mounter = on => { if (root) fs.writeFileSync(path.join(root, '.processes'), on ? 'ShadowMountPlus.elf\n' : ''); };
const api = async (...a) => (await (await fetch(url + 'api', { method: 'POST', headers: { 'X-PSVH': '1' }, body: a.join('\t') + '\n' })).text()).trim();

let passed = 0, failed = 0, shotIdx = 0;
const findings = [];
const snap = async (p, name) => {
  if (!shots) return;
  fs.mkdirSync(shots, { recursive: true });
  await p.screenshot({ path: path.join(shots, `s2-${String(++shotIdx).padStart(2, '0')}-${name}.png`) }).catch(() => {});
};
const check = async (name, fn, cleanup) => {
  try {
    await fn();
    passed++;
    console.log('ok    ' + name);
  } catch (e) {
    failed++;
    const msg = (e && e.message || String(e)).split('\n')[0];
    findings.push(`${name}: ${msg}`);
    console.log('HỎNG  ' + name + ': ' + msg);
    if (cleanup) await cleanup().catch(() => {});
  }
};
const until = async (fn, why, ms = 10000) => {
  for (const end = Date.now() + ms; Date.now() < end;) {
    if (await fn()) return;
    await wait(80);
  }
  throw new Error('hết giờ chờ: ' + why);
};

const browser = await webkit.launch({ headless: true });

/* ── Helper cho chế độ PS5 TV (1920x1080): mũi tên đi, ✕ là bấm chuột tại chỗ con trỏ đứng yên ── */
async function openTV() {
  const ctx = await browser.newContext({ viewport: { width: 1920, height: 1080 }, userAgent: PS5_UA, locale: 'vi' });
  await ctx.addInitScript(() => { localStorage.setItem('psvh.lang', '"vi"'); });
  await ctx.route(/raw\.githubusercontent\.com\/earthonion\/np-fake-signin/, r => r.fulfill({ status: 200, body: AUTH_BYTES }));
  const p = await ctx.newPage();
  p.setDefaultTimeout(5000);
  const pageErrors = [];
  p.on('pageerror', e => { pageErrors.push(e.message); console.log('  LỖI TRANG (TV):', e.message); });
  p._errors = pageErrors;
  await p.goto(url);
  await p.locator('.home').waitFor();
  await wait(800);
  await p.mouse.move(960, 540);
  await wait(80);
  return { ctx, p };
}

const at = p => p.evaluate(() => {
  const e = document.querySelector('.at');
  return e ? (e.getAttribute('aria-label') || e.textContent).trim().replace(/\s+/g, ' ').slice(0, 70) : '';
});
const place = p => p.evaluate(() => (document.querySelector('.page.on') || {}).id || '');
const sheets = p => p.evaluate(() => document.querySelectorAll('.sheet.up').length);
const cross = async p => { await p.mouse.down(); await wait(35); await p.mouse.up(); await wait(300); };
const back = async p => { await p.goBack().catch(() => {}); await wait(420); };

async function reveal(p, selector) {
  const t = p.locator(selector).first();
  for (let i = 0; i < 40; i++) {
    try { await t.waitFor({ state: 'attached', timeout: i ? 120 : 1800 }); return; } catch (_) {}
    await p.keyboard.press('ArrowDown');
  }
  throw new Error('không thấy phần tử ' + selector);
}

/* Đi từng bước bằng phím mũi tên như tay cầm PS5 rồi bấm ✕ (chuột tại chỗ đứng yên). */
async function reach(p, selector, hit = true) {
  await reveal(p, selector);
  const target = p.locator(selector).first();
  const seen = new Set();
  for (let i = 0; i < 110; i++) {
    const s = await target.evaluate(e => {
      const c = document.querySelector('.at');
      if (c === e) return null;
      if (!c) return 'ArrowDown';
      const a = c.getBoundingClientRect(), b = e.getBoundingClientRect();
      const pin = e.closest('.pin'), mine = c.closest('.pin');
      const dx = b.left + b.width / 2 - a.left - a.width / 2;
      const dy = b.top + b.height / 2 - a.top - a.height / 2;
      const down = b.top >= a.bottom - 8, up = b.bottom <= a.top + 8;
      const right = b.left >= a.right - 8, left = b.right <= a.left + 8;
      if (e.closest('.pickbar') && !c.closest('.pickbar')) return 'ArrowRight';
      if (pin && !mine) return 'ArrowUp';
      if (mine && !pin) return 'ArrowDown';
      const v = down ? 'ArrowDown' : up ? 'ArrowUp' : '';
      const h = right ? 'ArrowRight' : left ? 'ArrowLeft' : '';
      return (c.closest('[data-g]') === e.closest('[data-g]') || !h ? v || h : Math.abs(dx) > Math.abs(dy) || !v ? h || v : v) || (dy > 0 ? 'ArrowDown' : 'ArrowUp');
    });
    if (s === null) {
      if (hit) await cross(p);
      return;
    }
    const mark = await p.evaluate(() => [...document.querySelectorAll('.f')].indexOf(document.querySelector('.at'))) + s;
    const alt = { ArrowDown: 'ArrowLeft', ArrowUp: 'ArrowRight', ArrowLeft: 'ArrowUp', ArrowRight: 'ArrowDown' }[s];
    await p.keyboard.press(seen.has(mark) ? alt : s);
    if (!seen.delete(mark)) seen.add(mark);
    await wait(55);
  }
  throw new Error('không đi mũi tên tới được ' + selector + ' [đang ở: ' + await at(p) + ']');
}

/* Đăng ký thư mục Lantern Marsh để có đủ cả game thư mục thường (không held) lẫn ShadowMount+ held. */
await api('GAME_ADD', '/data/homebrew/Lantern Marsh').catch(() => {});

/* ══════════════════════════════════════════════════════════════════════════════
 * PHẦN A: TV 1920x1080 BẰNG TAY CẦM KIỂU PS5
 * ══════════════════════════════════════════════════════════════════════════════ */
console.log('── Phần A: TV 1920x1080 (tay cầm kiểu PS5) ──');
{
  const { ctx, p } = await openTV();
  await snap(p, 'tv-home');

  const recoverTV = async () => {
    for (let i = 0; i < 4 && await sheets(p) > 0; i++) { await p.keyboard.press('Escape'); await wait(350); }
    await p.goto(url);
    await p.locator('.home').waitFor();
    await wait(600);
    await p.mouse.move(960, 540);
    await wait(80);
  };

  await check('TV Trang chủ: hàng 5 biểu tượng (Tài khoản, Remote Play, Save, Dọn dẹp, Payload) và ○ quay lại đúng ô', async () => {
    const expected = [
      ['Tài khoản', 'p-account'],
      ['Remote Play', 'p-remote'],
      ['Save', 'p-saves'],
      ['Dọn dẹp', 'p-clean'],
      ['Payload', 'p-payload'],
    ];
    const count = await p.locator('.apps .app').count();
    if (count !== 5) throw new Error('phải có 5 biểu tượng, thấy ' + count);
    for (let i = 0; i < expected.length; i++) {
      const [label, pid] = expected[i];
      await reach(p, `.apps .app >> nth=${i}`, true);
      await until(async () => await place(p) === pid, 'vào ' + pid);
      await back(p);
      await until(async () => await place(p) === 'p-home', 'về Trang chủ từ ' + pid);
      const cur = await at(p);
      if (!cur.includes(label)) throw new Error(`sau ○ từ ${pid} phải đứng lại ở "${label}", đang ở "${cur}"`);
    }
  }, recoverTV);

  await check('TV Tài khoản: xem mã, kích hoạt người dùng, đặt mã, đổi mã quá lớn PXPlay, đăng nhập PSN giả & hoàn tác', async () => {
    await reach(p, '.apps .app >> nth=0', true);
    await until(() => p.locator('#p-account .grp').count().then(n => n >= 2), 'danh sách 2 người dùng');
    await snap(p, 'tv-account');

    /* Kích hoạt Player 2 */
    await reach(p, '#p-account .grp:has-text("Player 2") .row >> nth=0', true);
    await until(() => p.locator('.sheet.up .pri').count(), 'hộp xác nhận kích hoạt');
    await reach(p, '.sheet.up footer .pri', true);
    await until(async () => !/Player 2\taccount=0000000000000000/.test(await api('USERS')), 'Player 2 đã có mã');

    /* Xem mã của PSVIETHOA: TV phải là dòng chỉ đọc (không có nút chép) */
    await reach(p, '#p-account .grp:has-text("PSVIETHOA") .row >> nth=0', true);
    await until(() => p.locator('.sheet.up.ids, .panel.ids').count(), 'bảng mã tài khoản');
    await snap(p, 'tv-account-ids');
    const txt = await p.locator('.panel.ids').innerText();
    if (!txt.includes('E7nm0ncKHE8=') || !txt.includes('5700442738099927315') || !txt.includes('4f1c0a77d2e6b913')) {
      throw new Error('thiếu mã Chiaki/PXPlay/Hex: ' + txt.replace(/\n/g, ' | '));
    }
    if (await p.locator('.panel.ids button.vr').count() !== 0) {
      throw new Error('trên TV dòng mã không nên là nút sao chép');
    }

    /* Đặt mã tài khoản >= 2^63 (c81b40aa97d3115e) để thử kiểm tra đầu vào + rút ngắn PXPlay */
    await reach(p, '.panel.ids .row:has-text("Đặt mã tài khoản")', true);
    await until(() => p.locator('.sheet.up input').count(), 'ô nhập mã');
    await reach(p, '.sheet.up input', true);
    await p.locator('.sheet.up input').fill('khonghople');
    await p.keyboard.press('Enter');
    await until(async () => /16/.test(await p.locator('.sheet.up .bad').innerText()), 'báo sai định dạng 16 hex');
    await p.locator('.sheet.up input').fill('c81b40aa97d3115e');
    await p.keyboard.press('Enter');
    await until(() => p.locator('.sheet.up .red').count(), 'hỏi lại đổi mã');
    await reach(p, '.sheet.up .red', true);
    await until(async () => /c81b40aa97d3115e/i.test(await api('USERS')), 'đổi mã thành c81b40aa97d3115e');
    await until(async () => await sheets(p) === 0, 'đóng bảng mã');

    /* Mở lại bảng mã: phải báo quá lớn cho PXPlay và có nút Đổi mã… */
    await reach(p, '#p-account .grp:has-text("PSVIETHOA") .row >> nth=0', true);
    await until(() => p.locator('.panel.ids .row:has-text("quá lớn")').count(), 'báo số quá lớn cho PXPlay');
    await reach(p, '.panel.ids .row:has-text("quá lớn")', true);
    await until(() => p.locator('.sheet.up .red').count(), 'xác nhận rút ngắn mã');
    await reach(p, '.sheet.up .red', true);
    await until(async () => /481b40aa97d3115e/i.test(await api('USERS')), 'đã bỏ bit cao thành 481b40aa97d3115e');
    await until(async () => await sheets(p) === 0, 'đóng bảng sau rút ngắn');

    /* Đăng nhập PSN giả + Hoàn tác */
    await reach(p, '#p-account .grp:has-text("PSVIETHOA") .row:has-text("Đăng nhập PSN giả")', true);
    await until(() => p.locator('.panel.sign').count(), 'bảng Đăng nhập PSN giả');
    await snap(p, 'tv-account-signin');
    await reach(p, '.panel.sign footer .pri', true);
    await until(async () => /Khởi động lại/.test(await p.locator('.panel.sign').innerText()), 'đăng nhập giả xong (chờ khởi động lại)', 15000);
    await snap(p, 'tv-account-signed');

    /* Hoàn tác: thử đường lui 2 lớp trước (Hoàn tác -> hộp hỏi -> ○ đóng hộp hỏi, còn bảng sign) */
    await reach(p, '.panel.sign footer .btn:has-text("Hoàn tác")', true);
    await until(async () => await sheets(p) === 2, '2 bảng chồng nhau (sign + xác nhận hoàn tác)');
    await back(p);
    await until(async () => await sheets(p) === 1, '○ chỉ đóng hộp hỏi, còn bảng sign');
    await reach(p, '.panel.sign footer .btn:has-text("Hoàn tác")', true);
    await until(() => p.locator('.sheet.up .pri:has-text("Hoàn tác")').count(), 'nút xác nhận hoàn tác');
    await reach(p, '.sheet.up .pri:has-text("Hoàn tác")', true);
    await until(async () => /Chưa đăng nhập PSN|Đã hoàn tác/.test(await p.locator('.panel.sign').innerText()), 'hoàn tác xong');
    await back(p);
    await until(async () => await sheets(p) === 0, '○ đóng bảng sign');
    await back(p);
    await until(async () => await place(p) === 'p-home', '○ về Trang chủ');
  }, recoverTV);

  await check('TV Setup Remote Play: bật, tạo PIN, đếm ngược, mã Chiaki & PXPlay, huỷ PIN, tắt', async () => {
    await reach(p, '.apps .app >> nth=1', true);
    await until(() => p.locator('#p-remote .rpw').count(), 'trang Setup Remote Play');
    await snap(p, 'tv-remote-off');

    /* Bật và tạo PIN */
    await reach(p, '#p-remote .rpw .pri', true);
    await until(() => p.locator('#p-remote .pinw').count(), 'hiện mã PIN 8 chữ số');
    const pinText = (await p.locator('#p-remote .pin').innerText()).replace(/\s+/g, '');
    if (!/^\d{8}$/.test(pinText)) throw new Error('PIN không đủ 8 chữ số: ' + pinText);
    const t1 = await p.locator('#p-remote .rpw > span.s').innerText();
    await wait(2200);
    const t2 = await p.locator('#p-remote .rpw > span.s').innerText();
    if (t1 === t2) throw new Error('đếm ngược không chạy: ' + t1 + ' -> ' + t2);
    await snap(p, 'tv-remote-pin');

    /* Kiểm tra đủ mã Chiaki (Base64) và PXPlay (số) cho 481b40aa97d3115e */
    const listText = await p.locator('#p-remote .main .list').first().innerText();
    if (!listText.includes('XhHTl6pAG0g=') || !listText.includes('5195817696537809246') || !listText.includes(pinText)) {
      throw new Error('thiếu mã Chiaki/PXPlay/PIN: ' + listText.replace(/\n/g, ' | '));
    }

    /* Huỷ PIN */
    await reach(p, '#p-remote .rpw .btn', true);
    await until(() => p.locator('#p-remote .pinw').count().then(n => n === 0), 'huỷ PIN về trạng thái sẵn sàng');

    /* Tắt Remote Play */
    await reach(p, '#p-remote .main .card.gap .row', true);
    await until(async () => /đang tắt/.test(await p.locator('#p-remote .rpw').innerText()), 'Remote Play đã tắt');
    await back(p);
    await until(async () => await place(p) === 'p-home', '○ về Trang chủ');
  }, recoverTV);

  await check('TV Game: Game/Ứng dụng, bảng game, Gỡ (FPKG, Chính hãng, Thư mục, Ảnh đĩa, ShadowMount+ held)', async () => {
    await reach(p, '.pill button:nth-of-type(3)', true);
    await until(() => p.locator('#p-games .vi .game').count().then(n => n >= 4), 'danh sách game');
    await snap(p, 'tv-games');

    /* Chuyển sang Ứng dụng */
    await reach(p, '#p-games .head .seg button >> nth=1', true);
    await until(() => p.locator('#p-games .vi .game:has-text("Stream Player")').count(), 'thấy ứng dụng Stream Player');
    await snap(p, 'tv-apps');
    const appsText = await p.locator('#p-games').innerText();
    if (!appsText.includes('Payload Manager') || !appsText.includes('trang web')) {
      throw new Error('thiếu ứng dụng web trong mục Ứng dụng');
    }
    /* Quay lại Game */
    await reach(p, '#p-games .head .seg button >> nth=0', true);
    await until(() => p.locator('#p-games .vi .game:has-text("Hollow Coast")').count(), 'quay lại danh sách Game');

    /* 1. Game chính hãng (Chrome Alley) */
    await reach(p, '#p-games .vi .game:has-text("Chrome Alley")', true);
    await until(() => p.locator('.panel.gs .row:has-text("Dump game")').count(), 'bảng game Chrome Alley có nút Dump');
    await snap(p, 'tv-game-sheet');
    await reach(p, '.panel.gs .danger', true);
    await until(() => p.locator('.sheet.up .askb').count(), 'hộp gỡ game chính hãng');
    const retailTxt = await p.locator('.sheet.up .panel.ask').last().innerText();
    if (!retailTxt.includes('Chính hãng') || !retailTxt.includes('PlayStation Store')) {
      throw new Error('hộp gỡ game chính hãng thiếu cảnh báo: ' + retailTxt.replace(/\n/g, ' | '));
    }
    await snap(p, 'tv-un-retail');
    await back(p);
    await until(async () => await sheets(p) === 1, '○ đóng hộp gỡ chính hãng');
    if (!/Gỡ game/.test(await at(p))) throw new Error('tiêu điểm không về nút Gỡ game sau ○: ' + await at(p));
    await back(p);
    await until(async () => await sheets(p) === 0, '○ đóng bảng Chrome Alley');

    /* 2. Game do ShadowMount+ giữ (Astro Garden) */
    mounter(true);
    await reach(p, '#p-games .vi .game:has-text("Astro Garden")', true);
    await until(() => p.locator('.panel.gs .danger').count(), 'bảng Astro Garden');
    if (await p.locator('.panel.gs .row:has-text("Dump game")').count() !== 0) {
      throw new Error('game thư mục không được hiện nút Dump game');
    }
    await reach(p, '.panel.gs .danger', true);
    await until(() => p.locator('.sheet.up .askb').count(), 'hộp gỡ game ShadowMount+');
    await snap(p, 'tv-un-shadowmount');
    const smTxt = await p.locator('.sheet.up .panel.ask').last().innerText();
    if (!smTxt.includes('ShadowMount+')) throw new Error('không nhắc tới ShadowMount+: ' + smTxt);
    const yesBtn = p.locator('.sheet.up footer .red');
    if (!(await yesBtn.isDisabled())) throw new Error('nút Gỡ phải bị mờ (disabled) khi chưa bật Xoá luôn thư mục gốc');
    /* Bật "Xoá luôn thư mục gốc" -> nút Gỡ sáng lên thành "Gỡ và xoá" */
    await reach(p, '.sheet.up .row:has-text("Xoá luôn thư mục gốc")', true);
    if (await yesBtn.isDisabled()) throw new Error('bật Xoá luôn thư mục gốc rồi mà nút Gỡ vẫn mờ');
    if (!/Gỡ và xoá/.test(await yesBtn.innerText())) throw new Error('nút phải đổi thành Gỡ và xoá: ' + await yesBtn.innerText());
    /* Tắt lại -> nút Gỡ mờ lại */
    await reach(p, '.sheet.up .row:has-text("Xoá luôn thư mục gốc")', true);
    if (!(await yesBtn.isDisabled())) throw new Error('tắt Xoá luôn thư mục gốc mà nút Gỡ không mờ lại');
    await back(p); await back(p);
    await until(async () => await sheets(p) === 0, 'đóng hết bảng Astro Garden');
    mounter(false);

    /* 3. Game thư mục thường (Lantern Marsh) */
    if (await p.locator('#p-games .vi .game:has-text("Lantern Marsh")').count()) {
      await reach(p, '#p-games .vi .game:has-text("Lantern Marsh")', true);
      await until(() => p.locator('.panel.gs .danger').count(), 'bảng Lantern Marsh');
      await reach(p, '.panel.gs .danger', true);
      await until(() => p.locator('.sheet.up .askb').count(), 'hộp gỡ game thư mục');
      const fTxt = await p.locator('.sheet.up .panel.ask').last().innerText();
      if (!fTxt.includes('Thư mục') || !fTxt.includes('/data/homebrew/Lantern Marsh')) throw new Error('thiếu thông tin thư mục: ' + fTxt);
      if (await p.locator('.sheet.up footer .red').isDisabled()) throw new Error('game thư mục không bị held thì nút Gỡ không được mờ');
      await reach(p, '.sheet.up .row:has-text("Xoá luôn thư mục gốc")', true);
      if (!/Gỡ và xoá/.test(await p.locator('.sheet.up footer .red').innerText())) throw new Error('nút không đổi thành Gỡ và xoá');
      await back(p); await back(p);
      await until(async () => await sheets(p) === 0, 'đóng bảng Lantern Marsh');
    }

    /* 4. Game ảnh đĩa (giả lập phản hồi GAME_SOURCE source=image) */
    await p.route('**/api', async route => {
      const body = route.request().postData() || '';
      if (body.startsWith('GAME_SOURCE\tPPSA90006')) {
        return route.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\torigin=image\tsource=image\tpath=/mnt/ext1/images/QuietHarbour.exfat\tbytes=5368709120\tfiles=1\tpartial=0\theld=0\n' });
      }
      return route.fallback();
    });
    await reach(p, '#p-games .vi .game:has-text("Quiet Harbour")', true);
    await until(() => p.locator('.panel.gs .danger').count(), 'bảng Quiet Harbour');
    await reach(p, '.panel.gs .danger', true);
    await until(() => p.locator('.sheet.up .askb').count(), 'hộp gỡ ảnh đĩa');
    const imgTxt = await p.locator('.sheet.up .panel.ask').last().innerText();
    if (!imgTxt.includes('Ảnh đĩa') || !imgTxt.includes('Xoá luôn tệp ảnh đĩa')) throw new Error('thiếu câu chữ ảnh đĩa: ' + imgTxt);
    await back(p); await back(p);
    await p.unroute('**/api');

    /* 5. Game FPKG thật (Night Ferry): gỡ thật */
    await reach(p, '#p-games .vi .game:has-text("Night Ferry")', true);
    await until(() => p.locator('.panel.gs .danger').count(), 'bảng Night Ferry');
    await reach(p, '.panel.gs .danger', true);
    await until(() => p.locator('.sheet.up .askb').count(), 'hộp gỡ FPKG');
    const fpkgTxt = await p.locator('.sheet.up .panel.ask').last().innerText();
    if (!fpkgTxt.includes('FPKG')) throw new Error('thiếu nhãn FPKG: ' + fpkgTxt);
    await reach(p, '.sheet.up footer .red', true);
    await until(async () => !/PPSA90008/.test(await api('TITLES')), 'Night Ferry đã gỡ khỏi máy');
    await until(async () => await sheets(p) === 0, 'đóng bảng sau gỡ FPKG');
  }, async () => { await recoverTV(); await reach(p, '.pill button:nth-of-type(3)', true); });

  await check('TV Dump: cắm/rút ổ USB trực tiếp khi bảng Dump đang mở (tự chọn, không mất tiêu điểm)', async () => {
    if (!root) throw new Error('thiếu biến MAY');
    const usb = path.join(root, 'mnt/usb0'), off = path.join(root, 'mnt/.usb0-off');
    /* Rút ổ USB trước khi mở bảng Dump */
    fs.renameSync(usb, off);
    try {
      await reach(p, '#p-games .vi .game:has-text("Hollow Coast")', true);
      await until(() => p.locator('.panel.gs .row:has-text("Dump game")').count(), 'nút Dump game');
      await reach(p, '.panel.gs .row:has-text("Dump game")', true);
      await until(() => p.locator('.panel.dump .pickd').count().then(n => n >= 1), 'bảng Dump mở ra');
      await until(() => p.locator('.panel.dump .pickd.usb').count().then(n => n === 0), 'USB đang rút biến mất trong 3 giây', 3600);
      /* FPKG: không cần giải mã, có Kèm DLC */
      const dumpTxt = await p.locator('.panel.dump').innerText();
      if (!dumpTxt.includes('Không cần') || !dumpTxt.includes('Kèm DLC')) throw new Error('thiếu dòng FPKG/DLC: ' + dumpTxt);

      /* Đưa tiêu điểm vào thẻ ổ hiện tại rồi CẮM ổ USB */
      await reach(p, '.panel.dump .pickd >> nth=0', false);
      fs.renameSync(off, usb);
      const t0 = Date.now();
      await until(() => p.locator('.panel.dump .pickd.usb[aria-checked="true"]').count().then(n => n === 1), 'ổ USB hiện ra và được chọn sẵn trong 3 giây', 3600);
      const dtIn = Date.now() - t0;
      const focusAfterIn = await p.evaluate(() => { const c = document.querySelector('.at'); return !!(c && c.closest('.panel.dump')); });
      if (!focusAfterIn) throw new Error('mất tiêu điểm tay cầm khi cắm USB');
      await snap(p, 'tv-dump-usb-in');

      /* RÚT ổ USB lúc tiêu điểm đang nằm trên chính thẻ USB */
      await reach(p, '.panel.dump .pickd.usb', false);
      fs.renameSync(usb, off);
      await until(() => p.locator('.panel.dump .pickd.usb').count().then(n => n === 0), 'ổ USB biến mất trong 3 giây', 3600);
      const selectedAfterOut = await p.locator('.panel.dump .pickd[aria-checked="true"]').count();
      if (selectedAfterOut !== 1) throw new Error('rút USB nhưng không chuyển chọn sang ổ khác');
      const focusAfterOut = await p.evaluate(() => { const c = document.querySelector('.at'); return !!(c && c.closest('.panel.dump')); });
      if (!focusAfterOut) throw new Error('mất tiêu điểm tay cầm khi rút USB');

      /* Người dùng tự chọn ổ trong, sau đó cắm USB -> USB hiện ra nhưng KHÔNG cướp chọn */
      await reach(p, '.panel.dump .pickd:has-text("Ổ trong")', true);
      fs.renameSync(off, usb);
      await until(() => p.locator('.panel.dump .pickd.usb').count().then(n => n === 1), 'USB hiện lại');
      const stillInternal = await p.locator('.panel.dump .pickd:has-text("Ổ trong")').getAttribute('aria-checked');
      if (stillInternal !== 'true') throw new Error('người dùng đã tự chọn Ổ trong nhưng cắm USB lại cướp chọn');
      console.log(`      (cắm USB hiện sau ${dtIn} ms, rút và giữ chọn tay đều đúng)`);

      /* Đường lui: ○ đóng bảng Dump, quay lại bảng game, tiêu điểm về Dump game… */
      await back(p);
      await until(async () => await sheets(p) === 1, '○ chỉ đóng bảng Dump');
      if (!/Dump game/.test(await at(p))) throw new Error('đóng bảng Dump nhưng tiêu điểm không về Dump game: ' + await at(p));
      await back(p);
      await until(async () => await sheets(p) === 0, '○ đóng bảng game');
    } finally {
      if (fs.existsSync(off) && !fs.existsSync(usb)) fs.renameSync(off, usb);
    }
  }, async () => { await recoverTV(); await reach(p, '.pill button:nth-of-type(3)', true); });

  await check('TV Dump trong "Đang làm": dừng (có hỏi lại), chạy tới xong (hiện bảng kết quả & Xem thư mục), hỏng', async () => {
    /* Mở lại Hollow Coast -> Dump vào USB -> mở Đang làm -> Dừng */
    await reach(p, '#p-games .vi .game:has-text("Hollow Coast")', true);
    await reach(p, '.panel.gs .row:has-text("Dump game")', true);
    await until(() => p.locator('.panel.dump footer .pri:not([disabled])').count(), 'nút Bắt đầu dump sẵn sàng');
    await reach(p, '.panel.dump footer .pri', true);
    await until(() => p.locator('.sheet.up .job-row').count(), 'mở bảng Đang làm có dòng Dump');
    await snap(p, 'tv-dump-running');

    /* Dừng dump */
    if (await p.locator('.sheet.up .job-row .btn:visible').count()) {
      await reach(p, '.sheet.up .job-row .btn', true);
      await until(() => p.locator('.sheet.up .red').count(), 'hỏi xác nhận dừng dump');
      await reach(p, '.sheet.up .red', true);
      await until(async () => /Phần đã chép còn nguyên|Đã dừng|Đã dump xong/.test(await p.locator('.sheet.up').last().innerText()), 'dump đã dừng hoặc kịp xong', 10000);
    }
    while (await sheets(p) > 0) await back(p);

    /* Xoá bản dở nếu có để chạy một lượt mới tới XONG hoàn toàn */
    fs.rmSync(path.join(root, 'mnt/usb0/psviethoa-dump'), { recursive: true, force: true });
    fs.rmSync(path.join(root, 'mnt/ext1/psviethoa-dump'), { recursive: true, force: true });
    await reach(p, '#p-games .vi .game:has-text("Hollow Coast")', true);
    await reach(p, '.panel.gs .row:has-text("Dump game")', true);
    await until(() => p.locator('.panel.dump footer .pri:not([disabled])').count(), 'nút Bắt đầu dump (lượt 2)');
    await reach(p, '.panel.dump footer .pri', true);
    /* Đợi bảng "Đã dump xong" xuất hiện */
    await until(() => p.locator('.sheet.up h2:has-text("Đã dump xong")').count(), 'hiện hộp thoại Đã dump xong', 30000);
    await snap(p, 'tv-dump-done');
    /* Bấm "Xem thư mục" ở bảng trên cùng -> sang trang Tệp đúng thư mục chứa bản dump */
    await reach(p, '.sheet.up:has(h2:has-text("Đã dump xong")) footer .pri', true);
    await until(async () => await place(p) === 'p-files', 'chuyển sang trang Tệp');
    await until(async () => /psviethoa-dump/.test(await p.locator('#p-files .crumbs').innerText()), 'mở đúng thư mục psviethoa-dump');

    /* Giả lập dump hỏng (DUMP_STATUS state=failed error=game_closed) -> bảng Đang làm báo rõ lý do màu đỏ */
    await p.route('**/api', async route => {
      const body = route.request().postData() || '';
      if (body.startsWith('INFO')) {
        const res = await route.fetch();
        const t = await res.text();
        return route.fulfill({ response: res, body: t.replace(/\n$/, '\tdumping=1\n') });
      }
      if (body.startsWith('DUMP_STATUS')) {
        return route.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tstate=failed\ttitle=PPSA90002\tphase=copying\tbytes=50000000\ttotal_bytes=100000000\tfiles=10\ttotal_files=20\terror=game_closed\tdetail=\n' });
      }
      return route.fallback();
    });
    await until(() => p.locator('.job[data-state="bad"]').count(), 'viên tiến độ báo Có lỗi khi dump hỏng', 12000);
    await reach(p, '.job', true);
    await until(async () => /Game bị đóng khi chưa xong/.test(await p.locator('.sheet.up .job-row .s.bad').innerText()), 'lý do lỗi dump rõ ràng bằng tiếng Việt');
    await snap(p, 'tv-dump-failed');
    await p.unroute('**/api');
    await back(p);
  }, recoverTV);

  await check('TV Tệp: nút ngôi nhà ra /, vào /mnt thấy USB màu cam và cổng trống mờ "chưa gắn"', async () => {
    await reach(p, '.pill button:nth-of-type(5)', true);
    await until(() => p.locator('#p-files .crumbs .rnd').count().then(n => n >= 2), 'thanh đường dẫn trang Tệp');
    /* Nút ngôi nhà (rnd thứ 2 trong .crumbs) -> ra thư mục gốc / */
    await reach(p, '#p-files .crumbs .rnd >> nth=1', true);
    await until(() => p.locator('#p-files .fr:has-text("mnt")').count(), 'thấy thư mục mnt ở gốc /');
    await snap(p, 'tv-files-root');
    /* Vào /mnt */
    await reach(p, '#p-files .fr:has-text("mnt") .row', true);
    await until(() => p.locator('#p-files .fr:has-text("usb0")').count(), 'thấy usb0 trong /mnt');
    await snap(p, 'tv-files-mnt');
    const usbIcon = await p.locator('#p-files .fr:has-text("usb0") .k use').first().getAttribute('href');
    if (usbIcon !== '#i-dirusb') throw new Error('usb0 phải dùng biểu tượng thư mục USB màu cam (#i-dirusb), thấy ' + usbIcon);
    const usbNote = await p.locator('#p-files .fr:has-text("usb0") .to').innerText();
    if (!/USB.*trống/.test(usbNote)) throw new Error('usb0 phải ghi dung lượng trống: ' + usbNote);
    const usb1Pale = await p.locator('#p-files .fr:has-text("usb1")').evaluate(e => e.classList.contains('pale'));
    const usb1Note = await p.locator('#p-files .fr:has-text("usb1") .to').innerText();
    if (!usb1Pale || !/chưa gắn/.test(usb1Note)) throw new Error(`cổng trống usb1 phải mờ và ghi "chưa gắn": pale=${usb1Pale}, note="${usb1Note}"`);
  });

  if (p._errors.length) {
    failed++;
    findings.push('TV pageerror: ' + p._errors.join('; '));
  }
  await ctx.close();
}

/* ══════════════════════════════════════════════════════════════════════════════
 * PHẦN B: ĐIỆN THOẠI (CHẠM) Ở 390x844, 360x640, 844x390 NẰM NGANG
 * ══════════════════════════════════════════════════════════════════════════════ */
console.log('── Phần B: Điện thoại chạm (390x844, 360x640, 844x390) ──');
async function openPhone(w, h) {
  const ctx = await browser.newContext({ viewport: { width: w, height: h }, hasTouch: true, deviceScaleFactor: 2, locale: 'vi' });
  await ctx.addInitScript(() => { localStorage.setItem('psvh.lang', '"vi"'); });
  await ctx.route(/raw\.githubusercontent\.com\/earthonion\/np-fake-signin/, r => r.fulfill({ status: 200, body: AUTH_BYTES }));
  const p = await ctx.newPage();
  p.setDefaultTimeout(5000);
  p._errors = [];
  p.on('pageerror', e => { p._errors.push(e.message); console.log(`  LỖI TRANG (${w}x${h}):`, e.message); });
  await p.goto(url);
  await p.locator('.home').waitFor();
  await wait(700);
  return { ctx, p };
}

/* 1. Điện thoại 390x844: đầy đủ các màn hình mới + sao chép + tải cả thư mục lên */
{
  const { ctx, p } = await openPhone(390, 844);
  await snap(p, 'ph390-home');

  await check('Điện thoại 390x844: Trang chủ -> Tài khoản (sao chép mã), Remote Play (tạo PIN & chép), Game (ShadowMount+, Dump)', async () => {
    /* Tài khoản */
    await p.locator('.apps .app >> nth=0').tap();
    await until(() => p.locator('#p-account .grp').count().then(n => n >= 2), 'Tài khoản trên điện thoại');
    await snap(p, 'ph390-account');
    await p.locator('#p-account .grp:has-text("PSVIETHOA") .row >> nth=0').tap();
    await until(() => p.locator('.panel.ids button.vr').count().then(n => n >= 2), 'dòng chép mã trên điện thoại');
    await p.locator('.panel.ids button.vr').first().tap();
    await until(async () => /Đã sao chép|không cho chép/.test(await p.locator('.toast.up').innerText().catch(() => '')), 'thông báo sao chép mã');
    const toastTxt = await p.locator('.toast.up').innerText();
    console.log('      (sao chép trên WebKit điện thoại:', toastTxt.trim() + ')');
    await p.goBack();
    await until(async () => await sheets(p) === 0, 'vuốt/lùi đóng bảng mã');
    await p.goBack();
    await until(async () => await place(p) === 'p-home', 'lùi về Trang chủ');

    /* Remote Play */
    await p.locator('.apps .app >> nth=1').tap();
    await until(() => p.locator('#p-remote .rpw .pri').count(), 'Remote Play trên điện thoại');
    await p.locator('#p-remote .rpw .pri').tap();
    await until(() => p.locator('#p-remote .pinw').count(), 'hiện PIN trên điện thoại');
    await snap(p, 'ph390-remote-pin');
    await p.locator('#p-remote .rpw .btn').tap();
    await until(() => p.locator('#p-remote .pinw').count().then(n => n === 0), 'huỷ PIN trên điện thoại');

    /* Game & Ứng dụng + ShadowMount+ held + Dump sheet */
    await p.locator('.pill button:nth-of-type(3)').tap();
    await until(() => p.locator('#p-games .vi .game').count().then(n => n >= 3), 'Game trên điện thoại');
    await p.locator('#p-games .head .seg button >> nth=1').tap();
    await until(() => p.locator('#p-games .vi .game:has-text("Stream Player")').count(), 'Ứng dụng trên điện thoại');
    await p.locator('#p-games .head .seg button >> nth=0').tap();
    mounter(true);
    await p.locator('#p-games .vi .game:has-text("Astro Garden")').tap();
    await p.locator('.panel.gs .danger').tap();
    await until(() => p.locator('.sheet.up .askb').count(), 'hộp gỡ ShadowMount+ trên điện thoại');
    if (!(await p.locator('.sheet.up footer .red').isDisabled())) throw new Error('nút Gỡ phải mờ trên điện thoại');
    await p.locator('.sheet.up .row:has-text("Xoá luôn thư mục gốc")').tap();
    if (await p.locator('.sheet.up footer .red').isDisabled()) throw new Error('nút Gỡ phải bật sau khi gạt công tắc');
    await p.goBack(); await p.goBack();
    await until(async () => await sheets(p) === 0, 'đóng bảng Astro Garden');
    mounter(false);

    await p.locator('#p-games .vi .game:has-text("Chrome Alley")').tap();
    await p.locator('.panel.gs .row:has-text("Dump game")').tap();
    await until(() => p.locator('.panel.dump .pickd').count().then(n => n >= 1), 'bảng Dump trên điện thoại');
    await snap(p, 'ph390-dump');
    await p.goBack(); await p.goBack();
  }, async () => { await p.goto(url); await p.locator('.home').waitFor(); await wait(500); });

  await check('Điện thoại 390x844 Tệp: nút ngôi nhà ra /, /mnt USB cam + cổng trống mờ, tải cả thư mục từ điện thoại lên', async () => {
    await p.locator('.pill button:nth-of-type(5)').tap();
    await until(() => p.locator('#p-files .crumbs .rnd').count().then(n => n >= 2), 'Tệp trên điện thoại');
    await p.locator('#p-files .crumbs .rnd >> nth=1').tap();
    await until(() => p.locator('#p-files .fr:has-text("mnt")').count(), 'gốc / trên điện thoại');
    await p.locator('#p-files .fr:has-text("mnt") .row').tap();
    await until(() => p.locator('#p-files .fr:has-text("usb0")').count(), '/mnt trên điện thoại');
    await snap(p, 'ph390-files-mnt');
    const usbIcon = await p.locator('#p-files .fr:has-text("usb0") .k use').first().getAttribute('href');
    if (usbIcon !== '#i-dirusb') throw new Error('usb0 trên điện thoại không có biểu tượng cam');

    /* Về Ổ trong (/data) và tải cả thư mục 2 tầng từ điện thoại lên */
    await p.locator('#p-files .chip:has-text("Ổ trong")').tap();
    await until(async () => /Ổ trong/.test(await p.locator('#p-files .crumbs').innerText()), 'về Ổ trong');
    fs.rmSync(path.join(root, 'data/ThuMucDT'), { recursive: true, force: true });
    await p.evaluate(() => {
      window.__origClick = HTMLInputElement.prototype.click;
      HTMLInputElement.prototype.click = function () { if (this.type === 'file') { window.__lastInp = this; return; } return window.__origClick.apply(this, arguments); };
    });
    await p.locator('.fab').tap();
    await p.locator('.sheet.up .row:has-text("Tải thư mục lên")').tap();
    await until(() => p.evaluate(() => !!window.__lastInp), 'mở input webkitdirectory');
    await p.evaluate(() => {
      HTMLInputElement.prototype.click = window.__origClick;
      const inp = window.__lastInp;
      const mk = (rel, txt) => { const f = new File([new TextEncoder().encode(txt)], rel.split('/').pop(), { lastModified: 1700000000000 }); Object.defineProperty(f, 'webkitRelativePath', { value: rel }); return f; };
      Object.defineProperty(inp, 'files', { value: [mk('ThuMucDT/a.txt', 'xin-chao'), mk('ThuMucDT/con/b.txt', 'tu-dien-thoai'), mk('ThuMucDT/.DS_Store', 'rac')], configurable: true });
      inp.dispatchEvent(new Event('change', { bubbles: true }));
    });
    await p.locator('.sheet.up footer .pri').waitFor();
    await p.locator('.sheet.up footer .pri').tap();
    await until(() => fs.existsSync(path.join(root, 'data/ThuMucDT/con/b.txt')), 'thư mục từ điện thoại đã lên đĩa', 12000);
    if (fs.readFileSync(path.join(root, 'data/ThuMucDT/con/b.txt'), 'utf8') !== 'tu-dien-thoai') throw new Error('nội dung tệp tải lên sai');
    if (fs.existsSync(path.join(root, 'data/ThuMucDT/.DS_Store'))) throw new Error('không bỏ .DS_Store');
    await until(async () => await p.locator('.upcard').count() === 0, 'thẻ tải lên tự biến mất');
  });

  if (p._errors.length) { failed++; findings.push('ph390 pageerror: ' + p._errors.join('; ')); }
  await ctx.close();
}

/* 2. Điện thoại nhỏ 360x640 và nằm ngang 844x390 */
for (const [w, h, tag] of [[360, 640, 'ph360'], [844, 390, 'ph844']]) {
  const { ctx, p } = await openPhone(w, h);
  await check(`Điện thoại ${w}x${h}: chạm qua Trang chủ, Tài khoản, Remote Play, Game/Dump, Tệp (/mnt) không lỗi trang`, async () => {
    await snap(p, `${tag}-home`);
    await p.locator('.apps .app >> nth=0').tap();
    await until(() => p.locator('#p-account .grp').count().then(n => n >= 1), 'Tài khoản');
    await snap(p, `${tag}-account`);
    await p.goBack();
    await p.locator('.apps .app >> nth=1').tap();
    await until(() => p.locator('#p-remote .rpw').count(), 'Remote Play');
    await snap(p, `${tag}-remote`);
    await p.locator('.pill button:nth-of-type(3)').tap();
    await until(() => p.locator('#p-games .vi .game').count().then(n => n >= 1), 'Game');
    await p.locator('#p-games .vi .game:has-text("Chrome Alley")').tap();
    await p.locator('.panel.gs .row:has-text("Dump game")').tap();
    await until(() => p.locator('.panel.dump .pickd').count().then(n => n >= 1), 'Dump');
    await snap(p, `${tag}-dump`);
    await p.goBack(); await p.goBack();
    await p.locator('.pill button:nth-of-type(5)').tap();
    await until(() => p.locator('#p-files .crumbs .rnd').count().then(n => n >= 2), 'Tệp');
    await p.locator('#p-files .crumbs .rnd >> nth=1').tap();
    await until(() => p.locator('#p-files .fr:has-text("mnt")').count(), 'gốc /');
    await p.locator('#p-files .fr:has-text("mnt") .row').tap();
    await until(() => p.locator('#p-files .fr:has-text("usb0")').count(), '/mnt');
    await snap(p, `${tag}-mnt`);
    /* Kiểm tra tràn ngang toàn trang */
    const ov = await p.evaluate(() => document.documentElement.scrollWidth - innerWidth);
    if (ov > 1) throw new Error(`trang rộng hơn màn hình ${ov}px ở ${w}x${h}`);
  });
  if (p._errors.length) { failed++; findings.push(`${tag} pageerror: ` + p._errors.join('; ')); }
  await ctx.close();
}

await browser.close();
console.log(`\nTổng kết new_screens: ${passed}/${passed + failed} đạt`);
if (findings.length) console.log('Chi tiết lỗi:\n - ' + findings.join('\n - '));
process.exit(failed ? 1 : 0);
