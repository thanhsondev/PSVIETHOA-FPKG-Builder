/* Trang mở nhiều ngày trên TV: một giờ dùng liên tục với đồng hồ nhanh 60 lần, qua mọi nơi và mọi bảng, đo bộ nhớ sau mỗi vòng.
 *
 *   node page/tests/soak.mjs http://127.0.0.1:20310/ [số vòng, mặc định 10] [nhanh mấy lần, mặc định 60]
 *
 * Đạt khi từ vòng thứ ba tới vòng cuối: nút DOM tăng dưới 8% và trình nghe dưới 40 (một bảng vừa đóng có thể còn đó tới lượt dọn sau), đồ của chính trang trong bộ nhớ (đối tượng, hàm, mảng, chuỗi) tăng dưới 3%. Tổng bộ nhớ
 * cũng được in ra nhưng không chấm: nhật ký mạng của trình gỡ lỗi nằm trong đó và lớn dần. (cần playwright; xem flow.mjs)
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module';
import { pathToFileURL } from 'url';
const require = createRequire(process.cwd() + '/x.js');
const { chromium } = await import(pathToFileURL(require.resolve('playwright')).href).then(m => m.default || m);
const [, , url = 'http://127.0.0.1:20310/', rounds = '10', fast = '60'] = process.argv;
const browser = await chromium.launch({ headless: true, args: ['--js-flags=--expose-gc'] });
const context = await browser.newContext({ viewport: { width: 1540, height: 700 }, locale: 'vi' });
await context.addInitScript(() => localStorage.setItem('psvh.lang', '"vi"'));
/* Đồng hồ nhanh: mọi hẹn giờ ngắn lại, Date chạy nhanh. Mạng và khung hình vẫn thật. */
await context.addInitScript(k => {
  const T = window.setTimeout.bind(window), I = window.setInterval.bind(window), D = Date, t0 = D.now(), now = () => t0 + (D.now() - t0) * k;
  window.setTimeout = (f, ms, ...a) => T(f, (ms || 0) > 5000 ? Math.max(1500, ms / k) : (ms || 0) / k, ...a);   // hạn chờ của mạng không được ngắn hơn chính câu trả lời
  window.setInterval = (f, ms, ...a) => I(f, ms / k, ...a);
  window.Date = class extends D { constructor(...a) { a.length ? super(...a) : super(now()); } static now() { return now(); } };
}, Number(fast));
const list = Array.from({ length: 4000 }, (_, i) => `PPSA${String(10000 + i)}_01.00${i % 9}.000.json=Game ${i}`).join('\n') + '\nPPSA01234_01.004.000_x.json=Astro Garden';
await context.route(/github/, r => r.fulfill({ headers: { 'access-control-allow-origin': '*' }, body: r.request().url().includes('/main/json.txt') ? list : r.request().url().includes('api.') ? '{"tree":[]}' : '' }));
const page = await context.newPage();
page.setDefaultTimeout(6000);
const errors = [];
let requests = 0;
page.on('pageerror', e => errors.push(e.message));
page.on('request', () => requests++);
const cdp = await context.newCDPSession(page);
await cdp.send('Performance.enable');
const measure = async () => {
  await page.waitForTimeout(250);
  for (let i = 0; i < 3; i++) await cdp.send('HeapProfiler.collectGarbage');
  const m = Object.fromEntries((await cdp.send('Performance.getMetrics')).metrics.map(x => [x.name, x.value]));
  return { heap: m.JSHeapUsedSize / 1048576, nodes: m.Nodes, listeners: m.JSEventListeners, images: await page.evaluate(() => document.images.length) };
};
/* So hai ảnh chụp bộ nhớ, sau vòng 3 và sau vòng cuối. SNAP=1 in những loại lớn lên nhiều nhất. */
const snapshot = async () => {
  let text = '';
  const eat = e => { text += e.chunk; };
  cdp.on('HeapProfiler.addHeapSnapshotChunk', eat);
  await cdp.send('HeapProfiler.takeHeapSnapshot', { reportProgress: false });
  cdp.off('HeapProfiler.addHeapSnapshotChunk', eat);
  const s = JSON.parse(text), f = s.snapshot.meta.node_fields, w = f.length, types = s.snapshot.meta.node_types[0], out = {};
  for (let i = 0; i < s.nodes.length; i += w) {
    const type = types[s.nodes[i + f.indexOf('type')]], name = s.strings[s.nodes[i + f.indexOf('name')]], key = type + ': ' + (type.includes('string') ? '…' : name.slice(0, 60)), o = out[key] || (out[key] = [0, 0]);
    o[0]++; o[1] += s.nodes[i + f.indexOf('self_size')];
  }
  return out;
};
let early = null;
await page.goto(url);
await page.waitForTimeout(900);
const nav = n => page.click(`.pill button:nth-of-type(${n})`), pause = ms => page.waitForTimeout(ms), esc = async () => { await page.keyboard.press('Escape'); await pause(30); };
const start = Date.now(), rows = [];
for (let round = 1; round <= Number(rounds); round++) {
  try {
    await nav(1); await pause(120);
    await page.locator('.wd').nth(1).click(); await pause(60); await esc();
    await page.locator('.mac').click(); await pause(60); await esc();
    await nav(2); await pause(150);
    if (await page.locator('.lv:not([hidden]) .game').count()) await page.locator('.lv .game').first().click();
    await page.locator('.crow .main-b').first().waitFor();
    await page.locator('.crow .main-b').nth(1).click(); await pause(80); await page.locator('.crow .main-b').nth(1).click(); await pause(80);
    await page.click('.side .btn:has-text("Tìm thêm")'); await page.locator('.panel .row').first().waitFor(); await esc();
    await esc(); await page.locator('.lv .tools .btn').first().click(); await page.locator('.panel .row').first().waitFor(); await page.mouse.wheel(0, 4000); await pause(60); await esc();
    await nav(3); await page.locator('.vi .game').first().waitFor();
    for (let i = 0; i < 6; i++) { await page.mouse.move(700, 500); await page.mouse.wheel(0, 3000); await pause(50); }
    await page.evaluate(() => scrollTo(0, 0)); await pause(60); await page.locator('.vi .game').first().click(); await pause(150); await esc();
    await nav(4); await pause(250);
    await nav(5); await page.locator('.fr').first().waitFor();
    if (await page.locator('.fr:has-text("many") .row').count()) { await page.click('.fr:has-text("many") .row'); await pause(200); for (let i = 0; i < 5; i++) { await page.mouse.wheel(0, 9000); await pause(40); } await page.evaluate(() => scrollTo(0, 0)); await pause(60); await page.locator('.fr .ckf').first().click(); await esc(); await esc(); }
    await nav(6); await pause(60); await page.click('.sets .row:has-text("Ngôn ngữ")'); await page.click('.langs .row:has-text("English")'); await page.locator('.pill:has-text("Settings")').waitFor();
    await page.click('.sets .row:has-text("Language")'); await page.click('.langs .row:has-text("Tiếng Việt")'); await page.locator('.pill:has-text("Cài đặt")').waitFor();
    for (const i of [0, 1, 2, 3, 4]) { await nav(1); await page.locator('.app').nth(i).click(); await pause(200); }
  } catch (e) { errors.push(`vòng ${round}: ${e.message.split('\n')[0]}`); await page.keyboard.press('Escape'); }
  await nav(1); await pause(200);
  const m = await measure(), h = (Date.now() - start) / 1000 * Number(fast) / 60;
  rows.push(m);
  if (round === 3) early = await snapshot();
  console.log(`vòng ${String(round).padStart(2)}  ${h.toFixed(0).padStart(3)} phút  bộ nhớ ${m.heap.toFixed(2).padStart(6)} MB  nút ${String(m.nodes).padStart(6)}  trình nghe ${String(m.listeners).padStart(5)}  ảnh ${String(m.images).padStart(3)}  yêu cầu ${requests}`);
}
const own = s => Object.entries(s).filter(([k]) => /^(object|closure|array|string|concatenated string|sliced string|number|bigint)\b/.test(k)).reduce((n, [, v]) => n + v[1], 0) / 1048576;
let mine = [0, 0];
if (early) {
  const late = await snapshot();
  mine = [own(early), own(late)];
  if (process.env.SNAP)
  Object.keys(late).map(k => [k, late[k][1] - (early[k] || [0, 0])[1], late[k][0] - (early[k] || [0, 0])[0]]).sort((a, b) => b[1] - a[1]).slice(0, 16).forEach(x => console.log(`   +${(x[1] / 1024).toFixed(1).padStart(7)} KB  +${String(x[2]).padStart(5)}  ${x[0]}`));
}
/* Để yên ở Trang chủ: không có gì được tăng, và số yêu cầu mỗi phút là bao nhiêu. */
const r0 = requests, t0 = Date.now();
await page.mouse.move(3, 690);
await pause(6000);
const idle = await measure(), perMinute = (requests - r0) / ((Date.now() - t0) / 1000 * Number(fast) / 60);
/* Mười phút không ai động tới: thưa đi. */
await pause(4600);
const r2 = requests, t2 = Date.now();
await pause(5000);
const quiet = (requests - r2) / ((Date.now() - t2) / 1000 * Number(fast) / 60);
/* Trang bị che: không được hỏi máy nữa. */
await page.evaluate(() => { Object.defineProperty(document, 'hidden', { value: true, configurable: true }); document.dispatchEvent(new Event('visibilitychange')); });
await pause(600);
const r1 = requests;
await pause(3000);
const hidden = requests - r1, a = rows[2] || rows[0], b = rows[rows.length - 1], grow = (x, y) => (y - x) / x * 100;
console.log(`để yên: bộ nhớ ${idle.heap.toFixed(2)} MB, nút ${idle.nodes}, ${perMinute.toFixed(1)} yêu cầu mỗi phút, sau mười phút vắng ${quiet.toFixed(1)}; khi bị che: ${hidden} yêu cầu trong ${(3 * Number(fast) / 60).toFixed(0)} phút`);
console.log(`từ vòng 3 tới vòng cuối: đồ của trang ${mine[0].toFixed(2)} → ${mine[1].toFixed(2)} MB (${grow(mine[0], mine[1]).toFixed(1)}%), tổng bộ nhớ ${grow(a.heap, b.heap).toFixed(1)}%, nút ${grow(a.nodes, b.nodes).toFixed(1)}%, trình nghe ${b.listeners - a.listeners}`);
if (errors.length) console.log('lỗi:', [...new Set(errors)].slice(0, 6));
const bad = grow(a.nodes, b.nodes) > 8 || b.listeners - a.listeners > 40 || grow(mine[0], mine[1]) > 3 || hidden > 0 || errors.length;
console.log(bad ? 'CHƯA ĐẠT' : 'ĐẠT');
await browser.close();
process.exit(bad ? 1 : 0);
