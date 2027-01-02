/* Khung trang: thanh nổi, các nơi, đọc trạng thái máy, helper mất và trở lại. SPDX-License-Identifier: GPL-3.0-or-later */
var App = { rem: 10, top: 12.4, bottom: 4, still: false, place: '', phone: false, info: null, hello: null, volumes: [], onsize: [], seen: null };
var Places = {};
var BAR = [['home', 'house'], ['cheats', 'wand'], ['games', 'gamepad'], ['install', 'save2'], ['files', 'folder'], ['settings', 'gear']];

/* ── Cỡ: 1 rem = 10 px khi trang rộng 1540 px; toàn màn hình thì to lên theo ── */
function fit() {
  var w = window.innerWidth, high = window.innerHeight, phone = w < 760;
  App.phone = phone;
  App.rem = phone ? Math.max(6.4, Math.min(8, w / 55)) : Math.max(6.5, Math.min(16, Math.min(w / 154, high / 58)));
  App.top = phone ? 3 : 12.4;
  App.bottom = phone ? 14 : 4;
  document.documentElement.style.fontSize = App.rem + 'px';
  toggle(document.documentElement, 'phone', phone);
  App.onsize.forEach(function (f) { f(); });
  if (Bar.pill) { Bar.texts(); Bar.place(false); }
}

/* ── Giao diện ── */
var LOOKS = ['system', 'dark', 'light'], STEPS = [.9, 1, 1.12, 1.25];
function look() {
  var want = Store.get('look', 'dark'), light = want === 'light' || want === 'system' && window.matchMedia('(prefers-color-scheme: light)').matches;
  document.documentElement.dataset.theme = light ? 'light' : 'dark';
  document.documentElement.style.setProperty('--k', STEPS[Store.get('text', 1)] || 1);
  App.still = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
}

/* ── Thanh nổi ── */
var Bar = {};
Bar.build = function () {
  var buttons = {}, th = h('i.th'), pill = h('nav.pill', { 'data-g': 'pick' }, th, BAR.map(function (b) { return buttons[b[0]] = h('button.f', { tap: function () { go(b[0]); } }, icon(b[1]), h('span')); }));
  Bar.pill = pill; Bar.th = th; Bar.buttons = buttons;
  Bar.temp = h('span.tp'); Bar.clock = h('span.ck2');
  Bar.ring = ring(0); Bar.pct = h('span');
  Bar.job = h('button.job.glass.f', { tap: function () { Work.sheet(); }, hidden: true }, Bar.ring, icon('warn'), Bar.pct);
  /* Trên PS5: L1, R1 ở hai đầu thanh, để biết là chuyển mục được bằng hai nút đó. */
  var end = function (text) { return h('span.lr', { text: text, 'aria-hidden': 'true' }); };
  Bar.el = h('header.top.pin', null, h('img.mark', { src: Net.mark, alt: 'PSVIETHOA' }), Nav.pad ? h('div.mid', null, end('L1'), pill, end('R1')) : pill, h('div.right', { 'data-g': 'right' }, Bar.job, h('div.cap.glass', null, Bar.temp, Bar.clock)));
  Bar.texts();
  return Bar.el;
};
Bar.texts = function () { BAR.forEach(function (b) {
  var name = t('page.nav.' + b[0]);
  /* Sáu ô trên điện thoại chỉ rộng chừng 58 px: "PKG" thì tiếng nào cũng hiểu. */
  setText(Bar.buttons[b[0]].lastChild, App.phone && b[0] === 'install' ? 'PKG' : name);
  Bar.buttons[b[0]].setAttribute('aria-label', name);
}); };
Bar.place = function (move) {
  var was = move && Bar.th.offsetWidth ? Bar.th.getBoundingClientRect() : null;
  /* Tiếng dài (Đức, Nga): bỏ hình của các nơi khác trước khi chữ phải nhỏ lại. */
  toggle(Bar.pill, 'tight', false); toggle(Bar.pill, 'tiny', false);
  if (!App.phone) {
    var room = window.innerWidth - App.rem * (App.phone ? 0 : 11.2) - Bar.el.firstChild.offsetWidth - Bar.el.lastChild.offsetWidth - App.rem * 5.4 - (Bar.el.children[1].offsetWidth - Bar.pill.offsetWidth);
    if (Bar.pill.offsetWidth > room) toggle(Bar.pill, 'tight', true);
    if (Bar.pill.offsetWidth > room) toggle(Bar.pill, 'tiny', true);
  }
  for (var k in Bar.buttons) { toggle(Bar.buttons[k], 'on', k === App.place); if (k === App.place) Bar.buttons[k].setAttribute('aria-current', 'page'); else Bar.buttons[k].removeAttribute('aria-current'); }
  slide(Bar.th, Bar.pill.querySelector('.on'), was);
};
Bar.tick = function () {
  setText(Bar.clock, clock(new Date()));
  var c = App.info && App.info.cpu_temp;
  setText(Bar.temp, c ? c + '°' : '');
  toggle(Bar.temp, 'hot', c >= 80);
};

/* ── Đi tới một nơi ── */
function go(id, arg, back) {
  if (!Places[id]) id = 'home';
  while (Sheets.top()) Sheets.top().close();
  var was = Places[App.place], now = Places[id];
  if (was && was !== now) {
    was.at = window.pageYOffset;
    was.root.classList.remove('on');
    if (was.hide) was.hide();
  }
  if (!now.root) {
    now.root = h('section.page', { id: 'p-' + id });
    document.getElementById('view').appendChild(now.root);
    now.build(now.root);
  }
  App.place = id;
  now.root.classList.add('on');
  Bar.place(true);
  Nav.scroll = null;
  if (was !== now) window.scrollTo(0, now.at && arg === undefined ? now.at : 0);
  if (now.show) now.show(arg);
  Nav.from = null; Nav.moved = false;
  /* Vào bằng thanh nổi thì vẫn đứng ở thanh; vào từ một thẻ thì chọn mục đầu của trang mới. */
  var cur = Nav.current();
  Nav.hold = !back && !!(cur && cur.closest('.pin'));
  if (!Nav.hold) Nav.focus(now.focus && now.focus.isConnected && Nav.visible(now.focus) ? now.focus : now.root.querySelector('.f') || Bar.buttons[id] || null, false);
  Back.sync();
}

/* L1, R1: mục trước, mục sau trên thanh, tới cuối thì vòng lại. Trang con của Trang chủ (save, dọn dẹp) tính như Trang chủ. */
App.turn = function (step) {
  var ids = BAR.map(function (b) { return b[0]; }), to = ids[(Math.max(0, ids.indexOf(App.place)) + step + ids.length) % ids.length], p = Places[to];
  /* Ô sáng rời thanh nổi, vào mục đầu của trang mới. Trang nào nhớ được chỗ đang đứng (Tệp) thì về chỗ đó. */
  if (Nav.at) { Nav.at.classList.remove('at', 'dn'); Nav.at = null; }
  if (document.activeElement && document.activeElement.blur) document.activeElement.blur();
  if (!p.start) p.at = 0;
  go(to);
  var tries = 0;
  (function enter() {
    if (App.place !== to || Nav.moved || Sheets.top() || App.gone) return;
    var el = p.start && p.start() || Nav.first(p.root);
    if (el && !el.closest('.pin')) { Nav.focus(el, false); return; }
    if (++tries < 60) setTimeout(enter, 100); /* trang còn đang đọc dữ liệu */
  })();
};

Nav.canback = function () { return Sheets.list.length > 0 || App.place !== 'home' || !!(Places.home.deep && Places.home.deep()); };
Nav.onback = function () {
  var top = Sheets.top(), p = Places[App.place];
  if (top) { top.close(); return; }
  if (p.back && p.back()) return;
  if (App.place !== 'home') go('home', undefined, true);
};

/* ── Đọc trạng thái máy ── */
var readInfo = newest(function () { return api('INFO', { ms: 8000 }); }, function (i) {
  var was = App.info;
  /* Helper chưa cho biết game chạy bao lâu thì nhớ lúc trang thấy nó bắt đầu. */
  if (i.running && was && was.running !== i.running) Store.set('since', { id: i.running, at: Date.now() });
  App.info = i;
  Bar.tick();
});

function played() {
  var i = App.info, s = Store.get('since', null);
  if (!i || !i.running) return 0;
  if (i.running_for !== undefined) return Number(i.running_for);
  return s && s.id === i.running ? (Date.now() - s.at) / 1000 : 0;
}

/* Ổ vừa cắm hoặc vừa rút: trang đang mở được báo ngay. */
var readVolumes = newest(function () { return api('VOLUMES'); }, function (r) {
  var paths = r.rows.map(function (v) { return v.path; }).join(), was = App.drives;
  App.volumes = keepOld(App.volumes, r.rows, 'path');
  App.drives = paths;
  var p = Places[App.place];
  if (was !== undefined && was !== paths && p && p.drives) p.drives();
});

function volumeName(v) {
  var usb = App.volumes.filter(function (x) { return x.kind === 'usb'; });
  return t('page.drive.' + v.kind) + (v.kind === 'usb' && usb.length > 1 ? ' ' + (usb.indexOf(v) + 1) : '');
}

/* Ổ chứa đường dẫn này. Ổ trong là phần còn lại. */
function volumeOf(path) {
  var inside = null, found = null;
  App.volumes.forEach(function (v) { if (v.kind === 'internal') inside = v; else if ((path + '/').indexOf(v.path + '/') === 0) found = v; });
  return found || inside;
}

/* "USB/PKG", "Ổ trong/pkg": đường dẫn đọc được, bỏ phần gắn ổ. */
function place(path) {
  var v = volumeOf(path), rest = v && v.kind !== 'internal' ? path.slice(v.path.length) : path.replace(/^\/data(?=\/|$)/, '');
  return (v ? volumeName(v) : '') + rest;
}

/* Nhịp ba giây. Trang bị che thì đứng yên; hiện lại thì đọc ngay, không đợi nhịp sau. */
var Loop = { n: 0 };
/* Mười phút không ai động tới (TV để đó cả đêm): hỏi máy thưa đi năm lần. Động vào là đọc lại ngay ở nhịp kế tiếp. */
App.idle = function () { return Date.now() - Nav.last > 600000; };
Loop.run = async function () { for (var k = 1; ; k++) { await wait(3000); if (!document.hidden && (!App.idle() || k % 5 === 0)) await Loop.round(); } };
Loop.round = async function () {
  if (Loop.on) return;
  Loop.on = true;
  try {
    if (!Api.ok) await hello();
    var n = ++Loop.n, p = Places[App.place], moving = App.place === 'home' || App.place === 'settings';
    if (moving || n % 2 === 0) await readInfo();
    if (n % 5 === 0) await readVolumes();
    /* Helper có thể đã khởi động lại giữa hai nhịp, và điện thoại có thể vừa cho cài một gói. */
    if (n % 5 === 2) await hello();
    if (n % 5 === 4 && !Work.busy()) Work.poll();
    Dump.look();
    if (p.tick) p.tick(n);
    Bumper.look();
    /* Máy khác vừa gỡ hay cài gì đó: hai phút đọc lại danh sách game một lần. */
    if (n % 40 === 0 && Titles.list) Titles.read().then(Titles.changed, noop);
  } catch (e) { /* mất helper đã báo ở reachable(); lỗi lẻ thì lượt sau đọc lại */ } finally { Loop.on = false; }
};
document.addEventListener('visibilitychange', function () {
  if (document.hidden || !App.place) return;
  Loop.round();
  Work.poll();
  var p = Places[App.place];
  if (p.wake) p.wake(); else if (p.show) p.show();
});

/* Bản helper mới mang trang mới: nạp lại trang. */
async function hello() {
  var hi = await api('HELLO', { ms: 6000 }), was = App.hello;
  App.hello = hi;
  if (was && was.build && hi.build && hi.build !== was.build) { location.reload(); return; }
  if (was && was.pid !== hi.pid) Work.restarted();
}

/* ── Helper mất ── */
Api.onchange = function (ok) {
  if (ok) {
    App.stopped = false;
    var g = App.gone, p = Places[App.place];
    if (g) {
      App.gone = null;
      g.classList.remove('up');
      setTimeout(function () { g.parentNode.removeChild(g); }, 400);
      if (p && p.show) p.show();
      Nav.settle();
    }
    if (App.hello) hello().then(Work.start, noop);
    return;
  }
  setTimeout(function () {
    /* Mạng lỡ một nhịp thì không che cả trang. */
    api('HELLO', { ms: 4000 }).catch(function () {
      if (App.gone || Api.ok) return;
      /* Điện thoại ra khỏi Wi-Fi: lỗi không nằm ở helper. */
      var away = !Nav.pad && navigator.onLine === false;
      App.gone = h('div.gone', null, consolePhoto(App.info && App.info.model), h('h2', { text: t(away ? 'page.gone.offline' : App.stopped ? 'page.gone.stopped' : 'page.gone.title') }), h('p', { text: t(Up.on ? 'page.up.paused' : away ? 'page.gone.offline_text' : 'page.gone.text') }), h('div.wait', null, h('i'), h('i'), h('i')));
      document.body.appendChild(App.gone);
      App.gone.getBoundingClientRect();
      App.gone.classList.add('up');
    });
  }, 700);
};

/* ── Mở trang ── */
async function begin() {
  look();
  fit();
  if (App.phone && 'ontouchstart' in window) Nav.mode('touch');
  try { await loadLanguage(firstLanguage()); } catch (e) { Text.lang = 'en'; document.documentElement.lang = 'en'; document.documentElement.removeAttribute('dir'); }
  var app = document.getElementById('app');
  app.appendChild(Bar.build());
  app.appendChild(h('main', { id: 'view' }));
  Bar.tick();
  var q = /[?&]page=(\w+)/.exec(location.search), first = q && Places[q[1]] ? q[1] : Store.get('start', 'home');
  go(first);
  Bar.place(false);
  window.addEventListener('resize', fit);
  try { window.matchMedia('(prefers-color-scheme: light)').addListener(look); } catch (e) { /* trình duyệt cũ */ }
  setInterval(function () { if (!document.hidden) Bar.tick(); }, 10000);
  try { await hello(); if (!App.info) { await readInfo(); if (Places[App.place].tick) Places[App.place].tick(0); } } catch (e) { /* màn hình "mất helper" lo */ }
  Work.start();
  Loop.run();
}

/* Đổi tiếng: dựng lại mọi trang, giữ nơi đang đứng. */
async function setLanguage(code) {
  await loadLanguage(code);
  Store.set('lang', code);
  for (var k in Places) if (Places[k].root) { Places[k].root.parentNode.removeChild(Places[k].root); Places[k].root = null; if (Places[k].reset) Places[k].reset(); }
  Bar.texts();
  var id = App.place;
  App.place = '';
  go(id);
  /* Đổi hướng LTR ↔ RTL: đặt lại miếng trượt đúng vị trí mới ngay lập tức. */
  Bar.place(false);
}
