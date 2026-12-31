/* Save: theo người dùng và game, chép ra ổ USB. Khôi phục làm bằng ứng dụng trên máy tính. SPDX-License-Identifier: GPL-3.0-or-later */
Places.saves = (function () {
  var P = {}, el = {}, users = [], saves = null, user = '', picked = new Set(), turn = 0;

  P.build = function (root) {
    el.title = h('h1', { text: t('page.nav.saves') }); el.users = h('div.chips', { 'data-g': 'pick' });
    el.list = vlist({ key: function (s) { return s.path; }, tall: tall(10.4), render: item });
    el.card = h('div.card.list', null, bones(5, 'rw')); el.side = h('div.side.card.acts-s', { 'data-g': 'side' });
    add(root, [h('div.head', null, el.title, el.users), h('div.two.rev', null, h('div.main', null, el.card), el.side)]);
  };
  P.reset = function () { saves = null; picked.clear(); };

  function name(s) { return s.name || s.label || Titles.name(s.title); }
  function mine() { return (saves || []).filter(function (s) { return !user || s.uid === user; }); }
  function item(s) {
    var mark = check(picked.has(s.path)), b = row({ lead: [mark, cover(s.title)], title: name(s), text: [size(s.size), date(Number(s.mtime))].join(', '), tap: function () {
      if (picked.has(s.path)) picked.delete(s.path); else picked.add(s.path);
      toggle(mark, 'on', picked.has(s.path)); b.setAttribute('aria-pressed', picked.has(s.path)); side();
    } });
    b.setAttribute('aria-pressed', picked.has(s.path));
    return b;
  }

  function paint() {
    var list = mine(), with2 = users.filter(function (u) { return saves.some(function (s) { return s.uid === u.uid; }); });
    setText(el.title, list.length ? t('page.saves.count', list.length) : t('page.nav.saves'));
    toggle(el.card.closest('.two'), 'one', !list.length); el.side.hidden = !list.length;
    clear(el.users);
    el.users.hidden = with2.length < 2;
    if (with2.length > 1) with2.forEach(function (u) { add(el.users, h('button.chip.btn.f' + (u.uid === user ? '.on' : ''), { tap: function () { user = u.uid; picked.clear(); paint(); Nav.settle(el.users.querySelector('.on')); } }, icon('user'), h('span', { text: u.name }))); });
    clear(el.card);
    if (!list.length) add(el.card, empty('save', t('page.saves.none'))); else { add(el.card, el.list); el.list.fresh(); el.list.set(list); }
    side();
  }

  function side() {
    var list = mine().filter(function (s) { return picked.has(s.path); }), usb = App.volumes.filter(function (v) { return v.kind === 'usb'; }), act = Nav.cur(), was = el.side.contains(act), bytes = list.reduce(function (n, s) { return n + Number(s.size); }, 0);
    clear(el.side);
    toggle(el.side, 'some', list.length > 0);
    add(el.side, [h('h2', { text: list.length ? t('page.saves.picked', list.length) : t('page.saves.copy') }), h('p.s', { text: list.length ? size(bytes) : t(usb.length ? 'page.saves.pick' : 'page.saves.nousb') }),
      h('div.acts', null, list.length > 0 && usb.map(function (v) { return button(usb.length > 1 ? t('page.saves.to', volumeName(v)) : t('page.saves.to_usb'), function (e) { copy(list, v, e.currentTarget); }, 'pri', 'usb'); }),
        mine().length > list.length && button(t('page.files.all'), function () { mine().forEach(function (s) { picked.add(s.path); }); el.list.redraw(); side(); }, '', 'ok'), list.length > 0 && button(t('page.files.none'), function () { picked.clear(); el.list.redraw(); side(); }, '', 'x')),
      h('p.s.sm', { text: t('page.saves.restore') })]);
    if (was) Nav.settle(el.side.querySelector('.f'));
  }

  /* <USB>/PSVIETHOA/saves/<ngày giờ>/<người dùng>/<ps5|ps4>/<mã game>: bản chép nguyên của ảnh save. */
  async function copy(list, v, b) {
    var d = new Date(), stamp = d.getFullYear() + '-' + two(d.getMonth() + 1) + '-' + two(d.getDate()) + '_' + two(d.getHours()) + '-' + two(d.getMinutes()), base = v.path + '/PSVIETHOA/saves/' + stamp, groups = {};
    list.forEach(function (s) { var u = users.filter(function (x) { return x.uid === s.uid; })[0], k = base + '/' + ((u && u.name || s.uid).replace(/[<>:"\/\\|?*\x00-\x1f]/g, '_').replace(/[. ]+$/, '') || s.uid) + '/' + s.kind; (groups[k] = groups[k] || []).push(s.path); });
    await busy(b, async function () {
      var run = App.info && App.info.running;
      if (run && list.some(function (s) { return s.title === run; }) && !await ask({ title: t('page.saves.running', App.info.running_name || run), text: t('page.saves.running_text'), yes: t('page.saves.anyway') })) return;
      for (var k in groups) {
        await api('MKDIR', k, 'parents');
        await Work.run(t('page.job.saves', groups[k].length), ['copy', k, 'keep'], groups[k], function (j) { if (j.state === 'done' && !j.failed) { j.seen = true; Toast.show(t('page.saves.done', 'PSVIETHOA/saves/' + stamp)); } });
      }
      picked.clear(); el.list.redraw(); side();
    });
  }

  P.show = async function () {
    try {
      if (!Titles.list) await Titles.read().catch(function () {});
      var n = ++turn, r = await Promise.all([api('USERS'), api('SAVES', { ms: 60000 }), readVolumes()]), was = JSON.stringify([users, saves]);
      if (n !== turn) return;
      users = r[0].rows; saves = keepOld(saves, r[1].rows, 'path').sort(function (a, b) { return b.mtime - a.mtime; });
      if (!user || !saves.some(function (s) { return s.uid === user; })) { var front = users.filter(function (u) { return u.front === '1' && saves.some(function (s) { return s.uid === u.uid; }); })[0]; user = front ? front.uid : (saves[0] || {}).uid || ''; }
      if (was !== JSON.stringify([users, saves]) || !el.list.isConnected) paint(); else side();
    } catch (e) { if (e.code === 'gone') return; clear(el.card); add(el.card, broken(e, P.show)); }
    if (App.place === 'saves') { prefer(P, el.list.first()); if (lost()) Nav.settle(el.list.first()); }
  };
  P.drives = function () { if (saves) side(); };
  P.hide = function () { spot(P); };
  return P;
})();
