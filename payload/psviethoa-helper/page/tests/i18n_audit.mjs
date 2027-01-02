/* Tự động dò lỗi chữ & bố cục qua 10 ngôn ngữ (en vi zh ko ru fr de it es ar), sáng/tối, cỡ chữ vừa & lớn nhất,
 * trên cả TV (1920x1080) và điện thoại (390x844, 360x640, 844x390), cho toàn bộ các màn hình mới và kiểm tra RTL tiếng Ả Rập.
 *
 *   PLAYWRIGHT_BROWSERS_PATH=... SHOTS=<thư mục ảnh> node page/tests/i18n_audit.mjs http://127.0.0.1:21673/
 *
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module';
import { pathToFileURL } from 'url';
import fs from 'fs';
import path from 'path';

const require = createRequire(process.cwd() + '/x.js');
const { webkit } = await import(pathToFileURL(require.resolve('playwright')).href).then(m => m.default || m);

const [, , url = 'http://127.0.0.1:21673/'] = process.argv;
const shots = process.env.SHOTS || '';
const LANGS = (process.env.LANGS || 'en vi zh ko ru fr de it es ar').split(/\s+/).filter(Boolean);
const loadText = c => JSON.parse(fs.readFileSync(new URL(`../text/${c}.json`, import.meta.url), 'utf8'));
const EN = loadText('en');

const browser = await webkit.launch({ headless: true });

/* Bộ dò trong trình duyệt:
 * 1) phần tử có chữ mà scrollWidth > clientWidth (hoặc scrollHeight > clientHeight)
 * 2) hai phần tử chữ chồng lên nhau
 * 3) phần tử nằm ngoài màn hình / tràn khỏi nút hoặc thẻ cha
 * 4) tiếng Ả Rập: dir="rtl", lật đúng hướng, riêng đường dẫn & mã giữ LTR */
const inspectScreen = ([templates, screenName, lang]) => {
  const exact = new Map(), open = [], issues = [], eps = 1.5;
  for (const [k, v] of templates) {
    if (v.includes('{')) open.push([k, new RegExp('^' + v.replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\{\d\}/g, '.*') + '$', 's'), v.length]);
    else if (!exact.has(v)) exact.set(v, k);
  }
  open.sort((a, b) => b[2] - a[2]);
  const keyOf = s => exact.get(s) || (open.find(o => o[2] > 5 && o[1].test(s)) || [])[0];

  const top = [...document.querySelectorAll('.gone, .sheet.up')].pop();
  const scope = top || document.getElementById('app');
  const walker = document.createTreeWalker(scope, NodeFilter.SHOW_TEXT);
  const seen = [];

  for (let n; (n = walker.nextNode());) {
    const s = n.data.trim(), el = n.parentElement;
    if (!s || !el || !el.offsetWidth) continue;
    const st = getComputedStyle(el);
    if (st.visibility === 'hidden' || st.opacity === '0') continue;
    const r = document.createRange();
    r.selectNodeContents(n);
    let b = r.getBoundingClientRect();
    const e = el.getBoundingClientRect();
    const key = keyOf(s) || keyOf(el.textContent.trim());
    const scroll = el.closest('.scroll'), view = scroll && scroll.getBoundingClientRect();
    if (!b.width || !b.height) continue;
    /* Chữ thu gọn bằng "…" thì chỉ phần nhìn thấy mới tính. */
    const short = st.textOverflow === 'ellipsis' && st.whiteSpace === 'nowrap';
    if (st.overflowX !== 'visible') { const left = Math.max(b.left, e.left), right = Math.min(b.right, e.right); if (right <= left) continue; b = new DOMRect(left, b.top, right - left, b.height); }
    if (view && (b.bottom > view.bottom + 3 || b.top < view.top - 3)) continue;

    /* Chữ bị cắt (scrollWidth > clientWidth hoặc scrollHeight > clientHeight): bỏ qua tên game/tệp vốn cố tình thu gọn, chỉ bắt chữ giao diện và nhãn đường dẫn/mã. */
    const isDataName = !key && (el.matches('.game .n, .fr .nm .t, .crumbs .here, .crumbs .lnk span, .gh .body h2') || el.closest('.game .n'));
    if (!isDataName) {
      if (!short && el.scrollWidth > el.clientWidth + eps && st.overflowX !== 'visible') {
        issues.push(`CẮT NGANG [${key || el.className}] "${s.slice(0, 40)}" scrollWidth=${el.scrollWidth} > clientWidth=${el.clientWidth}`);
      }
      if (el.scrollHeight > el.clientHeight + 4 && st.overflowY !== 'visible') {
        issues.push(`CẮT DỌC [${key || el.className}] "${s.slice(0, 40)}" scrollHeight=${el.scrollHeight} > clientHeight=${el.clientHeight}`);
      }
    }

    /* Tràn khỏi hộp cha (nút, thẻ, dòng, bảng) */
    const box = el.closest('button, .cap, .row, .nt, .fact, .card, .panel, .pickd, .app');
    if (box && !el.closest('.game.at') && !isDataName) {
      const c = box.getBoundingClientRect();
      if (b.left < c.left - eps || b.right > c.right + eps || b.top < c.top - eps - 2 || b.bottom > c.bottom + eps + 2) {
        issues.push(`TRÀN KHỎI HỘP [${key || el.className}] "${s.slice(0, 36)}" ra ngoài ${box.className.split(' ').slice(0, 2).join('.')} (${Math.round(b.width)}x${Math.round(b.height)} trong ${Math.round(c.width)}x${Math.round(c.height)})`);
      }
    }

    /* Ra ngoài màn hình */
    const inScrollChips = el.closest('.chips') && getComputedStyle(el.closest('.chips')).overflowX === 'auto';
    if (!inScrollChips && (b.left < -eps || b.right > innerWidth + eps)) {
      issues.push(`NGOÀI MÀN HÌNH [${key || el.className}] "${s.slice(0, 36)}" (${Math.round(b.left)}..${Math.round(b.right)} / ${innerWidth})`);
    }

    /* Kiểm tra riêng tiếng Ả Rập: mã/đường dẫn phải giữ LTR (tránh bắt nhầm tên người dùng toàn chữ cái) */
    if (lang === 'ar') {
      const isCodeOrPath = /^(\/[\w.-]+|[0-9a-f]{16}|[A-Za-z0-9+/]{8,}={1,2}|(?=[A-Za-z0-9+/]*[+/])(?=[A-Za-z0-9+/]*\d)[A-Za-z0-9+/]{10,}|\d{16,20}|\d{4}\s*\d{4}|\d{1,3}(\.\d{1,3}){3})$/.test(s);
      if (isCodeOrPath && st.direction !== 'ltr') {
        issues.push(`RTL SAI HƯỚNG MÃ/ĐƯỜNG DẪN "${s}" có direction=${st.direction} (phải là ltr)`);
      }
    }

    seen.push([key, s, b, el]);
  }

  /* Hai phần tử chữ chồng lên nhau */
  for (let i = 0; i < seen.length; i++) {
    for (let j = i + 1; j < seen.length; j++) {
      const [k1, s1, a, e1] = seen[i], [k2, s2, b, e2] = seen[j];
      if (e1 === e2 || e1.contains(e2) || e2.contains(e1)) continue;
      if (!!e1.closest('.pin') !== !!e2.closest('.pin') || !!e1.closest('.side') !== !!e2.closest('.side')) continue;
      const w = Math.min(a.right, b.right) - Math.max(a.left, b.left);
      const h = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
      if (w > 2 && h > Math.min(a.height, b.height) * 0.3) {
        issues.push(`ĐÈ CHỮ "${s1.slice(0, 26)}" đè lên "${s2.slice(0, 26)}"`);
      }
    }
  }

  /* Tràn ngang toàn tài liệu */
  if (document.documentElement.scrollWidth > innerWidth + 1) {
    issues.push(`TRÀN NGANG TRANG scrollWidth=${document.documentElement.scrollWidth} > innerWidth=${innerWidth}`);
  }

  /* Kiểm tra hướng RTL tổng thể cho tiếng Ả Rập */
  if (lang === 'ar') {
    if (document.documentElement.dir !== 'rtl' || document.documentElement.lang !== 'ar') {
      issues.push(`RTL THIẾU THUỘC TÍNH dir=${document.documentElement.dir} lang=${document.documentElement.lang}`);
    }
    const pillBtns = [...document.querySelectorAll('.pill button')].filter(x => x.offsetWidth);
    if (pillBtns.length >= 2 && pillBtns[0].getBoundingClientRect().left < pillBtns[pillBtns.length - 1].getBoundingClientRect().left) {
      issues.push('RTL THANH CHỌN không đảo từ phải sang trái');
    }
    if (screenName === 'game-sheet') {
      const c = document.querySelector('.gh > .case'), bd = document.querySelector('.gh .body');
      if (c && bd && c.getBoundingClientRect().left < bd.getBoundingClientRect().left) {
        issues.push('RTL BẢNG GAME bìa không nằm bên phải');
      }
    }
    if (screenName === 'remote-pin') {
      /* Kiểm tra 4 góc của khối 8 số PIN có chạm vào vòng vạch tròn đồng hồ (.dial) không (vạch dài từ bán kính 84..98 trên 103) */
      const pin = document.querySelector('.pinw .pin'), dial = document.querySelector('.pinw .dial');
      if (pin && dial) {
        const pr = pin.getBoundingClientRect(), dr = dial.getBoundingClientRect();
        const cx = dr.left + dr.width / 2, cy = dr.top + dr.height / 2, innerR = dr.width * (84 / 206);
        const cornerR = Math.hypot(Math.max(cx - pr.left, pr.right - cx), Math.max(cy - pr.top, pr.bottom - cy));
        if (cornerR > innerR - 2) {
          issues.push(`PIN CHẠM VẠCH ĐỒNG HỒ (góc r=${Math.round(cornerR)} > bán kính trong ${Math.round(innerR)})`);
        }
      }
    }
  } else if (screenName === 'remote-pin') {
    const pin = document.querySelector('.pinw .pin'), dial = document.querySelector('.pinw .dial');
    if (pin && dial) {
      const pr = pin.getBoundingClientRect(), dr = dial.getBoundingClientRect();
      const cx = dr.left + dr.width / 2, cy = dr.top + dr.height / 2, innerR = dr.width * (84 / 206);
      const cornerR = Math.hypot(Math.max(cx - pr.left, pr.right - cx), Math.max(cy - pr.top, pr.bottom - cy));
      if (cornerR > innerR - 2) {
        issues.push(`PIN CHẠM VẠCH ĐỒNG HỒ (góc r=${Math.round(cornerR)} > bán kính trong ${Math.round(innerR)})`);
      }
    }
  }

  return [...new Set(issues)];
};

/* Dựng một kịch bản API giả cố định cho mọi trạng thái mới để 10 tiếng × 2 cỡ × sáng/tối chạy nhanh, nhất quán và không làm đổi dữ liệu của nhau. */
async function installMock(ctx) {
  let rpWaiting = false;
  await ctx.route('**/api', async route => {
    const body = (route.request().postData() || '').trim();
    const cmd = body.split(/[\t\n]/)[0];
    const ok = s => route.fulfill({ contentType: 'text/plain; charset=utf-8', body: s });
    if (cmd === 'REMOTEPLAY') {
      if (body.includes('\tpin')) rpWaiting = true;
      else if (body.includes('\tcancel') || body.includes('\toff')) rpWaiting = false;
      return ok(rpWaiting
        ? 'OK\tsupported=1\ton=1\tallowed=1\tuid=1a2b3c4d\taccount=4f1c0a77d2e6b913\tdevices=0\tsession=-1\tstate=waiting\tpin=04071985\tleft=285\n'
        : 'OK\tsupported=1\ton=1\tallowed=1\tuid=1a2b3c4d\taccount=4f1c0a77d2e6b913\tdevices=0\tsession=-1\tstate=idle\n');
    }
    if (cmd === 'PAGE') {
      return ok('OK\tport=9144\tlan=1\taddress=http://192.168.1.23:9144\ttile=1\ttile_state=shown\ttile_error=\n');
    }
    if (cmd === 'USERS') {
      return ok('OK\nUSER\tuid=1a2b3c4d\tname=PSVIETHOA\taccount=4f1c0a77d2e6b913\tfront=1\nUSER\tuid=2b3c4d5e\tname=Player 2\taccount=c81b40aa97d3115e\tfront=0\nUSER\tuid=3c4d5e6f\tname=Guest\taccount=0000000000000000\tfront=0\n');
    }
    if (cmd === 'SIGNIN') {
      if (body.includes('2b3c4d5e')) return ok('OK\tstate=on\tuid=2b3c4d5e\tbackup=1\tlinked=0\tundone=0\n');
      return ok('OK\tstate=none\tuid=1a2b3c4d\tbackup=0\tlinked=1\tundone=0\n');
    }
    if (cmd === 'DUMP_CHECK') {
      return ok('OK\tfw=10.20\tdecrypt=1\topen=0\trunning=\tapp=18700000000\tpatch=2100000000\taddcont=900000000\tpath=/mnt/usb0/psviethoa-dump/PPSA90002-app\tfree=88100000000\tfound=none\n');
    }
    return route.fallback();
  });
}

async function auditOne(lang, vp, theme, textStep, takeShots) {
  const [w, h] = vp.split('x').map(Number);
  const phone = w < 760;
  const ctx = await browser.newContext({ viewport: { width: w, height: h }, hasTouch: phone, locale: lang });
  await ctx.addInitScript(([l, th, ts]) => {
    localStorage.setItem('psvh.lang', JSON.stringify(l));
    localStorage.setItem('psvh.look', JSON.stringify(th));
    localStorage.setItem('psvh.text', JSON.stringify(ts));
  }, [lang, theme, textStep]);
  await installMock(ctx);
  const p = await ctx.newPage();
  p.setDefaultTimeout(5000);
  const templates = Object.entries({ ...EN, ...loadText(lang) });
  const found = [];
  p.on('pageerror', e => found.push(['pageerror', e.message]));

  const go = async where => {
    for (let i = 0; i < 10; i++) {
      const r = await p.goto(url + '?page=' + where);
      if (r && r.status() !== 503) break;
      await p.waitForTimeout(250);
    }
    await p.waitForTimeout(550);
  };
  /* Danh sách dài chỉ dựng những hàng đang thấy: màn hình thấp thì phải cuộn mới có. */
  const click = async q => {
    for (let i = 0; i < 12 && !await p.locator(q).count(); i++) { await p.evaluate(() => window.scrollBy(0, 180)); await p.waitForTimeout(120); }
    await p.locator(q).first().evaluate(e => e.click());
  };
  const esc = async () => { await p.keyboard.press('Escape'); await p.waitForTimeout(300); };
  const check = async name => {
    await p.waitForTimeout(420);
    const list = await p.evaluate(inspectScreen, [templates, name, lang]);
    for (const msg of list) found.push([name, msg]);
    if (takeShots && shots) {
      fs.mkdirSync(shots, { recursive: true });
      await p.screenshot({ path: path.join(shots, `i18n-${lang}-${vp}-${theme}-k${textStep}-${name}.png`) }).catch(() => {});
    }
  };

  try {
    /* 1. Trang chủ */
    await go('home');
    await check('home');

    /* 2. Tài khoản + bảng mã + đăng nhập PSN giả */
    await go('account');
    await check('account');
    await click('#p-account .grp >> nth=0 >> .row >> nth=0');
    await check('account-ids');
    await esc();
    await click('#p-account .grp >> nth=1 >> .row >> nth=0');
    await check('account-ids-large');
    await esc();
    await click('#p-account .grp >> nth=0 >> .row >> nth=1');
    await check('account-signin');
    await esc();

    /* 3. Setup Remote Play (sẵn sàng + đang chờ PIN) */
    await go('remote');
    await check('remote-ready');
    await click('#p-remote .rpw .pri');
    await check('remote-pin');

    /* 4. Game / Ứng dụng / bảng game / gỡ Chính hãng / gỡ ShadowMount+ / bảng Dump */
    await go('games');
    await check('games');
    await click('#p-games .head .seg button >> nth=1');
    await check('games-apps');
    await click('#p-games .head .seg button >> nth=0');
    await p.waitForTimeout(250);

    await click('#p-games .vi .game:has-text("Chrome Alley")');
    await p.waitForTimeout(350);
    await check('game-sheet');
    await click('.panel.gs .danger');
    await p.waitForTimeout(350);
    await check('un-retail');
    await esc();
    await click('.panel.gs .row:has-text("Dump"), .panel.gs .list .row >> nth=-2');
    await p.waitForTimeout(450);
    await check('dump-sheet');
    await esc(); await esc();

    await click('#p-games .vi .game:has-text("Astro Garden")');
    await p.waitForTimeout(350);
    await click('.panel.gs .danger');
    await p.waitForTimeout(350);
    await check('un-shadowmount');
    await esc(); await esc();

    /* 5. Tệp: / và /mnt */
    await go('files');
    await click('#p-files .crumbs .rnd >> nth=1');
    await p.waitForTimeout(350);
    await click('#p-files .fr:has-text("mnt") .row');
    await p.waitForTimeout(350);
    await check('files-mnt');
  } catch (e) {
    found.push(['exception', e.message.split('\n')[0]]);
  }
  await ctx.close();
  return found;
}

/* Chạy đầy đủ:
 * - 10 tiếng × 2 cỡ chữ (vừa=1, lớn nhất=3) × TV 1920x1080 & Điện thoại 390x844, luân phiên tối/sáng + chạy đủ cả sáng lẫn tối cho cỡ lớn nhất
 * - Bổ sung điện thoại nhỏ 360x640 và nằm ngang 844x390 cho cả 10 tiếng ở cỡ lớn nhất
 * Chạy song song tối đa 4 việc cùng lúc. */
const jobs = [];
for (const lang of LANGS) {
  jobs.push([lang, '1920x1080', 'dark', 1, lang === 'ar']);
  jobs.push([lang, '1920x1080', 'light', 3, lang === 'ar' || lang === 'de' || lang === 'vi']);
  jobs.push([lang, '390x844', 'dark', 1, false]);
  jobs.push([lang, '390x844', 'light', 3, lang === 'ar' || lang === 'ru' || lang === 'vi']);
  jobs.push([lang, '360x640', 'dark', 3, lang === 'ar' || lang === 'de']);
  jobs.push([lang, '844x390', 'dark', 3, lang === 'ar']);
}

const summary = [];
let totalIssues = 0;
for (let i = 0; i < jobs.length; i += 4) {
  const batch = jobs.slice(i, i + 4);
  const res = await Promise.all(batch.map(j => auditOne(...j)));
  batch.forEach((j, k) => {
    const [lang, vp, theme, ts] = j;
    const issues = res[k];
    totalIssues += issues.length;
    const head = `${lang.padEnd(2)} ${vp.padEnd(9)} ${theme.padEnd(5)} k=${ts}`;
    if (!issues.length) console.log(`ok    ${head}`);
    else {
      console.log(`LỖI   ${head} (${issues.length} vấn đề)`);
      for (const [scr, msg] of issues) console.log(`      [${scr}] ${msg}`);
    }
    summary.push({ lang, vp, theme, ts, issues });
  });
}

await browser.close();
console.log(`\nTổng kết i18n_audit: ${jobs.length} tổ hợp đã quét, ${totalIssues} vấn đề phát hiện`);
process.exit(totalIssues ? 1 : 0);
