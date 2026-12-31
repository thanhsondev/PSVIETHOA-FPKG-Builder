/* Cheat: game đang chạy mở sẵn; công tắc cho lần chạy này, "Tự bật" cho mọi lần mở game. SPDX-License-Identifier: GPL-3.0-or-later */
var ENGINES = { etahen: 'etaHEN', cheatrunner: 'CheatRunner' };

Places.cheats = (function () {
  var P = {}, el = {}, all = null, open = '', data = null, rows = new Map(), timer = 0, origin = '', sig = '', sent = 0, got = 0, drawn = '';

  P.build = function (root) {
    el.list = h('div.lv'); el.game = h('div.gv', { hidden: true });
    add(root, [el.list, el.game]);
    paintList();
  };
  P.reset = function () { sig = drawn = ''; rows.clear(); open = ''; el.art = null; clearTimeout(timer); };

  /* ── Các game có cheat ── */
  function paintList(e) {
    var look2 = e || !all ? '' : [all.other, all.other_active, all.code, all.partial].concat(all.rows.map(function (g) { return [g.title, g.name, g.cheats, g.on, g.paused, g.fits, g.installed].join(); })).join('|');
    if (look2 && look2 === drawn && el.list.firstChild) return;
    drawn = look2;
    var act = Nav.cur(), held = el.list.contains(act) ? act.dataset.t || '-' : '';
    drawList(e);
    if (held) Nav.settle(el.list.querySelector('[data-t="' + held + '"]') || el.list.querySelector('.f'));
  }
  function drawList(e) {
    clear(el.list);
    var tools = h('div.tools', { 'data-g': 'tools' }, button(t('page.cheats.find'), function () { Finder.sheet(); }, '', 'globe'), button(t('page.cheats.usb'), function () { Finder.usb(); }, '', 'usb'));
    if (e) { add(el.list, broken(e, P.show)); return; }
    if (!all) { add(el.list, [h('div.head', null, h('h1', { text: t('page.nav.cheats') })), h('div.games', null, bones(6, 'cs'))]); return; }
    if (!all.rows.length) { add(el.list, empty('wand', t('page.cheats.none'), t('page.cheats.none_text'), tools)); return; }
    var total = all.rows.reduce(function (n, r) { return n + Number(r.cheats); }, 0);
    add(el.list, [h('div.head', null, h('h1', { text: t('page.cheats.count', total) }), tools), notices(all),
      h('div.games', { 'data-g': 'list' }, all.rows.map(function (g) {
        var note = g.paused === '1' ? t('page.cheats.paused_short') : Number(g.on) ? t('page.cheats.on', g.on) : g.installed !== '1' ? t('page.cheats.not_installed') : g.fits === '0' ? t('page.cheats.other_version') : t('page.cheats.count', g.cheats);
        var b = tile({ id: g.title, name: g.name || g.title }, function () { if (!el.list.hidden) show(g.title); }, note);
        toggle(b, 'live', Number(g.on) > 0);
        b.dataset.t = g.title;
        return b;
      })), all.partial === '1' && h('p.note', { text: t('page.cheats.partial') })]);
  }

  /* Điều cần biết trước khi bật: công cụ cheat khác, firmware 14, tự bật đang tạm dừng. */
  function notices(r, game) {
    var out = [];
    if (game && r.paused === '1') out.push(note('warn', t('page.cheats.paused'), button(t('page.cheats.resume'), function (e) {
      busy(e.currentTarget, async function () { await cheat('CHEAT_RESUME', open); settled(); await read(); });
    })));
    if (r.other) out.push(note('warn', t(r.other_active === '1' ? 'page.cheats.other_active' : 'page.cheats.other', ENGINES[r.other] || r.other)));
    var code = game ? all && all.code : r.code;
    if (code === '0') out.push(note('warn', t('page.cheats.code'), button(t('page.cheats.code_yes'), async function (e) {
      var b = e.currentTarget;
      if (await ask({ title: t('page.cheats.code_title'), text: t('page.cheats.code_text'), yes: t('page.cheats.code_yes'), danger: true })) busy(b, async function () { await cheat('CHEAT_OPTION', 'code', 'on'); settled(); sig = drawn = ''; await P.list(); if (open) await read(); });
    })));
    return out.length ? h('div.notes', null, out) : null;
  }
  function note(glyph, text, action) { return h('div.nt', null, icon(glyph), h('span', { text: text }), action); }

  /* ── Một game ── */
  async function show(id) {
    open = id; data = null; sig = ''; rows.clear();
    el.list.hidden = true; el.game.hidden = false;
    window.scrollTo(0, 0);
    clear(el.game);
    add(el.game, h('div.two', null, h('div.side.gc2', null, (el.art = { id: id, back: backdrop(id), cover: cover(id) }).back, h('i.sh'), h('div.who', null, el.art.cover, h('span.tx', null, h('h1', { text: Titles.name(id) })))), h('div.main', null, h('div.card', null, bones(6, 'rw')))));
    Back.sync();
    try { await read(); } catch (e) { clear(el.game.querySelector('.main')); add(el.game.querySelector('.main'), broken(e, function () { show(id); })); }
    if (open === id) { Nav.prefer(el.game.querySelector('.main-b')); if (lost()) Nav.settle(el.game.querySelector('.f')); }
  }

  function level(list) {
    var was = open;
    open = ''; origin = ''; data = null; sig = '';
    clearTimeout(timer);
    el.list.hidden = false; el.game.hidden = true;
    if (list) { window.scrollTo(0, 0); paintList(); Nav.settle(); Nav.focus(el.list.querySelector('[data-t="' + was + '"]') || el.list.querySelector('.f'), true); }
  }

  /* Câu trả lời đã lên đường trước lần gạt công tắc gần nhất (settled) thì bỏ: nó còn mang trạng thái cũ. */
  async function read() {
    var id = open, n = ++sent;
    try {
      var r = await cheat('CHEAT_LIST', id);
      if (open !== id || n <= got) return;
      got = n;
      data = r;
      paint();
    } finally { again(); }
  }
  function settled() { got = sent; }

  /* Đọc lại khi game đang chạy hoặc còn cheat đang đợi. */
  function again() {
    clearTimeout(timer);
    if (!open || !data || App.place !== 'cheats') return;
    if (data.running === '1' || data.rows.some(function (c) { return c.state === 'waiting'; })) timer = setTimeout(function () { if (document.hidden) again(); else read().catch(noop); }, App.idle() ? 15000 : 2500);
  }

  function state(c) {
    var args = (c.detail || '').split('|');
    if (c.state === 'waiting') return [c.reason ? reason(c) : t('page.cheats.waiting')];
    if (c.state === 'applied') return c.late === '1' ? [c.after_ms !== undefined ? t('page.cheats.applied_late', Math.max(1, Math.round(c.after_ms / 1000))) : t('page.cheats.applied_unseen'), 'warn'] : [t('page.cheats.applied'), 'ok'];
    if (c.state === 'failed') return [reason(c), 'bad'];
    if (c.state === 'changed') return [t('page.cheats.changed'), 'bad'];
    if (c.fits === '0') return [t('page.err.cheat_wrong_version', version(args[0]), version(args[1]))];
    return [''];
  }
  function reason(c) { return c.reason ? why(new Fail('cheat_' + c.reason, c.detail)) : t('page.cheats.failed'); }

  function paint() {
    var on = data.running === '1', list = data.rows.filter(function (r) { return r._ === 'CHEAT'; }), files = data.rows.filter(function (r) { return r._ === 'FILE'; });
    var now = [on, data.paused, data.other, data.other_active, data.version, Number(data.on) > 0, list.map(function (c) { return c.cheat + c.fits; }).join(), files.map(function (f) { return f.file + f.problem; }).join()].join('|');
    if (now !== sig) { sig = now; frame(on, list, files); }
    list.forEach(function (c) { var r = rows.get(c.cheat); if (r) r.set(c); });
    if (el.count) setText(el.count, Number(data.on) ? t('page.cheats.on', data.on) : on ? t('page.home.running') : t('page.cheats.not_running'));
  }

  function frame(on, list, files) {
    var act = Nav.cur(), mine = el.game.contains(act), key = mine && act.closest('[data-c]'), part = key && (act.classList.contains('auto') ? '.auto' : '.main-b'), y = window.pageYOffset, first = !el.game.querySelector('.crow');
    key = key && key.dataset.c;
    rows.clear();
    clear(el.game);
    el.count = h('p.s');
    var art = el.art && el.art.id === open ? el.art : el.art = { id: open, back: backdrop(open), cover: cover(open) };
    var side = h('div.side.gc2', { 'data-g': 'side' }, art.back, h('i.sh'), h('div.who', null, art.cover, h('span.tx', null, h('h1', { text: data.name || Titles.name(open) }), data.version && h('p.s', { text: t('page.version', version(data.version)) }), el.count)),
      h('div.acts', null,
        !on && data.installed === '1' && button(t('page.start'), function (e) { launch(open, data.name, e.currentTarget).then(function (ok) { if (ok) read().catch(noop); }); }, 'pri', 'play'),
        Number(data.on) > 0 && button(t('page.cheats.alloff'), function (e) { busy(e.currentTarget, async function () { var r = await cheat('CHEAT_OFF'); settled(); Toast.show(t('page.cheats.off_done', r.off)); await read(); }); }),
        button(t('page.cheats.more'), function () { Finder.sheet(open, data.name, data.version); }, '', 'globe'), button(t('page.cheats.usb'), function () { Finder.usb(open); }, '', 'usb'),
        files.some(function (f) { return f.ours === '1'; }) && button(t('page.cheats.files'), function () { fileSheet(files); }, '', 'doc')));
    var main = h('div.main', null, notices(data, true)), groups = [];
    if (!on && data.installed === '1' && list.some(function (c) { return c.fits !== '0'; })) add(main, h('p.lead', { text: t('page.cheats.next_start') }));
    files.forEach(function (f) {
      var mineC = list.filter(function (c) { return c.file === f.file; }), g = groups.filter(function (x) { return x.fits === f.fits && x.made === f.made_for; })[0];
      if (f.problem) { groups.push({ fits: '0', made: '', bad: f, list: [] }); return; }
      if (!g) groups.push(g = { fits: f.fits, made: f.made_for, list: [] });
      g.list = g.list.concat(mineC);
    });
    /* Tệp XML có thể chứa nhiều bản: cheat lạc nhóm vẫn phải hiện. */
    groups.sort(function (a, b) { return order(a) - order(b); });
    function order(g) { return g.fits === '1' ? 0 : g.fits === '-1' ? 1 : 2; }
    groups.forEach(function (g) {
      if (g.bad) { add(main, h('p.lead.bad', { text: fileName(g.bad.file) + ': ' + why(new Fail('cheat_' + g.bad.problem.split('|')[0], g.bad.problem.split('|').slice(1).join('|'))) })); return; }
      if (!g.list.length) return;
      if (g.fits === '0') add(main, h('p.lead', { text: t('page.cheats.for_other', version(g.made), version(data.version)) }));
      else if (g.fits === '-1' && g.made) add(main, h('p.lead', { text: t('page.cheats.maybe', version(g.made)) }));
      add(main, h('div.card.list', { 'data-g': 'list' }, g.list.map(function (c) { var r = cheatRow(c, on, g.fits !== '0' && c.fits !== '0'); rows.set(c.cheat, r); return r.el; })));
    });
    if (!list.length) add(main, empty('wand', t('page.cheats.none_here'), '', button(t('page.cheats.more'), function () { Finder.sheet(open, data.name, data.version); }, 'pri', 'globe')));
    add(el.game, h('div.two', null, side, main));
    if (first) Array.prototype.slice.call(main.querySelectorAll('.crow'), 0, 6).forEach(function (r, i) { r.classList.add('rise'); r.style.animationDelay = i * 45 + 'ms'; });
    window.scrollTo(0, first ? 0 : y);
    var want = key && el.game.querySelector('[data-c="' + key + '"] ' + part);
    if (mine || lost()) Nav.settle(want || (first ? main.querySelector('.main-b') : null) || el.game.querySelector('.f'));
  }

  /* Đang chạy: công tắc bật ngay, "Tự bật" bên cạnh. Chưa chạy: công tắc chính là tự bật. */
  function cheatRow(c, on, usable) {
    var once = c.kind === 'button', sw = once ? h('span.use', { text: t('page.cheats.press') }) : knob(false), line = h('span.s'), cur = c, main, auto = null, mark = check(false);
    var tx = h('span.tx', null, h('span.t', { text: c.name }), c.hint && h('span.s', { text: c.hint }), line);
    main = usable && (on || !once) ? h('button.row.f.main-b', { tap: function () { on ? now() : later(main); } }, tx, h('span.tl', null, sw)) : h('div.row.dead', null, tx);
    if (usable && on && !once) auto = h('button.auto.f', { tap: function () { later(auto); } }, mark, h('span', { text: t('page.cheats.auto') }));
    async function now() {
      var want = cur.on !== '1' || once;
      if (!once) toggle(sw, 'on', want);
      await busy(main, async function () {
        try { var r = await cheat('CHEAT_SET', open, cur.cheat, want ? 'on' : 'off'); settled(); set(r.rows[0]); if (once) Toast.show(t('page.cheats.pressed', cur.name)); } catch (e) {
          settled(); set(cur);
          setText(line, why(e)); line.className = 's bad';
          me.held = Date.now() + 6000;
          throw e;
        }
      });
      read().catch(function () {});
    }
    async function later(b) {
      var want = cur.auto !== '1';
      toggle(on ? mark : sw, 'on', want);
      if (await busy(b, async function () { var r = await cheat('CHEAT_AUTO', open, cur.cheat, want ? 'on' : 'off'); settled(); set(r.rows[0]); return true; }) === undefined) set(cur);
    }
    function set(n) {
      cur = n;
      if (!once) toggle(sw, 'on', on ? n.on === '1' : n.auto === '1');
      toggle(mark, 'on', n.auto === '1');
      if (!once && usable) main.setAttribute('aria-pressed', (on ? n.on : n.auto) === '1');
      if (auto) { auto.setAttribute('aria-pressed', n.auto === '1'); toggle(auto, 'sel', n.auto === '1'); }
      if (me.held > Date.now()) return;
      var s = usable ? state(n) : [''];
      if (n.state === 'applied' && !s[1]) s = [''];
      setText(line, n.state === 'applied' && s[1] === 'ok' ? '' : s[0]);
      line.className = 's' + (s[1] ? ' ' + s[1] : '');
    }
    var me = { el: h('div.crow', { 'data-c': c.cheat }, main, auto), set: set, held: 0 };
    set(c);
    return me;
  }

  /* Tệp do PSVIETHOA giữ: xoá được. */
  function fileSheet(files) {
    var body = h('div.list', { 'data-g': 'list' });
    files.forEach(function (f) {
      add(body, row({ lead: icon('doc'), title: fileName(f.file), text: f.problem ? why(new Fail('cheat_' + f.problem)) : t('page.cheats.count', f.cheats) + (f.author ? ', ' + f.author : ''), tail: f.ours === '1' && icon('trash'), label: t('page.cheats.delete', fileName(f.file)),
        tap: f.ours === '1' && async function () {
          if (!await ask({ title: t('page.cheats.delete', fileName(f.file)), text: t('page.cheats.delete_text'), yes: t('page.delete'), danger: true })) return;
          try { await cheat('CHEAT_DELETE', f.file); delete Finder.taken[fileName(f.file)]; me.close(); await read(); } catch (e) { Toast.show(why(e), true); }
        } }));
    });
    var me = Sheets.open({ title: t('page.cheats.files'), body: body, foot: button(t('page.done'), function () { me.close(); }, 'pri') });
  }

  P.changed = function (id) { settled(); if (open && (!id || id === open)) read().catch(noop); P.list().catch(noop); };
  P.list = newest(function () { return cheat('CHEATS'); }, function (r) {
    all = r;
    all.rows.sort(function (a, b) { return b.running - a.running || b.on - a.on || b.installed - a.installed || a.name.localeCompare(b.name); });
    if (!open && App.place === 'cheats') paintList();
  });

  P.show = async function (id) {
    Titles.read().catch(function () {});
    if (!id) origin = '';
    if (id) { P.list().catch(function () {}); if (open !== id || !data) await show(id); else read().catch(noop); return; }
    if (open) { read().catch(noop); P.list().catch(noop); return; }
    if (!all) paintList();
    try {
      await P.list();
      if (App.place === 'cheats' && !open && all.running && all.rows.some(function (r) { return r.title === all.running; })) await show(all.running);
      else if (App.place === 'cheats' && lost()) Nav.settle(el.list.querySelector('.f'));
    } catch (e) { if (e.code !== 'gone') paintList(e); }
  };
  P.hide = function () { clearTimeout(timer); spot(P); };
  /* Game vừa mở hay vừa đóng thì đọc ngay; còn lại thưa thôi, đủ để thấy điều điện thoại vừa đổi. */
  P.tick = function (n) {
    if (open) { if (data && ((App.info.running === open) !== (data.running === '1') || data.running !== '1' && n % 4 === 0)) read().catch(noop); } else if (all && n % 5 === 0) P.list().catch(noop);
  };
  /* Vào từ Trang chủ hay từ bảng của game thì ○ về lại đúng nơi đó; vào từ danh sách thì về danh sách. */
  P.back = function () {
    if (!open) return false;
    var to = origin;
    level(!to);
    if (to) go(to);
    return true;
  };
  P.comes = function (from) { origin = from; };
  return P;
})();

/* Mở cheat của một game từ nơi khác. */
function openCheats(id, from) { Places.cheats.comes(from); go('cheats', id); Places.cheats.comes(from); }

/* ── Lấy cheat: ba bộ sưu tập công khai trên GitHub, hoặc ổ USB ── */
var Finder = {
  sources: [['etaHEN/PS5_Cheats', 'main', '', true], ['GoldHEN/GoldHEN_Cheat_Repository', 'main', '', true], ['TeeKay87/HEN-Cheats-Collection', 'master', 'cheats/', false]],
  kinds: ['json', 'shn', 'mc4'], lists: {}, taken: {}
};

Finder.parse = function (name) {
  var m = /^([A-Za-z]{4}\d{5})(?:_(\d+(?:\.\d+)+))?(?=[_.])/.exec(name);
  return m && /^[A-Za-z0-9._-]{1,128}$/.test(name) && name.indexOf('..') < 0 ? { id: m[1].toUpperCase(), version: m[2] || '' } : null;
};

/* "01.004.000" và "1.4" là một. */
Finder.same = function (a, b) {
  var norm = function (v) { return v.split('.').map(Number).join('.').replace(/(\.0)+$/, ''); };
  return !!a && !!b && norm(a) === norm(b);
};

Finder.get = async function (url, kind) {
  var stop = new AbortController(), timer = setTimeout(function () { stop.abort(); }, 30000);
  try {
    var r = await Net.web(url, { signal: stop.signal, credentials: 'omit', referrerPolicy: 'no-referrer' });
    if (!r.ok) throw new Error('HTTP ' + r.status);
    return await r[kind]();
  } finally { clearTimeout(timer); }
};

/* Danh sách của một bộ: [tên tệp, tên game, loại]. Giữ trong trang tới khi đóng. */
Finder.list = async function (s) {
  if (Finder.lists[s[0]]) return Finder.lists[s[0]];
  var out = [], put = function (name, game, kind) { var p = Finder.parse(name); if (p && name.toLowerCase().slice(-kind.length - 1) === '.' + kind) out.push({ name: name, game: game, kind: kind, id: p.id, version: p.version, from: s }); };
  if (s[3]) {
    var pages = await Promise.all(Finder.kinds.map(function (k) { return Finder.get('https://raw.githubusercontent.com/' + s[0] + '/' + s[1] + '/' + k + '.txt', 'text'); }));
    pages.forEach(function (text, i) { text.split('\n').forEach(function (line) { var at = line.indexOf('='); if (at > 0 && line[0] !== '#') put(line.slice(0, at).trim(), line.slice(at + 1).trim(), Finder.kinds[i]); }); });
  } else {
    var tree = await Finder.get('https://api.github.com/repos/' + s[0] + '/git/trees/' + s[1] + '?recursive=1', 'json');
    tree.tree.forEach(function (n) { var p = n.path.indexOf(s[2]) === 0 ? n.path.slice(s[2].length).split('/') : []; if (p.length === 2 && Finder.kinds.indexOf(p[0]) >= 0) put(p[1], '', p[0]); });
  }
  return Finder.lists[s[0]] = out;
};

Finder.take = async function (name, blob, id) {
  var up = await post('/inbox/' + encodeURIComponent(name), blob, 60000);
  var r = await cheat('CHEAT_IMPORT', up.path, name, id || '');
  Finder.said(r);
};
Finder.said = function (r) {
  if (r.fits === '0') Toast.show(t('page.cheats.added_other', Titles.name(r.title), version(r.made_for), version(r.version)), true);
  else Toast.show(t('page.cheats.added', r.cheats, Titles.name(r.title)));
  Places.cheats.changed(r.title);
};

Finder.sheet = function (id, name, installed) {
  var body = h('div', null, h('p.note', { text: t('page.cheats.searching') }), h('div.list', null, bones(5, 'rw')));
  var me = Sheets.open({ title: id ? t('page.cheats.find_for', name || id) : t('page.cheats.find'), cls: 'tall', body: body, foot: button(t('page.done'), function () { me.close(); }, 'pri'), onclose: function () { clearTimeout(Finder.timer); Finder.timer = setTimeout(function () { Finder.lists = {}; }, 600000); } });
  clearTimeout(Finder.timer); /* danh sách hàng nghìn dòng: mười phút không dùng thì bỏ */
  (async function load() {
    try {
      if (!Titles.list) await Titles.read();
      var missing = [], lists = await Promise.all(Finder.sources.map(function (s) { return Finder.list(s).catch(function () { missing.push(s[0].split('/')[0]); return []; }); }));
      if (!me.open) return;
      clear(body);
      if (missing.length === 3) { add(body, empty('globe', t('page.cheats.offline'), t('page.cheats.offline_text'), button(t('page.retry'), function () { clear(body); add(body, bones(5, 'rw')); load(); }, 'pri'))); Nav.settle(); return; }
      var seen = {}, found = [].concat.apply([], lists).filter(function (f) { if ((id ? f.id !== id : !Titles.map.has(f.id)) || seen[f.name]) return false; seen[f.name] = 1; return true; });
      found.forEach(function (f) { f.fits = Finder.same(f.version, f.id === id ? installed : (Titles.map.get(f.id) || {}).version); });
      found.sort(function (a, b) { return b.fits - a.fits || Titles.name(a.id).localeCompare(Titles.name(b.id)) || (a.version < b.version ? 1 : -1); });
      if (missing.length) add(body, h('p.note', { text: t('page.cheats.unreachable', missing.join(', ')) }));
      if (!found.length) { add(body, empty('wand', t('page.cheats.nothing'), id ? '' : t('page.cheats.nothing_text'))); Nav.settle(); return; }
      var list = vlist({ key: function (f) { return f.name; }, tall: tall(10, 13), render: function (f) {
        var got = Finder.taken[f.name], pill = h('span.use', { text: t(got ? 'page.cheats.taken' : 'page.cheats.get') });
        return row({ lead: cover(f.id), title: Titles.name(f.id), text: (f.version ? t('page.version', version(f.version)) : f.name) + (f.fits ? ', ' + t('page.cheats.fits') : ''), tail: pill, cls: got ? 'taken' : f.fits ? 'fit' : '', tap: function (e) {
          var b = e.currentTarget;
          busy(b, async function () {
            var blob;
            try { blob = await Finder.get('https://raw.githubusercontent.com/' + f.from[0] + '/' + f.from[1] + '/' + f.from[2] + f.kind + '/' + f.name, 'blob'); } catch (x) { throw new Fail('download', f.name); }
            await Finder.take(f.name, blob, f.id);
            Finder.taken[f.name] = 1;
            setText(pill, t('page.cheats.taken')); b.classList.add('taken'); b.classList.remove('fit');
          });
        } });
      } });
      add(body, h('div.list', null, list));
      list.set(found);
      Nav.settle(list.first());
    } catch (e) { if (me.open) { clear(body); add(body, broken(e)); Nav.settle(); } }
  })();
};

/* Tệp cheat trên ổ USB: helper tìm, đọc và giữ một bản của riêng nó; tệp trên USB không bị đụng tới. */
Finder.usb = async function (id) {
  await readVolumes().catch(noop); /* ổ có thể vừa được cắm hay vừa rút */
  var drives = App.volumes.filter(function (v) { return v.kind === 'usb'; });
  var body = h('div', null, h('div.list', null, bones(3, 'rw')));
  var me = Sheets.open({ title: t('page.cheats.usb'), cls: 'tall', body: body, foot: button(t('page.done'), function () { me.close(); }, 'pri') });
  if (!drives.length) { clear(body); add(body, empty('usb', t('page.nousb'), t('page.cheats.usb_text'))); return; }
  try {
    var found = [];
    for (var i = 0; i < drives.length; i++) for (var k = 0; k < 4 && me.open; k++) found = found.concat(await findAll(drives[i].path, '*.' + ['json', 'shn', 'mc4', 'xml'][k], { stop: function () { return !me.open; } }));
    found = found.filter(function (f) { var p = Finder.parse(f.name); return p && f.name[0] !== '.' && (!id || p.id === id); });
    if (!me.open) return;
    clear(body);
    if (!found.length) { add(body, empty('usb', t('page.cheats.usb_none'), t('page.cheats.usb_text'))); return; }
    add(body, h('div.list', { 'data-g': 'list' }, found.map(function (f) {
      var p = Finder.parse(f.name), pill = h('span.use', { text: t('page.cheats.get') });
      return row({ lead: cover(p.id), title: Titles.name(p.id), text: f.name, tail: pill, tap: function (e) {
        var b = e.currentTarget;
        busy(b, async function () {
          try { Finder.said(await cheat('CHEAT_IMPORT', f.path, f.name, p.id)); } catch (x) { throw x.code === 'cheat_bad_request' ? new Fail('not_here') : x; }
          setText(pill, t('page.cheats.taken')); b.classList.add('taken');
        });
      } });
    })));
    Nav.settle(body.querySelector('.f'));
  } catch (e) { if (me.open) { clear(body); add(body, broken(e)); } }
};

/* Tìm trên một ổ (hoặc "*") rồi trả mọi kết quả; o.each nhận từng đợt trong lúc tìm, o.stop() dừng giữa chừng. */
async function findAll(root, pattern, o) {
  var id = (await api('JOB_START', 'find', root, pattern)).id, out = [], at = 0, r;
  try {
    do {
      r = await api('JOB_RESULTS', id, String(at), '400');
      if (r.rows.length) { out = out.concat(r.rows); at = Number(r.next); if (o && o.each) o.each(r.rows); }
      if (r.more !== '1' && Work.live(r)) await wait(300);
      if (o && o.stop && o.stop()) break;
    } while (r.more === '1' || Work.live(r));
    if (r.state === 'failed') throw new Fail('io', root);
  } finally { api('JOB_DROP', id).catch(function () {}); }
  return out;
}
