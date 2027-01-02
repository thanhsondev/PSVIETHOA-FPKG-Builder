/* Những lúc mọi thứ không suôn sẻ: câu trả lời cũ tới sau câu mới, helper chết giữa lúc cài, rút ổ giữa lúc chép, ổ đầy, TV và điện thoại cùng mở trang, máy chưa có gì.
 * Bài thử tự dựng máy giả, tự tắt và bật lại helper.
 *
 *   node page/tests/faults.mjs <thư mục nháp> <cổng đầu> [webkit|chromium]      ONLY='helper|ổ' chỉ chạy các bước có tên khớp
 *
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module';
import { pathToFileURL, fileURLToPath } from 'url';
import { spawn, execFileSync } from 'child_process';
import fs from 'fs';
import path from 'path';
const require = createRequire(process.cwd() + '/x.js');
const { webkit, chromium } = await import(pathToFileURL(require.resolve('playwright')).href).then(m => m.default || m);
const [, , scratch, first = '20350', engine = 'webkit'] = process.argv;
const page0 = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..'), home = path.resolve(page0, '..'), binary = process.env.HELPER || path.join(home, 'build/host/psviethoa-helper-host');
const port = Number(first), url = `http://127.0.0.1:${port + 2}/`, wait = ms => new Promise(r => setTimeout(r, ms)), FAST = 5;
let root = '', helper = null, bridge = null, failed = 0, steps = 0;

/* Trang của chính helper nghe ở cổng riêng: để mặc định thì nó giành cổng của dev.py mỗi khi máy bận. */
const start = (env = {}) => { helper = spawn(binary, [], { env: { ...process.env, PSVH_ROOT: root, PSVH_PORT: String(port), PSVH_FTP_PORT: String(port + 1), PSVH_PAGE_PORT: String(port + 3), PSVH_USB_DEV: '1', PSVH_RATE: '6', ...env }, stdio: 'ignore' }); };
const kill = async () => { helper.kill('SIGKILL'); await wait(150); };
const post = (where, body) => fetch(url + where, { method: 'POST', headers: { 'X-PSVH': '1' }, body });
const api = async (...a) => (await (await post('api', a.join('\t') + '\n')).text()).trim();
const dev = o => post('dev', JSON.stringify(o));
const up = async () => { for (let i = 0; i < 60; i++) { try { if ((await api('HELLO')).startsWith('OK')) return; } catch (e) { /* chưa lên */ } await wait(80); } throw new Error('helper không lên'); };
const browser = await (engine === 'webkit' ? webkit : chromium).launch({ headless: true, executablePath: process.env.CHROME || undefined });
const errors = [];
async function open(where = '', o = {}, context) {
  const c = context || await browser.newContext({ viewport: o.phone ? { width: 390, height: 844 } : { width: 1540, height: 700 }, locale: 'vi' });
  if (!context) await c.addInitScript(() => { if (!localStorage.getItem('psvh.lang')) localStorage.setItem('psvh.lang', '"vi"'); });
  if (!context) await c.addInitScript(k => {
    const T = window.setTimeout.bind(window), D = Date, t0 = D.now(), now = () => t0 + (D.now() - t0) * k;
    window.setTimeout = (f, ms, ...a) => T(f, (ms || 0) > 3500 ? Math.max(1500, ms / k) : (ms || 0) / k, ...a);
    window.Date = class extends D { constructor(...a) { a.length ? super(...a) : super(now()); } static now() { return now(); } };
  }, FAST);
  const p = await c.newPage();
  p.setDefaultTimeout(4000);
  p.on('pageerror', e => errors.push(e.message));
  for (let i = 0; i < 12 && (await p.goto(url + where)).status() === 503; i++) await wait(250);
  await wait(700);
  return p;
}
const until = async (test, why, ms = 7000) => { for (const end = Date.now() + ms; Date.now() < end;) { if (await test()) return; await wait(60); } throw new Error('không thấy: ' + why); };
const text = (p, q) => p.evaluate(s => [...document.querySelectorAll(s)].filter(e => e.offsetWidth).map(e => e.textContent).join(' | '), q);
const only = process.env.ONLY && new RegExp(process.env.ONLY);
async function step(name, work, tree = []) {
  if (only && !only.test(name)) return;
  steps++;
  root = fs.realpathSync(fs.mkdtempSync(path.join(scratch, 'faults-')));
  execFileSync('python3', [path.join(page0, 'tests/tree.py'), root, ...tree]);
  start();
  bridge = spawn('python3', [path.join(page0, 'dev.py'), '--root', root, '--helper', String(port), '--port', String(port + 2)], { stdio: 'ignore' });
  let p = null;
  try { await up(); await work(q => (p = q)); if (errors.length) throw new Error('lỗi trang: ' + errors.join('; ')); console.log('ok   ' + name); } catch (e) {
    failed++;
    console.log('HỎNG ' + name + ': ' + e.message.split('\n')[0]);
    if (p) await p.screenshot({ path: `fault-${port}-${steps}.png` }).catch(() => {});
  }
  errors.length = 0;
  for (const c of browser.contexts()) await c.close();
  helper.kill('SIGKILL'); bridge.kill('SIGKILL');
  await wait(250);
}
const TIDE = '/mnt/usb0/PKG/PPSA20501-Tidebound.pkg';
const pick = async (p, ...names) => { await p.locator('.vi .row').first().waitFor(); await wait(500); for (const n of names) { const r = p.locator(`.vi .row:has-text("${n}")`).first(); for (let i = 0; i < 20 && !await r.count(); i++) { await p.mouse.move(500, 420); await p.mouse.wheel(0, 260); await wait(60); } await r.click(); } };

await step('câu trả lời cũ tới sau: công tắc cheat không tự bật ngược', async see => {
  await api('LAUNCH', 'PPSA01234');
  const p = see(await open('?page=cheats')), row = p.locator('[data-c] .main-b').first();
  await row.waitFor();
  await dev({ hold: { CHEAT_LIST: [1400, 1400] } });
  await wait(700);           // lượt đọc theo nhịp đã lên đường, mang trạng thái "tắt"
  await row.click();
  const seen = [];
  for (let i = 0; i < 26; i++) { seen.push(await row.getAttribute('aria-pressed')); await wait(80); }
  if (seen.slice(6).includes('false')) throw new Error('công tắc nhảy ngược: ' + seen.join(','));
});
await step('câu trả lời cũ tới sau: đóng game xong không hiện lại', async see => {
  await api('LAUNCH', 'PPSA01234');
  const p = see(await open(''));
  await p.locator('.hero.on').waitFor();
  await dev({ hold: { INFO: [1600] } });
  await wait(750);
  await p.click('.hero .btn >> nth=1'); await p.click('.ask .red');
  await p.locator('.three .game').first().waitFor();
  for (let i = 0; i < 25; i++) { if (await p.locator('.hero.on').count()) throw new Error('thẻ game đang chạy hiện lại'); await wait(80); }
});
await step('helper chết giữa lúc cài: nói rõ, hàng chờ chạy tiếp', async see => {
  const p = see(await open('?page=install'));
  await pick(p, '38 MB', 'Update 1.003');
  await p.click('.pick .pri');
  await until(async () => /copying/.test(await api('LOCAL_STATUS')), 'đang chép');
  await kill(); start(); await up();
  await until(async () => /khởi động lại/.test(await text(p, '.vi .row')), 'lý do ở dòng của gói');
  await until(async () => /Bỏ qua vì game gốc/.test(await text(p, '.vi .row')), 'update không cài lên game chưa có');
  await pick(p, 'khởi động lại');
  await p.click('.pick .pri');
  /* Trình cài giả của Sony chết cùng helper nên lượt cũ không bao giờ khép lại, và helper đợi nó trước khi giao gói mới (đúng như trên máy thật): chỉ xét gói đã được nhận lại. */
  await until(async () => /state=(handing|copying|finishing|done)/.test(await api('LOCAL_STATUS')), 'gói được nhận lại', 15000);
  await until(async () => /PS5 đang nhận gói|trong 38 MB|Đã cài/.test(await text(p, '.vi .row')), 'dòng của gói nói đang làm gì');
});
await step('helper khởi động lại khi đang chép: việc cũ không nhận tiến độ của việc mới cùng số', async see => {
  const p = see(await open('?page=files'));
  await dev({ reply: { JOB_STATUS: 'OK\tid=1\tkind=copy\tstate=running\tbytes=50\ttotal_bytes=100\tfiles=1\ttotal_files=3\tskipped=0\tfailed=0' } });
  await p.click('.chips .chip >> nth=2'); await p.click('.fr:has-text("cheats") .ckf'); await p.click('[data-a=copy]'); await wait(500); await p.click('.panel .chip >> nth=1'); await wait(500); await p.click('.panel footer .pri');
  await until(() => p.locator('.job[data-state=on]').count(), 'viên tiến độ');
  await kill(); start(); await up();
  await until(() => p.locator('.job[data-state=bad]').count(), 'viên báo có lỗi');
  await p.click('.job'); await wait(300);
  if (!/khởi động lại/.test(await text(p, '.job-row'))) throw new Error('bảng không nói lý do: ' + await text(p, '.job-row'));
  await p.keyboard.press('Escape');
  await until(async () => !(await p.locator('.job[data-state=bad]').count()), 'xem rồi thì viên lặn');
});
await step('helper không trả lời: Enter không bấm vào nút bị che, bảng đang mở vẫn dùng được sau đó', async see => {
  const p = see(await open('?page=games'));
  await p.locator('.vi .game').first().click(); await wait(400);
  await p.locator('.gs .danger').hover();
  await kill();
  await until(() => p.locator('.gone.up').count(), 'màn hình báo');
  await p.keyboard.press('Enter'); await p.keyboard.press('ArrowDown'); await p.keyboard.press('Enter'); await wait(300);
  if (await p.locator('.sheet.up').count() !== 1) throw new Error('có bảng mới mở ra bên dưới');
  start(); await up();
  await until(async () => !(await p.locator('.gone').count()), 'trang trở lại');
  await p.locator('.gs .danger').click(); await p.locator('.ask .red').waitFor();
});
await step('rút ổ giữa lúc chép: lý do dễ hiểu, trang Tệp về ổ trong, cắm lại thì thấy', async see => {
  const p = see(await open('?page=files'));
  fs.writeFileSync(root + '/mnt/usb0/Trailers/big.bin', Buffer.alloc(400 << 20));
  await p.click('.chips .chip >> nth=2'); await p.locator('.fr:has-text("cheats")').waitFor();
  const t = await p.locator('.fr:has-text("Trailers") .ckf').count() ? 0 : 1; if (t) { await p.mouse.move(500, 420); await p.mouse.wheel(0, 900); await wait(300); }
  await p.click('.fr:has-text("Trailers") .ckf'); await p.click('[data-a=copy]'); await wait(500); await p.click('.panel .chip >> nth=0'); await wait(500); await p.click('.panel footer .pri');
  await wait(60); fs.renameSync(root + '/mnt/usb0', root + '/pulled');
  await until(async () => /rút ra/.test(await text(p, '.toast.up')) || !(await p.locator('.chips .chip:has-text("USB")').count()), 'ổ biến khỏi danh sách', 9000);
  await until(async () => /Ổ trong/.test(await text(p, '#p-files .here')), 'về ổ trong');
  fs.renameSync(root + '/pulled', root + '/mnt/usb0');
  await until(() => p.locator('.chips .chip:has-text("USB")').count(), 'USB hiện lại', 9000);
});
await step('ổ đầy: nói thiếu bao nhiêu', async see => {
  await kill(); start({ PSVH_USB_FREE: '1000000' }); await up();
  const p = see(await open('?page=files'));
  fs.writeFileSync(root + '/data/games/film.bin', Buffer.alloc(30 << 20));
  await p.click('.fr:has-text("games") .ckf'); await p.click('[data-a=copy]'); await wait(500); await p.click('.panel .chip:has-text("USB")'); await wait(500); await p.click('.panel footer .pri');
  await until(async () => /cần thêm \d/.test(await text(p, '.toast.up')), 'cần thêm bao nhiêu');
  await until(() => p.locator('.job[data-state=bad]').count(), 'viên báo có lỗi');
});
await step('TV và điện thoại: gói cài từ điện thoại hiện trên TV, cheat đổi ở điện thoại TV thấy theo', async see => {
  const tv = see(await open('?page=cheats')), phone = await open('?page=install', { phone: true });
  await tv.locator('.lv .game').first().waitFor();
  await tv.click('.lv .game:has-text("Hollow Coast")'); await tv.locator('[data-c]').first().waitFor();
  await api('LOCAL_INSTALL', TIDE, 'Tidebound', 'keep');
  await until(() => tv.locator('.job[data-state=on]').count(), 'viên tiến độ trên TV', 9000);
  const id = /cheat=(\w+)/.exec(await api('CHEAT_LIST', 'vi', 'PPSA02110'))[1];
  await api('CHEAT_AUTO', 'vi', 'PPSA02110', id, 'on');
  await until(async () => await tv.locator('[data-c] .main-b').first().getAttribute('aria-pressed') === 'true', 'công tắc trên TV đổi theo', 9000);
  await phone.close();
});
await step('hai tab cùng trình duyệt: mỗi gói chỉ được giao một lần', async see => {
  const a = see(await open('?page=install')), b = await open('?page=install', {}, a.context());
  await pick(a, '38 MB', 'Update 1.003', 'Tidebound: Soundtrack');
  await a.click('.pick .pri');
  await until(async () => (await api('LOCAL_STATUS')).split('state=done').length === 4, 'ba gói xong', 25000).catch(async e => { throw new Error(e.message + ' ' + (await api('LOCAL_STATUS')).replace(/\tpath=[^\t]*/g, '').split('\n').slice(1).map(l => l.slice(0, 150)).join(' // ') + ' HÀNG ' + (await a.evaluate(() => localStorage.getItem('psvh.queue') + localStorage.getItem('psvh.owner'))).replace(/"path":"[^"]*",/g, '')); });
  await wait(1500);
  const n = (await api('LOCAL_STATUS')).split('\nINSTALL').length - 1;
  if (n !== 3) throw new Error(`có ${n} lượt cài cho 3 gói`);
  await b.close();
});
await step('hai tab: tab đang giao gói bị đóng, tab kia nhận cả hàng chờ', async see => {
  const a = await open('?page=install'), b = see(await open('', {}, a.context()));
  await pick(a, '38 MB', 'Update 1.003', 'Tidebound: Soundtrack');
  await a.click('.pick .pri');
  await until(async () => /copying/.test(await api('LOCAL_STATUS')), 'đang chép');
  await a.close();
  await until(async () => (await api('LOCAL_STATUS')).split('state=done').length === 4, 'ba gói xong', 25000);
  if ((await api('LOCAL_STATUS')).split('\nINSTALL').length !== 4) throw new Error('có gói bị giao hai lần');
});
await step('chọn hết 2.000 tệp rồi chép: chia thành nhiều phần', async see => {
  const p = see(await open('?page=files'));
  await p.click('.fr:has-text("many") .row'); await p.locator('.fr:has-text("file-00000.dat")').waitFor();
  await p.click('.fh .ckf'); await p.click('[data-a=copy]'); await wait(500); await p.click('.panel .chip:has-text("M.2")'); await wait(500); await p.click('.panel footer .pri');
  await until(async () => (await api('LIST', '/mnt/ext1')).split('name=file-').length === 2001, '2.000 tệp ở ổ kia', 20000);
  await p.click('.chips .chip:has-text("Ổ trong")'); await p.click('.fr:has-text("many") .row'); await p.locator('.fr:has-text("file-00000.dat")').waitFor();
  await p.click('.fh .ckf'); await p.click('[data-a=copy]'); await wait(500); await p.click('.panel .chip:has-text("M.2")'); await wait(500); await p.click('.panel footer .pri');
  await until(async () => /2000 mục đã có ở đó/.test(await text(p, '.sheet.up h2')), 'hỏi về mục trùng');
}, ['--files', '2000']);
await step('nhiều máy cùng mở: hết chỗ thì chờ, không báo mất helper, bìa vẫn đủ', async see => {
  const all = await Promise.all([0, 1, 2, 3].map(i => open('?page=games', { phone: i % 2 }))), p = see(all[0]);
  const has = Object.fromEntries(await Promise.all((await api('TITLES')).split('\n').slice(1).map(async l => [/\tname=([^\t]*)/.exec(l)[1], fs.existsSync(`${root}/user/appmeta/${/\tid=(\w+)/.exec(l)[1]}/icon0.png`)])));
  for (const q of all) { await until(async () => (await q.evaluate(has => [...document.querySelectorAll('.vi .game')].filter(c => { const r = c.getBoundingClientRect(); return r.top < innerHeight && r.width && has[c.getAttribute('aria-label')] && !c.querySelector('img.lit'); }).length, has)) === 0, 'mọi bìa', 9000); if (await q.locator('.gone').count()) throw new Error('báo mất helper'); }
});
await step('ô web không phải game; bản PS4 có tên và phiên bản', async see => {
  await dev({ reply: { TITLES: 'OK\nTITLE\tid=PPSA01234\tname=Astro Garden\tversion=01.004.000\torigin=package\tpath=/user/app/PPSA01234/app.pkg\tsize=100\nTITLE\tid=PPSA77777\tname=Payload Manager\torigin=web\tpath=/user/app/PPSA77777\tsize=0\nTITLE\tid=CUSA00123\tname=Paper Racer\tversion=01.50\torigin=package\tpath=/user/app/CUSA00123/app.pkg\tsize=5' } });
  const p = see(await open('?page=games'));
  await p.locator('.vi .game').first().waitFor();
  const all = await text(p, '#p-games');
  if (/Payload Manager/.test(all) || !/2 game/.test(all) || !/Paper Racer/.test(all)) throw new Error(all);
});
await step('máy mới: chưa cài gì, chưa ai lưu gì', async see => {
  await dev({ reply: { TITLES: 'OK', SAVES: 'OK', CHEATS: 'OK\trunning=\tpartial=0', JUNK: 'OK', VOLUMES: 'OK\nVOLUME\tpath=/user\tkind=internal\ttotal=1787000000000\tfree=1752000000000' } });
  const p = see(await open(''));
  await until(async () => /Chưa cài game nào/.test(await text(p, '.hero')), 'lời mời cài game');
  if (await p.locator('.shelf').isVisible()) throw new Error('hàng "Mới cài" trống vẫn hiện');
  for (const [n, want] of [[2, /Chưa có cheat nào/], [3, /Chưa cài game nào/]]) { await p.click(`.pill button:nth-of-type(${n})`); await until(async () => want.test(await text(p, '.page.on')), String(want)); }
  await p.click('.pill button:nth-of-type(1)'); await p.click('.app >> nth=2'); await until(async () => /PS5 chưa có save nào/.test(await text(p, '.page.on')), 'chưa có save');
});
console.log(`${steps - failed}/${steps} tình huống đạt (${engine})`);
await browser.close();
process.exit(failed ? 1 : 0);
