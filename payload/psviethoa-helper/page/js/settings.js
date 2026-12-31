/* Cài đặt và trợ giúp. SPDX-License-Identifier: GPL-3.0-or-later */
Places.settings = (function () {
  var P = {}, el = {}, page = null, poll = 0;

  function group(title, rows) { return h('div.grp', null, h('div.lab', null, h('span', { text: title })), h('div.card.list', { 'data-g': 'list' }, rows)); }
  function line(title, control) { return h('div.row.set', null, h('span.tx', null, h('span.t', { text: title })), control); }
  function switchRow(title, text, tap) {
    var sw = knob(false), r = row({ title: title, text: text, tail: sw, tap: tap });
    r.set = function (on) { toggle(sw, 'on', on); r.setAttribute('aria-pressed', !!on); };
    return r;
  }

  P.build = function (root) {
    var lang = LANGS.filter(function (l) { return l[0] === Text.lang; })[0];
    el.fan = h('span.v'); el.full = switchRow(t('page.set.full'), t('page.set.full_text'), full); el.lan = switchRow(t('page.set.lan'), t('page.set.lan_text'), lan); el.tile = switchRow(t('page.set.tile'), '', tile2);
    el.ver = h('span.v.ltr', { dir: 'ltr' }); el.fw = h('span.v.ltr', { dir: 'ltr' });
    add(root, h('div.sets', null, h('div', null,
      group(t('page.set.look'), [
        line(t('page.set.theme'), segment(LOOKS.map(function (l) { return [l, t('page.set.look.' + l)]; }), Store.get('look', 'dark'), function (v) { Store.set('look', v); look(); })),
        line(t('page.set.text'), segment([1.8, 2.2, 2.7, 3.2].map(function (s, i) { return [i, 'A', t('page.set.text.' + i), 'font-size:' + s + 'rem']; }), Store.get('text', 1), function (v) { Store.set('text', v); look(); fit(); segs(); })),
        row({ title: t('page.set.language'), tail: [h('span.v', null, use('f-' + lang[0], 'flag', '0 0 24 24'), h('span', { text: lang[1] })), icon('chevr')], tap: languages }),
        line(t('page.set.start'), segment([['home', t('page.nav.home')], ['cheats', t('page.nav.cheats')]], Store.get('start', 'home'), function (v) { Store.set('start', v); })),
        el.full
      ]),
      group(t('page.set.help'), [
        row({ title: t('page.set.buttons'), tail: icon('chevr'), tap: Help.buttons }),
        row({ title: t('page.set.test'), text: t('page.set.test_text'), tail: icon('chevr'), tap: Help.test })
      ])
    ), h('div', null,
      group('PS5', [
        row({ title: t('page.home.fan'), tail: [el.fan, icon('chevr')], tap: function () { Fan.sheet(); } }),
        el.lan, el.tile
      ]),
      group(t('page.set.power'), Machine.rows()),
      group(t('page.set.versions'), [
        h('div.row.set', null, h('span.tx', null, h('span.t', { text: 'PSVIETHOA Helper' })), el.ver), h('div.row.set', null, h('span.tx', null, h('span.t', { text: 'Firmware' })), el.fw),
        row({ title: t('page.set.stop'), cls: 'danger', tap: stop })
      ])
    )));
    el.root = root;
    paint();
  };

  ['fullscreenchange', 'webkitfullscreenchange'].forEach(function (n) { document.addEventListener(n, function () { if (el.root) paint(); }); });
  P.reset = function () { el.root = null; };

  function segs() { var s = el.root.querySelectorAll('.seg'); for (var i = 0; i < s.length; i++) s[i].place(); }
  function paint() {
    var i = App.info || {};
    el.full.set(document.fullscreenElement || document.webkitFullscreenElement);
    if (page) { el.lan.set(page.lan === '1'); el.tile.set(page.tile === '1'); setText(el.tile.querySelector('.s') || add(el.tile.querySelector('.tx'), h('span.s')).lastChild, page.tile_state === 'failed' ? t('page.set.tile.failed', page.tile_error || '') : has('page.set.tile.' + page.tile_state) ? t('page.set.tile.' + page.tile_state) : ''); }
    var customFan = i.fan_target && i.fan_target !== i.fan_default;
    setText(el.fan, customFan ? i.fan_target + ' °C' : t('page.fan.auto'));
    if (customFan) el.fan.dir = 'ltr'; else el.fan.removeAttribute('dir');
    setText(el.ver, (App.hello || {}).version || ''); setText(el.fw, i.fw || '');
  }

  var askPage = newest(function () { return api('PAGE'); }, function (r) { page = Phone.page = r; });
  async function readPage() {
    clearTimeout(poll);
    try { await askPage(); } catch (e) { if (e.code === 'not_here' || e.code === 'unknown_command') page = null; }
    if (!el.root) return;
    el.lan.hidden = el.tile.hidden = !page;
    paint();
    if (page && (page.tile_state === 'adding' || page.tile_state === 'removing') && App.place === 'settings') poll = setTimeout(readPage, 1500);
  }
  P.show = function () { paint(); segs(); readPage(); };
  P.hide = function () { clearTimeout(poll); spot(P); };
  P.tick = function (n) { paint(); if (n % 5 === 0 && !Sheets.top()) readPage(); };

  function full() {
    var d = document, on = d.fullscreenElement || d.webkitFullscreenElement, e = d.documentElement, f = on ? d.exitFullscreen || d.webkitExitFullscreen : e.requestFullscreen || e.webkitRequestFullscreen;
    if (!f) { Toast.show(t('page.set.full_no'), true); return; }
    try { var p = f.call(on ? d : e); if (p && p.catch) p.catch(function () { Toast.show(t('page.set.full_no'), true); }); } catch (x) { Toast.show(t('page.set.full_no'), true); }
  }

  async function lan() {
    await Phone.turn(page.lan !== '1', el.lan);
    page = Phone.page || page;
    askPage.stale();
    paint();
  }

  async function tile2() {
    var on = page.tile !== '1';
    if (!on && !await ask({ title: t('page.set.tile_title'), text: t('page.set.tile_ask'), yes: t('page.set.tile_yes'), danger: true })) return;
    await busy(el.tile, async function () { page = await api('PAGE', 'tile', on ? 'on' : 'off'); askPage.stale(); paint(); });
    readPage();
  }

  async function stop() {
    if (!await ask({ title: t('page.set.stop_title'), text: t('page.set.stop_text'), yes: t('page.set.stop_yes'), danger: true })) return;
    try { await api('STOP'); App.stopped = true; reachable(false); } catch (e) { Toast.show(why(e), true); }
  }

  function languages() {
    var me = Sheets.open({ title: t('page.set.language'), body: h('div.list.langs', { 'data-g': 'pick' }, LANGS.map(function (l) {
      var on = l[0] === Text.lang, r = row({ lead: use('f-' + l[0], 'flag', '0 0 24 24'), title: l[1], tail: on && icon('ok'), cls: on ? 'on' : '', tap: async function () {
        if (on) { me.close(); return; }
        await busy(r, async function () { await setLanguage(l[0]); });
        /* Mọi trang vừa dựng lại: đứng lại ở hàng Ngôn ngữ. */
        var again = el.root && el.root.querySelector('.row.f .flag');
        if (again) Nav.focus(again.closest('.f'), true);
      } });
      if (on) r.setAttribute('data-first', '');
      r.setAttribute('lang', l[0]);
      return r;
    })) });
  }
  return P;
})();

var Help = {};
Help.buttons = function () {
  var k = function (glyph, text) { return h('div.key', null, h('span.kb', null, glyph), h('span', { text: text })); };
  var shape = function (d) { return svg('svg', { 'class': 'pad', viewBox: '0 0 40 40', 'aria-hidden': 'true' }, svg('path', { d: d })); };
  var me = Sheets.open({ title: t('page.set.buttons'), body: h('div.keys', null,
    k(shape('M20 12a8 8 0 1 0 .01 0M20 4v3M20 33v3M4 20h3M33 20h3'), t('page.help.left')), k(shape('M12 12l16 16M28 12L12 28'), t('page.help.cross')), k(shape('M20 10a10 10 0 1 0 .01 0'), t('page.help.circle')),
    k(shape('M20 12a8 8 0 1 0 .01 0M20 3l-3 4h6zM20 37l-3-4h6z'), t('page.help.right')), k(shape('M15 6h10v9h9v10h-9v9H15v-9H6V15h9z'), t('page.help.pad')),
    h('div.key', null, h('span.lrs', null, h('span.lr', { text: 'L1' }), h('span.lr', { text: 'R1' })), h('span', { text: t('page.help.bumpers') }))), foot: button(t('page.done'), function () { me.close(); }, 'pri') });
};

/* Hiện từng thứ trình duyệt nhận từ tay cầm và gửi về nhật ký, để biết phím điều hướng làm gì. */
Help.test = function () {
  var list = h('div.lines'), last = '', n = 0, status = h('p.note', { text: t('page.help.test_text') }), queue = [], timer = 0;
  api('PAGE_LOG', 'test ' + navigator.userAgent + ' ' + window.innerWidth + 'x' + window.innerHeight + ' dpr ' + window.devicePixelRatio).catch(function () {});
  function flush() { timer = 0; var line = queue.splice(0, 8).join(' | '); if (line) api('PAGE_LOG', line).catch(function () {}); if (queue.length) timer = setTimeout(flush, 300); }
  Nav.log = function (what, detail) {
    var text = what + (detail ? '  ' + detail : '');
    if (text === last && what === 'wheel') return;
    last = text;
    list.insertBefore(h('div', null, h('b', { text: ++n }), h('span', { text: text })), list.firstChild);
    while (list.childNodes.length > 40) list.removeChild(list.lastChild);
    queue.push(text);
    if (!timer) timer = setTimeout(flush, 300);
  };
  var me = Sheets.open({ title: t('page.set.test'), cls: 'tall full', body: [status, list], foot: button(t('page.done'), function () { me.close(); }, 'pri'), onclose: function () { Nav.log = null; } });
};
