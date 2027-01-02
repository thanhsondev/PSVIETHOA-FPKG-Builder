/* Đi hết các việc chính của trang trên máy giả, một lượt bằng con trỏ và một lượt bằng phím mũi tên, rồi hỏi lại helper xem việc có thật sự xảy ra.
 *
 *   PSVH_ROOT=… PSVH_PORT=20300 … build/host/psviethoa-helper-host &      (cây dựng bằng page/tests/tree.py)
 *   python3 page/dev.py --root … --helper 20300 --port 20310 &
 *   node page/tests/flow.mjs http://127.0.0.1:20310/ mouse|keys|ps5 [webkit|chromium]      (cần playwright: npm i playwright)
 *
 * ps5 là cách máy thật gửi phím: mũi tên là phím, ✕ là cú bấm chuột tại chỗ con trỏ tay bị bỏ lại (không rê chuột), ○ là Back của trình duyệt.
 *
 * ONLY='Tệp|Save' chỉ chạy các bước có tên khớp (chia ra chạy song song được); TRACE=1 in từng phím đã bấm.
 *
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module';
import { pathToFileURL } from 'url';
const require = createRequire(process.cwd() + '/x.js');
const { webkit, chromium } = await import(pathToFileURL(require.resolve('playwright')).href).then(m => m.default || m);

const [, , url = 'http://127.0.0.1:20310/', how = 'mouse', engine = 'webkit'] = process.argv;
const api = async (...a) => (await (await fetch(url + 'api', { method: 'POST', headers: { 'X-PSVH': '1' }, body: a.join('\t') + '\n' })).text()).trim();
const browser = await (engine === 'webkit' ? webkit : chromium).launch({ headless: true, executablePath: process.env.CHROME || undefined });
const PS5 = 'Mozilla/5.0 (PlayStation; PlayStation 5/10.20) AppleWebKit/605.1.15 (KHTML, like Gecko)', pad = how === 'ps5';
/* Trang luôn mở ra tiếng Anh cho tới khi người dùng chọn; bài thử đọc chữ tiếng Việt nên chọn sẵn. */
const context = await browser.newContext({ viewport: { width: 1540, height: 700 }, locale: 'vi', ...(pad ? { userAgent: PS5 } : {}) });
const fresh = await browser.newContext({ locale: 'vi' }), first = await fresh.newPage();
await first.goto(url); await first.locator('.pill button').first().waitFor();
const spoken = await first.evaluate(() => document.documentElement.lang + ' ' + document.querySelector('.pill').textContent);
await fresh.close();
await context.addInitScript(() => { if (!localStorage.getItem('psvh.lang')) localStorage.setItem('psvh.lang', '"vi"'); });
const page = await context.newPage();
page.setDefaultTimeout(3500);
let failed = 0, steps = 0;
page.on('pageerror', e => { failed++; console.log('  LỖI TRANG', e.message); });
/* GitHub không được gọi trong bài thử: trả danh sách giả. */
await page.route(/github/, r => r.fulfill({ headers: { 'access-control-allow-origin': '*' }, body: r.request().url().includes('/PS5_Cheats/main/json.txt') ? 'PPSA02110_01.012.000_x.json=Hollow Coast' : r.request().url().endsWith('.json') ? '{"name":"x","id":"PPSA02110","version":"01.012.000","mods":[{"name":"Từ mạng","type":"checkbox","memory":[{"offset":"10","on":"90","off":"11"}]}]}' : r.request().url().includes('api.') ? '{"tree":[]}' : '' }));

const at = () => page.evaluate(() => { const e = document.querySelector('.at'); return e ? (e.getAttribute('aria-label') || e.textContent).trim().slice(0, 60) : ''; });
const until = async (test, why, ms = 9000) => { for (const end = Date.now() + ms; Date.now() < end;) { if (await test()) return; await page.waitForTimeout(80); } throw new Error('không thấy: ' + why); };
const only = process.env.ONLY && new RegExp(process.env.ONLY);
/* Mỗi bước con trỏ tay nằm một chỗ khác: ô bên dưới nó không bao giờ được chọn nhầm. */
const PARK = [[640, 430], [1300, 600], [180, 300], [900, 640], [420, 210], [1180, 330], [760, 38]];
const park = async () => { if (pad) await page.mouse.move(...PARK[steps % PARK.length]); };
const enter = async () => { if (!pad) return page.keyboard.press('Enter'); await page.mouse.down(); await page.waitForTimeout(40); await page.mouse.up(); };
const step = async (name, work) => { if (only && !only.test(name)) return; steps++; try { await park(); await work(); console.log('ok   ' + name); } catch (e) { failed++; console.log('HỎNG ' + name + ': ' + e.message.split('\n')[0] + ' [đang ở: ' + await at() + ']'); await page.screenshot({ path: `flow-${how}-${steps}.png` }); for (let i = 0; i < 4 && await sheet(); i++) { await page.keyboard.press('Escape'); await page.waitForTimeout(400); } } };

/* Danh sách dài chỉ dựng phần nhìn thấy: mục ở dưới thì cuộn (cần phải) hoặc đi mũi tên xuống cho tới khi nó hiện ra. */
async function reveal(selector) {
  const target = page.locator(selector).first();
  for (let i = 0; i < 40; i++) {
    try { await target.waitFor({ state: 'attached', timeout: i ? 120 : 1800 }); return; } catch (e) { /* chưa có */ }
    if (how === 'mouse') { await page.mouse.move(500, 420); await page.mouse.wheel(0, 260); } else await page.keyboard.press('ArrowDown');
  }
  throw new Error('không có ' + selector);
}

/* Bấm một mục: bằng chuột thì trỏ vào rồi bấm; bằng phím thì đi mũi tên tới đó như người chơi, không bao giờ nhảy thẳng. */
async function press(selector) { return reach(selector, true); }
async function reach(selector, hit) {
  const target = page.locator(selector).first();
  await reveal(selector);
  /* Trang có thể vừa vẽ lại cột nút: thử lại một lần như người ta bấm lại. */
  if (how === 'mouse') for (let again = 1; ; again--) try { await target.scrollIntoViewIfNeeded(); await target.hover(); await until(() => target.evaluate(e => e.classList.contains('at')), 'trỏ vào thì sáng ' + selector, 1500); await target.click(); return; } catch (e) { if (!again) throw e; await page.waitForTimeout(300); }
  const seen = new Set();
  for (let i = 0; i < 90; i++) {
    const s = await target.evaluate(e => {
      const c = document.querySelector('.at'); if (c === e) return null; if (!c) return 'ArrowDown';
      const a = c.getBoundingClientRect(), b = e.getBoundingClientRect(), pin = e.closest('.pin'), mine = c.closest('.pin');
      const dx = b.left + b.width / 2 - a.left - a.width / 2, dy = b.top + b.height / 2 - a.top - a.height / 2;
      const down = b.top >= a.bottom - 8, up = b.bottom <= a.top + 8, right = b.left >= a.right - 8, left = b.right <= a.left + 8;
      if (e.closest('.pickbar') && !c.closest('.pickbar')) return 'ArrowRight'; /* từ một hàng của bảng tệp: phải là thanh việc */
      if (pin && !mine) return 'ArrowUp';
      if (mine && !pin) return 'ArrowDown';
      const v = down ? 'ArrowDown' : up ? 'ArrowUp' : '', h = right ? 'ArrowRight' : left ? 'ArrowLeft' : '';
      return (c.closest('[data-g]') === e.closest('[data-g]') || !h ? v || h : Math.abs(dx) > Math.abs(dy) || !v ? h || v : v) || (dy > 0 ? 'ArrowDown' : 'ArrowUp');
    });
    if (s === null) { if (hit) await enter(); return; }
    const mark = await page.evaluate(() => { const c = document.querySelector('.at'); return [...document.querySelectorAll('.f')].indexOf(c); }) + s;
    if (process.env.TRACE) console.log('     ', s, 'từ', await at());
    /* Đứng nguyên chỗ cũ: người chơi sẽ thử hướng khác, rồi thử lại. */
    await page.keyboard.press(seen.has(mark) ? { ArrowDown: 'ArrowLeft', ArrowUp: 'ArrowRight', ArrowLeft: 'ArrowUp', ArrowRight: 'ArrowDown' }[s] : s);
    if (!seen.delete(mark)) seen.add(mark);
    await page.waitForTimeout(60);
  }
  throw new Error('không đi tới được ' + selector);
}
const go = n => press(`.pill button:nth-of-type(${n})`);
const back = async () => { how !== 'keys' ? await page.goBack().catch(() => {}) : await page.keyboard.press('Escape'); await page.waitForTimeout(450); };
const place = () => page.evaluate(() => (document.querySelector('.page.on') || {}).id);
const sheet = () => page.evaluate(() => document.querySelectorAll('.sheet.up').length);

if (!only || /Trang chủ/.test(process.env.ONLY)) await api('CLOSE');
await step('Trang chủ: máy tiếng Việt mà chưa chọn gì thì trang mở ra tiếng Anh', async () => { if (!/^en .*Home.*Settings/.test(spoken)) throw new Error(spoken); });
await page.goto(url);
await page.waitForTimeout(900);

await step('Trang chủ: mở game, thấy game đang chạy', async () => {
  await press('.three .game >> nth=1');
  await until(async () => /running=PPSA|running=CUSA/.test(await api('INFO')), 'game chạy');
  await until(() => page.locator('.hero.on').count(), 'thẻ game đang chạy');
});
await step('Trang chủ: ○ quay lại đúng ô vừa rời', async () => {
  await press('.app >> nth=2'); await until(async () => await place() === 'p-saves', 'trang Save');
  await back(); if (await place() !== 'p-home') throw new Error('phải về Trang chủ');
  if (how !== 'mouse' && !/^Save/.test(await at())) throw new Error('phải đứng ở ô Save');
  await press('.hero .btn >> nth=0'); await until(async () => await place() === 'p-cheats', 'cheat của game đang chạy');
  await back(); if (await place() !== 'p-home') throw new Error('vào cheat từ Trang chủ thì ○ phải về Trang chủ, đang ở ' + await place());
});
if (pad) await step('Trang chủ: phần dưới con trỏ tay vẽ lại giữa lúc nhấn và nhả ✕, cú bấm không mất', async () => {
  await page.mouse.move(420, 210); await reach('.app >> nth=2');
  await page.mouse.down(); await page.evaluate(() => { const c = document.querySelector('.hero'); while (c.firstChild) c.removeChild(c.firstChild); }); await page.waitForTimeout(40); await page.mouse.up();
  await until(async () => await place() === 'p-saves', 'trang Save'); await back(); await page.reload(); await page.waitForTimeout(900);
});
await step('Cheat: mở sẵn game đang chạy, bật ngay và tự bật', async () => {
  await api('CLOSE'); await api('LAUNCH', 'PPSA01234'); await page.waitForTimeout(3300);
  await go(2);
  await until(() => page.locator('.crow').count(), 'danh sách cheat');
  await press('[data-c] .main-b >> nth=1');
  await until(async () => /name=Infinite Water.*\ton=1/.test(await api('CHEAT_LIST', 'vi', 'PPSA01234')), 'cheat bật trong game');
  await press('[data-c] .auto >> nth=2');
  await until(async () => /name=Max Seeds.*\tauto=1/.test(await api('CHEAT_LIST', 'vi', 'PPSA01234')), 'tự bật');
  await press('[data-c] .main-b >> nth=1');
  await until(async () => /name=Infinite Water.*\ton=0/.test(await api('CHEAT_LIST', 'vi', 'PPSA01234')), 'cheat tắt');
  await press('[data-c] .auto >> nth=2');
});
await step('Cheat: ○ về danh sách, tìm trên mạng rồi lấy về', async () => {
  await back();
  await until(() => page.locator('.lv .game').count(), 'danh sách game có cheat');
  await press('.lv .tools .btn >> nth=0');
  await press('.panel .row');
  await until(async () => /Từ mạng/.test(await api('CHEAT_LIST', 'vi', 'PPSA02110')), 'cheat lấy về');
  await back();
});
await step('Cheat: nhập từ USB', async () => {
  await press('.lv .tools .btn >> nth=1');
  await press('.panel .row:has-text("PPSA05530")');
  await until(async () => /title=PPSA05530/.test(await api('CHEATS', 'vi')), 'cheat của Copper Canyon');
  await back();
});
await step('Cheat: mở một game trong danh sách, có ô sáng, ○ về đúng game đó', async () => {
  await press('.lv .game:has-text("Hollow Coast")'); await until(() => page.locator('.gv .main-b').count(), 'cheat của Hollow Coast'); await page.waitForTimeout(300);
  if (how !== 'mouse' && !await page.evaluate(() => { const e = document.querySelector('.at'); return e && e.offsetWidth && e.closest('.gv'); })) throw new Error('không có ô nào sáng');
  await back(); if (how !== 'mouse' && !/Hollow Coast/.test(await at())) throw new Error('phải đứng ở Hollow Coast');
});
await step('Game: tìm, mở bảng, gỡ update có hỏi lại, ○ đóng bảng', async () => {
  await go(3);
  await press('.vi .game:has-text("Quiet Harbour")');
  await press('.gs .row:has-text("Update")');
  if (!(await at()).match(/Huỷ/)) throw new Error('ô chọn sẵn phải là Huỷ');
  await press('.ask .red');
  await until(async () => !/patch=/.test(await api('TITLE', 'PPSA08205')), 'update đã gỡ');
  await until(async () => await sheet() === 1, 'còn bảng của game');
  await back();
  if (await sheet() || await place() !== 'p-games') throw new Error('○ phải đóng bảng và ở lại trang Game');
});
await step('Game: ○ đóng bảng không cuộn trang về đầu; gỡ game xong đứng ở game bên cạnh', async () => {
  await press('.vi .game:has-text("Violet Meridian")'); await page.waitForTimeout(500);
  const y = await page.evaluate(() => pageYOffset); await back(); await page.waitForTimeout(300);
  if (Math.abs(await page.evaluate(() => pageYOffset) - y) > 4 || y < 100) throw new Error('trang cuộn từ ' + y + ' về ' + await page.evaluate(() => pageYOffset));
  await press('.vi .game:has-text("Winter Signal")'); await press('.gs .danger');
  if (/^0$/m.test(await page.locator('.ask .askb').innerText())) throw new Error('dòng "0" trong câu hỏi');
  await press('.ask .red'); await until(async () => !/PPSA11569/.test(await api('TITLES')), 'game đã gỡ');
  await until(async () => await sheet() === 0, 'bảng đóng'); await page.waitForTimeout(400);
  if (how !== 'mouse' && !await page.evaluate(() => { const e = document.querySelector('.at'), r = e && e.getBoundingClientRect(); return r && e.closest('.vi') && r.top >= 0 && r.bottom <= innerHeight + 4; })) throw new Error('ô sáng phải còn trong danh sách');
});
if (pad) await step('Game: trỏ con trỏ tay vào một game rồi ✕, ✕ tiếp là của ô sáng trong bảng chứ không phải chỗ con trỏ', async () => {
  await page.evaluate(() => scrollTo(0, 0)); await page.waitForTimeout(200);
  const b = await page.locator('.vi .game >> nth=0').boundingBox(); await page.mouse.move(b.x + 40, b.y + 60); await page.waitForTimeout(150); await enter(); await page.waitForTimeout(600);
  if (!/Mở game|Đóng game/.test(await at())) throw new Error('bảng mở ra phải chọn sẵn nút đầu');
  await page.keyboard.press('ArrowRight'); await page.waitForTimeout(80); await page.keyboard.press('ArrowLeft'); await page.waitForTimeout(80);
  await back(); await page.mouse.move(b.x + 44, b.y + 66); await page.waitForTimeout(150); await enter(); await page.waitForTimeout(600); await enter(); await page.waitForTimeout(700);
  if (!await page.locator('.ask').count() && await sheet() === 0 && !/running=PPSA/.test(await api('INFO'))) throw new Error('✕ rơi ra ngoài bảng');
  for (let i = 0; i < 3 && await sheet(); i++) await back();
});
await step('Cài PKG: ba gói đúng thứ tự, theo dõi tới khi xong', async () => {
  await go(4);
  await until(() => page.locator('.vi .row').count(), 'các gói');
  await page.waitForTimeout(1200);
  for (const n of ['Tidebound: Soundtrack', 'Update 1.003', '38 MB']) await press(`.vi .row:has-text("${n}")`);
  await press('.pick .pri');
  await until(() => page.locator('.now').count(), 'mặt số');
  await until(async () => (await api('LOCAL_STATUS')).split('state=done').length === 4, 'cả ba gói cài xong', 40000);
  const order = (await api('LOCAL_STATUS')).split('\n').slice(1).map(l => /path=([^\t]*)/.exec(l)[1]);
  if (!/Soundtrack/.test(order[0]) || !/A0100/.test(order[1])) throw new Error('sai thứ tự: ' + order);
});
await step('Cài PKG: gói PS4 có tên, chọn và cài được như gói PS5', async () => {
  await go(4); await press('.vi .row:has-text("Tin Lighthouse")'); await press('.pick .pri');
  await until(async () => /name=Tin Lighthouse[^\n]*state=done|state=done[^\n]*Tin Lighthouse/.test(decodeURIComponent(await api('LOCAL_STATUS'))), 'gói PS4 cài xong', 30000);
});
await step('Tệp: thư mục mới, chép thư mục sang ổ khác, xoá', async () => {
  await go(5);
  await press('.chips .chip >> nth=2');
  await press('.fr:has-text("Trailers") .ckf');
  await press('.pickbar [data-a=copy]');
  await press('.panel .chip >> nth=1');
  await page.waitForTimeout(500);
  await press('.panel footer .pri');
  await until(async () => /name=launch.mp4/.test(await api('LIST', '/mnt/ext1/Trailers')), 'thư mục đã sang ổ M.2', 20000);
  await page.waitForTimeout(700);
  await press('.chips .chip >> nth=1');
  await press('.fr:has-text("Trailers") .ckf');
  await press('.pickbar [data-a=del]');
  await press('.ask .red');
  await until(async () => !/Trailers/.test(await api('LIST', '/mnt/ext1')), 'đã xoá');
});
await step('Tệp: vào thư mục, ○ ra từng bước rồi về Trang chủ', async () => {
  await press('.chips .chip >> nth=2');
  await press('.fr:has-text("Save the photos") .row');
  await press('.fr:has-text("2026-03") .row');
  await until(() => page.locator('.fr:has-text("holiday-3.jpg")').count(), 'ảnh');
  await back(); await until(() => page.locator('.fr:has-text("2026-05")').count(), 'thư mục trên');
  if (how !== 'mouse' && !(await at()).startsWith('2026-03')) throw new Error('phải đứng lại ở thư mục vừa ra');
  await back(); await until(() => page.locator('#p-files .here:has-text("USB")').count(), 'gốc ổ');
  await back(); if (await place() !== 'p-home') throw new Error('phải về Trang chủ, đang ở ' + await place());
  if (await page.evaluate(() => history.state && history.state.psvh)) throw new Error('ở Trang chủ không được còn mục nào trên lịch sử');
});
await step('Cài đặt: sáng rồi tối, cỡ chữ, tiếng Anh rồi tiếng Việt', async () => {
  await go(6);
  await press('.sets .seg >> nth=0 >> button >> nth=2');
  if (await page.evaluate(() => document.documentElement.dataset.theme) !== 'light') throw new Error('chưa sáng');
  await press('.sets .seg >> nth=0 >> button >> nth=1');
  await press('.sets .seg >> nth=1 >> button >> nth=2'); await press('.sets .seg >> nth=1 >> button >> nth=1');
  await press('.sets .row:has-text("Ngôn ngữ")'); await press('.langs .row:has-text("English")');
  await until(() => page.locator('.pill:has-text("Settings")').count(), 'tiếng Anh');
  await press('.sets .row:has-text("Language")'); await press('.langs .row:has-text("Tiếng Việt")');
  await until(() => page.locator('.pill:has-text("Cài đặt")').count(), 'tiếng Việt');
});
await step('Quạt: tự chọn mức, tăng một bậc, trả về mức của máy', async () => {
  await press('.sets .row:has-text("Quạt")'); await press('.panel .list .row');
  await press('.panel .rnd >> nth=0');
  await until(async () => /fan_target=60\b/.test(await api('INFO')), '60 °C');
  await press('.panel .list .row');
  await until(async () => { const i = await api('INFO'); return /fan_target=(\d+)/.exec(i)[1] === /fan_default=(\d+)/.exec(i)[1]; }, 'mức của máy');
  await back();
});
await step('Save: chép ra USB', async () => {
  await go(1); await press('.app >> nth=2');
  await press('#p-saves .vi .row >> nth=0'); await press('#p-saves .side .pri');
  await until(async () => /PSVIETHOA/.test(await api('LIST', '/mnt/usb0')), 'thư mục trên USB', 15000);
});
await step('Dọn dẹp: bỏ gói PKG, xoá phần còn lại', async () => {
  await go(1); await press('.app >> nth=3');
  await until(() => page.locator('#p-clean .crow').count(), 'kết quả quét');
  if (await page.locator('#p-clean [data-k=pkg]').count()) await press('#p-clean [data-k=pkg]');
  await press('#p-clean .side .pri'); await press('.ask .red');
  await until(async () => !/kind=(system|patch)/.test(await api('JUNK')), 'đã dọn');
  await until(() => page.locator('.toast.up:has-text("Đã giải phóng")').count(), 'tin báo'); if (/ 0.B/.test(await page.locator('.toast.up').innerText())) throw new Error('báo sai: ' + await page.locator('.toast.up').innerText());
});
await step('Payload: chạy một tệp có hỏi lại', async () => {
  await go(1); await press('.app >> nth=4');
  await press('#p-payload .row:has-text("kstuff.elf")'); await press('.ask .pri');
  await until(() => page.locator('.toast.up:has-text("kstuff")').count(), 'đã chạy');
});
await step('Đóng game có hỏi lại', async () => {
  await go(1); await press('.hero .btn >> nth=1'); await press('.ask .red');
  await until(async () => /running=\t/.test(await api('INFO')), 'game đã đóng');
  await until(() => page.locator('.three .game').count(), 'các bìa để mở game');
});
/* Với phần HTTP thật trong C: không có /dev, nhật ký đọc từ ổ đĩa của máy giả (REAL=<thư mục gốc>). */
const real = process.env.REAL, { readFileSync } = await import('fs');
const journal = async () => real ? readFileSync(real + '/data/psviethoa/helper/page.log', 'utf8') : (await (await fetch(url + 'dev', { method: 'POST', body: '{}' })).text());
await step('Thử tay cầm: hiện từng dòng và gửi về nhật ký', async () => {
  await go(6); await press('.sets .row:has-text("Thử tay cầm")');
  await page.keyboard.press('ArrowDown'); await page.keyboard.press('F9');
  await until(() => page.locator('.lines div:has-text("F9")').count(), 'dòng F9');
  await until(async () => /keydown {2}F9/.test(await journal()), 'nhật ký của helper');
  await page.keyboard.press('Escape');
});
await step('Bền: đóng trang giữa lúc cài, mở lại vẫn thấy; helper mất rồi trở lại', async () => {
  await api('LOCAL_INSTALL', '/mnt/usb0/PKG/PPSA20501-Tidebound.pkg', 'Tidebound', 'keep');
  await page.reload();
  await until(() => page.locator('.job:not([hidden])').count(), 'viên tiến độ sau khi mở lại');
  if (real) return;
  await fetch(url + 'dev', { method: 'POST', body: '{"down":true}' });
  await until(() => page.locator('.gone.up').count(), 'báo helper không trả lời', 12000);
  await fetch(url + 'dev', { method: 'POST', body: '{"down":false}' });
  await until(async () => !(await page.locator('.gone').count()), 'trang tự trở lại', 12000);
  await go(3); await until(() => page.locator('.vi .game').count(), 'dùng tiếp được');
});
console.log(`${how} ${engine}: ${steps - failed}/${steps} bước đạt`);
await browser.close();
process.exit(failed ? 1 : 0);
