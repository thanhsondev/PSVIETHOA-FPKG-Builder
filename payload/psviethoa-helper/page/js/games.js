/* Game và ứng dụng: bìa của mọi thứ đã cài, bảng của từng game, gỡ và dump. SPDX-License-Identifier: GPL-3.0-or-later */
Places.games = (function () {
  var P = {}, el = {}, query = '', apps = false;

  P.build = function (root) {
    el.input = h('input.f', { type: 'text', placeholder: t('page.games.find'), 'aria-label': t('page.games.find'), value: query, autocomplete: 'off', spellcheck: 'false', on: { input: function () { query = el.input.value; paint(); }, go: function () { el.input.blur(); Nav.from = null; Nav.move('down'); } } });
    el.title = h('h1', { text: t('page.nav.games') });
    el.grid = vlist({ key: function (g) { return g.id; }, cols: function () { return App.phone ? 3 : 7; }, tall: function () { return (App.phone ? 32 : 36.6) + (STEPS[Store.get('text', 1)] - 1) * 5; }, render: function (g) { return h('div.gc' + (g.origin === 'none' ? '.gone2' : ''), null, tile(g, function () { Game.sheet(g.id); }, note(g))); } });
    el.body = h('div', null, h('div.games', null, bones(14, 'cs')));
    el.kind = segment([[false, t('page.un.games')], [true, t('page.un.apps')]], false, function (v) { apps = v; query = el.input.value = ''; el.grid.fresh(); paint(); });
    add(root, [h('div.head', null, el.title, el.kind, el.find = h('label.field.find', null, icon('search'), el.input, h('i.rg'))), el.body]);
  };
  function note(g) { return g.origin === 'web' ? t('page.un.web') : g.origin === 'none' ? t('page.games.gone') : g.origin === 'folder' ? t('page.games.folder') : g.origin === 'image' ? t('page.games.image') : g.size ? size(g.size) : ''; }

  function paint() {
    if (!Titles.apps.length) apps = false;
    el.kind.hidden = !Titles.apps.length;
    el.input.placeholder = t(apps ? 'page.un.find_app' : 'page.games.find');
    var all = apps ? Titles.apps : Titles.list || [], list = all.filter(function (g) { return g.origin !== 'none'; }).concat(all.filter(function (g) { return g.origin === 'none'; })), q = plain(query).trim(), found = q ? list.filter(function (g) { return plain(g.name + ' ' + g.id).indexOf(q) >= 0; }) : list;
    setText(el.title, list.length ? t(apps ? 'page.un.apps_count' : 'page.games.count', list.length) : t('page.nav.games'));
    el.find.hidden = !list.length;
    if (found.length && el.grid.isConnected) { el.grid.set(found); return; }
    clear(el.body);
    if (!list.length) add(el.body, empty('gamepad', t('page.home.nogames'), t('page.home.nogames_text'), button(t('page.nav.install'), function () { go('install'); }, 'pri')));
    else if (!found.length) add(el.body, empty('search', t('page.games.nomatch')));
    else { add(el.body, el.grid); el.grid.set(found); }
  }

  P.show = async function () {
    if (el.kind.place) el.kind.place();
    if (Titles.list) paint();
    try { await Titles.read(); if (el.body.isConnected) paint(); } catch (e) { if (e.code !== 'gone' && !Titles.list) { clear(el.body); add(el.body, broken(e, P.show)); } }
    if (App.place === 'games') { prefer(P, el.grid.first()); if (lost()) Nav.settle(el.grid.first()); }
  };
  P.titles = P.refresh = function () { if (el.body && el.body.isConnected && Titles.list) paint(); };
  P.reset = function () { query = ''; apps = false; };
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
  var g = Titles.map.get(id) || { id: id, name: id, size: 0, path: '', origin: 'package', made: '', game: true }, body = h('div', null, bones(3, 'rw')), run = App.info && App.info.running === id;
  var start = run ? button(t('page.close.yes'), function () { closeGame(start).then(function (ok) { if (ok) { me.close(); P2(); } }); }) : button(t('page.start'), function () { launch(id, g.name, start).then(function (ok) { if (ok) { me.close(); P2(); } }); }, 'pri', 'play');
  var acts = h('div.acts', { 'data-g': 'acts' }, start, g.game && button(t('page.nav.cheats'), function () { openCheats(id, App.place); }, run ? 'pri' : '', 'wand'));
  if (!g.game && !run) setText(start.lastChild, t('page.un.open'));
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
      var rows = [];
      if (info.base) rows.push(part(t('page.games.base'), info.base));
      if (info.patch) rows.push(part(t('page.games.patch'), info.patch, function () { remove('patch', '', t('page.games.patch'), info.patch); }));
      dlc.forEach(function (d, n) { rows.push(part(dlc.length > 1 ? t('page.games.dlc_n', n + 1) : t('page.games.dlc'), d.size, function () { remove('addon', d.label, t('page.games.dlc'), d.size); }, d.label)); });
      var drive = volumeOf(info.folder || info.base_path || g.path);
      var at = info.folder || info.base_path || g.path, place = h('div.row.set', null, h('span.tx', null, h('span.t', { text: Game.kind(g) }), h('span.s.ltr', { text: at || (g.origin === 'web' ? '' : '–'), dir: 'ltr' })), h('span.v', { text: drive && at ? volumeName(drive) : '' }));
      clear(body);
      if (g.origin === 'none') add(body, h('p.note.off-n', { text: t('page.games.gone_text') }));
      add(body, h('div.list', { 'data-g': 'list' }, rows, place,
        /* Game đã là thư mục thì không có gì để chép ra. */
        g.game && g.origin === 'package' && row({ lead: icon('save2'), title: t('page.dump.do'), tail: icon('chevr'), tap: function () { Dump.sheet(g, function () { me.close(); }); } }),
        row({ lead: icon('trash'), title: t(g.game ? 'page.un.do' : 'page.un.do_app'), cls: 'danger', tap: function (e) { removeAll(info.patch > 0 || dlc.length > 0, e.currentTarget); } })));
    } catch (e) { if (me.open) { clear(body); add(body, broken(e, function () { clear(body); add(body, bones(3, 'rw')); fill2(); })); } }
    if (me.open && lost()) Nav.settle();
  }
  function part(name, bytes, tap, more) { return row({ title: name, text: more, tail: [h('span.v', { text: size(bytes) }), tap && icon('trash')], tap: tap, label: tap && t('page.games.remove_part', name) }); }

  /* Gỡ riêng bản update hoặc một DLC: nói rõ cái gì mất, cái gì còn. */
  var remove = once(async function (kind, label, what, bytes) {
    if (!await ask({ picture: cover(id), title: t('page.games.remove.part_title', what, g.name), text: [t('page.games.remove.part_goes', size(bytes)), t(kind === 'patch' ? 'page.games.remove.patch_stays' : 'page.games.remove.dlc_stays')], yes: t('page.remove'), danger: true })) return;
    Toast.show(t('page.games.removing', what));
    try {
      var r = await api.apply(null, ['UNINSTALL', kind, id].concat(label ? [label] : [], [{ ms: 90000 }]));
      await Titles.read(true);
      Toast.show(t(r.gone === '1' ? 'page.games.removed' : 'page.games.still', what));
      clear(body); add(body, bones(3, 'rw')); await fill2(); Places.games.refresh();
    } catch (e) { Toast.show(why(e), true); }
  });

  /* Gỡ cả game. Máy cho biết nó là gói FPKG, bản gốc hay chạy từ thư mục; với thư mục và ảnh đĩa thì hỏi luôn có xoá nguồn không. */
  var removeAll = once(async function (more, b) {
    /* Cân một thư mục lớn mất tới 20 giây. Người dùng có thể đã đóng bảng trong lúc đó. */
    var from = await busy(b, function () { return api('GAME_SOURCE', id, { ms: 40000 }); }), all = false;
    if (!from || !me.open) return;
    if (from.running === '1') { Toast.show(t('page.err.running'), true); return; }
    /* held: công cụ gắn đang chạy và sẽ đưa game trở lại chừng nào tệp game còn đó, nên chỉ gỡ được khi xoá luôn tệp. */
    var source = from.source, free = source && !from.blocked, held = from.held === '1', kind = source || (g.origin === 'web' ? 'web' : from.origin === 'package' ? from.made || 'package' : ''), answer = false;
    var lines = [h('p', { text: kind ? t('page.un.' + kind + '_text') : t('page.games.gone_text') })], tog = null;
    if (source) lines.push(h('p.ltr.pathline', { text: from.path, dir: 'ltr' }));
    else if (g.size) lines.push(h('p', { text: [t('page.games.remove.goes', size(g.size)), more && t('page.games.remove.with')].filter(Boolean).join(' ') }));
    if (kind === 'retail' && g.game) lines.push(h('p.bad', { text: t('page.un.retail_warn') }));
    if (held || from.origin === 'tool') lines.push(h('p' + (held ? '.bad' : ''), { text: !from.tool ? t('page.un.tool_any') : t(held ? 'page.un.holds' : 'page.un.tool', from.tool) }));
    if (g.game) lines.push(h('p', { text: t('page.games.remove.stays') }));
    if (source && !free) lines.push(h('p', { text: t('page.un.blocked.' + from.blocked, from.blocked === 'shared' ? Titles.name(from.other) : from.other) }));
    var yes = button(t('page.remove'), function () { answer = true; sheet.close(); }, 'red'), no = button(t('page.cancel'), function () { sheet.close(); });
    no.setAttribute('data-first', '');
    if (free) {
      var sw = knob(false);
      tog = h('div.list', { 'data-g': 'list' }, row({ lead: icon('trash'), title: t('page.un.' + source), text: t(from.partial === '1' ? 'page.un.frees_more' : 'page.un.frees', size(from.bytes)), tail: sw, tap: function (e) { all = !all; toggle(sw, 'on', all); e.currentTarget.setAttribute('aria-pressed', all); setText(yes.lastChild, t(all ? 'page.un.both' : 'page.remove')); yes.disabled = held && !all; keeps.hidden = all || held; } }));
      tog.firstChild.setAttribute('aria-pressed', 'false');
      var keeps = h('p.note', { text: t('page.un.keeps') });
      keeps.hidden = held;
    }
    yes.disabled = held;
    var sheet, closed = new Promise(function (done) {
      sheet = Sheets.open({ cls: 'ask', label: t('page.games.remove.title', g.name), onclose: done, foot: [no, yes],
        body: [h('div.askb', null, cover(id), h('div.tx', null, h('h2', { text: t('page.games.remove.title', g.name) }), kind && has('page.un.kind.' + kind) && h('span.tag.kind', { text: t('page.un.kind.' + kind) }), lines)), tog, free && keeps] });
    });
    await closed;
    if (!answer) return;
    Toast.show(t('page.games.removing', g.name));
    try {
      var off = function () { return api('UNINSTALL', 'app', id, { ms: 90000 }); }, r = held ? null : await off(), still = r && r.gone !== '1';
      /* Chưa gỡ xong thì chưa đụng tới tệp gốc. */
      if (all && !still) await Work.run(t('page.un.deleting', g.name), ['delete'], [from.path], async function (j) {
        var ok = j.state === 'done' && !j.failed;
        j.seen = true;
        readVolumes().catch(noop);
        /* Tệp game đi trước thì công cụ kia không còn gì để đưa trở lại; giờ mới gỡ biểu tượng. Xoá chưa hết thì chưa gỡ. */
        if (held && ok) try { await off(); await Titles.read(true); Titles.changed(); } catch (e) { Toast.show(why(e), true); return; }
        Toast.show(t(ok ? 'page.un.deleted' : held ? 'page.un.kept' : 'page.un.not_all', g.name), !ok);
      });
      await Titles.read(true);
      if (still) Toast.show(t(all ? 'page.un.later' : 'page.games.still', g.name));
      else if (!all) Toast.show(t('page.games.removed', g.name));
      me.close();
      Titles.changed();
    } catch (e) { Toast.show(why(e), true); }
  });
  fill2();
};

/* "FPKG", "Game gốc", "Thư mục"…: game này đến từ đâu, nói bằng một hai chữ. */
Game.kind = function (g) {
  if (g.origin === 'web') return t('page.un.web_text');
  if (g.origin === 'folder' || g.origin === 'image') return t('page.un.kind.' + g.origin);
  if (g.origin === 'tool') return t('page.un.kind.folder');
  return g.origin === 'package' ? t('page.un.kind.' + (g.made || 'package')) : t('page.games.where');
};
