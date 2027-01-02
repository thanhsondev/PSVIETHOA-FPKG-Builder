/* Bản xem thử: một PS5 bằng dữ liệu mẫu, nằm ngay trong trang. Trả lời đúng dạng của helper nên trang chạy y như thật, không gửi yêu cầu nào ra ngoài.
 * build.py --demo ghép tệp này vào build/page/demo.html. Tên game và bìa đều tự đặt, tự vẽ. SPDX-License-Identifier: GPL-3.0-or-later */
(function () {
  var GB = 1073741824, MB = 1048576, NOW = Math.floor(Date.now() / 1000), H = 3600, away = 0, seq = 0;
  var S = { running: 'PPSA01234', since: Date.now() - 4320000, fan: 72, own: 72, lan: 0, tile: 1, boot: Date.now() - 71000000, paused: { PPSA02110: 1 } };

  var GAMES = [ /* mã, tên, bản, GB game, GB update, DLC, cài mấy giờ trước, ổ */
    ['PPSA01234', 'Astro Garden', '01.004.000', 41.2, 3.1, 2, 5], ['PPSA02110', 'Hollow Coast', '01.012.000', 58.7, 6.4, 0, 26], ['PPSA03381', 'Chrome Alley', '01.002.000', 73.4, 0, 1, 50, '/mnt/ext1'],
    ['PPSA04120', 'Lantern Marsh', '01.000.000', 21.9, 0, 0, 80], ['PPSA05530', 'Copper Canyon', '01.031.000', 96.3, 12.8, 1, 130, '/mnt/ext1'], ['PPSA06612', 'Night Ferry', '01.000.000', 33.6, 0, 0, 200],
    ['CUSA07714', 'Iron Orchard', '01.50', 23.1, 1.9, 0, 300], ['PPSA08205', 'Quiet Harbour', '01.007.000', 39.9, .6, 0, 420], ['PPSA10458', 'Neon Parish', '02.003.000', 62, 8.8, 0, 900, '/mnt/ext1'],
    ['PPSA12670', 'Ember Line', '01.110.000', 88.2, 21.5, 3, 1300, '/mnt/ext1'], ['PPSA14892', 'Orbit Nine', '01.000.000', 5.2, 0, 0, 1800], ['PPSA15903', 'Salt Runner', '01.006.000', 27.7, 1.1, 0, 2100]
  ].map(function (g) { return { id: g[0], name: g[1], version: g[2], base: g[3] * GB, patch: g[4] * GB, dlc: g[5], at: NOW - g[6] * H, root: g[7] || '' }; });
  /* Một game chạy từ thư mục, một bản gốc, hai ứng dụng: để xem hộp thoại gỡ nói gì với từng loại. */
  GAMES.forEach(function (g) { g.origin = 'package'; g.made = g.id[0] === 'C' ? '' : g.id === 'PPSA12670' ? 'retail' : 'fake'; g.game = 1; });
  GAMES.push({ id: 'PPSA16004', name: 'Velvet Reef', version: '01.002.000', base: 34.1 * GB, patch: 0, dlc: 0, at: NOW - 30 * H, root: '/mnt/ext1', origin: 'folder', folder: '/mnt/ext1/games/Velvet Reef', game: 1 },
    { id: 'PPSA00444', name: 'StreamBox', version: '03.010.000', base: .2 * GB, patch: 0, dlc: 0, at: NOW - 2400 * H, root: '', origin: 'package', made: 'retail', game: 0 }, { id: 'PLDM00001', name: 'Payload Manager', version: '', base: 0, patch: 0, dlc: 0, at: NOW - 2000 * H, root: '', origin: 'web', game: 0 });
  var USERS = [{ uid: '1a2b3c4d', name: 'Sơn', account: '4f1c0a77d2e6b913', front: 1, sign: 'none' }, { uid: '2b3c4d5e', name: 'Player 2', account: 'c81b40aa97d3115e', front: 0, sign: 'on' }, { uid: '3c4d5e6f', name: 'Guest', account: '0000000000000000', front: 0, sign: 'none' }];
  var RP = { on: 1, state: 'idle', pin: '', until: 0, why: '', session: -1 }, dumpRun = null;
  function person(uid) { var u = USERS.filter(function (x) { return x.uid === uid; })[0]; if (!u) throw ['no_user', uid]; return u; }
  function signState(u) { return lines([], { state: u.sign, uid: u.uid, backup: u.sign === 'on' || u.sign === 'restart' && !u.undone ? 1 : 0, linked: 0, undone: u.undone ? 1 : 0 }); }
  function remote() {
    var left = Math.round((RP.until - Date.now()) / 1000), u = USERS[0], failed = /pin=(\w+)/.exec(location.hash);
    if (RP.state === 'waiting' && left <= 0) { RP.state = 'expired'; RP.pin = ''; }
    if (RP.state === 'waiting' && failed && left < 297) { RP.state = failed[1] === 'paired' ? 'paired' : 'failed'; RP.why = failed[1]; RP.pin = ''; }
    return lines([], { supported: 1, on: RP.on, allowed: RP.on, uid: u.uid, account: u.account, devices: 0, session: RP.session, state: RP.state, pin: RP.pin || undefined, left: RP.state === 'waiting' ? left : undefined, why: RP.state === 'failed' ? RP.why : undefined });
  }
  function dumpState() {
    var d = dumpRun;
    if (!d) return lines([], { state: 'none' });
    var s = (Date.now() - d.start) / 1000, total = d.total;
    if (d.state === 'running') { d.bytes = s < 3 ? 0 : Math.min(total, (s - 3) * total / 22); if (d.bytes >= total) d.state = 'done'; }
    return lines([], { state: d.state === 'running' && s < 2 ? 'starting' : d.state === 'running' && s < 3 ? 'counting' : d.state, id: 1, title: d.title, phase: s < 2 ? 'starting' : s < 3 ? 'counting' : d.bytes > total * .9 ? 'decrypting' : 'copying', current: '', files: Math.round(1834 * d.bytes / total), total_files: 1834, bytes: Math.round(d.bytes), total_bytes: s < 3 ? 0 : Math.round(total), kept_bytes: 0, elapsed: Math.round(s), lite: 0, plain: d.fake ? 12 : 0, locked: d.fake ? 0 : 12, path: d.path, decrypted: d.fake ? 0 : d.decrypt ? 12 : 0, decrypt_failed: 0, decrypt_skipped: 0, missing: 0, missing_bytes: 0, source_bytes: 0 });
  }
  function game(id) { return GAMES.filter(function (g) { return g.id === id; })[0]; }

  var CHEATS = {}, FILES = {};
  function cheats(id, made, list) {
    var file = '/data/psviethoa/helper/cheats/json/' + id + '_' + made + '.json';
    (FILES[id] = FILES[id] || []).push({ file: file, made: made });
    CHEATS[id] = (CHEATS[id] || []).concat(list.map(function (c) { return { id: ('000000000000000' + (++seq + 4096).toString(16)).slice(-16), name: c[0], hint: c[1] || '', once: !!c[2], file: file, made: made, on: 0, auto: 0 }; }));
  }
  cheats('PPSA01234', '01.004.000', [['Infinite Health'], ['Infinite Water', 'Watering can never runs dry'], ['Max Seeds', 'Open the seed bag once after switching it on'], ['Fast Growth'], ['Fly Through the Greenhouse'], ['Freeze Time of Day', 'The clock stands still, day and night'], ['60 FPS'],
    ['Unlock All Planets', 'Save before you use it. It cannot be taken back in the same run', 1], ['Add 10,000 Stardust', '', 1], ['One Hit Harvest'], ['No Weeds'], ['Super Jump']]);
  cheats('PPSA01234', '01.003.000', [['Infinite Health'], ['Max Seeds']]);
  cheats('PPSA02110', '01.012.000', [['Infinite Stamina'], ['Infinite Arrows'], ['Calm Sea', 'No storms while sailing']]);
  cheats('PPSA05530', '01.031.000', [['Infinite Ammo'], ['No Reload'], ['Slow Motion']]);
  cheats('PPSA10458', '02.003.000', [['Infinite Neon'], ['Invisible to Guards'], ['Unlimited Grapple']]);
  cheats('CUSA07714', '01.50', [['Infinite Apples'], ['Walk Through Walls']]);
  cheats('PPSA03381', '01.000.000', [['Infinite Money'], ['No Police']]);
  CHEATS.PPSA01234[0].on = CHEATS.PPSA01234[0].auto = CHEATS.PPSA01234[1].on = CHEATS.PPSA01234[6].on = CHEATS.PPSA01234[6].auto = 1;

  /* ── Ổ đĩa ── */
  function dir(kids, at) { return { dir: 1, kids: kids || {}, at: at || NOW - 40 * H }; }
  function file(bytes, at) { return { size: bytes, at: at || NOW - 60 * H }; }
  var PK = {}, disk = dir({
    data: dir({ homebrew: dir({ 'itemzflow.elf': file(6 * MB), 'readme.txt': file(900) }), payloads: dir({ 'kstuff.elf': file(412 * 1024), 'ftpsrv.elf': file(188 * 1024) }), pkg: dir({ 'Meridian Drift.pkg': file(11.8 * GB, NOW - 3 * H) }), games: dir({}), psviethoa: dir({ helper: dir({}) }) }),
    user: dir({ app: dir({}), addcont: dir({}) }),
    mnt: dir({
      disc: dir({}), ext0: dir({}), usb1: dir({}), usb2: dir({}), usb3: dir({}),
      ext1: dir({ pkg: dir({ 'CUSA21044 - Juniper Falls.pkg': file(6.2 * GB, NOW - 9 * H) }), games: dir({ 'Velvet Reef': dir({ 'eboot.bin': file(96 * MB), data: dir({ 'world.pak': file(33.9 * GB) }), sce_sys: dir({ 'param.json': file(4200) }) }) }), Movies: dir({ 'Holiday in Da Lat.mp4': file(4.1 * GB), 'New Year.mp4': file(2.6 * GB) }), user: dir({ app: dir({}), addcont: dir({}) }) }),
      usb0: dir({ PKG: dir({ 'PPSA20501-Tidebound.pkg': file(8.4 * GB, NOW - 2 * H), 'PPSA20501-Tidebound-A0100-V0103.pkg': file(1.1 * GB, NOW - 2 * H), 'PPSA20501-Tidebound-DLC-Soundtrack.pkg': file(.4 * GB, NOW - 2 * H), 'PPSA03381-Chrome Alley-A0100-V0112.pkg': file(1.4 * GB, NOW - 30 * H) }),
        payloads: dir({ 'etaHEN-2.1b.bin': file(3 * MB), 'shadowmountplus.elf': file(640 * 1024) }), Trailers: dir({ 'launch.mp4': file(412 * MB), 'teaser.mp4': file(96 * MB) }), Photos: dir({ 'beach.jpg': file(5 * MB), 'birthday.jpg': file(4 * MB), 'family.jpg': file(6 * MB) }), cheats: dir({ 'PPSA06612_01.000.000.json': file(2200) }), 'notes.txt': file(2400) })
    })
  });
  function pkg(path, kind, id, name, version, label) { PK[path] = { kind: kind, title: id, name: name, version: version, label: label || '' }; }
  pkg('/data/pkg/Meridian Drift.pkg', 'app', 'PPSA22077', 'Meridian Drift', '01.000.000');
  pkg('/mnt/ext1/pkg/CUSA21044 - Juniper Falls.pkg', 'app', 'CUSA21044', 'Juniper Falls: Deluxe Edition', '01.00');
  pkg('/mnt/usb0/PKG/PPSA20501-Tidebound.pkg', 'app', 'PPSA20501', 'Tidebound', '01.000.000');
  pkg('/mnt/usb0/PKG/PPSA20501-Tidebound-A0100-V0103.pkg', 'patch', 'PPSA20501', 'Tidebound', '01.003.000');
  pkg('/mnt/usb0/PKG/PPSA20501-Tidebound-DLC-Soundtrack.pkg', 'addon', 'PPSA20501', 'Tidebound: Soundtrack', '01.000.000', 'SOUNDTRACK000001');
  pkg('/mnt/usb0/PKG/PPSA03381-Chrome Alley-A0100-V0112.pkg', 'patch', 'PPSA03381', 'Chrome Alley', '01.012.000');

  var VOL = [{ path: '/user', kind: 'internal', total: 667.2 * GB, free: 214.6 * GB }, { path: '/mnt/ext1', kind: 'm2', total: 1907.7 * GB, free: 1102.3 * GB }, { path: '/mnt/usb0', kind: 'usb', total: 465.7 * GB, free: 88.1 * GB }];
  function volume(path) { return VOL.filter(function (v) { return path.indexOf(v.path + '/') === 0; })[0] || VOL[0]; }
  function at(path) { return path.split('/').filter(Boolean).reduce(function (n, k) { return n && n.dir ? n.kids[k] : undefined; }, disk); }
  function need(path) { var n = at(path); if (!n) throw ['missing', path]; return n; }
  function weigh(n) { return n.dir ? Object.keys(n.kids).reduce(function (s, k) { return s + weigh(n.kids[k]); }, 0) : n.size; }
  function number(n) { return n.dir ? Object.keys(n.kids).reduce(function (s, k) { return s + number(n.kids[k]); }, 0) : 1; }
  function put(path, n) { need(parent(path)).kids[fileName(path)] = n; }
  function take(path) { delete need(parent(path)).kids[fileName(path)]; }
  function twin(n) { if (!n.dir) return { size: n.size, at: n.at }; var o = dir({}, n.at); for (var k in n.kids) o.kids[k] = twin(n.kids[k]); return o; }
  function walk(path, n, each) { each(path, n); if (n.dir) for (var k in n.kids) walk(join(path, k), n.kids[k], each); }

  var SAVES = [['PPSA02110', 'Hollow Coast', 12, 3], ['PPSA01234', 'Astro Garden', 29, 1], ['PPSA05530', 'Copper Canyon', 63, 60], ['PPSA03381', 'Chrome Alley', 46, 41], ['CUSA07714', 'Iron Orchard', 97, 98], ['PPSA08205', 'Quiet Harbour', 114, 117], ['PPSA10458', 'Neon Parish', 38, 136]].map(function (s) {
    return { uid: '1a2b3c4d', kind: s[0][0] === 'C' ? 'ps4' : 'ps5', title: s[0], name: s[1], path: '/user/home/1a2b3c4d/savedata/' + s[0], size: s[2] * MB, mtime: NOW - s[3] * H, count: 1 };
  }).concat([{ uid: '2b3c4d5e', kind: 'ps5', title: 'PPSA14892', name: 'Orbit Nine', path: '/user/home/2b3c4d5e/savedata/PPSA14892', size: 9 * MB, mtime: NOW - 70 * H, count: 1 }]);
  var JUNK = [['patch', '/user/patch/PPSA09999/patch.pkg', 7.2 * GB, 1, 'PPSA09999', 'Winter Signal'], ['download', '/user/download/PPSA18136', 3.4 * GB, 1, 'PPSA18136', 'Stone Lullaby'], ['pkg', '/data/pkg/Meridian Drift.pkg', 11.8 * GB, 1], ['temp', '/data/psviethoa/helper/inbox/upload.part', 212 * MB, 1], ['system', '/mnt/usb0', 1.6 * MB, 214]];

  /* ── Việc chạy nền ── */
  var jobs = {}, installs = [];
  function advance(j) {
    if (j.state !== 'running') return;
    j.bytes = Math.min(j.total, (Date.now() - j.start) / 1000 * j.rate);
    if (j.bytes >= j.total && Date.now() - j.start > 900) { j.state = 'done'; j.end(); }
  }
  function begin2(id, kind, total, count, end) { return jobs[id] = { id: id, kind: kind, state: 'running', start: Date.now(), total: total, files: count, bytes: 0, rate: kind === 'delete' ? 1e14 : Math.max(180 * MB, total / 26), end: end }; }
  function step(i) {
    var s = (Date.now() - i.start) / 1000;
    if (i.state === 'done' || i.state === 'failed') return;
    if (s < 1.5) i.state = 'handing';
    else if (i.bytes < i.total) { i.state = 'copying'; i.bytes = Math.min(i.total, (s - 1.5) * i.rate); }
    else if (!i.full) { i.full = Date.now(); i.state = 'finishing'; }
    else if (Date.now() - i.full > 2200) {
      i.state = 'done';
      var p = i.pkg, g = game(p.title);
      if (!g) GAMES.unshift(g = { id: p.title, name: p.name, version: p.version, base: 0, patch: 0, dlc: 0, at: 0, root: '' });
      if (p.kind === 'app') g.base = i.total; else if (p.kind === 'patch') { g.patch = i.total; g.version = p.version; } else g.dlc++;
      g.at = Math.floor(Date.now() / 1000);
      VOL[0].free -= i.total;
      if (i.del) { take(i.path); volume(i.path).free += i.total; JUNK = JUNK.filter(function (x) { return x[1] !== i.path; }); }
    }
  }

  /* ── Trả lời ── */
  function line(head, o) { for (var k in o) if (o[k] !== undefined && o[k] !== null) head += '\t' + k + '=' + encode(o[k]); return head; }
  function lines(rows, o) { return [line('OK', o || {})].concat(rows).join('\n') + '\n'; }
  function entry(name, n, path) { return line('ENTRY', { path: path, name: name, type: n.dir ? 'dir' : 'file', size: n.dir ? 0 : Math.round(n.size), mtime: Math.round(n.at), mode: 511 }); }
  function cheatRow(id, c) {
    var g = game(id), fits = !g || g.version === c.made ? 1 : 0;
    return line('CHEAT', { cheat: c.id, name: c.name, hint: c.hint, kind: c.once ? 'button' : 'toggle', file: c.file, made_for: c.made, fits: fits, on: c.on, auto: c.auto, state: c.on ? 'applied' : 'off', detail: fits ? undefined : c.made + '|' + g.version, late: 0 });
  }
  function about(id) {
    var g = game(id), all = CHEATS[id] || [], sum = function (k) { return all.reduce(function (n, c) { return n + c[k]; }, 0); };
    return { title: id, name: g ? g.name : id, version: g ? g.version : '', installed: g ? 1 : 0, running: S.running === id ? 1 : 0, files: (FILES[id] || []).length, cheats: all.length, on: S.running === id ? sum('on') : 0, auto: sum('auto'), paused: S.paused[id] || 0, fits: g && (FILES[id] || []).some(function (f) { return f.made === g.version; }) ? 1 : 0, versions: (FILES[id] || []).map(function (f) { return f.made; }).join('|') };
  }
  function find(id, key) { var c = (CHEATS[id] || []).filter(function (x) { return x.id === key; })[0]; if (!c) throw ['cheat_unknown_cheat', '']; return c; }
  function run(id) { for (var k in CHEATS) CHEATS[k].forEach(function (c) { c.on = 0; }); S.running = id; S.since = Date.now(); if (id && !S.paused[id]) (CHEATS[id] || []).forEach(function (c) { if (c.auto) c.on = 1; }); }
  function roots(kind) { var out = {}; GAMES.forEach(function (g) { if (g.folder) return; var r = g.root + '/user/' + kind; (out[r] = out[r] || []).push(g); }); return out; }
  function glob(p) { return new RegExp('^' + p.replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*').replace(/\?/g, '.') + '$', 'i'); }

  var DO = {
    HELLO: function () { return lines([], { name: 'psviethoa-helper', version: '1.0.0', protocol: 1, pid: 77, fw: '10.20', build: 'demo0001' }); },
    INFO: function () {
      var s = Date.now() / 1000;
      return lines([], { fw: '10.20', model: 'CFI-7019B', uptime: Math.round((Date.now() - S.boot) / 1000), cpu_temp: Math.round(58 + Math.sin(s / 19) * 3), soc_temp: Math.round(53 + Math.sin(s / 23) * 2), fan: Math.round(33 + Math.sin(s / 17) * 3 + (S.own - S.fan) * .9), fan_target: S.fan, fan_default: S.own, running: S.running, running_name: S.running ? game(S.running).name : undefined, running_for: S.running ? Math.round((Date.now() - S.since) / 1000) : undefined, installing: 0 });
    },
    VOLUMES: function () { return lines(VOL.map(function (v) { return line('VOLUME', { path: v.path, kind: v.kind, total: Math.round(v.total), free: Math.round(v.free) }); })); },
    PROCESSES: function () { return lines([line('PROCESS', { pid: 77, name: 'psviethoa-helper', memory: 9 * MB, self: 1 }), line('PROCESS', { pid: 61, name: 'kstuff.elf', memory: 2 * MB, self: 0 }), line('PROCESS', { pid: 68, name: 'ftpsrv.elf', memory: 3 * MB, self: 0 })].concat(S.running ? [line('PROCESS', { pid: 141, name: 'eboot.bin', title: S.running, memory: 9.1 * GB, self: 0 })] : [])); },
    TITLES: function () { return lines(GAMES.map(function (g) { return line('TITLE', { id: g.id, name: g.name, version: g.version, origin: g.origin, made: g.made || undefined, game: g.game, path: g.folder || (g.origin === 'web' ? '' : g.root + '/user/app/' + g.id + '/app.pkg'), size: g.folder ? 0 : Math.round(g.base + g.patch) }); })); },
    GAME_SOURCE: function (a) { var g = game(a[1]); return g.folder ? lines([], { origin: 'folder', source: 'folder', path: g.folder, bytes: Math.round(g.base), files: 2210, partial: 0, blocked: '', other: '' }) : lines([], { origin: g.origin, made: g.made || undefined, path: g.root + '/user/app/' + g.id + '/app.pkg' }); },
    ACCOUNT: function (a) { var u = person(a[1]); u.account = a[2] === 'auto' ? '2a97c3d1508be64f' : a[2]; return lines([], { account: u.account }); },
    SIGNIN: function (a) { var u = person(a[1]); if (a[2] === 'on') { if (/^0+$/.test(u.account)) throw ['signin_no_account', '']; if (!a[3] && !S.session) throw ['signin_no_session', '']; S.session = 1; u.sign = 'restart'; u.undone = 0; } else if (a[2] === 'undo') { u.sign = 'restart'; u.undone = 1; } return signState(u); },
    REMOTEPLAY: function (a) { if (a[1] === 'on') RP.on = 1; else if (a[1] === 'off') { RP.on = 0; RP.state = 'idle'; RP.pin = ''; } else if (a[1] === 'cancel') { RP.state = 'idle'; RP.pin = ''; } else if (a[1] === 'pin') { if (!RP.on) throw ['remote_off', '']; RP.state = 'waiting'; RP.pin = '40719852'; RP.until = Date.now() + 300000; } return remote(); },
    DUMP_CHECK: function (a) { var g = game(a[1]), v = a[2] && volume(a[2] + '/'); return lines([], { fw: '10.20', decrypt: 1, open: S.running === g.id ? 1 : 0, running: S.running, app: Math.round(g.base), patch: Math.round(g.patch), addcont: Math.round(g.dlc * .42 * GB), path: a[2] ? a[2] + '/' + g.id + (g.id[0] === 'C' ? '' : '-app') : undefined, free: v ? Math.round(v.free) : undefined, found: v ? at(a[2] + '/' + g.id + '-app') ? 'done' : 'none' : undefined }); },
    DUMP_START: function (a) { var g = game(a[1]); if (S.running && S.running !== g.id) throw ['other_running', S.running]; run(g.id); dumpRun = { title: g.id, start: Date.now(), total: (g.base + g.patch) * 1.35, bytes: 0, state: 'running', path: a[2] + '/' + g.id + '-app', fake: g.made === 'fake', decrypt: /decrypt|fself/.test(a[3]) }; return lines([], { id: 1, path: dumpRun.path }); },
    DUMP_STATUS: dumpState,
    DUMP_CANCEL: function () { if (!dumpRun || dumpRun.state !== 'running') throw ['no_dump', '']; dumpRun.state = 'cancelled'; return 'OK\n'; },
    TITLE: function (a) { var g = game(a[1]); if (g.folder || g.origin === 'web') return lines([], { name: g.name, version: g.version, folder: g.folder, folder_held: g.folder ? 1 : undefined }); return lines([], { name: g.name, version: g.version, base: g.base ? Math.round(g.base) : undefined, base_path: g.root + '/user/app/' + g.id + '/app.pkg', patch: g.patch ? Math.round(g.patch) : undefined }); },
    LAUNCH: function (a) { run(a[1]); return 'OK\tapp_id=1\n'; },
    CLOSE: function () { run(''); return 'OK\twas_running=1\n'; },
    UNINSTALL: function (a) {
      var g = game(a[2]);
      if (a[1] === 'app') { if (S.running === g.id) throw ['running', g.id]; VOL[g.root ? 1 : 0].free += g.base + g.patch; GAMES.splice(GAMES.indexOf(g), 1); } else if (a[1] === 'patch') { g.patch = 0; g.version = '01.000.000'; } else g.dlc--;
      return 'OK\tgone=1\n';
    },
    USERS: function () { return lines(USERS.map(function (u) { return line('USER', { uid: u.uid, name: u.name, account: u.account, front: u.front }); })); },
    SAVES: function () { return lines(SAVES.map(function (s) { return line('SAVE', s); })); },
    JUNK: function () { return lines(JUNK.map(function (j) { return line('JUNK', { kind: j[0], path: j[1], size: Math.round(j[2]), count: j[3], title: j[4], name: j[5], mtime: NOW - 90 * H }); })); },
    JUNK_DELETE: function (a) { var j = JUNK.filter(function (x) { return x[0] === a[1] && x[1] === a[2]; })[0]; JUNK.splice(JUNK.indexOf(j), 1); if (at(a[2]) && !at(a[2]).dir) take(a[2]); volume(a[2]).free += j[2]; return lines([], { files: j[3], bytes: Math.round(j[2]), failed: 0 }); },
    LIST: function (a) {
      var own = roots('app')[a[1]], add2 = /\/user\/addcont\/(\w+)(\/(\w+))?$/.exec(a[1]);
      if (own) return lines(own.map(function (g) { return line('ENTRY', { name: g.id, type: 'dir', size: 0, mtime: g.at }); }));
      if (add2) { var g = game(add2[1]), out = []; if (add2[3]) return lines([line('ENTRY', { name: 'ac.pkg', type: 'file', size: Math.round(.42 * GB), mtime: g.at })]); for (var i = 0; g && !/^\/mnt/.test(a[1]) && i < g.dlc; i++) out.push(line('ENTRY', { name: 'EXPANSION000000' + (i + 1), type: 'dir', size: 0, mtime: g.at })); return lines(out); }
      var n = need(a[1]);
      if (!n.dir) throw ['not_dir', a[1]];
      return lines(Object.keys(n.kids).map(function (k) { return entry(k, n.kids[k]); }));
    },
    DU: function (a) { var n = need(a[1]); return lines([], { bytes: Math.round(weigh(n)), files: number(n), dirs: 1, partial: 0 }); },
    MKDIR: function (a) { if (a[2]) { var p = ''; a[1].split('/').filter(Boolean).forEach(function (k) { p += '/' + k; if (!at(p)) put(p, dir({}, Date.now() / 1000)); }); return 'OK\n'; } if (at(a[1])) throw ['exists', a[1]]; put(a[1], dir({}, Date.now() / 1000)); return 'OK\n'; },
    RENAME: function (a) { var n = need(a[1]); if (at(a[2])) throw ['exists', a[2]]; take(a[1]); put(a[2], n); if (PK[a[1]]) PK[a[2]] = PK[a[1]]; return 'OK\n'; },
    EXISTING: function (a, more) { var n = need(a[1]); return lines(more.filter(function (k) { return n.kids[k]; }).map(function (k) { return line('NAME', { name: k }); })); },
    JOB_NEW: function (a) { var id = String(++seq); jobs[id] = { id: id, kind: a[1], to: a[2], how: a[3], state: 'staged', paths: [] }; return lines([], { id: id }); },
    JOB_PATHS: function (a, more) { jobs[a[1]].paths = more; return lines([], { count: more.length }); },
    JOB_GO: function (a) {
      var j = jobs[a[1]], paths = j.paths, total = 0, count = 0;
      paths.forEach(function (p) { var s = SAVES.filter(function (x) { return x.path === p; })[0], n = s ? null : need(p); total += s ? s.size : weigh(n); count += s ? 1 : number(n); });
      begin2(j.id, j.kind, total, count, function () {
        paths.forEach(function (p) {
          var n = at(p) || dir({}), name = fileName(p), to = j.to && join(j.to, name);
          if (j.kind !== 'copy' && at(p)) { take(p); volume(p).free += weigh(n); }
          if (!to) return;
          if (at(to) && j.how === 'skip') return;
          for (var i = 2; at(to) && j.how === 'keep'; i++) to = join(j.to, name.replace(/(\.\w+)?$/, ' (' + i + ')$1'));
          put(to, twin(n)); if (PK[p]) PK[to] = PK[p]; volume(to).free -= weigh(n);
        });
      });
      return 'OK\n';
    },
    JOB_START: function (a) {
      var id = String(++seq), hits = [], re;
      if (a[1] === 'find') {
        re = glob(a[3]);
        (a[2] === '*' ? ['/data', '/mnt/ext1', '/mnt/usb0'] : [a[2]]).forEach(function (r) { walk(r, need(r), function (p, n) { if (p !== r && re.test(fileName(p))) hits.push(entry(fileName(p), n, p)); }); });
        jobs[id] = { id: id, state: 'done', hits: hits, start: Date.now() };
      } else begin2(id, a[1], 1, 1, function () {});
      return lines([], { id: id });
    },
    JOB_STATUS: function (a) { var j = jobs[a[1]]; if (!j) throw ['no_job', a[1]]; advance(j); return lines([], { id: j.id, kind: j.kind, state: j.state, bytes: Math.round(j.bytes), total_bytes: Math.round(j.total), files: 0, total_files: j.files, skipped: 0, failed: 0 }); },
    JOB_CANCEL: function (a) { var j = jobs[a[1]]; if (j && j.state === 'running') j.state = 'cancelled'; return 'OK\n'; },
    JOB_RESULTS: function (a) { var j = jobs[a[1]], n = Math.min(j.hits.length, Math.floor((Date.now() - j.start) / 220) + 1), from = Number(a[2]), out = j.hits.slice(from, n); return lines(out, { state: n < j.hits.length ? 'running' : 'done', total: n, next: from + out.length, more: 0 }); },
    JOB_DROP: function (a) { delete jobs[a[1]]; return 'OK\n'; },
    PKG_INFO: function (a) { var p = PK[a[1]]; if (!p) throw ['bad_package', a[1]]; return lines([], { kind: p.kind, platform: p.title[0] === 'C' ? 'ps4' : 'ps5', title: p.title, label: p.label, name: p.name, version: p.version, size: Math.round(need(a[1]).size), icon: p.kind === 'addon' ? 0 : 1 }); },
    LOCAL_INSTALL: function (a) { var p = PK[a[1]], total = need(a[1]).size, i = { id: 'i' + (++seq), path: a[1], name: a[2], pkg: p, state: 'handing', start: Date.now(), bytes: 0, total: total, rate: Math.max(210 * MB, Math.min(560 * MB, total / 14)), del: a[3] === 'delete' }; installs.unshift(i); return lines([], { id: i.id, resumed: 0 }); },
    LOCAL_STATUS: function () { installs.forEach(step); return lines(installs.slice(0, 8).map(function (i) { return line('INSTALL', { id: i.id, path: i.path, name: i.name, content_id: 'UP9000-' + i.pkg.title + '_00-DEMO000000000000', state: i.state, bytes: Math.round(i.bytes), total: Math.round(i.total), idle_ms: 200, verified: i.state === 'done' ? 1 : 0, deleted: i.del ? 1 : 0, error: i.error }); })); },
    LOCAL_CANCEL: function (a) { installs.forEach(function (i) { if (i.id === a[1]) { i.state = 'failed'; i.error = 'pkg_cancelled'; } }); return 'OK\n'; },
    FAN: function (a) { S.fan = a[1] === 'default' ? S.own : Number(a[1]); return lines([], { fan_target: S.fan }); },
    PAGE: function (a) { if (a[1]) S[a[1]] = a[2] === 'on' ? 1 : 0; return lines([], { port: 9144, lan: S.lan, address: S.lan ? 'http://192.168.1.23:9144' : '', tile: S.tile, tile_state: S.tile ? 'shown' : 'off', tile_error: '' }); },
    PAGE_LOG: function () { return 'OK\n'; },
    PAYLOAD_RUN: function (a) { return lines([], { bytes: need(a[1]).size }); },
    /* Máy khởi động lại hoặc helper dừng: trang mất liên lạc vài giây rồi tự nối lại, như trên máy thật khi helper được chạy lại. */
    POWER: function () { setTimeout(function () { away = Date.now() + 9000; run(''); S.boot = Date.now(); }, 1500); return 'OK\n'; },
    STOP: function () { away = Date.now() + 9000; return 'OK\n'; },
    CHEATS: function () { return lines(Object.keys(CHEATS).map(function (id) { return line('TITLE', about(id)); }), { running: S.running, partial: 0 }); },
    CHEAT_LIST: function (a) { var id = a[2]; return lines((FILES[id] || []).map(function (f) { return line('FILE', { file: f.file, format: 'json', made_for: f.made, fits: game(id) && game(id).version === f.made ? 1 : 0, ours: 1, cheats: CHEATS[id].filter(function (c) { return c.file === f.file; }).length, author: 'orchardkeeper' }); }).concat((CHEATS[id] || []).map(function (c) { return cheatRow(id, c); })), about(id)); },
    CHEAT_SET: function (a) { if (S.running !== a[2]) throw ['cheat_not_running', '']; var c = find(a[2], a[3]); if (!c.once) c.on = a[4] === 'on' ? 1 : 0; return lines([cheatRow(a[2], c)]); },
    CHEAT_AUTO: function (a) { var c = find(a[2], a[3]); c.auto = a[4] === 'on' ? 1 : 0; return lines([cheatRow(a[2], c)]); },
    CHEAT_OFF: function () { var n = 0; (CHEATS[S.running] || []).forEach(function (c) { n += c.on; c.on = 0; }); return lines([], { off: n }); },
    CHEAT_RESUME: function (a) { S.paused[a[2]] = 0; return 'OK\n'; },
    CHEAT_DELETE: function (a) { for (var id in FILES) { FILES[id] = FILES[id].filter(function (f) { return f.file !== a[2]; }); CHEATS[id] = CHEATS[id].filter(function (c) { return c.file !== a[2]; }); if (!FILES[id].length) { delete FILES[id]; delete CHEATS[id]; } } return 'OK\n'; },
    CHEAT_IMPORT: function (a) { var m = /^(\w{9})_([\d.]+)\.\w+$/.exec(a[3]), g = game(m[1]); if (!(FILES[m[1]] || []).some(function (f) { return f.made === m[2]; })) cheats(m[1], m[2], [['Infinite Health'], ['Infinite Fuel'], ['Unlock Everything', '', 1]]); return lines([], { title: m[1], name: a[3], cheats: 3, made_for: m[2], fits: g && g.version === m[2] ? 1 : 0, version: g ? g.version : '' }); }
  };

  Net.mark = DEMO.mark;
  Net.put = null; /* bản xem thử không tải gì lên hay về */
  Net.icon = function (id) { return DEMO.covers[id] || 'data:,'; };
  Net.packageIcon = function (path) { return Net.icon((PK[path] || {}).title); };
  Net.text = async function (code) { if (!DEMO.text[code]) throw new Fail('no_text', code); return DEMO.text[code]; };
  Net.send = async function (path, body) {
    await wait(50 + Math.random() * 110);
    if (Date.now() < away) throw new Error('away');
    if (path.indexOf('/inbox/') === 0) return [200, lines([], { path: '/data/psviethoa/helper/inbox/' + decodeURIComponent(path.slice(7)) })];
    var all = body.replace(/\n$/, '').split('\n'), a = all[0].split('\t').map(decode), f = DO[a[0]];
    if (a[0] === 'LAUNCH' || a[0] === 'CLOSE' || a[0] === 'UNINSTALL') await wait(900);
    try { return [200, f ? f(a, all.slice(1).map(decode)) : 'ERR\terror=not_here\n']; } catch (e) { if (!Array.isArray(e)) throw e; return [200, line('ERR', { error: e[0], detail: e[1] }) + '\n']; }
  };
  /* "Tìm cheat" cũng dùng danh sách mẫu. */
  Net.web = async function (url) {
    await wait(500);
    var list = ['PPSA01234_01.004.000=Astro Garden', 'PPSA06612_01.000.000=Night Ferry', 'PPSA08205_01.007.000=Quiet Harbour', 'PPSA12670_01.110.000=Ember Line', 'PPSA12670_01.100.000=Ember Line', 'PPSA15903_01.006.000=Salt Runner', 'PPSA04120_01.000.000=Lantern Marsh'].map(function (l) { return l.replace('=', '.json='); }).join('\n');
    return { ok: true, text: async function () { return /etaHEN\/PS5_Cheats\/main\/json\.txt$/.test(url) ? list : ''; }, json: async function () { return { tree: [] }; }, blob: async function () { return ''; } };
  };
  LANGS = LANGS.filter(function (l) { return l[0] === 'en' || DEMO.text[l[0]]; });
  /* Mở ra là tiếng Việt, giao diện tối. */
  if (!Store.get('lang', '')) Store.own.lang = 'vi';
})();
