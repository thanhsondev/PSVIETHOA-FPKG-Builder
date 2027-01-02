/* Việc đang chạy trên máy: chép, xoá, cài. Chúng chạy trong helper nên vẫn tiếp tục khi đóng trang; mở lại thì hiện lại.
 * Trang có thể mở nhiều ngày, ở hai nơi cùng lúc (TV và điện thoại), và helper có thể khởi động lại giữa chừng: số việc khi đó đếm lại từ 1, nên
 * mỗi việc nhớ helper nào (pid) đã nhận nó. SPDX-License-Identifier: GPL-3.0-or-later */
var Work = { jobs: [], installs: [], known: {}, timer: 0, watch: {}, done: new Map(), seq: 0, flight: null, queued: null, saved: '' };

Work.live = function (j) { return j.state === 'staged' || j.state === 'scanning' || j.state === 'running'; };
Work.installing = function (i) { return i.state !== 'done' && i.state !== 'failed'; };
Work.on = function (w) { return w.content_id !== undefined ? Work.installing(w) : Work.live(w); };
/* Kết thúc không trọn vẹn mà người dùng chưa xem lý do. */
Work.bad = function (w) { return !w.seen && (w.state === 'failed' && !(w.fail && w.fail.code === 'pkg_cancelled') || w.state === 'lost' || w.state === 'done' && w.failed > 0); };
Work.pid = function () { return App.hello ? App.hello.pid : undefined; };

/* Tốc độ: trung bình trượt của khoảng mười giây. */
function pace(w, bytes) {
  var now = Date.now(), s = w.samples = (w.samples || []).filter(function (x) { return now - x[0] < 10000; });
  s.push([now, bytes]);
  var a = s[0], dt = (now - a[0]) / 1000;
  w.speed = dt >= 2 ? Math.max(0, (bytes - a[1]) / dt) : w.speed || 0;
}

/* Việc của tab khác cùng trình duyệt cũng nằm trong danh sách này: chỉ sửa phần của mình. */
Work.keep = function () {
  var mine = Work.jobs.map(function (j) { return j.id; }), others = Store.get('jobs', []).filter(function (j) { return mine.indexOf(j.id) < 0 && j.pid === Work.pid(); });
  var list = Work.jobs.filter(function (j) { return Work.live(j) && !j.own; }).map(function (j) { return { id: j.id, title: j.title, pid: j.pid }; }).concat(others), text = JSON.stringify(list);
  if (text !== Work.saved) { Work.saved = text; Store.set('jobs', list); }
};

Work.add = function (id, title, more) {
  var j = Object.assign({ id: id, key: 'j' + ++Work.seq, title: title, state: 'running', bytes: 0, total: 0, files: 0, pid: Work.pid() }, more);
  Work.jobs.unshift(j);
  return j;
};

Work.start = function () {
  var pid = Work.pid();
  Store.get('jobs', []).forEach(function (j) {
    if (pid !== undefined && j.pid !== undefined && j.pid !== pid) return;
    if (!Work.jobs.some(function (x) { return x.id === j.id && x.pid === j.pid; })) Work.add(j.id, j.title, { restored: true });
  });
  return Work.poll();
};

/* Mỗi lúc một lượt hỏi. Gọi khi đang hỏi dở thì câu trả lời đó có thể đã cũ: hỏi lại đúng một lượt ngay sau nó. */
Work.poll = function () {
  clearTimeout(Work.timer);
  if (!Work.flight) {
    var over = function () { Work.flight = null; Work.rest(); };
    return Work.flight = Work.round().then(over, over);
  }
  if (!Work.queued) Work.queued = Work.flight.then(function () { Work.queued = null; return Work.poll(); });
  return Work.queued;
};

/* Hẹn lượt sau: chỉ khi còn việc, và khi trang bị che thì chỉ vì còn gói đang chờ được giao. */
Work.rest = function () {
  if (Work.queued || !Api.ok || !Work.busy() || document.hidden && !Install.waiting().length) return;
  Work.timer = setTimeout(Work.poll, document.hidden ? 4000 : 1000);
};
Work.busy = function () { return Work.jobs.some(Work.live) || Work.installs.some(Work.installing) || Install.waiting().length > 0; };

Work.round = async function () {
  await Promise.all(Work.jobs.filter(Work.live).map(Work.ask).concat(api('LOCAL_STATUS').then(Work.take, function () {})));
  Install.next();
  Work.trim();
  Work.keep();
  Work.paint();
  for (var k in Work.watch) Work.watch[k]();
};

/* own: việc không nằm trong bảng việc của helper (dump), tự hỏi trạng thái bằng lệnh của nó. */
Work.ask = async function (j) {
  if (j.own) return j.ask().catch(noop); /* mất mạng một nhịp: lượt sau hỏi lại */
  try {
    var r = await api('JOB_STATUS', j.id);
    if (!Work.live(j)) return;
    j.state = r.state; j.kind = r.kind; j.bytes = Number(r.bytes) || 0; j.total = Number(r.total_bytes) || 0; j.files = Number(r.files) || 0; j.totalFiles = Number(r.total_files) || 0;
    j.failed = Number(r.failed) || 0; j.fails = r.rows.slice(0, 40); j.error = r.error ? new Fail(r.error, r.detail) : null;
    if (j.error) { j.error.need = r.need; j.error.free = r.free; j.error.missing = r.missing; }
    pace(j, j.bytes);
    if (!Work.live(j)) Work.finish(j);
  } catch (e) {
    if (e.code !== 'no_job' && e.code !== 'bad_request' || !Work.live(j)) return;
    j.state = 'lost';
    if (j.restored) j.seen = true; /* mở lại trang khi việc đã xong từ lâu: không có gì để báo */
    Work.finish(j);
  }
};

/* LOCAL_STATUS: nhận trạng thái mới; lượt nào biến mất thì hoặc helper đã khởi động lại, hoặc nó đã xong và bị các lượt mới hơn đẩy ra. */
Work.take = async function (r) {
  var here = {};
  Work.installs = r.rows.map(function (i) {
    var w = Work.known[i.id] || (Work.known[i.id] = { id: i.id, key: i.id, pid: Work.pid() }), was = w.state;
    here[i.id] = 1;
    Object.assign(w, i);
    w.bytes = Number(i.bytes); w.total = Number(i.total);
    if (Work.installing(w)) pace(w, w.bytes);
    w.fail = i.error ? new Fail(i.error, i.detail, i.code) : null;
    if (Work.installing(w) || was === w.state) return w;
    /* Gói vừa giao từ trang này có thể hỏng ngay trước lượt hỏi đầu tiên; còn lượt đã xong từ trước khi mở trang thì không báo lại. */
    if (was || Install.queue.some(function (q) { return q.id === w.id && q.state === 'run'; })) Work.ended(w); else w.seen = true;
    return w;
  });
  var gone = Object.keys(Work.known).map(function (id) { return Work.known[id]; }).filter(function (w) { return !here[w.id] && Work.installing(w); });
  var asked = Install.queue.filter(function (q) { return q.state === 'run' && q.id && !here[q.id] && !Work.known[q.id]; });
  if (!gone.length && !asked.length) return;
  try { await hello(); } catch (e) { return; }
  gone.forEach(function (w) { Work.vanish(w); });
  asked.forEach(function (q) { if (q.pid !== undefined && q.pid !== Work.pid()) { q.state = 'failed'; q.error = ['restarted', '', '']; } else q.state = 'done'; });
  Install.next();
};
Work.vanish = function (w) {
  if (w.pid !== undefined && w.pid !== Work.pid()) { w.state = 'failed'; w.fail = new Fail('restarted'); } else { w.state = 'done'; w.verified = '0'; }
  Work.ended(w);
};

/* Helper khác đang trả lời: mọi việc của helper cũ coi như đã dừng. */
Work.restarted = function () {
  var pid = Work.pid();
  Work.jobs.forEach(function (j) { if (Work.live(j) && j.pid !== pid) { j.state = 'lost'; Work.finish(j); } });
  Object.keys(Work.known).forEach(function (id) { var w = Work.known[id]; if (Work.installing(w) && w.pid !== pid) Work.vanish(w); });
  Work.poll();
};

/* Mở nhiều ngày thì danh sách không được dài mãi. */
Work.trim = function () {
  var done = 0, used = {};
  Work.jobs = Work.jobs.filter(function (j) { if (Work.live(j)) return true; j.samples = null; return Work.bad(j) ? ++done < 30 : false; });
  Install.queue.forEach(function (q) { if (q.id) used[q.id] = 1; });
  Work.installs.forEach(function (w) { used[w.id] = 1; if (!Work.installing(w)) w.samples = null; });
  Object.keys(Work.known).forEach(function (id) { if (!used[id] && !Work.bad(Work.known[id])) delete Work.known[id]; });
};

Work.finish = function (j) {
  var after = Work.done.get(j.key);
  Work.done.delete(j.key);
  if (Work.rows) Work.rows.add(j); /* bảng "Đang làm" đang mở: giữ dòng này tới khi đóng */
  if (after) after(j);
  if (j.seen) return;
  if (j.state === 'done' && !j.failed) Toast.show(t('page.job.done', j.title));
  else if (j.state === 'failed') Toast.show(j.title + ': ' + why(j.error || new Fail('other', '')), true);
  else if (j.state === 'lost') Toast.show(j.title + ': ' + t('page.job.lost'), true);
  else if (j.state === 'done') Toast.show(t('page.job.failed_some', j.title, j.failed), true);
};

Work.ended = function (i) {
  if (i.state === 'done') { Toast.show(t(i.verified === '1' ? 'page.install.done' : 'page.install.sent', i.name)); Titles.read(true).then(Titles.changed, function () {}); readVolumes().catch(function () {}); }
  else if (i.fail && i.fail.code !== 'pkg_cancelled') Toast.show(i.name + ': ' + why(i.fail), true);
  if (App.place === 'install' && !document.hidden) i.seen = true; /* lý do đang hiện ngay ở dòng của nó */
  Install.next();
};

/* Bắt đầu một việc với nhiều mục. kind: ['copy', đích, cách xử lý mục trùng] … */
Work.run = async function (title, kind, paths, after) {
  var id = (await api.apply(null, ['JOB_NEW'].concat(kind))).id;
  try {
    var all = parts(paths);
    for (var i = 0; i < all.length; i++) await api('JOB_PATHS', id, String(all[i].length), { lines: all[i] });
    await api('JOB_GO', id);
  } catch (e) {
    /* Chưa chạy được thì trả lại chỗ: helper chỉ giữ được ít việc một lúc. */
    api('JOB_DROP', id).catch(noop);
    throw e;
  }
  var j = Work.add(id, title);
  if (after) Work.done.set(j.key, after);
  Work.keep();
  Work.poll();
  return j;
};

Work.part = function (w) { return w.total > 0 ? Math.min(1, w.bytes / w.total) : 0; };

/* Viên ở góc phải: vòng và phần trăm của mọi việc đang chạy; xong mà có lỗi thì ở lại tới khi người dùng xem. */
Work.paint = function () {
  var on = Work.jobs.filter(Work.live).concat(Work.installs.filter(Work.installing)), bytes = 0, total = 0, bad = !on.length && (Work.jobs.some(Work.bad) || Object.keys(Work.known).some(function (id) { return Work.bad(Work.known[id]); }));
  on.forEach(function (w) { bytes += w.bytes || 0; total += w.total || 0; });
  var state = on.length ? 'on' : bad ? 'bad' : '', was = Bar.job.dataset.state || '';
  if (state !== was) {
    if (!state && Nav.cur() === Bar.job) Nav.focus(Bar.buttons[App.place] || Bar.buttons.home, false);
    Bar.job.dataset.state = state;
    Bar.job.hidden = !state;
    Bar.job.setAttribute('aria-label', t('page.job.sheet'));
  }
  if (on.length) Bar.ring.set(total ? bytes / total : 0);
  if (state) setText(Bar.pct, bad ? t('page.job.problem') : total ? Math.floor(bytes / total * 100) + '%' : t('page.job.count'));
  if (state !== was) Bar.place(false);
};

/* Dòng chữ dưới tên: "12,4 trong 58 GB, 96 MB/giây, còn 8 phút". */
Work.line = function (w, brief) {
  if (w.own) return w.line(brief);
  if (w.content_id !== undefined) {
    if (w.state === 'handing') return t('page.install.handing');
    if (w.state === 'finishing') return t('page.install.finishing');
    if (w.state === 'done') return t(w.verified === '1' ? 'page.install.done_row' : 'page.install.sent_row');
    if (w.state === 'failed') return why(w.fail);
    if (Number(w.idle_ms) > 12000) return t('page.install.paused');
  } else {
    if (w.state === 'scanning' || !w.total && Work.live(w)) return w.totalFiles || w.files ? t('page.job.counting', w.totalFiles || w.files) : t('page.job.count');
    if (w.state === 'cancelled') return t('page.job.stopped');
    if (w.state === 'failed') return why(w.error || new Fail('other', ''));
    if (w.state === 'lost') return t('page.job.lost');
    if (w.state === 'done') return w.failed ? t('page.job.some', w.failed) : t('page.job.ok');
  }
  var rate = Work.rate(w);
  return t('page.job.of', size(w.bytes), size(w.total)) + (rate && !brief ? ', ' + rate : '');
};
Work.rate = function (w) { return w.speed > 1000 && w.total > w.bytes ? t('page.job.speed', size(w.speed)) + ', ' + left((w.total - w.bytes) / w.speed) : ''; };

Work.sheet = function () {
  var list = h('div'), rows = new Map(), keep = Work.rows = new Set(), note = h('p.note', { text: t('page.job.note') });
  function paint() {
    Work.jobs.concat(Work.installs, Object.keys(Work.known).map(function (id) { return Work.known[id]; })).forEach(function (w) { if (Work.on(w) || Work.bad(w)) keep.add(w); });
    if (keep.size && !rows.size) clear(list);
    keep.forEach(function (w) {
      var r = rows.get(w.key), on = Work.on(w);
      if (!r) {
        r = { bar: bar(0), line: h('span.s'), fails: h('div.fails'), stop: button(t('page.stop'), function () { Work.stop(w, r.stop); }) };
        r.el = h('div.job-row', null, h('span.tx', null, h('span.t', { text: w.title || w.name }), r.line, r.bar, r.fails), r.stop);
        rows.set(w.key, r);
        list.appendChild(r.el);
      }
      setText(r.line, Work.line(w));
      r.line.className = 's' + (Work.bad(w) ? ' bad' : '');
      r.bar.set(w.state === 'done' ? 1 : Work.part(w));
      toggle(r.el, 'off', !on);
      if (!on && w.fails && w.fails.length && !r.fails.firstChild) w.fails.slice(0, 12).forEach(function (f) { add(r.fails, h('p.s', { text: fileName(f.path) + ': ' + why(new Fail(f.error, f.detail)) })); });
      if (r.stop.hidden === on) { var had = Nav.cur() === r.stop; r.stop.hidden = !on; if (had) Nav.settle(me && me.panel.querySelector('footer .f')); }
    });
    if (!keep.size && !list.firstChild) list.appendChild(empty('ok', t('page.job.none')));
    note.hidden = !Array.from(keep).some(Work.on); /* mọi việc đã xong hoặc hỏng thì không nói "vẫn chạy tiếp" */
  }
  var me = null;
  paint();
  Work.watch.sheet = paint;
  me = Sheets.open({ title: t('page.job.sheet'), body: [list, note], foot: button(t('page.done'), function () { me.close(); }, 'pri'), onclose: function () {
    delete Work.watch.sheet;
    Work.rows = null;
    keep.forEach(function (w) { if (!Work.on(w)) w.seen = true; });
    Work.trim();
    Work.paint();
  } });
};

Work.stop = async function (w, el) {
  var install = w.content_id !== undefined;
  if (install && !await ask({ title: t('page.install.stop.title', w.name), text: t('page.install.stop.text'), yes: t('page.stop'), no: t('page.install.stop.no'), danger: true })) return;
  await busy(el, async function () {
    if (w.own) { await w.cancel(); await Work.poll(); return; }
    /* Vừa xong trong lúc hỏi thì thôi, không phải lỗi. */
    try { await api(install ? 'LOCAL_CANCEL' : 'JOB_CANCEL', w.id); } catch (e) { if (e.code !== 'no_install' && e.code !== 'no_job') throw e; }
    await Work.poll();
  });
};
