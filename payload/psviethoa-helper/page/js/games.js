/* Game: bìa của mọi game trên máy, và bảng của từng game. SPDX-License-Identifier: GPL-3.0-or-later */
Places.games = (function () {
  var P = {}, el = {}, query = '';

  P.build = function (root) {
    el.input = h('input.f', { type: 'text', placeholder: t('page.games.find'), 'aria-label': t('page.games.find'), value: query, autocomplete: 'off', spellcheck: 'false', on: { input: function () { query = el.input.value; paint(); }, go: function () { el.input.blur(); Nav.from = null; Nav.move('down'); } } });
    el.title = h('h1', { text: t('page.nav.games') });
    el.grid = vlist({ key: function (g) { return g.id; }, cols: function () { return App.phone ? 3 : 7; }, tall: function () { return (App.phone ? 32 : 36.6) + (STEPS[Store.get('text', 1)] - 1) * 5; }, render: function (g) { return h('div.gc' + (g.origin === 'none' ? '.gone2' : ''), null, tile(g, function () { Game.sheet(g.id); }, note(g))); } });
    el.body = h('div', null, h('div.games', null, bones(14, 'cs')));
    add(root, [h('div.head', null, el.title, el.find = h('label.field.find', null, icon('search'), el.input, h('i.rg'))), el.body]);
  };
  function note(g) { return g.origin === 'none' ? t('page.games.gone') : g.origin === 'folder' ? t('page.games.folder') : g.origin === 'image' ? t('page.games.image') : g.size ? size(g.size) : ''; }

  function paint() {
    var list = (Titles.list || []).filter(function (g) { return g.origin !== 'none'; }).concat((Titles.list || []).filter(function (g) { return g.origin === 'none'; })), q = plain(query).trim(), found = q ? list.filter(function (g) { return plain(g.name + ' ' + g.id).indexOf(q) >= 0; }) : list;
    setText(el.title, list.length ? t('page.games.count', list.length) : t('page.nav.games'));
    el.find.hidden = !list.length;
    if (found.length && el.grid.isConnected) { el.grid.set(found); return; }
    clear(el.body);
    if (!list.length) add(el.body, empty('gamepad', t('page.home.nogames'), t('page.home.nogames_text'), button(t('page.nav.install'), function () { go('install'); }, 'pri')));
    else if (!found.length) add(el.body, empty('search', t('page.games.nomatch')));
    else { add(el.body, el.grid); el.grid.set(found); }
  }

  P.show = async function () {
    if (Titles.list) paint();
    try { await Titles.read(); if (el.body.isConnected) paint(); } catch (e) { if (e.code !== 'gone' && !Titles.list) { clear(el.body); add(el.body, broken(e, P.show)); } }
    if (App.place === 'games') { prefer(P, el.grid.first()); if (lost()) Nav.settle(el.grid.first()); }
  };
  P.titles = P.refresh = function () { if (el.body && el.body.isConnected && Titles.list) paint(); };
  P.reset = function () { query = ''; };
  P.hide = function () { spot(P); };
  P.tick = Titles.follow;
  /* Đang lọc thì ○ bỏ lọc trước, rồi mới rời trang. */
  P.back = function () {
    if (!query) return false;
    query = el.input.value = '';
    paint();
    Nav.focus(el.input, true);
    return true;
  };
  return P;
})();

var Game = {};

Game.sheet = async function (id) {
  var g = Titles.map.get(id) || { id: id, name: id, size: 0, path: '', origin: 'package' }, body = h('div', null, bones(3, 'rw')), run = App.info && App.info.running === id;
  var start = run ? button(t('page.close.yes'), function () { closeGame(start).then(function (ok) { if (ok) { me.close(); P2(); } }); }) : button(t('page.start'), function () { launch(id, g.name, start).then(function (ok) { if (ok) { me.close(); P2(); } }); }, 'pri', 'play');
  var acts = h('div.acts', { 'data-g': 'acts' }, start, button(t('page.nav.cheats'), function () { openCheats(id, App.place); }, run ? 'pri' : '', 'wand'));
  function P2() { var p = Places[App.place]; if (p.tick) p.tick(1); }
  start.setAttribute('data-first', '');
  start.disabled = g.origin === 'none';
  var me = Sheets.open({ label: g.name, cls: 'gs', head: h('header.gh', null, backdrop(id), h('i.sh'), cover(id), h('div.body', null, h('h2', { text: g.name }), h('p', { text: [g.version && t('page.version', version(g.version)), g.at && t('page.games.installed', date(g.at))].filter(Boolean).join(', ') }), acts)), body: body });
  async function fill2() {
    try {
      var info = await api('TITLE', id), dlc = [];
      var roots = ['/user/addcont/' + id].concat(App.volumes.filter(function (v) { return v.kind !== 'usb' && v.kind !== 'internal'; }).map(function (v) { return v.path + '/user/addcont/' + id; }));
      for (var i = 0; i < roots.length; i++) {
        var folders = await api('LIST', roots[i]).then(function (r) { return r.rows; }, function () { return []; });
        for (var k = 0; k < folders.length; k++) if (folders[k].type === 'dir') {
          var inside = await api('LIST', join(roots[i], folders[k].name)).then(function (r) { return r.rows; }, function () { return []; });
          dlc.push({ label: folders[k].name, size: inside.reduce(function (n, f) { return n + Number(f.size || 0); }, 0) });
        }
      }
      if (!me.open) return;
      var rows = [], own = info.folder || (g.origin !== 'package' && g.origin !== 'none');
      if (info.base) rows.push(part(t('page.games.base'), info.base));
      if (info.patch) rows.push(part(t('page.games.patch'), info.patch, function () { remove('patch', '', t('page.games.patch'), info.patch); }));
      dlc.forEach(function (d, n) { rows.push(part(dlc.length > 1 ? t('page.games.dlc_n', n + 1) : t('page.games.dlc'), d.size, function () { remove('addon', d.label, t('page.games.dlc'), d.size); }, d.label)); });
      var drive = volumeOf(info.folder || info.base_path || g.path);
      var place = h('div.row.set', null, h('span.tx', null, h('span.t', { text: t('page.games.where') }), h('span.s.ltr', { text: info.folder || info.base_path || g.path || '–', dir: 'ltr' })), h('span.v', { text: drive ? volumeName(drive) : '' }));
      clear(body);
      if (g.origin === 'none') add(body, h('p.note.off-n', { text: t('page.games.gone_text') }));
      add(body, h('div.list', { 'data-g': 'list' }, rows, place, row({ lead: icon('trash'), title: t(own ? 'page.games.takeoff' : 'page.games.remove'), cls: 'danger', tap: function () { own ? takeOff(info.folder) : remove('app', '', '', g.size, info.patch, dlc.length); } })));
    } catch (e) { if (me.open) { clear(body); add(body, broken(e, function () { clear(body); add(body, bones(3, 'rw')); fill2(); })); } }
    if (me.open && lost()) Nav.settle();
  }
  function part(name, bytes, tap, more) { return row({ title: name, text: more, tail: [h('span.v', { text: size(bytes) }), tap && icon('trash')], tap: tap, label: tap && t('page.games.remove_part', name) }); }

  /* Nói rõ cái gì mất, cái gì còn. */
  async function remove(kind, label, what, bytes, patch, dlc) {
    var lines = kind === 'app' ? [t('page.games.remove.goes', size(bytes)), (patch > 0 || dlc > 0) && t('page.games.remove.with'), t('page.games.remove.stays')] : [t('page.games.remove.part_goes', size(bytes)), t(kind === 'patch' ? 'page.games.remove.patch_stays' : 'page.games.remove.dlc_stays')];
    if (!await ask({ picture: cover(id), title: kind === 'app' ? t('page.games.remove.title', g.name) : t('page.games.remove.part_title', what, g.name), text: lines, yes: t('page.remove'), danger: true })) return;
    Toast.show(t('page.games.removing', kind === 'app' ? g.name : what));
    try {
      var r = await api.apply(null, ['UNINSTALL', kind, id].concat(label ? [label] : [], [{ ms: 90000 }]));
      await Titles.read(true);
      Toast.show(t(r.gone === '1' ? 'page.games.removed' : 'page.games.still', kind === 'app' ? g.name : what));
      if (kind === 'app') { me.close(); Titles.changed(); } else { clear(body); add(body, bones(3, 'rw')); await fill2(); Places.games.refresh(); }
    } catch (e) { Toast.show(why(e), true); }
  }
  async function takeOff(folder) {
    if (!await ask({ picture: cover(id), title: t('page.games.takeoff.title', g.name), text: t('page.games.takeoff.text', folder || g.path), yes: t('page.takeoff'), danger: true })) return;
    try { await api('UNINSTALL', 'app', id, { ms: 90000 }); await Titles.read(true); me.close(); Places.games.refresh(); Toast.show(t('page.games.removed', g.name)); } catch (e) { Toast.show(why(e), true); }
  }
  fill2();
};
