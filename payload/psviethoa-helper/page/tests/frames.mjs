/* Đo khoảng cách giữa hai khung hình trong các chuyển động chính, với CPU chậm đi 6 lần (Chromium). Đạt khi không khung nào quá 50 ms.
 *
 *   node page/tests/frames.mjs http://127.0.0.1:20310/ [6]      (cần playwright; xem flow.mjs để dựng máy giả)
 *
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module';
import { pathToFileURL } from 'url';
const require = createRequire(process.cwd() + '/x.js');
const { chromium } = await import(pathToFileURL(require.resolve('playwright')).href).then(m => m.default || m);
const [, , url = 'http://127.0.0.1:20310/', slow = '6'] = process.argv;
const browser = await chromium.launch({ headless: true, executablePath: process.env.CHROME || undefined });
const context = await browser.newContext({ viewport: { width: 1540, height: 700 }, locale: 'vi' });
await context.addInitScript(() => localStorage.setItem('psvh.lang', '"vi"'));
const page = await context.newPage();
const cdp = await page.context().newCDPSession(page);
await page.goto(url); await page.waitForTimeout(1500);
await page.evaluate(() => {
  let on = false, t = 0, d = [];
  const tick = now => { if (!on) return; if (t) d.push(now - t); t = now; requestAnimationFrame(tick); };
  window.startFrames = () => { on = true; t = 0; d = []; requestAnimationFrame(tick); };
  window.stopFrames = () => { on = false; return d; };
});
await cdp.send('Emulation.setCPUThrottlingRate', { rate: Number(slow) });
const key = k => page.keyboard.press(k), nav = n => page.click(`.pill button:nth-of-type(${n})`);
let bad = 0;
const measure = async (name, work, ms = 650) => {
  await page.waitForTimeout(500);
  await page.evaluate(() => window.startFrames());
  await work();
  await page.waitForTimeout(ms);
  const d = (await page.evaluate(() => window.stopFrames())).sort((a, b) => a - b), max = d[d.length - 1], p95 = d[Math.floor(d.length * .95)];
  if (max > 50) bad++;
  console.log(`${max > 50 ? 'CHẬM' : 'ok  '} ${name.padEnd(38)} khung ${String(d.length).padStart(3)}  giữa ${d[d.length >> 1].toFixed(1)}  p95 ${p95.toFixed(1)}  lớn nhất ${max.toFixed(1)} ms`);
};
await nav(3); await page.waitForTimeout(1200); await nav(1); await page.waitForTimeout(800);
await measure('Trang chủ: đi giữa các thẻ', async () => { for (const k of ['ArrowDown', 'ArrowRight', 'ArrowRight', 'ArrowUp']) { await key(k); await page.waitForTimeout(140); } });
await measure('Trang chủ: cuộn xuống hàng bìa', async () => { for (let i = 0; i < 4; i++) { await key('ArrowDown'); await page.waitForTimeout(120); } });
await measure('Sang trang Game (đã mở trước đó)', () => nav(3));
await measure('Game: đi giữa các bìa', async () => { await key('ArrowDown'); for (let i = 0; i < 5; i++) { await key('ArrowRight'); await page.waitForTimeout(110); } });
await measure('Game: cuộn qua các hàng', async () => { for (let i = 0; i < 6; i++) { await key('ArrowDown'); await page.waitForTimeout(120); } });
await measure('Game: bảng của game trượt lên', () => key('Enter'));
await measure('Game: bảng trượt xuống', () => key('Escape'));
await measure('Sang trang Cheat', () => nav(2), 900);
await page.waitForTimeout(600);
await measure('Cheat: gạt công tắc', async () => { await key('ArrowDown'); await key('Enter'); });
await measure('Cheat: đi xuống mười dòng', async () => { for (let i = 0; i < 10; i++) { await key('ArrowDown'); await page.waitForTimeout(90); } });
await measure('Sang Cài đặt', () => nav(6));
await measure('Cài đặt: sáng rồi tối', async () => { await page.click('.sets .seg button >> nth=2'); await page.waitForTimeout(250); await page.click('.sets .seg button >> nth=1'); });
await measure('Hỏi lại (tắt máy) hiện lên', () => page.click('.sets .row:has-text("Tắt máy")'));
await key('Escape');
await measure('Sang Tệp', () => nav(5));
await measure('Tệp: giữ mũi tên xuống', async () => { for (let i = 0; i < 25; i++) await key('ArrowDown'); }, 900);
console.log(bad ? `${bad} chuyển động có khung quá 50 ms` : 'mọi chuyển động đều dưới 50 ms mỗi khung');
await browser.close();
process.exit(bad ? 1 : 0);
