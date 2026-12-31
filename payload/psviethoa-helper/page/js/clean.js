/* Dọn dẹp: những thứ xoá được, theo loại. SPDX-License-Identifier: GPL-3.0-or-later */
Places.clean = (function () {
  var P = {}, el = {}, items = null, off = new Set(), turn = 0, KINDS = ['pkg', 'patch', 'download', 'temp', 'system', 'unsaved'];

  P.build = function (root) {
    el.head = h('div.sum'); el.card = h('div.card.list', { 'data-g': 'list' }, bones(4, 'rw')); el.side = h('div.side.card.acts-s', { 'data-g': 'side' });
    add(root, [h('div.two.rev', null, h('div.main', null, el.head, el.card), el.side)]);
  };
  P.reset = function () { items = null; };

  function chosen() { return items.filter(function (j) { return !off.has(j.kind + j.path); }); }
  function total(list) { return list.reduce(function (n, j) { return n + Number(j.size); }, 0); }
  function count(list) { return list.reduce(function (n, j) { return n + (Number(j.count) || 1); }, 0); }
  function label(j) { return j.kind === 'system' ? (volumeOf(j.path) ? volumeName(volumeOf(j.path)) : j.path) : j.name || (j.title && Titles.map.has(j.title) ? Titles.name(j.title) : j.kind === 'patch' && j.title || fileName(j.path)); }

  function paint() {
    var act = Nav.cur(), key = act && act.dataset && act.dataset.k;
    clear(el.head); clear(el.card);
    var none = !items.length;
    toggle(el.card.closest('.two'), 'one', none); el.side.hidden = none;
    if (none) { var b = button(t('page.clean.again'), function () { items = null; P.show(); }, 'pri'); add(el.card, empty('broom', t('page.clean.none'), t('page.clean.none_text'), b)); Nav.settle(key ? b : null); Nav.prefer(b); return; }
    var sum = sizeParts(total(items));
    add(el.head, h('div.num.sumn', null, h('span.big', { text: sum[0] }), h('span.u', { text: t('page.clean.can', sum[1]) })));
    KINDS.forEach(function (k) {
      var list = items.filter(function (j) { return j.kind === k; });
      if (!list.length) return;
      var on = list.filter(function (j) { return !off.has(j.kind + j.path); }), mark = check(on.length > 0);
      toggle(mark, 'half', on.length > 0 && on.length < list.length);
      var main = row({ lead: mark, title: t('page.clean.' + k), text: k === 'unsaved' ? t('page.clean.unsaved_text') : t('page.clean.items', count(list)) + (App.phone ? ', ' + size(total(list)) : ''), tail: !App.phone && h('span.v', { text: size(total(list)) }), tap: function () { list.forEach(function (j) { if (on.length) off.add(j.kind + j.path); else off.delete(j.kind + j.path); }); paint(); } });
      main.dataset.k = k; main.setAttribute('aria-pressed', on.length > 0);
      var more = h('button.auto.f', { tap: function () { sheet(k, list); }, 'data-k': k + '.more' }, h('span', { text: t('page.clean.show') }));
      add(el.card, h('div.crow', null, main, more));
    });
    side();
    if (key) Nav.settle(el.card.querySelector('[data-k="' + key + '"]'));
  }

  function side() {
    var list = items.length ? chosen() : [], was = el.side.contains(Nav.cur());
    clear(el.side);
    toggle(el.side, 'some', list.length > 0);
    add(el.side, [items.length > 0 && h('h2', { text: list.length ? size(total(list)) : t('page.clean.nothing') }), list.length > 0 && h('p.s', { text: t('page.clean.items', count(list)) }), h('div.acts', null, list.length > 0 && button(t('page.clean.go'), function (e) { wipe(list, e.currentTarget); }, 'pri', 'broom'), button(t('page.clean.again'), function () { items = null; P.show(); }, '', 'upd'))]);
    if (was) Nav.settle(el.side.querySelector('.f'));
  }

  function sheet(k, list) {
    var me = Sheets.open({ title: t('page.clean.' + k), cls: 'tall', body: h('div.list', { 'data-g': 'list' }, list.map(function (j) {
      var id = j.kind + j.path, mark = check(!off.has(id)), b = row({ lead: mark, title: label(j), text: k === 'system' ? t('page.clean.hidden', j.count) : j.path, textDir: k === 'system' ? '' : 'ltr', tail: h('span.v', { text: size(j.size) }), tap: function () { if (off.has(id)) off.delete(id); else off.add(id); toggle(mark, 'on', !off.has(id)); b.setAttribute('aria-pressed', !off.has(id)); } });
      b.setAttribute('aria-pressed', !off.has(id));
      return b;
    })), foot: button(t('page.done'), function () { me.close(); }, 'pri'), onclose: paint });
  }

  async function wipe(list, b) {
    var unsaved = list.some(function (j) { return j.kind === 'unsaved'; });
    if (!await ask({ title: t('page.clean.title', size(total(list))), text: [t('page.files.delete_text'), unsaved && t('page.clean.unsaved_ask')], yes: t('page.delete'), danger: true })) return;
    var freed = 0, bad = [];
    await busy(b, async function () {
      for (var i = 0; i < list.length; i++) {
        setText(b.lastChild, t('page.clean.deleting', i + 1, list.length));
        try { var r = await api('JUNK_DELETE', list[i].kind, list[i].path, { ms: 300000 }); /* update thừa do máy gỡ nên chỉ trả gone */ if (r.gone === '0') throw new Fail('io', list[i].path); freed += Number(r.bytes !== undefined ? r.bytes : list[i].size) || 0; if (Number(r.failed)) bad.push(new Fail('io', list[i].path)); } catch (e) { bad.push(e); }
      }
    });
    items = items.filter(function (j) { return j.kind === 'unsaved' || list.indexOf(j) < 0; });
    await P.show();
    readVolumes().catch(noop);
    if (bad.length) Toast.show(t('page.clean.some', bad.length, why(bad[0])), true); else Toast.show(t('page.clean.freed', size(freed)));
  }

  P.show = async function () {
    if (!items) { clear(el.head); clear(el.side); clear(el.card); add(el.head, h('p.lead', { text: t('page.clean.looking') })); add(el.card, bones(4, 'rw')); }
    try {
      await Promise.all([App.volumes.length ? 0 : readVolumes(), Titles.list ? 0 : Titles.read().catch(function () {})]);
      var first = !items;
      var n = ++turn, r = await api('JUNK', { ms: 180000 });
      if (n !== turn) return; /* đã xoá hoặc quét lại trong lúc chờ */
      items = r.rows;
      if (first) { off.clear(); items.forEach(function (j) { if (j.kind === 'unsaved' || j.kind === 'pkg') off.add(j.kind + j.path); }); }
      if (el.card.isConnected) paint();
    } catch (e) { if (e.code === 'gone') return; items = items || []; clear(el.head); clear(el.card); add(el.card, broken(e, function () { items = null; P.show(); })); }
    if (App.place === 'clean') { prefer(P, el.card.querySelector('.f') || el.side.querySelector('.f')); if (lost()) Nav.settle(el.card.querySelector('.f') || el.side.querySelector('.f')); }
  };
  P.hide = function () { spot(P); };
  P.wake = noop; /* quét lại mất nhiều phút trên ổ lớn: chỉ khi người dùng bấm */
  return P;
})();
