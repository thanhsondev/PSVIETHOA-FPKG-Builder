/* Cài PKG có sẵn trên các ổ: tìm, chọn, cài đúng thứ tự (game, update, DLC), xem tiến độ. SPDX-License-Identifier: GPL-3.0-or-later */
var Install = { queue: Store.get('queue', []) };
var RANK = { app: 0, patch: 1, addon: 2 };

Install.save = function () {
  var extra = Install.queue.length - 40;
  if (extra > 0) Install.queue = Install.queue.filter(function (q) { return q.state === 'wait' || q.state === 'run' || extra-- <= 0; });
  Store.set('queue', Install.queue);
};
/* Hai tab của cùng một trình duyệt (mở biểu tượng hai lần) dùng chung hàng chờ: chỉ một tab được giao gói. Tab đó gia hạn ở mỗi lượt hỏi; im quá mười lăm
 * giây (đã đóng) thì tab kia nhận thay, và nhận cả hàng chờ đang lưu chứ không dùng bản của mình. */
var ME = Math.random().toString(36).slice(2);
Install.mine = function (take) {
  var o = Store.get('owner', null), now = Date.now();
  if (!take && o && o.id !== ME && Math.abs(now - o.at) < 15000) return false;
  Store.set('owner', { id: ME, at: now });
  return true;
};
/* true: tab này được giao gói. Hàng chờ trong tay luôn là bản mới nhất. */
Install.hold = function () {
  var held = (Store.get('owner', null) || {}).id === ME, mine = Install.mine();
  if (!held) Install.queue = Store.get('queue', []);
  return mine;
};
Install.live = function (q) { return q.state === 'wait' || q.state === 'run'; };
Install.waiting = function () { return Install.queue.filter(function (q) { return q.state === 'wait'; }); };

/* Giao cho máy những gói đang được phép chạy: update đợi game gốc, tối đa bốn gói một lúc. */
Install.next = async function () {
  if (Install.handing || !Install.queue.some(Install.live) && !Store.get('queue', []).some(Install.live) || !Install.hold()) return;
  Install.handing = true;
  try {
    Install.queue.forEach(function (q) { var w = q.id && Work.known[q.id]; if (w && q.state === 'run' && !Work.installing(w)) q.state = w.state; });
    for (var i = 0; i < Install.queue.length; i++) {
      var q = Install.queue[i];
      if (q.state !== 'wait') continue;
      var before = Install.queue.filter(function (o) { return o !== q && o.title && o.title === q.title && RANK[o.kind] < RANK[q.kind]; });
      if (before.some(function (o) { return o.state === 'wait' || o.state === 'run'; })) continue;
      if (before.some(function (o) { return o.state === 'failed'; }) && !Titles.map.has(q.title)) { q.state = 'held'; continue; }
      if (Work.installs.filter(Work.installing).length + Install.queue.filter(function (o) { return o.state === 'run' && !Work.known[o.id]; }).length >= 4) break;
      try { q.id = (await api('LOCAL_INSTALL', q.path, q.name, q.del ? 'delete' : 'keep', { ms: 60000 })).id; q.pid = Work.pid(); q.state = 'run'; } catch (e) {
        if (e.code === 'pkg_busy' || e.code === 'gone' || e.code === 'slow') break;
        q.state = 'failed'; q.error = [e.code, e.detail, e.sony];
        Toast.show(q.name + ': ' + why(e), true);
      }
    }
    Install.save();
  } finally { Install.handing = false; }
};

Places.install = (function () {
  var P = {}, el = {}, found = [], picked = new Set(), looking = false, stopIt = 0, bad = 0, del = Store.get('delete', false), lastFind = 0, where = '';

  P.build = function (root) {
    el.title = h('h1', { text: t('page.install.looking') });
    el.again = button(t('page.reload'), function () { find(); }, '', 'upd');
    el.list = vlist({ key: function (p) { return p.path; }, tall: tall(11.6, 14), render: item });
    el.card = h('div.card.list', null, bones(4, 'rw'));
    el.foot = h('p.note'); el.side = h('div.side', { 'data-g': 'side' });
    el.now = h('div'); el.pick = h('div.card.pick');
    add(el.side, [el.now, el.pick]);
    add(root, [h('div.head', null, el.title, h('div.tools', null, el.again)), h('div.two.rev', null, h('div.main', null, el.card, el.foot), el.side)]);
    Work.watch.install = function () { if (App.place !== 'install' || document.hidden) return; if (el.list.isConnected) paint(); else now(); };
  };
  P.reset = function () { el.sig = el.nowId = ''; };

  function state(p) {
    var q = Install.queue.filter(function (x) { return x.path === p.path && x.state !== 'gone'; }).pop(), w = q && q.id ? Work.known[q.id] : Work.installs.filter(function (x) { return x.path === p.path && Work.installing(x); })[0];
    if (w && (Work.installing(w) || q)) return { on: Work.installing(w), text: Work.line(w), part: Work.part(w), bad: w.state === 'failed' && !(w.fail && w.fail.code === 'pkg_cancelled'), done: w.state === 'done' };
    if (!q) return null;
    if (q.state === 'wait') return { on: true, text: t('page.install.waiting') };
    if (q.state === 'held') return { text: t('page.install.held'), bad: true };
    if (q.state === 'failed') return { text: q.error ? why(new Fail(q.error[0], q.error[1], q.error[2])) : t('page.failed'), bad: true };
    return q.state === 'done' ? { text: t('page.install.done_row'), done: true } : null;
  }

  function stand(path) { return !!path && (el.list.focusAt(path) || el.list.scrollTo(path)); }

  function about(p) {
    var where = place(parent(p.path));
    return [p.kind && t('page.install.kind.' + p.kind) + (p.kind === 'patch' && p.version ? ' ' + version(p.version) : ''), size(p.size), where].filter(Boolean).join(', ');
  }

  function item(p) {
    var s = state(p), mark = check(picked.has(p.path)), pic = p.icon ? cover(p.title, Net.packageIcon(p.path)) : cover(p.title || '', p.title && Titles.map.has(p.title) ? Net.icon(p.title) : null);
    var b = row({ lead: [s && s.on ? h('span.ckb') : mark, pic], title: p.name, text: s ? s.text : about(p), bad: s && s.bad, tap: function () {
      if (s && s.on) { Work.sheet(); return; }
      if (picked.has(p.path)) picked.delete(p.path); else picked.add(p.path);
      toggle(mark, 'on', picked.has(p.path));
      b.setAttribute('aria-pressed', picked.has(p.path));
      side();
    } });
    if (!(s && s.on)) b.setAttribute('aria-pressed', picked.has(p.path));
    if (s && s.on && s.part) { var x = bar(s.part); x.classList.add('under'); b.appendChild(x); }
    return b;
  }

  function sorted() {
    var groups = {};
    found.forEach(function (p) { var k = p.title || p.path; groups[k] = groups[k] || p.name; if (p.kind === 'app') groups[k] = p.name; });
    return found.slice().sort(function (a, b) { var x = groups[a.title || a.path], y = groups[b.title || b.path]; return x.localeCompare(y) || (a.title || a.path).localeCompare(b.title || b.path) || (RANK[a.kind] || 0) - (RANK[b.kind] || 0) || a.name.localeCompare(b.name); });
  }

  function paint() {
    setText(el.title, looking && !found.length ? t('page.install.looking') : found.length ? t('page.install.count', found.length) : t('page.nav.install'));
    toggle(el.card.closest('.two'), 'one', !looking && !found.length && !Work.installs.some(Work.installing));
    el.again.disabled = looking;
    if (found.length) {
      if (!el.list.isConnected) { clear(el.card); add(el.card, el.list); }
      var sig = sorted().map(function (p) { var s = state(p); return p.path + p.name + (s ? s.text + s.part : ''); }).join('\n');
      if (sig !== el.sig) { el.sig = sig; el.list.set(sorted().map(function (p) { return Object.assign({}, p); })); }
    } else if (!looking) {
      clear(el.card);
      add(el.card, empty('save2', t('page.install.none'), t('page.install.none_text'), button(t('page.reload'), function () { find(); }, 'pri')));
    }
    setText(el.foot, looking && found.length ? t('page.install.looking_more') : bad ? t('page.install.skipped', bad) : '');
    side(); now();
  }

  function side() {
    var list = found.filter(function (p) { return picked.has(p.path); }), bytes = list.reduce(function (n, p) { return n + p.size; }, 0), sig = list.map(function (p) { return p.path; }).join() + del;
    var live = Work.installs.some(Work.installing);
    sig += live + '|' + (found.length > 0);
    if (sig === el.pickSig && el.pick.firstChild) { return; }
    if (!found.length) el.pick.hidden = true;
    el.pickSig = sig;
    var act = Nav.cur(), was = el.pick.contains(act) ? (act.classList.contains('row') ? '.row' : '.btn') : '';
    clear(el.pick);
    var inside = App.volumes.filter(function (v) { return v.kind === 'internal'; })[0], sw = knob(del), need = bytes * 1.2 + 2 * 1073741824;
    if (!list.length) { add(el.pick, h('p.hint', { text: t('page.install.pick') })); }
    else {
      add(el.pick, [h('h2', { text: t('page.install.picked', list.length) }), h('p.s', { text: size(bytes) }), inside && need > inside.free && h('p.s.warn', { text: t('page.install.space', size(inside.free)) }),
        h('div.list', null, row({ title: t('page.install.delete'), tail: sw, tap: function (e) { del = !del; Store.set('delete', del); toggle(sw, 'on', del); e.currentTarget.setAttribute('aria-pressed', del); el.pickSig = list.map(function (p) { return p.path; }).join() + del + live + '|true'; } })),
        button(t('page.install.go', list.length), function (e) { begin2(list, e.currentTarget); }, 'pri')]);
    }
    toggle(el.pick, 'some', list.length > 0); toggle(el.side, 'some', list.length > 0);
    /* Đang chọn gói thì chỗ này dành cho nút Cài; tiến độ vẫn thấy ở dòng và ở góc trên. */
    el.now.hidden = list.length > 0; el.pick.hidden = !found.length || !list.length && !!Work.installs.filter(Work.installing).length;
    if (was && (el.pick.querySelector(was) || !stand(el.goal))) Nav.settle(el.pick.querySelector(was) || el.list.first());
  }

  async function begin2(list, b) {
    var run = App.info && App.info.running, clash = run && list.some(function (p) { return p.title === run; }), again = list.filter(function (p) { return p.kind === 'app' && Titles.map.has(p.title); });
    var no = list.filter(function (p) { return p.kind !== 'app' && p.title && p.kind && !Titles.map.has(p.title) && !list.some(function (o) { return o.kind === 'app' && o.title === p.title; }); });
    var lines = [clash && t('page.install.warn.running', App.info.running_name || run), again.length && t('page.install.warn.again', again.map(function (p) { return p.name; }).join(', ')), no.length && t('page.install.warn.nobase', no.map(function (p) { return p.name; }).join(', '))].filter(Boolean);
    if (lines.length && !await ask({ title: t('page.install.warn.title'), text: lines, yes: t('page.install.warn.yes') })) return;
    list = list.slice().sort(function (a, c) { return (RANK[a.kind] || 0) - (RANK[c.kind] || 0) || (a.version < c.version ? -1 : 1); });
    var paths = list.map(function (p) { return p.path; });
    Install.hold();
    Install.mine(true);
    Install.queue = Install.queue.filter(function (q) { return (q.state === 'wait' || q.state === 'run') || paths.indexOf(q.path) < 0; });
    list.forEach(function (p) { Install.queue.push({ path: p.path, name: p.name, title: p.title || '', kind: p.kind || 'app', icon: p.icon, del: del, state: 'wait' }); });
    Install.save();
    picked.clear();
    el.goal = paths[0]; /* nút Cài sắp biến mất: đứng ở dòng của gói đầu tiên, nơi tiến độ hiện ra */
    await busy(b, async function () { await Install.next(); await Work.poll(); });
    paint();
  }

  /* Thẻ mặt số: lượt cài đang chạy. */
  function now() {
    var w = Work.installs.filter(Work.installing), q = Install.waiting().length, one = w.filter(function (x) { return x.state === 'copying'; })[0] || w[0];
    if (!one) { if (el.now.firstChild) { var had = el.now.contains(Nav.cur()); clear(el.now); el.nowId = ''; if (had && !stand(el.nowPath)) Nav.settle(); } return; }
    if (el.nowId !== one.id) {
      el.nowId = one.id; el.nowPath = one.path;
      var hadIt = el.now.contains(Nav.cur()), src = Net.packageIcon(one.path), title = one.content_id.slice(7, 16);
      el.dial = dial(); el.pct = h('span.big'); el.line = h('p'); el.rate = h('p'); el.more = h('p.s');
      clear(el.now);
      add(el.now, h('div.card.now', null, backdrop(title, src), h('i.sh'), h('h2', { text: one.name }), h('div.dw', null, el.dial, h('span.num', null, el.pct, h('span.u', { text: '%' }))), el.line, el.rate, el.more, h('div.acts', null, button(t('page.stop'), function (e) { Work.stop(Work.known[el.nowId], e.currentTarget); }))));
      if (hadIt) Nav.settle(el.now.querySelector('.f'));
    }
    el.dial.set(Work.part(one));
    setText(el.pct, Math.floor(Work.part(one) * 100));
    setText(el.line, Work.line(one, true));
    setText(el.rate, one.state === 'copying' && Number(one.idle_ms) < 12000 ? Work.rate(one) : '');
    setText(el.more, w.length + q > 1 ? t('page.install.and', w.length + q - 1) : '');
  }

  function guess(p) {
    /* Không đọc được gói thì đoán từ tên tệp. */
    var n = p.file.toLowerCase(), id = /(PPSA|CUSA)\d{5}/i.exec(p.file);
    p.title = id ? id[0].toUpperCase() : '';
    p.kind = /dlc|addon|addcont|-ac\b/.test(n) ? 'addon' : /patch|update|\bupd\b|a0100-v01(?!00)/.test(n) ? 'patch' : 'app';
    p.name = p.file.replace(/\.f?pkg$/i, '');
    if (p.title && Titles.map.has(p.title)) p.name = Titles.name(p.title);
  }

  async function find() {
    if (looking) return;
    looking = true; bad = 0; found = []; el.sig = ''; lastFind = Date.now(); where = App.drives;
    if (Install.hold()) { Install.queue = Install.queue.filter(Install.live); Install.save(); }
    clear(el.card); add(el.card, bones(4, 'rw'));
    var run = ++stopIt, ask2 = true, todo = [];
    paint();
    async function read(p) {
      if (ask2) {
        try { Object.assign(p, await api('PKG_INFO', p.path)); p.size = Number(p.size) || p.bytes; p.icon = p.icon === '1'; if (!p.name) p.name = Titles.map.has(p.title) ? Titles.name(p.title) : p.file.replace(/\.f?pkg$/i, ''); delete p.rows; } catch (e) {
          if (e.code === 'bad_package') { bad++; return; }
          if (e.code === 'missing') return;
          if (e.code === 'not_here' || e.code === 'unknown_command') ask2 = false;
          guess(p);
        }
      } else guess(p);
      if (run === stopIt) { found.push(p); paint(); }
    }
    try {
      await Promise.all([readVolumes(), Titles.list ? 0 : Titles.read().catch(function () {})]);
      await findAll('*', '*pkg', { stop: function () { return run !== stopIt; }, each: function (rows) {
        rows.forEach(function (e) {
          var inner = e.path.replace(/^\/mnt\/ext\d+/, '');
          if (e.type !== 'file' || e.name[0] === '.' || !/\.f?pkg$/i.test(e.name) || /^\/(user\/(app|patch|addcont|bgft|download|appmeta|temp)|system)/i.test(inner)) return;
          todo.push(read({ path: e.path, file: e.name, name: e.name, size: Number(e.size), bytes: Number(e.size) }));
        });
      } });
      await Promise.all(todo);
      if (run !== stopIt) return;
      looking = false;
      picked.forEach(function (p) { if (!found.some(function (f) { return f.path === p; })) picked.delete(p); });
      paint();
    } catch (e) {
      if (run !== stopIt) return;
      looking = false;
      if (e.code !== 'gone') { clear(el.card); add(el.card, broken(e, find)); setText(el.title, t('page.nav.install')); el.again.disabled = false; }
    }
    if (App.place === 'install') { prefer(P, el.list.first()); if (lost()) Nav.settle(el.list.first()); }
  }

  P.show = function () { Work.poll(); if (!looking && (!found.length || where !== App.drives || Date.now() - lastFind > 120000)) find(); else paint(); };
  P.hide = function () { spot(P); };
  P.wake = function () { if (where !== App.drives && !looking) find(); else if (el.list.isConnected) paint(); };
  /* Cắm hay rút ổ: gói trên ổ đó hiện ra hoặc biến mất. Đang tìm dở thì tìm lại từ đầu. */
  P.drives = function () { looking = false; stopIt++; find(); };
  P.pick = function (path) { picked.add(path); el.sig = ''; el.pickSig = ''; };
  return P;
})();
