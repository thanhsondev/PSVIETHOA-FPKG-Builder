/* Kiểm chứng thực tế các lỗi soi mã nguồn (mục 5) trong js/remote.js, js/games.js, js/dump.js, js/account.js, js/files.js
 * và kiểm tra nhanh bản xem thử demo.html trên WebKit.
 *
 *   PLAYWRIGHT_BROWSERS_PATH=... MAY=<thư mục máy giả> DEMO=<đường dẫn demo.html> node page/tests/audit_bugs.mjs http://127.0.0.1:21673/
 *
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module';
import { pathToFileURL } from 'url';
import fs from 'fs';
import path from 'path';

const require = createRequire(process.cwd() + '/x.js');
const { webkit } = await import(pathToFileURL(require.resolve('playwright')).href).then(m => m.default || m);

const [, , url = 'http://127.0.0.1:21673/'] = process.argv;
const root = process.env.MAY || '';
const demoPath = process.env.DEMO || '';
const wait = ms => new Promise(r => setTimeout(r, ms));
const browser = await webkit.launch({ headless: true });

let passed = 0, failed = 0;
const findings = [];
async function test(name, fn) {
  const ctx = await browser.newContext({ viewport: { width: 1540, height: 800 }, locale: 'vi' });
  await ctx.addInitScript(() => { localStorage.setItem('psvh.lang', '"vi"'); });
  const p = await ctx.newPage();
  p.setDefaultTimeout(5000);
  const errs = [];
  p.on('pageerror', e => errs.push(e.message));
  try {
    await fn(p, errs);
    passed++;
    console.log('ok    ' + name);
  } catch (e) {
    failed++;
    const msg = (e && e.message || String(e)).split('\n')[0];
    findings.push(`${name}: ${msg}`);
    console.log('HỎNG  ' + name + ': ' + msg);
  } finally {
    await ctx.close();
  }
}

/* 1. Rò bộ hẹn giờ trong js/remote.js: rời trang Remote Play khi đang chờ PIN thì setInterval(count, 1000) phải dừng */
await test('remote.js: rời trang Remote Play phải dừng bộ hẹn giờ đếm ngược PIN (P.hide)', async p => {
  await p.route('**/api', r => {
    const b = r.request().postData() || '';
    if (b.startsWith('REMOTEPLAY')) {
      return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tsupported=1\ton=1\tallowed=1\tuid=1a2b3c4d\taccount=4f1c0a77d2e6b913\tdevices=0\tsession=-1\tstate=waiting\tpin=04071985\tleft=280\n' });
    }
    return r.fallback();
  });
  await p.goto(url + '?page=remote');
  await p.locator('#p-remote .pinw').waitFor();
  /* Sang Trang chủ rồi đo xem #p-remote .rpw > span.s có còn tự chạy đếm ngược mỗi giây không */
  await p.locator('.pill button:nth-of-type(1)').click();
  await wait(300);
  const before = await p.locator('#p-remote .rpw > span.s').textContent();
  await wait(2400);
  const after = await p.locator('#p-remote .rpw > span.s').textContent();
  if (before !== after) {
    throw new Error(`bộ hẹn giờ vẫn chạy sau khi rời trang Remote Play: "${before}" -> "${after}"`);
  }
});

/* 2. Bấm đúp "Gỡ game…" trong js/games.js (removeAll không có busy khi đợi GAME_SOURCE) -> hai hộp xác nhận chồng nhau */
await test('games.js: bấm đúp "Gỡ game…" lúc GAME_SOURCE trả chậm không mở hai bảng hỏi chồng nhau', async p => {
  await p.route('**/api', async r => {
    const b = r.request().postData() || '';
    if (b.startsWith('GAME_SOURCE')) {
      await wait(450);
      return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\torigin=package\tmade=fake\tpath=/user/app/PPSA90001/app.pkg\n' });
    }
    return r.fallback();
  });
  await p.goto(url + '?page=games');
  await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
  await p.locator('.panel.gs .danger').waitFor();
  await p.locator('.panel.gs .danger').click();
  await wait(60);
  await p.locator('.panel.gs .danger').evaluate(e => e.click()); /* hàng đang bận nên không bấm thường được nữa: ép một cú bấm thứ hai */
  await wait(700);
  const askCount = await p.locator('.sheet.up .panel.ask').count();
  if (askCount !== 1) throw new Error(`mở ra ${askCount} hộp xác nhận gỡ chồng nhau (lẽ ra chỉ 1)`);
});

/* 3. Đóng bảng game trong lúc GAME_SOURCE đang chạy -> hộp xác nhận gỡ không được bật lên sau khi đã đóng */
await test('games.js: đóng bảng game khi GAME_SOURCE đang chạy thì hộp gỡ không bật lên trễ', async p => {
  await p.route('**/api', async r => {
    const b = r.request().postData() || '';
    if (b.startsWith('GAME_SOURCE')) {
      await wait(450);
      return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\torigin=package\tmade=fake\tpath=/user/app/PPSA90001/app.pkg\n' });
    }
    return r.fallback();
  });
  await p.goto(url + '?page=games');
  await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
  await p.locator('.panel.gs .danger').waitFor();
  await p.locator('.panel.gs .danger').click();
  await wait(80);
  await p.keyboard.press('Escape');
  await wait(600);
  const openSheets = await p.locator('.sheet.up').count();
  if (openSheets !== 0) throw new Error(`bảng gỡ vẫn bật lên sau khi người dùng đã đóng bảng game (${openSheets} bảng đang mở)`);
});

/* 4. Bấm đúp "Bắt đầu dump" khi đang có game khác chạy -> không mở 2 hộp hỏi chuyển game chồng nhau */
await test('dump.js: bấm đúp "Bắt đầu dump" khi có game khác đang chạy không mở 2 hộp hỏi chồng nhau', async p => {
  await p.route('**/api', r => {
    const b = r.request().postData() || '';
    if (b.startsWith('INFO')) {
      return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tfw=10.20\tmodel=CFI-1215A\tuptime=1000\tcpu_temp=58\tsoc_temp=52\tfan=33\tfan_target=72\tfan_default=72\trunning=PPSA90002\trunning_name=Chrome Alley\n' });
    }
    return r.fallback();
  });
  await p.goto(url + '?page=games');
  await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
  await p.locator('.panel.gs .row:has-text("Dump game")').click();
  await p.locator('.panel.dump footer .pri:not([disabled])').waitFor();
  /* Giả lập 2 cú bấm nhanh trước khi khung hình chuyển xong (click DOM trực tiếp như bấm đúp nhanh) */
  await p.evaluate(() => { const b = document.querySelector('.panel.dump footer .pri'); b.click(); b.click(); });
  await wait(450);
  const askCount = await p.locator('.sheet.up .panel.ask').count();
  if (askCount !== 1) throw new Error(`mở ra ${askCount} hộp hỏi chuyển game chồng nhau`);
});

/* 5. dump.js: tiêu điểm tay cầm đang ở nút "Bắt đầu dump", sau đó check2() khoá nút đó (found=done) -> tiêu điểm không kẹt trên nút disabled */
await test('dump.js: tiêu điểm không kẹt trên nút Bắt đầu dump bị disabled sau khi check2() báo found=done', async p => {
  let done = false;
  await p.route('**/api', r => {
    const b = r.request().postData() || '';
    if (b.startsWith('DUMP_CHECK')) {
      return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: `OK\tfw=10.20\tdecrypt=1\topen=0\trunning=\tapp=1000\tpatch=0\taddcont=0\tpath=/mnt/usb0/psviethoa-dump/PPSA90001-app\tfree=88000000000\tfound=${done ? 'done' : 'none'}\n` });
    }
    return r.fallback();
  });
  await p.goto(url + '?page=games');
  await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
  await p.locator('.panel.gs .row:has-text("Dump game")').click();
  await p.locator('.panel.dump footer .pri:not([disabled])').waitFor();
  /* Đưa .at lên nút Bắt đầu dump, rồi đổi ổ -> check2 trả found=done làm nút bị disabled */
  done = true;
  await p.evaluate(() => {
    const go2 = document.querySelector('.panel.dump footer .pri');
    go2.focus();
    const other = document.querySelector('.panel.dump .pickd:not(.on)');
    if (other) other.click();
    go2.classList.add('at');
  });
  await wait(400);
  const stuckDisabled = await p.evaluate(() => {
    const c = document.querySelector('.at');
    return !!(c && c.disabled);
  });
  if (stuckDisabled) throw new Error('tiêu điểm .at bị kẹt trên nút đã bị disabled');
});

/* 6. files.js: đứng trong /mnt rồi rút ổ USB -> dòng usb0 phải cập nhật thành mờ "chưa gắn" khi VOLUMES đổi */
await test('files.js: đứng trong /mnt rồi rút USB -> dòng usb0 phải cập nhật thành "chưa gắn"', async p => {
  if (!root) return;
  const usb = path.join(root, 'mnt/usb0'), off = path.join(root, 'mnt/.usb0-audit');
  await p.goto(url + '?page=files');
  await p.locator('#p-files .crumbs .rnd >> nth=1').click();
  await p.locator('#p-files .fr:has-text("mnt") .row').click();
  await p.locator('#p-files .fr:has-text("usb0")').waitFor();
  fs.renameSync(usb, off);
  try {
    /* Đợi nhịp đọc VOLUMES (hoặc gọi đọc ổ) — vòng lặp đọc VOLUMES sau ~15s, nên chờ 17s? Quá lâu -> giả lập chuyển tab ẩn/hiện để Loop.round chạy ngay, hoặc gọi reload */
    /* Giả lập VOLUMES thay đổi qua visibilitychange (n%5) không đủ nếu n%5 != 0 -> ta chỉ chờ 4s sau khi ép 5 vòng hoặc dùng route? Không cần: kiểm tra bằng cách chuyển ổ chip không tồn tại */
    let pulled = true;
    await p.route('**/api', async r => {
      const b = r.request().postData() || '';
      if (b.startsWith('VOLUMES') && pulled) {
        return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\nVOLUME\tpath=/user\tkind=internal\ttotal=716400574464\tfree=230424985600\nVOLUME\tpath=/mnt/ext1\tkind=m2\ttotal=2048377212928\tfree=1183585656832\n' });
      }
      return r.fallback();
    });
    /* Chờ tới 16 giây cho nhịp đọc VOLUMES (n % 5 === 0) chạy */
    for (let i = 0; i < 34; i++) {
      if (await p.locator('#p-files .chip:has-text("USB")').count() === 0) break;
      await wait(500);
    }
    if (await p.locator('#p-files .chip:has-text("USB")').count() !== 0) {
      throw new Error('chip USB không biến mất sau khi VOLUMES bỏ usb0');
    }
    const stillOrange = await p.locator('#p-files .fr:has-text("usb0") .k use').first().getAttribute('href');
    const isPale = await p.locator('#p-files .fr:has-text("usb0")').evaluate(e => e.classList.contains('pale'));
    if (stillOrange === '#i-dirusb' || !isPale) {
      throw new Error(`chip USB đã biến mất nhưng dòng usb0 trong /mnt vẫn giữ icon=${stillOrange}, pale=${isPale} (P.drives() không vẽ lại bảng /mnt)`);
    }
  } finally {
    if (fs.existsSync(off) && !fs.existsSync(usb)) fs.renameSync(off, usb);
  }
});

/* 7. Kiểm tra rò rỉ PIN / mã tài khoản ra localStorage, sessionStorage, URL hoặc page.log */
await test('Bảo mật dữ liệu: PIN và mã tài khoản không lọt ra localStorage, sessionStorage, URL hay PAGE_LOG', async p => {
  const logs = [];
  await p.route('**/api', async r => {
    const b = r.request().postData() || '';
    if (b.startsWith('PAGE_LOG')) { logs.push(b); return r.fulfill({ contentType: 'text/plain', body: 'OK\n' }); }
    if (b.startsWith('REMOTEPLAY')) return r.fulfill({ contentType: 'text/plain', body: 'OK\tsupported=1\ton=1\tallowed=1\tuid=1a2b3c4d\taccount=4f1c0a77d2e6b913\tdevices=0\tsession=-1\tstate=waiting\tpin=98765432\tleft=290\n' });
    return r.fallback();
  });
  await p.goto(url + '?page=account');
  await p.locator('#p-account .grp >> nth=0 >> .row >> nth=0').click();
  await wait(300);
  await p.keyboard.press('Escape');
  await p.goto(url + '?page=remote');
  await p.locator('#p-remote .pinw').waitFor();
  await wait(300);
  const leaked = await p.evaluate(() => {
    const all = [location.href, JSON.stringify(localStorage), JSON.stringify(sessionStorage)].join(' ');
    return ['98765432', '4f1c0a77d2e6b913', 'E7nm0ncKHE8=', '5700442738099927315'].filter(s => all.includes(s));
  });
  const logLeaked = logs.filter(l => /98765432|4f1c0a77d2e6b913|E7nm0ncKHE8=|5700442738099927315/.test(l));
  if (leaked.length || logLeaked.length) {
    throw new Error('lọt thông tin nhạy cảm: ' + JSON.stringify({ leaked, logLeaked }));
  }
});

/* 8. Kiểm tra nhanh bản xem thử demo.html (tất cả màn hình mới không lỗi JS) */
if (demoPath && fs.existsSync(demoPath)) {
  await test('demo.html: chạy đủ các màn hình mới (Tài khoản, Remote Play, Game/Ứng dụng, Dump, Tệp /mnt) không lỗi JS', async (p, errs) => {
    await p.goto('file://' + demoPath);
    await p.locator('.home').waitFor();
    await wait(500);
    await p.locator('.apps .app >> nth=0').click();
    await p.locator('#p-account .grp').first().waitFor();
    await p.locator('#p-account .grp >> nth=0 >> .row >> nth=0').click();
    await p.locator('.panel.ids').waitFor();
    await p.keyboard.press('Escape');
    await p.locator('.pill button:nth-of-type(1)').click();
    await p.locator('.apps .app >> nth=1').click();
    await p.locator('#p-remote .rpw .pri').click();
    await p.locator('#p-remote .pinw').waitFor();
    await p.locator('.pill button:nth-of-type(3)').click();
    await p.locator('#p-games .vi .game').first().waitFor();
    await p.locator('#p-games .vi .game:has-text("Ember Line")').click();
    await p.locator('.panel.gs .row:has-text("Dump game")').click();
    await p.locator('.panel.dump .pickd').first().waitFor();
    await p.keyboard.press('Escape');
    await p.keyboard.press('Escape');
    await p.locator('.pill button:nth-of-type(5)').click();
    await p.locator('#p-files .crumbs .rnd >> nth=1').click();
    await p.locator('#p-files .fr:has-text("mnt") .row').click();
    await p.locator('#p-files .fr:has-text("usb0")').waitFor();
    if (errs.length) throw new Error('pageerror trên demo.html: ' + errs.join('; '));
  });
}

await browser.close();
console.log(`\nTổng kết audit_bugs: ${passed}/${passed + failed} đạt`);
if (findings.length) console.log('Lỗi xác nhận được:\n - ' + findings.join('\n - '));
process.exit(failed ? 1 : 0);
