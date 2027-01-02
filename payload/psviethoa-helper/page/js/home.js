/* Trang chủ: game đang chạy, nhiệt độ, quạt, các ổ, máy, và những nơi không có trên thanh. SPDX-License-Identifier: GPL-3.0-or-later */
Places.home = (function () {
  var P = {}, el = {}, cheats = null, hero = '';

  P.build = function (root) {
    el.hero = h('div.card.hero', { 'data-g': 'hero' }, h('div.bone.fill'));
    el.gauge = gauge(); el.temp = h('span.big'); el.soc = h('span.s');
    el.heat = h('button.card.wd.heat.f', { tap: function () { Fan.sheet(); } }, h('span.t', { text: t('page.home.temp') }), h('span.gw', null, el.gauge, el.temp), el.soc);
    el.fanN = h('span.big'); el.fanS = h('span.s');
    el.fan = h('button.card.wd.f', { tap: function () { Fan.sheet(); } }, h('span.t', { text: t('page.home.fan') }), h('span.num', null, el.fanN, el.fanU = h('span.u', { text: '%', hidden: true })), el.fanS);
    el.apps = h('div.card.apps', { 'data-g': 'apps' }, [['account', 'user', 'g4'], ['remote', 'remote', 'g5'], ['saves', 'save', 'g1'], ['clean', 'broom', 'g2'], ['payload', 'bolt', 'g3']].map(function (a) {
      return h('button.app.f', { tap: function () { go(a[0]); } }, h('span.sq.' + a[2], null, icon(a[1])), h('span', { text: t('page.nav.' + a[0]) }));
    }));
    el.phone = Phone.here() && h('button.card.wd.qrc.f', { 'aria-label': t('page.set.lan'), tap: function () { if (Phone.on()) Phone.sheet(); else Phone.turn(true, el.phone).then(phone); } }, h('span.t', { text: t('page.home.phone') }), h('span.qrb'));
    el.mac = h('button.card.mac.f', { tap: function () { Machine.sheet(); } }, h('div.bone.fill'));
    el.drives = h('div.drives', { 'data-g': 'drives' }, bones(2, 'dr'));
    el.shelf = h('div.shelf', null, h('div.lab', null, h('span', { text: t('page.home.new') })), h('div.r', { 'data-g': 'shelf' }, bones(7, 'cs')));
    add(root, h(el.phone ? 'div.home.tv' : 'div.home', null, el.hero, el.heat, el.fan, el.phone, el.apps, el.mac, el.drives, el.shelf));
    setText(el.temp, '–'); setText(el.fanN, '–');
    hero = '';
    if (!P.sized) { P.sized = true; App.onsize.push(labels); }
    labels();
  };
  function labels() {
    if (!el.apps || !el.apps.isConnected || App.place !== 'home') return;
    shrink(el.apps, [].slice.call(el.apps.querySelectorAll('.app > span:last-child')));
    [el.heat, el.fan, el.phone].forEach(function (c) { if (c) shrink(c, [c.querySelector('.t')]); });
  }

  /* ── Thẻ lớn ── */
  function running(i) {
    var id = i.running, line = h('p'), on = h('p');
    el.time = line; el.on = on;
    el.close = button(t('page.close.yes'), async function () { if (await closeGame(el.close)) { Nav.key = true; P.tick(); Nav.settle(el.hero.querySelector('.f')); } });
    clear(el.hero);
    add(el.hero, [backdrop(id), h('i.sh'), cover(id), h('div.body', null, h('h1', { text: i.running_name || id }), line, on, h('div.acts', null, button(t('page.nav.cheats'), function () { openCheats(id, 'home'); }, 'pri', 'wand'), el.close))]);
  }

  function idle() {
    var list = Titles.recent(3);
    clear(el.hero);
    if (!list.length) { add(el.hero, empty('gamepad', t('page.home.nogames'), t('page.home.nogames_text'), button(t('page.nav.install'), function () { go('install'); }, 'pri'))); return; }
    add(el.hero, [h('h1', { text: t('page.home.play') }), h('div.three', null, list.map(function (g) { return tile(g, function (e) { start(g, e.currentTarget); }); }))]);
  }

  /* Mã QR để mở trang này trên điện thoại: chỉ vẽ lại khi địa chỉ đổi. */
  function phone() {
    if (!el.phone || !Phone.page) return;
    var at = Phone.on() ? Phone.page.address : '', box = el.phone.lastChild;
    if (at === el.phoneAt) return;
    el.phoneAt = at;
    clear(box);
    add(box, at ? qr(Phone.link()) : h('span.s', { text: t('page.home.phone_off') }));
  }

  async function start(g, b) { if (await launch(g.id, g.name, b)) { P.tick(); Nav.settle(el.hero.querySelector('.f')); } }

  function paint() {
    var i = App.info;
    if (!i) return;
    var key = i.running || (Titles.list ? 'idle:' + Titles.recent(3).map(function (g) { return g.id; }).join() : '');
    if (key !== hero) {
      if (!key) return;
      var had = el.hero.contains(Nav.cur());
      hero = key;
      toggle(el.hero, 'on', !!i.running);
      if (i.running) { cheats = null; running(i); countCheats(); } else idle();
      if (had) Nav.settle(el.hero.querySelector('.f')); else prefer(P, el.hero.querySelector('.f'));
    }
    if (i.running) { var s = played(); setText(el.time, s ? t('page.home.played', span(s)) : t('page.home.running')); setText(el.on, cheats ? t('page.cheats.on', cheats) : ''); }
    var c = Number(i.cpu_temp), soc = Number(i.soc_temp);
    setText(el.temp, c ? c + '°' : '–');
    el.gauge.set(c ? (c - 25) / 70 : 0);
    toggle(el.gauge, 'hot', c >= 80);
    setText(el.soc, soc ? t('page.home.soc', soc) : '');
    setText(el.fanN, i.fan !== undefined ? i.fan : '–'); el.fanU.hidden = i.fan === undefined;
    setText(el.fanS, i.fan_target && i.fan_default && i.fan_target !== i.fan_default ? t('page.fan.from', i.fan_target) : t('page.fan.auto'));
    if (el.model !== i.model || !el.up || !el.up.isConnected) {
      el.model = i.model; el.up = h('span.s');
      clear(el.mac);
      add(el.mac, [consolePhoto(i.model), h('span.tx', null, h('span.t2', { text: consoleName(i.model) }), h('span.s', { text: t('page.home.firmware', i.fw) }), el.up)]);
    }
    setText(el.up, t('page.home.up', span(Number(i.uptime))));
  }

  /* Game chiếm bao nhiêu trên ổ này (gói và update). */
  function gamesOn(v) { return (Titles.list || []).reduce(function (n, g) { return g.origin === 'package' && volumeOf(g.path) === v ? n + g.size : n; }, 0); }

  function drives() {
    var key = App.volumes.map(function (v) { return v.path + v.free + gamesOn(v); }).join();
    if (key === el.key) return;
    el.key = key;
    var had = el.drives.contains(Nav.cur()) ? Array.prototype.indexOf.call(el.drives.children, Nav.cur()) : -1;
    clear(el.drives);
    el.drives.className = 'drives n' + Math.min(4, App.volumes.length);
    App.volumes.forEach(function (v) {
      var free = sizeParts(v.free), used = v.total - v.free, legend = App.volumes.length < 2, many = App.volumes.length > 2, games = legend ? Math.min(used, gamesOn(v)) : used, b = h('i.stack', null, games > 0 && h('b.g', { style: 'width:' + games / v.total * 100 + '%' }), h('b.o', { style: 'width:' + (used - games) / v.total * 100 + '%' }));
      toggle(b, 'full', used / v.total > .92);
      add(el.drives, h('button.card.dr.f', { tap: function () { go('files', v.kind === 'internal' ? '/data' : v.path); } }, /* Từ ba ổ trở lên thẻ hẹp: đơn vị xuống dòng dưới con số, cùng dòng với cỡ ổ. */
        h('span.lb', null, h('span.t', { text: volumeName(v) }), !many && h('span.s', { text: size(v.total) })),
        h('span.num', null, h('span.big', { text: free[0] }), !many && h('span.u', { text: t('page.home.free', free[1]) }), legend && games > 0 && h('span.leg', null, h('span.lg', { text: t('page.home.games', size(games)) }), h('span.lo', { text: t('page.home.rest', size(used - games)) }))), many && h('span.lb.s', null, h('span', { text: t('page.home.free', free[1]) }), h('span', { text: size(v.total) })), b));
    });
    if (had >= 0) Nav.settle(el.drives.children[Math.min(had, el.drives.children.length - 1)]);
  }

  function here(g) { return g.origin !== 'none'; }
  function shelf() {
    var key = (Titles.list || []).filter(here).slice(0, 7).map(function (g) { return g.id + g.at; }).join(), r = el.shelf.lastChild;
    if (key === el.shelfKey && r.firstChild) return;
    el.shelfKey = key;
    clear(r);
    el.shelf.hidden = !Titles.list.some(here);
    Titles.list.filter(here).slice(0, 7).forEach(function (g) { add(r, tile(g, function () { Game.sheet(g.id); })); });
    if (el.shelf.firstChild.childNodes.length < 2) add(el.shelf.firstChild, h('button.lnk.f', { tap: function () { go('games'); } }, h('span')));
    setText(el.shelf.firstChild.lastChild.firstChild, t('page.home.all', Titles.list.length));
  }

  var askCheats = newest(function () { return cheat('CHEATS'); }, function (r) {
    var row = r.rows.filter(function (x) { return x.title === r.running; })[0];
    cheats = row ? Number(row.on) : 0;
    paint();
  });
  function countCheats() { askCheats().catch(noop); /* không có số cheat thì dòng đó trống */ }

  P.show = async function () {
    labels();
    paint();
    if (el.phone) Phone.read().then(phone, noop); /* helper cũ không có lệnh này: ô để trống */
    try {
      await Promise.all([readInfo().then(paint), readVolumes().then(drives), Titles.read().then(function () { paint(); shelf(); drives(); })]);
      if (App.info.running) countCheats();
      if (App.place === 'home' && lost()) Nav.settle(el.hero.querySelector('.f'));
    } catch (e) {
      if (e.code === 'gone' || Titles.list || hero) return;
      clear(el.hero); clear(el.shelf.lastChild); el.shelf.hidden = true;
      add(el.hero, broken(e, P.show));
    }
  };
  P.tick = function (n) { paint(); drives(); if (n % 3 === 0 && App.info.running) countCheats(); if (n % 5 === 0 && !Titles.list) P.show(); Titles.follow(n); };
  P.drives = drives;
  P.hide = function () { spot(P); };
  P.titles = function () { paint(); shelf(); drives(); };
  P.reset = function () { hero = ''; el.key = el.shelfKey = el.model = el.phoneAt = null; };
  return P;
})();

/* Hộp game với tên bên dưới. */
function tile(g, tap, note) {
  return h('button.game.f', { tap: tap, 'aria-label': g.name }, cover(g.id), h('span.n', { text: g.name, dir: 'auto' }), note && h('span.s', { text: note }));
}

/* ── Mở trang này trên điện thoại ── */
var Phone = { page: null };
/* Chỉ có ích khi trang đang hiện trên TV: đã mở từ điện thoại rồi thì không cần mã nữa. */
Phone.here = function () { return /^(127\.|localhost$)/.test(location.hostname) && !App.phone; };
/* Thiếu "http://" thì camera của điện thoại coi mã là chữ và đem đi tìm kiếm. */
Phone.link = function () { return 'http://' + Phone.page.address + '/'; };
Phone.on = function () { return !!Phone.page && Phone.page.lan === '1' && !!Phone.page.address; };
Phone.read = newest(function () { return api('PAGE'); }, function (r) { Phone.page = r; });
/* Mã to, quét được từ chỗ ngồi. */
Phone.sheet = function () {
  var at = Phone.page.address, me = Sheets.open({ title: t('page.set.lan'), cls: 'phone-s', body: h('div.qrs', null, qr(Phone.link()), h('div', null, h('p.addr.ltr', { text: at.replace('http://', ''), dir: 'ltr' }), h('p', { text: t('page.set.lan_how') }))), foot: button(t('page.done'), function () { me.close(); }, 'pri') });
};
Phone.turn = async function (on, b) {
  if (on && !await ask({ title: t('page.set.lan_title'), text: t('page.set.lan_ask'), yes: t('page.set.lan_yes') })) return;
  await busy(b, async function () { Phone.page = await api('PAGE', 'lan', on ? 'on' : 'off'); Phone.read.stale(); });
  if (on && Phone.on()) Phone.sheet();
};

/* ── Quạt ── */
var Fan = {};
Fan.sheet = function () {
  var i = App.info || {}, own = Number(i.fan_default) || 0, target = Number(i.fan_target) || own, max = Math.min(80, own || 80), saved = Store.get('fan', 65);
  if (!own) { Toast.show(t('page.err.unsupported'), true); return; }
  var on = target !== own, want = on ? target : Math.max(45, Math.min(max, saved));
  var sw = knob(on), line = h('span.s'), n = h('span.big'), less = round('minus', t('page.fan.cooler'), function () { step(-5); }), more = round('plus', t('page.fan.quieter'), function () { step(5); }), now = h('p.note');
  var tog = row({ title: t('page.fan.own'), text: ' ', tail: sw, tap: function () { on = !on; send(); } }), dialEl = h('div.step', { 'data-g': 'step' }, less, h('span.num', null, n, h('span.u', { text: '°C' })), more);
  tog.setAttribute('aria-pressed', on);
  var timer = 0;
  function step(d) { want = Math.max(45, Math.min(max, Math.round((want + d) / 5) * 5 === want ? want : (want + d) > want ? Math.min(max, Math.floor(want / 5) * 5 + 5) : Math.ceil(want / 5) * 5 - 5)); paint(); clearTimeout(timer); timer = setTimeout(send, 500); }
  function paint() {
    toggle(sw, 'on', on); tog.setAttribute('aria-pressed', on);
    setText(tog.querySelector('.s'), on ? '' : t('page.fan.auto'));
    setText(n, want);
    toggle(dialEl, 'off', !on);
    less.disabled = more.disabled = !on;
    /* Hết mức: nút mờ đi nhưng không khoá, ô sáng không rời khỏi chỗ đang bấm. */
    toggle(less, 'end', want <= 45); toggle(more, 'end', want >= max);
    setText(now, t('page.fan.now', App.info.cpu_temp || '–', App.info.fan || '–'));
  }
  var turn = 0;
  async function send() {
    paint();
    var n = ++turn;
    try {
      var r = await api('FAN', on ? String(want) : 'default');
      if (n !== turn) return; /* đã chọn mức khác trong lúc chờ */
      target = Number(r.fan_target); readInfo.stale();
      if (on) Store.set('fan', want);
      App.info.fan_target = r.fan_target;
      var here2 = Places[App.place]; if (here2.tick) here2.tick(1);
    } catch (e) { if (n !== turn) return; on = target !== own; if (on) want = target; paint(); Toast.show(why(e), true); }
  }
  paint();
  var poll = setInterval(paint, 3000);
  var me = Sheets.open({ title: t('page.fan.title'), body: [h('div.list', null, tog), dialEl, h('p.note', { text: t('page.fan.hint') }), now], foot: button(t('page.done'), function () { me.close(); }, 'pri'), onclose: function () { clearInterval(poll); } });
};

/* ── Máy: thông tin và nguồn ── */
var Machine = {}, POWER = [['restart', 'upd'], ['rest', 'moon'], ['off', 'power']];
Machine.power = async function (how) {
  var game = App.info && App.info.running;
  if (!await ask({ title: t('page.power.' + how + '.title'), text: [game && t('page.power.game', App.info.running_name || game), t('page.power.text')], yes: t('page.power.' + how), danger: true })) return;
  try { await api('POWER', how); Toast.show(t('page.power.' + how + '.sent')); } catch (e) { Toast.show(why(e), true); }
};
Machine.rows = function () {
  return POWER.map(function (p) { return row({ lead: icon(p[1]), title: t('page.power.' + p[0]), tap: function () { Machine.power(p[0]); }, tail: icon('chevr') }); });
};
Machine.sheet = function () {
  var i = App.info || {}, hi = App.hello || {}, fact = function (a, b, ltr) { return b ? h('div.fact', null, h('span', { text: a }), h(ltr ? 'span.ltr' : 'span', { text: b, dir: ltr ? 'ltr' : null })) : null; };
  var me = Sheets.open({
    label: consoleName(i.model), cls: 'machine', head: h('header.stage', null, consolePhoto(i.model), h('div.tx', null, h('h2', { text: consoleName(i.model) }), h('div.facts.one', null, fact(t('page.set.model'), i.model, true), fact('Firmware', i.fw, true), fact(t('page.set.uptime'), i.uptime && span(Number(i.uptime))), fact('PSVIETHOA Helper', hi.version, true)))),
    body: h('div.trio', { 'data-g': 'row' }, POWER.map(function (p) { return h('button.tilep.auto.f', { tap: function () { Machine.power(p[0]); } }, icon(p[1]), h('span', { text: t('page.power.' + p[0]) })); })),
    foot: button(t('page.done'), function () { me.close(); }, 'pri')
  });
};
