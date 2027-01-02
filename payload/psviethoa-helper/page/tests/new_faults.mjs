/* Thử lỗi mạng giữa chừng, helper khởi động lại, và helper trả lỗi cho từng lệnh mới
 * (GAME_SOURCE, UNINSTALL, DUMP_*, ACCOUNT, REMOTEPLAY, SIGNIN): câu báo dễ hiểu, không kẹt, không trắng trang.
 *
 *   PLAYWRIGHT_BROWSERS_PATH=... node page/tests/new_faults.mjs http://127.0.0.1:21673/
 *
 * SPDX-License-Identifier: GPL-3.0-or-later */
import { createRequire } from 'module';
import { pathToFileURL } from 'url';

const require = createRequire(process.cwd() + '/x.js');
const { webkit } = await import(pathToFileURL(require.resolve('playwright')).href).then(m => m.default || m);

const [, , url = 'http://127.0.0.1:21673/'] = process.argv;
const wait = ms => new Promise(r => setTimeout(r, ms));
const browser = await webkit.launch({ headless: true });

let passed = 0, failed = 0;
const findings = [];

const until = async (fn, why, ms = 9000) => {
  for (const end = Date.now() + ms; Date.now() < end;) {
    if (await fn()) return;
    await wait(70);
  }
  throw new Error('hết giờ chờ: ' + why);
};

/* Kiểm tra câu báo lỗi dễ hiểu: không rỗng, không chứa tên khoá page.err.*, không undefined / [object */
function assertClearVietnamese(text, label) {
  const s = (text || '').trim();
  if (!s) throw new Error(label + ': không thấy câu thông báo nào');
  if (/page\.(err|rp|sign|un|dump)\.|undefined|\[object|NaN/.test(s)) {
    throw new Error(`${label}: câu lỗi thô hoặc hỏng: "${s}"`);
  }
}

async function withPage(name, fn) {
  const ctx = await browser.newContext({ viewport: { width: 1540, height: 800 }, locale: 'vi' });
  await ctx.addInitScript(() => { localStorage.setItem('psvh.lang', '"vi"'); });
  const p = await ctx.newPage();
  p.setDefaultTimeout(5000);
  const errors = [];
  p.on('pageerror', e => errors.push(e.message));
  try {
    await fn(p);
    /* Không được trắng trang và không có pageerror */
    const bodyText = await p.evaluate(() => (document.getElementById('app') || document.body).innerText.trim());
    if (!bodyText) throw new Error('trang bị trắng');
    if (errors.length) throw new Error('lỗi JS: ' + errors.join('; '));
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

const errReply = (code, detail = '', extra = '') => ({
  contentType: 'text/plain; charset=utf-8',
  body: `ERR\terror=${code}\tdetail=${detail}${extra ? '\t' + extra : ''}\n`
});

/* 1. GAME_SOURCE trả các lỗi khác nhau */
for (const [code, detail] of [['missing', '/user/app/PPSA90001'], ['not_here', ''], ['other', 'boom']]) {
  await withPage(`GAME_SOURCE lỗi ${code}: báo câu dễ hiểu, không kẹt`, async p => {
    await p.route('**/api', r => (r.request().postData() || '').startsWith('GAME_SOURCE') ? r.fulfill(errReply(code, detail)) : r.fallback());
    await p.goto(url + '?page=games');
    await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
    await p.locator('.panel.gs .danger').click();
    await until(() => p.locator('.toast.up').count(), 'hiện toast lỗi GAME_SOURCE');
    assertClearVietnamese(await p.locator('.toast.up').innerText(), 'GAME_SOURCE ' + code);
    if (await p.locator('.panel.gs .danger.busy').count()) throw new Error('nút bị kẹt trạng thái busy');
  });
}

/* 1b. GAME_SOURCE báo game đang chạy (running=1) */
await withPage('GAME_SOURCE running=1: báo đóng game trước, không mở hộp gỡ', async p => {
  await p.route('**/api', r => (r.request().postData() || '').startsWith('GAME_SOURCE')
    ? r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\trunning=1\torigin=package\tmade=fake\n' }) : r.fallback());
  await p.goto(url + '?page=games');
  await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
  await p.locator('.panel.gs .danger').click();
  await until(() => p.locator('.toast.up').count(), 'toast game đang chạy');
  const t = await p.locator('.toast.up').innerText();
  if (!/đang chạy/.test(t)) throw new Error('sai câu báo: ' + t);
  if (await p.locator('.sheet.up').count() !== 1) throw new Error('không được mở hộp xác nhận gỡ');
});

/* 2. UNINSTALL trả lỗi */
for (const [code, detail, extra] of [['running', 'PPSA90001', ''], ['not_installed', '', ''], ['game_in_use', 'busy', ''], ['sony', '', 'code=80A30004']]) {
  await withPage(`UNINSTALL lỗi ${code}: báo rõ, không kẹt, bảng vẫn dùng được`, async p => {
    await p.route('**/api', r => (r.request().postData() || '').startsWith('UNINSTALL') ? r.fulfill(errReply(code, detail, extra)) : r.fallback());
    await p.goto(url + '?page=games');
    await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
    await p.locator('.panel.gs .danger').click();
    await p.locator('.sheet.up footer .red').click();
    await until(() => p.locator('.toast.up.bad').count(), 'toast lỗi UNINSTALL');
    assertClearVietnamese(await p.locator('.toast.up').innerText(), 'UNINSTALL ' + code);
    /* Bảng game vẫn còn, bấm lại được */
    if (await p.locator('.panel.gs').count() !== 1) throw new Error('bảng game bị mất');
  });
}

/* 3. DUMP_CHECK trả lỗi & DUMP_START trả lỗi */
for (const code of ['no_package', 'no_drive', 'ps5_only', 'unsupported']) {
  await withPage(`DUMP_CHECK lỗi ${code}: hiện dòng lỗi đỏ trong bảng Dump, nút Bắt đầu vẫn khoá`, async p => {
    await p.route('**/api', r => (r.request().postData() || '').startsWith('DUMP_CHECK') ? r.fulfill(errReply(code)) : r.fallback());
    await p.goto(url + '?page=games');
    await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
    await p.locator('.panel.gs .row:has-text("Dump game")').click();
    await until(() => p.locator('.panel.dump .note.bad').count(), 'dòng lỗi đỏ trong bảng Dump');
    assertClearVietnamese(await p.locator('.panel.dump .note.bad').innerText(), 'DUMP_CHECK ' + code);
    if (!(await p.locator('.panel.dump footer .pri').isDisabled())) throw new Error('nút Bắt đầu phải bị khoá khi DUMP_CHECK lỗi');
  });
}

for (const [code, detail] of [['other_running', 'Chrome Alley'], ['dump_busy', ''], ['no_drive', ''], ['no_space', '1000000']]) {
  await withPage(`DUMP_START lỗi ${code}: báo rõ, không kẹt busy`, async p => {
    await p.route('**/api', r => (r.request().postData() || '').startsWith('DUMP_START') ? r.fulfill(errReply(code, detail)) : r.fallback());
    await p.goto(url + '?page=games');
    await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
    await p.locator('.panel.gs .row:has-text("Dump game")').click();
    await until(() => p.locator('.panel.dump footer .pri:not([disabled])').count(), 'nút Bắt đầu sẵn sàng');
    await p.locator('.panel.dump footer .pri').click();
    await until(() => p.locator('.toast.up.bad').count(), 'toast lỗi DUMP_START');
    assertClearVietnamese(await p.locator('.toast.up').innerText(), 'DUMP_START ' + code);
    if (await p.locator('.panel.dump footer .pri.busy').count()) throw new Error('nút Bắt đầu bị kẹt busy');
  });
}

/* 4. DUMP_STATUS trả failed (no_space, game_closed) và DUMP_CANCEL lỗi */
await withPage('DUMP_STATUS lỗi no_space: báo cần thêm bao nhiêu trong "Đang làm"', async p => {
  let started = false;
  await p.route('**/api', r => {
    const b = r.request().postData() || '';
    if (b.startsWith('DUMP_START')) { started = true; return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tid=1\tpath=/mnt/usb0/psviethoa-dump/PPSA90001-app\n' }); }
    if (b.startsWith('DUMP_STATUS')) {
      return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: started
        ? 'OK\tstate=failed\ttitle=PPSA90001\tphase=copying\tbytes=100\ttotal_bytes=5000000000\tfiles=1\ttotal_files=10\terror=no_space\tdetail=5000000000 1000000000\n'
        : 'OK\tstate=none\n' });
    }
    return r.fallback();
  });
  await p.goto(url + '?page=games');
  await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
  await p.locator('.panel.gs .row:has-text("Dump game")').click();
  await until(() => p.locator('.panel.dump footer .pri:not([disabled])').count(), 'nút Bắt đầu');
  await p.locator('.panel.dump footer .pri').click();
  await until(() => p.locator('.sheet.up .job-row .s.bad').count(), 'dòng lỗi thiếu dung lượng');
  const txt = await p.locator('.sheet.up .job-row .s.bad').innerText();
  assertClearVietnamese(txt, 'DUMP_STATUS no_space');
  if (!/cần thêm/.test(txt)) throw new Error('không nói cần thêm bao nhiêu: ' + txt);
});

await withPage('DUMP_CANCEL lỗi (khác no_dump): báo rõ, không kẹt busy', async p => {
  await p.route('**/api', r => {
    const b = r.request().postData() || '';
    if (b.startsWith('DUMP_START')) return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tid=1\tpath=/mnt/usb0/psviethoa-dump/PPSA90001-app\n' });
    if (b.startsWith('DUMP_STATUS')) return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tstate=running\ttitle=PPSA90001\tphase=copying\tbytes=50000000\ttotal_bytes=200000000\tfiles=5\ttotal_files=20\n' });
    if (b.startsWith('DUMP_CANCEL')) return r.fulfill(errReply('io', 'disk busy'));
    return r.fallback();
  });
  await p.goto(url + '?page=games');
  await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
  await p.locator('.panel.gs .row:has-text("Dump game")').click();
  await until(() => p.locator('.panel.dump footer .pri:not([disabled])').count(), 'nút Bắt đầu');
  await p.locator('.panel.dump footer .pri').click();
  await until(() => p.locator('.sheet.up .job-row .btn').count(), 'nút Dừng dump');
  await p.locator('.sheet.up .job-row .btn').click();
  await p.locator('.sheet.up footer .red').click();
  await until(() => p.locator('.toast.up.bad').count(), 'toast lỗi DUMP_CANCEL');
  assertClearVietnamese(await p.locator('.toast.up').innerText(), 'DUMP_CANCEL io');
  if (await p.locator('.sheet.up .job-row .btn.busy').count()) throw new Error('nút Dừng bị kẹt busy');
});

/* 5. Helper khởi động lại giữa lúc đang Dump (HELLO trả pid khác) */
await withPage('Helper khởi động lại giữa lúc đang Dump: dừng việc cũ, báo "Helper đã khởi động lại"', async p => {
  let pid = 1001;
  await p.route('**/api', r => {
    const b = r.request().postData() || '';
    if (b.startsWith('HELLO')) return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: `OK\tname=psviethoa-helper\tversion=1.0.0\tprotocol=1\tpid=${pid}\tfw=10.20\tbuild=test1\n` });
    if (b.startsWith('DUMP_START')) return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tid=1\tpath=/mnt/usb0/psviethoa-dump/PPSA90001-app\n' });
    if (b.startsWith('DUMP_STATUS')) {
      return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: pid === 1001
        ? 'OK\tstate=running\ttitle=PPSA90001\tphase=copying\tbytes=50000000\ttotal_bytes=200000000\tfiles=5\ttotal_files=20\n'
        : 'OK\tstate=none\n' });
    }
    return r.fallback();
  });
  await p.goto(url + '?page=games');
  await p.locator('#p-games .vi .game:has-text("Hollow Coast")').click();
  await p.locator('.panel.gs .row:has-text("Dump game")').click();
  await until(() => p.locator('.panel.dump footer .pri:not([disabled])').count(), 'nút Bắt đầu');
  await p.locator('.panel.dump footer .pri').click();
  await until(() => p.locator('.sheet.up .job-row').count(), 'đang dump');
  /* Đổi pid giả lập helper khởi động lại */
  pid = 2002;
  await until(async () => /khởi động lại/.test(await p.locator('.sheet.up .job-row').innerText()), 'báo helper khởi động lại', 10000);
});

/* 6. ACCOUNT trả lỗi */
for (const [code, detail] of [['bad_account', ''], ['same_name', 'PSVIETHOA'], ['no_account', ''], ['no_user', '1a2b3c4d']]) {
  await withPage(`ACCOUNT lỗi ${code}: báo câu dễ hiểu, không trắng trang`, async p => {
    await p.route('**/api', r => (r.request().postData() || '').startsWith('ACCOUNT') ? r.fulfill(errReply(code, detail)) : r.fallback());
    await p.goto(url + '?page=account');
    await p.locator('#p-account .grp >> nth=0 >> .row >> nth=0').click();
    await p.locator('.panel.ids .row:has-text("Đặt mã tài khoản")').click();
    await p.locator('.sheet.up input').fill('1122334455667788');
    await p.locator('.sheet.up').last().locator('footer .pri').click();
    await p.locator('.sheet.up').last().locator('footer .red').click();
    await until(() => p.locator('.toast.up.bad').count(), 'toast lỗi ACCOUNT');
    assertClearVietnamese(await p.locator('.toast.up').innerText(), 'ACCOUNT ' + code);
  });
}

/* 7. REMOTEPLAY trả lỗi lệnh và các trạng thái lỗi ghép */
for (const [code, detail] of [['remote_off', ''], ['remote_no_account', ''], ['remote_in_use', ''], ['remote_pin', '0x80fc0001'], ['remote_switch', '0x80fc0002'], ['unsupported', '']]) {
  await withPage(`REMOTEPLAY lệnh pin lỗi ${code}: báo câu dễ hiểu, không kẹt busy`, async p => {
    await p.route('**/api', r => {
      const b = r.request().postData() || '';
      if (b === 'REMOTEPLAY\n') return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tsupported=1\ton=1\tallowed=1\tuid=1a2b3c4d\taccount=4f1c0a77d2e6b913\tdevices=0\tsession=-1\tstate=idle\n' });
      if (b.startsWith('REMOTEPLAY\t')) return r.fulfill(errReply(code, detail));
      return r.fallback();
    });
    await p.goto(url + '?page=remote');
    await p.locator('#p-remote .rpw .pri').click();
    await until(() => p.locator('.toast.up.bad').count(), 'toast lỗi REMOTEPLAY');
    assertClearVietnamese(await p.locator('.toast.up').innerText(), 'REMOTEPLAY ' + code);
    if (await p.locator('#p-remote .rpw .pri.busy').count()) throw new Error('nút Tạo mã PIN bị kẹt busy');
  });
}

for (const [st, why, expectRe] of [
  ['failed', 'pin', /Sai mã PIN/],
  ['failed', 'account', /Sai mã tài khoản/],
  ['failed', 'network', /Đứt kết nối/],
  ['failed', 'stopped', /đã dừng/],
  ['failed', '0xdeadbeef', /0xdeadbeef/],
  ['expired', '', /hết hạn/],
]) {
  await withPage(`REMOTEPLAY trạng thái ${st}/${why || '-'}: hiện thông báo dễ hiểu`, async p => {
    await p.route('**/api', r => (r.request().postData() || '').startsWith('REMOTEPLAY')
      ? r.fulfill({ contentType: 'text/plain; charset=utf-8', body: `OK\tsupported=1\ton=1\tallowed=1\tuid=1a2b3c4d\taccount=4f1c0a77d2e6b913\tdevices=0\tsession=-1\tstate=${st}\twhy=${why}\n` }) : r.fallback());
    await p.goto(url + '?page=remote');
    await until(async () => expectRe.test(await p.locator('#p-remote .rpw').innerText()), 'thông báo ' + st + '/' + why);
  });
}

/* 8. SIGNIN trả các lỗi + lỗi tải tệp phiên từ GitHub */
for (const [code, detail] of [['signin_no_account', ''], ['signin_already', ''], ['signin_backup', ''], ['signin_failed', '0x800d'], ['signin_file', ''], ['signin_partly', 'reg1']]) {
  await withPage(`SIGNIN on lỗi ${code}: báo câu dễ hiểu, không kẹt busy`, async p => {
    await p.route('**/api', r => {
      const b = r.request().postData() || '';
      if (b.startsWith('SIGNIN\t') && b.includes('\ton')) return r.fulfill(errReply(code, detail));
      if (b.startsWith('SIGNIN\t')) return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tstate=none\tuid=1a2b3c4d\tbackup=0\tlinked=0\tundone=0\n' });
      return r.fallback();
    });
    await p.goto(url + '?page=account');
    await p.locator('#p-account .grp >> nth=0 >> .row >> nth=1').click();
    await p.locator('.panel.sign footer .pri').click();
    await until(() => p.locator('.toast.up.bad').count(), 'toast lỗi SIGNIN');
    assertClearVietnamese(await p.locator('.toast.up').innerText(), 'SIGNIN ' + code);
    if (await p.locator('.panel.sign footer .pri.busy').count()) throw new Error('nút Đăng nhập giả bị kẹt busy');
  });
}

await withPage('SIGNIN signin_no_session + đứt mạng GitHub: báo không tải được tệp phiên', async p => {
  await p.route('**/api', r => {
    const b = r.request().postData() || '';
    if (b.startsWith('SIGNIN\t') && b.includes('\ton')) return r.fulfill(errReply('signin_no_session'));
    if (b.startsWith('SIGNIN\t')) return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tstate=none\tuid=1a2b3c4d\tbackup=0\tlinked=0\tundone=0\n' });
    return r.fallback();
  });
  await p.route(/raw\.githubusercontent\.com/, r => r.abort('failed'));
  await p.goto(url + '?page=account');
  await p.locator('#p-account .grp >> nth=0 >> .row >> nth=1').click();
  await p.locator('.panel.sign footer .pri').click();
  await until(() => p.locator('.toast.up.bad').count(), 'toast lỗi tải GitHub');
  const txt = await p.locator('.toast.up').innerText();
  assertClearVietnamese(txt, 'SIGNIN github fail');
  if (!/Không tải được/.test(txt)) throw new Error('câu lỗi chưa rõ: ' + txt);
});

await withPage('SIGNIN undo lỗi signin_no_backup: báo rõ, không kẹt', async p => {
  await p.route('**/api', r => {
    const b = r.request().postData() || '';
    if (b.startsWith('SIGNIN\t') && b.includes('\tundo')) return r.fulfill(errReply('signin_no_backup'));
    if (b.startsWith('SIGNIN\t')) return r.fulfill({ contentType: 'text/plain; charset=utf-8', body: 'OK\tstate=on\tuid=1a2b3c4d\tbackup=1\tlinked=0\tundone=0\n' });
    return r.fallback();
  });
  await p.goto(url + '?page=account');
  await p.locator('#p-account .grp >> nth=0 >> .row >> nth=1').click();
  await p.locator('.panel.sign footer .btn:has-text("Hoàn tác")').click();
  await p.locator('.sheet.up').last().locator('footer .pri').click();
  await until(() => p.locator('.toast.up.bad').count(), 'toast lỗi signin_no_backup');
  assertClearVietnamese(await p.locator('.toast.up').innerText(), 'SIGNIN undo');
});

/* 9. Mất mạng giữa chừng (abort mọi /api) trên các màn hình mới -> hiện .gone.up, có mạng lại -> tự hồi phục */
await withPage('Mất mạng giữa chừng ở Remote Play rồi có mạng lại: hiện màn hình mất helper và tự hồi phục', async p => {
  let down = false;
  await p.route('**/api', r => down ? r.abort('failed') : r.fallback());
  await p.goto(url + '?page=remote');
  await until(() => p.locator('#p-remote .rpw').count(), 'vào Remote Play');
  down = true;
  await p.locator('#p-remote .rpw .pri').click();
  await until(() => p.locator('.gone.up').count(), 'hiện màn hình Helper không trả lời', 10000);
  down = false;
  await until(async () => await p.locator('.gone').count() === 0, 'tự hồi phục khi mạng trở lại', 12000);
  await until(() => p.locator('#p-remote .rpw').count(), 'Remote Play dùng tiếp được');
});

await browser.close();
console.log(`\nTổng kết new_faults: ${passed}/${passed + failed} đạt`);
if (findings.length) console.log('Chi tiết lỗi:\n - ' + findings.join('\n - '));
process.exit(failed ? 1 : 0);
