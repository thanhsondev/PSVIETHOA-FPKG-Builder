/* Dump: chép một game đã cài ra thành thư mục trên một ổ của PS5. Helper làm việc này và cứ chạy tiếp khi đóng trang; mở lại thì trang theo dõi tiếp.
 * SPDX-License-Identifier: GPL-3.0-or-later */
var Dump = { job: null, FOLDER: 'psviethoa-dump' };

/* Ổ nào cũng ghi vào một thư mục cố định ngay dưới gốc: dễ tìm, và lượt sau chép tiếp được bản dở. */
Dump.place = function (v) { return (v.kind === 'internal' ? '/data' : v.path) + '/' + Dump.FOLDER; };

Dump.sheet = async function (g, after) {
  var drives = [], at = null, byHand = false, known = new Map(), look = null, turn = 0, dlc = true, unlock = true;
  var list = h('div.dest', { 'data-g': 'row', role: 'radiogroup' }), more = h('div.list.gap', { 'data-g': 'list' }), note = h('p.note'), big = h('p.note'), go2 = button(t('page.dump.start'), once(start), 'pri');
  go2.disabled = true;
  fill();
  if (!at) return;
  var me = Sheets.open({ title: t('page.dump.title', g.name), cls: 'dump', onclose: function () { clearInterval(clock); }, body: [h('p.lead', { text: t('page.dump.about') }), h('div.lab', null, h('span', { text: t('page.dump.where') })), list, big, more, note, h('p.note', { text: t('page.dump.open') })], foot: [button(t('page.cancel'), function () { me.close(); }), go2] });
  /* Bảng đang mở thì cứ vài giây xem lại các ổ: cắm ổ USB vào là hiện ra, rút ra là biến mất. */
  function again() { if (!document.hidden && !go2.classList.contains('busy')) readVolumes().then(function () { if (me.open) check2(!fill()); }, noop); }
  var clock = setInterval(again, 2500);

  function id(v) { return v.path + '|' + v.total; }
  function one(v) {
    var mark = h('i.ck', null, icon('ok')), free = h('span.s'), el = h('button.pickd.auto.f' + (v.kind === 'usb' ? '.usb' : ''), { role: 'radio', tap: function () { at = x.v; byHand = true; paint(); check2(); } }, h('span.top2', null, icon(v.kind === 'usb' ? 'usb' : 'drive'), mark), h('span.t', { text: volumeName(v) }), v.kind === 'usb' && h('span.s.ltr', { text: v.path, dir: 'ltr' }), free), x = { v: v, el: el, mark: mark, free: free };
    return x;
  }
  /* Ổ cắm ngoài đứng đầu. Chọn sẵn ổ đầu tiên chứa nổi bản bung ra, không có thì ổ trống nhất; ổ USB vừa cắm trong lúc bảng mở thì chọn nó, trừ khi người dùng đã tự chọn.
   * Trả về true khi chỗ đang chọn đổi. */
  function fill() {
    var now = App.volumes.slice().sort(function (a, b) { return (b.kind === 'usb') - (a.kind === 'usb') || b.free - a.free; }), was = at;
    var fresh = drives.length && !byHand && now.filter(function (v) { return v.kind === 'usb' && !drives.some(function (d) { return id(d) === id(v); }); })[0];
    at = fresh || at && now.filter(function (v) { return id(v) === id(at); })[0] || now.filter(function (v) { return v.free > g.size * 2; })[0] || now.slice().sort(function (a, b) { return b.free - a.free; })[0];
    if (!at) return false;
    if (drives.map(id).join() !== now.map(id).join()) {
      var on = drives.length && list.contains(Nav.current());
      clear(list);
      list.style.gridTemplateColumns = 'repeat(' + Math.min(4, now.length) + ', minmax(0, 1fr))';
      now.forEach(function (v) { if (!known.has(id(v))) known.set(id(v), one(v)); add(list, known.get(id(v)).el); });
      if (on) Nav.focus(known.get(id(at)).el);
    }
    drives = now;
    now.forEach(function (v) { var x = known.get(id(v)); x.v = v; setText(x.free, t('page.home.free', size(v.free))); });
    paint();
    return !was || id(was) !== id(at);
  }
  function paint() { drives.forEach(function (v) { var x = known.get(id(v)); toggle(x.mark, 'on', v === at); toggle(x.el, 'on', v === at); x.el.setAttribute('aria-checked', v === at ? 'true' : 'false'); }); }
  function flag(title, text, on, set) {
    var sw = knob(on), r = row({ title: title, text: text, tail: sw, tap: function () { on = !on; toggle(sw, 'on', on); r.setAttribute('aria-pressed', on); set(on); } });
    r.setAttribute('aria-pressed', on);
    return r;
  }
  /* Hỏi máy: đủ chỗ không, ở đó có bản dở hay bản xong chưa, firmware có giải mã được không. */
  async function check2(quiet) {
    var n = ++turn;
    /* Vẫn là ổ đó, chỉ xem lại: nút không được chớp mỗi khi chỗ trống đổi. */
    if (quiet !== true) go2.disabled = true;
    try {
      var r = await api('DUMP_CHECK', g.id, Dump.place(at));
      if (n !== turn || !me.open) return;
      var first = !look; look = r;
      var least = Number(r.app) + Number(r.patch) + (dlc ? Number(r.addcont) : 0), tight = Number(r.free) < least && r.found !== 'unfinished';
      setText(big, tight ? t('page.err.no_space_by', size(least - Number(r.free))) : t('page.dump.size', size(least))); toggle(big, 'bad', tight);
      if (first) {
        clear(more);
        if (Number(r.addcont) > 0) add(more, flag(t('page.dump.addons'), size(r.addcont), dlc, function (on) { dlc = on; check2(); }));
        /* FPKG không mã hoá nên không có gì để giải; gói PS4 không cho biết nó thuộc loại nào, cứ để người dùng bật. */
        if (g.made === 'fake') add(more, h('div.row.set.pale', null, h('span.tx', null, h('span.t', { text: t('page.dump.decrypt') }), h('span.s', { text: t('page.dump.decrypt_fake') }))));
        else if (r.decrypt !== '1') add(more, h('div.row.set.pale', null, h('span.tx', null, h('span.t', { text: t('page.dump.decrypt') }), h('span.s', { text: t('page.dump.decrypt_no', r.fw) }))));
        else add(more, flag(t('page.dump.decrypt'), t('page.dump.decrypt_text'), unlock, function (on) { unlock = on; }));
      }
      setText(note, r.found === 'unfinished' ? t('page.dump.found_part') : r.found === 'done' ? t('page.dump.found_done') : ''); toggle(note, 'bad', r.found === 'done');
      setText(go2.lastChild, t(r.found === 'unfinished' ? 'page.dump.go_on' : 'page.dump.start'));
      go2.disabled = r.found === 'done' || tight;
      if (go2.disabled && Nav.current() === go2) Nav.settle(known.get(id(at)).el);
    } catch (e) { if (n === turn && me.open && quiet !== true) { setText(note, why(e)); toggle(note, 'bad', true); } }
  }

  async function start() {
    var run = App.info && App.info.running;
    if (run && run !== g.id && !await ask({ title: t('page.switch.title', App.info.running_name || run, g.name), text: t('page.close.text'), yes: t('page.switch.yes') })) return;
    await busy(go2, async function () {
      var to = Dump.place(at);
      if (run && run !== g.id) await api('CLOSE', { ms: 40000 });
      var opts = ['launch'];
      if (dlc && Number(look.addcont) > 0) opts.push('dlc');
      if (g.made !== 'fake' && look.decrypt === '1' && unlock) opts.push('fself');
      await api('DUMP_START', g.id, to, opts.join(','));
      Dump.follow(g.id, g.name);
      me.close();
      if (after) after();
      Work.sheet();
    });
  }
  check2();
  again();
};

/* Lượt dump thành một dòng trong "Đang làm", hỏi bằng lệnh riêng của nó. */
Dump.follow = function (id, name) {
  if (Dump.job && Work.live(Dump.job)) return;
  var j = Dump.job = Work.add('dump-' + id, t('page.dump.job', name), { own: true, title_id: id, state: 'scanning', phase: 'starting' });
  j.ask = function () { return Dump.ask(j); };
  j.line = function (brief) { return Dump.line(j, brief); };
  j.cancel = async function () { if (await ask({ title: t('page.dump.stop_ask', name), text: t('page.dump.stopped_text'), yes: t('page.stop'), danger: true })) await api('DUMP_CANCEL').catch(function (e) { if (e.code !== 'no_dump') throw e; }); };
  Work.done.set(j.key, Dump.over);
  Work.poll();
};

/* Helper đang dump mà trang vừa mở, hoặc điện thoại vừa bắt đầu còn TV thì chưa biết. */
Dump.look = async function () {
  if (!App.info || App.info.dumping !== '1' || Dump.job && Work.live(Dump.job)) return;
  var r = await api('DUMP_STATUS').catch(noop);
  /* lite: một máy tính đang kéo game về, máy tính đó tự theo dõi. */
  if (r && r.title && r.lite !== '1') Dump.follow(r.title, Titles.name(r.title));
};

Dump.ask = async function (j) {
  var r = await api('DUMP_STATUS');
  if (!Work.live(j)) return;
  if (r.state === 'none' || r.title !== j.title_id) { j.state = 'lost'; Work.finish(j); return; }
  j.phase = r.phase; j.result = r; j.failed = 0;
  j.bytes = Number(r.bytes) || 0; j.total = Number(r.total_bytes) || 0; j.files = Number(r.files) || 0; j.totalFiles = Number(r.total_files) || 0;
  j.state = r.state === 'done' || r.state === 'failed' || r.state === 'cancelled' ? r.state : r.state === 'running' ? 'running' : 'scanning';
  /* Phần có sẵn từ lượt trước không phải tốc độ. */
  pace(j, Math.max(0, j.bytes - (Number(r.kept_bytes) || 0)));
  if (j.state === 'failed') {
    j.error = new Fail(r.error, r.detail);
    if (r.error === 'no_space') { var two2 = String(r.detail).split(' '); j.error.need = two2[0]; j.error.free = two2[1]; }
  }
  if (!Work.live(j)) Work.finish(j);
};

Dump.line = function (j, brief) {
  if (j.state === 'done') return t('page.dump.done');
  if (j.state === 'cancelled') return t('page.dump.stopped_text');
  if (j.state === 'failed') return why(j.error);
  if (j.state === 'lost') return t('page.job.lost');
  var what = t('page.dump.phase.' + (has('page.dump.phase.' + j.phase) ? j.phase : 'copying')), rate = Work.rate(j);
  return j.state === 'scanning' || !j.total ? what : what + ', ' + t('page.job.of', size(j.bytes), size(j.total)) + (rate && !brief ? ', ' + rate : '');
};

/* Xong: nói được gì, thiếu gì, nằm ở đâu. */
Dump.over = function (j) {
  var r = j.result || {};
  if (j.state !== 'done') return;
  j.seen = true;
  /* Bản gốc chép ra mà không giải mã: nói rõ là chưa đóng gói được. */
  var bad = Number(r.decrypt_failed) > 0, left = r.decrypt_skipped === '1' || Number(r.decrypted) === 0 && (Number(r.locked) > 0 || (Titles.map.get(j.title_id) || {}).made === 'retail'), lines = [t('page.dump.done_text', r.files, size(r.bytes), place(r.path)),
    Number(r.decrypted) > 0 && t('page.dump.done_decrypted', r.decrypted), bad && t('page.dump.done_failed', r.decrypt_failed), !bad && left && t('page.dump.done_locked'), Number(r.missing) > 0 && t('page.dump.done_missing', r.missing)];
  readVolumes().catch(noop);
  var open = Sheets.top(), me = Sheets.open({ cls: 'ask', label: t('page.dump.done'), body: h('div.askb', null, cover(j.title_id), h('div.tx', null, h('h2', { text: t('page.dump.done') }), lines.filter(Boolean).map(function (l) { return h('p', { text: l }); }))),
    foot: [button(t('page.done'), function () { me.close(); }), button(t('page.dump.show'), function () { me.close(); if (open && open.open) open.close(); go('files', parent(r.path)); }, 'pri', 'folder')] });
};
