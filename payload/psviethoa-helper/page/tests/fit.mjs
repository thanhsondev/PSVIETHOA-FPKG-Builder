/* Chữ của trang có vừa chỗ không, ở mọi thứ tiếng: bị cắt, tràn khỏi nút hay thẻ, ra ngoài màn hình, đè lên nhau. Chỉ xét chữ của trang, không xét tên game và tên tệp.
 *
 *   node page/tests/fit.mjs http://127.0.0.1:20310/ "de ru fr" "1540x700 390x844" [thư mục ảnh]      WIDE=1.06 làm chữ rộng ra (phông của máy có thể rộng hơn)
 *
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module';
import { pathToFileURL } from 'url';
import fs from 'fs';
const require = createRequire(process.cwd() + '/x.js');
const { webkit, chromium } = await import(pathToFileURL(require.resolve('playwright')).href).then(m => m.default || m);
const [, , url, langs = 'en vi zh ko ru fr de it es ar', sizes = '1540x700 1920x1080 390x844', shots = ''] = process.argv, wide = Number(process.env.WIDE || 1);
const load = c => JSON.parse(fs.readFileSync(new URL(`../text/${c}.json`, import.meta.url)));
const english = load('en');
let total = 0;
const browser = await (process.env.ENGINE === 'chromium' ? chromium : webkit).launch({ headless: true, executablePath: process.env.CHROME || undefined });

/* Chạy trong trang: templates là các câu của tiếng đang xem, {0} khớp mọi thứ. */
const inspect = ([templates, wide]) => {
  const exact = new Map(), open = [], out = [], eps = 1.5;
  for (const [k, v] of templates) if (v.includes('{')) open.push([k, new RegExp('^' + v.replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\{\d\}/g, '.*') + '$', 's'), v.length]); else if (!exact.has(v)) exact.set(v, k);
  open.sort((a, b) => b[2] - a[2]);
  const keyOf = s => exact.get(s) || (open.find(o => o[2] > 6 && o[1].test(s)) || [])[0];
  const top = [...document.querySelectorAll('.gone, .sheet.up')].pop(), scope = top || document.getElementById('app'), walker = document.createTreeWalker(scope, NodeFilter.SHOW_TEXT), seen = [];
  for (let n; (n = walker.nextNode());) {
    const s = n.data.trim(), el = n.parentElement;
    if (!s || !el.offsetWidth) continue;
    const st = getComputedStyle(el);
    if (st.visibility === 'hidden') continue;
    const key = keyOf(s) || keyOf(el.textContent.trim());
    const r = document.createRange(); r.selectNodeContents(n);
    let b = r.getBoundingClientRect();
    const e = el.getBoundingClientRect();
    /* Tên dài bị giới hạn số dòng: chỉ tính phần nhìn thấy. */
    if (!keyOf(s) && st.overflow !== 'visible') b = new DOMRect(Math.max(b.left, e.left), Math.max(b.top, e.top), Math.min(b.right, e.right) - Math.max(b.left, e.left), Math.min(b.bottom, e.bottom) - Math.max(b.top, e.top));
    /* Phần đã cuộn khuất trong bảng thì không ai thấy. */
    const scroll = el.closest('.scroll'), view = scroll && scroll.getBoundingClientRect();
    if (!b.width || view && (b.bottom > view.bottom + 3 || b.top < view.top - 3)) continue;
    if (key) {
      const say = why => out.push(`${key} "${s.slice(0, 48)}" ${why}`);
      if (st.overflow !== 'visible' && (el.scrollWidth > el.clientWidth + eps || el.scrollHeight > el.clientHeight + 4)) say(`bị cắt, cần ${el.scrollWidth}x${el.scrollHeight}, có ${el.clientWidth}x${el.clientHeight}`);
      /* Chữ bị bẻ giữa một từ (tiếng Trung, Hàn thì xuống dòng ở đâu cũng được; chỗ có dấu nối mềm thì có gạch nối). */
      if (!/[\u3000-\u9fff\uac00-\ud7af]/.test(s)) for (const m of n.data.matchAll(/[^\s/\-–—.\u00ad]{4,}/g)) { const w = document.createRange(); w.setStart(n, m.index); w.setEnd(n, m.index + m[0].length); const tops = new Set([...w.getClientRects()].map(q => Math.round(q.top / 6))); if (tops.size > 1) { say(`bẻ giữa từ "${m[0]}"`); break; } }
      const box = el.closest('button, .cap, .row, .nt, .fact, .card, .panel');
      /* Hộp game đang sáng to ra và đẩy chữ bên dưới xuống vài điểm ảnh, không có gì cắt nó. */
      if ((box && box !== el || el.tagName === 'BUTTON') && !el.closest('.game.at')) { const c = (box || el).getBoundingClientRect(); if (b.left < c.left - eps || b.right > c.right + eps || b.top < c.top - eps - 2 || b.bottom > c.bottom + eps + 2) say(`tràn khỏi ${(box || el).className.split(' ').slice(0, 2).join('.')} (${Math.round(b.width)}x${Math.round(b.height)} trong ${Math.round(c.width)}x${Math.round(c.height)})`); }
      const clip = el.closest('.chips');
      if ((b.right > innerWidth + eps || b.left < -eps) && !(clip && getComputedStyle(clip).overflowX === 'auto')) say(`ra ngoài màn hình (${Math.round(b.left)}…${Math.round(b.right)})`);
    }
    seen.push([key, s, b, el]);
  }
  for (let i = 0; i < seen.length; i++) for (let j = i + 1; j < seen.length; j++) {
    const [k1, s1, a, e1] = seen[i], [k2, s2, b, e2] = seen[j];
    if (!k1 && !k2 || e1.contains(e2) || e2.contains(e1) || !!e1.closest('.pin') !== !!e2.closest('.pin') || !!e1.closest('.side') !== !!e2.closest('.side')) continue;
    const w = Math.min(a.right, b.right) - Math.max(a.left, b.left), h = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
    if (w > 2 && h > Math.min(a.height, b.height) * .3) out.push(`${k1 || k2} "${s1.slice(0, 26)}" đè lên "${s2.slice(0, 26)}"`);
  }
  /* Thanh trên: viên không chạm nhau và không ra ngoài. Hỗ trợ cả LTR lẫn RTL. */
  const isRtl = document.documentElement.dir === 'rtl';
  const g = q => { const e = document.querySelector(q); return e && e.offsetWidth ? e.getBoundingClientRect() : null; }, pill = g('.pill'), right = g('.right .cap'), job = g('.job'), mark = g('.mark');
  const tabs = [...document.querySelectorAll('.pill button > span')].filter(e => e.offsetWidth).map(e => { const r = document.createRange(); r.selectNodeContents(e); return { r: r.getBoundingClientRect(), text: e.textContent }; }).sort((a, b) => a.r.left - b.r.left);
  tabs.forEach((t, i) => { if (i && t.r.left - tabs[i - 1].r.right < 3) out.push(`THANH: "${t.text}" sát chữ bên cạnh`); });
  if (isRtl) {
    if (pill && right && pill.left < Math.max(right.right, job ? job.right : 0) + 4) out.push('THANH TRÊN: chạm viên bên trái');
    if (pill && mark && pill.right > mark.left - 4) out.push('THANH TRÊN: chạm dấu bên phải');
  } else {
    if (pill && right && pill.right > Math.min(right.left, job ? job.left : 1e9) - 4) out.push('THANH TRÊN: chạm viên bên phải');
    if (pill && mark && pill.left < mark.right + 4) out.push('THANH TRÊN: chạm dấu bên trái');
  }
  if (document.documentElement.scrollWidth > innerWidth + 1) out.push(`TRANG rộng hơn màn hình (${document.documentElement.scrollWidth} > ${innerWidth})`);
  if (document.querySelector('.pill.tiny')) out.push('(thanh phải thu chữ nhỏ)');
  return out;
};

async function look(lang, size) {
  const [w, high] = size.split('x').map(Number), phone = w < 700, found = new Map();
  const c = await browser.newContext({ viewport: { width: w, height: high }, hasTouch: phone, locale: lang });
  await c.addInitScript(([l, k]) => { localStorage.setItem('psvh.lang', JSON.stringify(l)); if (k !== 1) addEventListener('DOMContentLoaded', () => { const s = document.createElement('style'); s.textContent = `*:not(.big){letter-spacing:${(k - 1) * .5}em !important}`; document.head.appendChild(s); }); }, [lang, wide]);
  await c.route(/github/, r => r.fulfill({ headers: { 'access-control-allow-origin': '*' }, body: r.request().url().includes('/PS5_Cheats/main/json.txt') ? 'PPSA01234_01.004.000_x.json=Astro Garden\nPPSA02110_01.011.000.json=Hollow Coast' : r.request().url().includes('api.') ? '{"tree":[]}' : '' }));
  const p = await c.newPage(), templates = Object.entries({ ...english, ...load(lang) });
  p.setDefaultTimeout(5000);
  p.on('pageerror', e => found.set('LỖI TRANG ' + e.message, '')); 
  let n = 0, last = 'mở trang';
  const check = async name => {
    last = name;
    await p.waitForTimeout(500);
    for (const f of await p.evaluate(inspect, [templates, wide])) if (!found.has(f)) found.set(f, name);
    if (shots) await p.screenshot({ path: `${shots}/${lang}-${size}-${String(++n).padStart(2, '0')}-${name}.png` });
  };
  /* Nhiều tiếng chạy song song có thể chạm giới hạn tám kết nối của máy phục vụ: mở lại. */
  const go = async where => { for (let i = 0; i < 12; i++) { const r = await p.goto(url + '?page=' + where); if (r.status() !== 503) break; await p.waitForTimeout(300 + 200 * i); } await p.waitForTimeout(650); }, esc = async () => { await p.keyboard.press('Escape'); await p.waitForTimeout(330); };
  const tap = q => p.locator(q).first().evaluate(e => e.click());
  try {
    await go('home'); await check('home');
    await tap('.wd'); await p.waitForTimeout(300); await tap('.panel .row'); await check('fan'); await tap('.panel .row'); await esc();
    await tap('.mac'); await check('machine'); await tap('.trio .f'); await check('restart'); await esc(); await esc();
    await tap('.hero .acts .btn:last-child'); await check('close'); await esc();
    await go('cheats'); await check('cheats'); await tap('.side .acts .btn >> nth=1'); await p.waitForTimeout(300); await check('find'); await esc(); await esc(); await check('cheat-list');
    await tap('.lv .game:has-text("Chrome Alley")'); await p.waitForTimeout(300); await check('cheats-other'); await esc();
    /* Mọi lý do một cheat có thể hỏng, mỗi lý do một dòng: không câu nào được cụt. */
    const reasons = Object.keys(english).filter(k => k.startsWith('page.err.cheat_')).map(k => k.slice(15)), row = (i, o) => 'CHEAT\t' + Object.entries({ cheat: String(i).padStart(16, '0'), name: 'Infinite Health', hint: '', kind: 'toggle', file: '/f/a.json', made_for: '01.004.000', fits: 1, on: 1, auto: 0, ...o }).map(x => x.join('=')).join('\t');
    await p.route('**/api', r => (r.request().postData() || '').startsWith('CHEAT_LIST') ? r.fulfill({ contentType: 'text/plain; charset=utf-8', body: ['OK\ttitle=PPSA01234\tname=Astro Garden\tversion=01.004.000\tinstalled=1\trunning=1\tfiles=1\tcheats=40\ton=1\tauto=0\tpaused=1\tfits=1\tother=elf-arsenal\tother_active=1', 'FILE\tfile=/f/a.json\tformat=json\tmade_for=01.004.000\tfits=1\tours=1\tcheats=40\tauthor=x\tproblem=',
      ...reasons.map((x, i) => row(i, { state: 'failed', reason: x, detail: x === 'bad_cheat' ? 'offset|3' : x === 'wrong_version' ? '01.002.000|01.004.000' : 'libkernel_sys.sprx|eboot.bin' })), row(90, { state: 'applied', after_ms: 41000, late: 1 }), row(91, { state: 'applied', late: 1 }), row(92, { state: 'changed' }), row(93, { state: 'waiting' })].join('\n') + '\n' }) : r.fallback());
    await go('cheats'); await check('cheat-errors'); await p.unroute('**/api');
    await go('games'); await check('games'); await tap('.vi .game:has-text("Hollow Coast")'); await p.waitForTimeout(300); await check('game'); await tap('.gs .danger'); await check('remove'); await esc(); await tap('.gs .row.f'); await check('remove-part'); await esc(); await esc();
    await go('install'); await p.waitForTimeout(900); await check('install'); await tap('.vi .row.f >> nth=0'); await check('install-picked');
    await go('files'); await check('files'); if (phone) { await tap('.fab'); await check('files-add'); await esc(); await tap('.more'); await check('files-sort'); await esc(); } else { await tap('.upl'); await check('files-up'); await esc(); } await tap('.fr .ckf'); await check('files-picked'); await tap('[data-a=copy]'); await p.waitForTimeout(400); await check('picker'); await esc(); await tap('[data-a=del]'); await check('delete'); await esc(); await tap('[data-a=name]'); await check('rename'); await esc();
    await go('settings'); await check('settings'); for (const [i, name] of [[1, 'lan'], [2, 'tile']]) { await tap(`.sets > div:nth-child(2) .list .row >> nth=${i}`); await check(name); await esc(); }
    await tap('.sets > div:nth-child(1) .grp:nth-child(2) .row >> nth=0'); await check('buttons'); await esc(); await tap('.sets .danger'); await check('stop'); await esc();
    await go('saves'); await check('saves'); await tap('.vi .row'); await check('saves-picked');
    await go('clean'); await check('clean'); await tap('#p-clean .crow .f'); await check('clean-picked');
    await go('payload'); await p.waitForTimeout(500); await check('payload'); await tap('#p-payload .row.f'); await check('payload-ask'); await esc();
  } catch (e) { found.set('BƯỚC HỎNG ' + e.message.split('\n')[0], 'sau ' + last); }
  await c.close();
  return [...found].filter(([f]) => !f.startsWith('(')).length ? `${lang} ${size}\n` + [...found].map(([f, at]) => `   ${at}: ${f}`).join('\n') : `${lang} ${size} ok${[...found].length ? ' ' + [...found].map(x => x[0]).join() : ''}`;
}
for (const size of sizes.split(' ')) for (const text of await Promise.all(langs.split(' ').map(l => look(l, size)))) { if (!/^\S+ \S+ ok/.test(text)) total += text.split('\n').length - 1; console.log(text); }
console.log(total ? `${total} chỗ chưa vừa` : 'mọi chữ đều vừa');
await browser.close();
process.exit(total ? 1 : 0);
