/* Tải tệp từ điện thoại hoặc máy tính lên PS5. Mỗi lúc một tệp, từng đoạn 32 MB lấy thẳng từ đĩa của điện thoại (Blob.slice), nên tệp vài chục GB cũng không
 * vào bộ nhớ. Mất mạng thì đợi rồi hỏi helper đã nhận tới đâu và gửi tiếp từ đó; đóng trang rồi chọn lại đúng tệp ấy cũng nối tiếp.
 * SPDX-License-Identifier: GPL-3.0-or-later */
var Up = { list: [], seq: 0, on: false, xhr: null, part: 32 * 1024 * 1024, card: null };

/* POST có tiến độ gửi. Đứt mạng mà không ai báo (ra khỏi vùng Wi-Fi) thì tự buông sau hai mươi giây đứng yên; gửi hết rồi thì đợi máy ghi xong lâu hơn. */
Net.put = function (url, body, progress, own) {
  return new Promise(function (done, lost) {
    var x = new XMLHttpRequest(), last = Date.now(), all = false, watch = setInterval(function () { if (Date.now() - last > (all ? 60000 : 20000)) x.abort(); }, 1000);
    var end = function (f) { return function () { clearInterval(watch); f(); }; };
    x.open('POST', url);
    x.setRequestHeader('X-PSVH', '1');
    x.upload.onprogress = function (e) { last = Date.now(); if (progress) progress(e.loaded); };
    x.upload.onload = function () { last = Date.now(); all = true; };
    x.onload = end(function () { done([x.status, x.responseText]); });
    x.onerror = x.onabort = end(function () { lost(new Fail('gone')); });
    x.send(body);
    if (own) own(x);
  });
};

/* Trên chính PS5 thì không có gì để tải lên. */
Up.can = function (path) { return !Nav.pad && Net.put && /^\/(data|user\/data|mnt\/(usb|ext)\d+)(\/|$)/.test(path); };
/* Mỗi tab một tên, giữ qua lần nạp lại trang: helper cho đúng tab này nối tiếp tệp dở. */
Up.me = (function () {
  var id = '';
  try { id = sessionStorage.getItem('psvh.up') || ''; } catch (e) { /* khung không cho */ }
  if (!id) { id = Math.random().toString(36).slice(2, 12) + Date.now().toString(36); try { sessionStorage.setItem('psvh.up', id); } catch (e) { /* như trên */ } }
  return id;
})();

/* Tên dùng được trên mọi ổ (exFAT không nhận các dấu này). iPhone gửi chữ có dấu ở dạng tách rời: gộp lại. */
Up.name = function (s) {
  s = String(s).normalize('NFC').replace(/[\\\/:*?"<>|\u0000-\u001f\u007f]/g, '_').replace(/[. ]+$/, '');
  while (new Blob([s]).size > 240) { var dot = s.lastIndexOf('.'), cut = dot > 0 && s.length - dot < 12 ? dot : s.length; s = s.slice(0, cut - 1) + s.slice(cut); }
  return s || 'file';
};

/* Hộp chọn tệp của máy. Phải gọi ngay trong cú chạm. */
Up.pick = function (dir) {
  var input = h('input', { type: 'file', multiple: true, tabindex: '-1', style: 'display:none', on: { change: function () {
    var files = Array.prototype.slice.call(input.files);
    if (input.parentNode) input.parentNode.removeChild(input);
    if (files.length) Up.add(files, dir);
  } } });
  if (Up.input && Up.input.parentNode) Up.input.parentNode.removeChild(Up.input);
  document.getElementById('app').appendChild(Up.input = input);
  input.click();
};

Up.add = async function (files, dir) {
  var names = files.map(function (f) { return Up.name(f.name); }), how, there = new Set(), seen = new Set();
  try {
    how = await clash(dir, names);
    if (!how) return;
    if (how === 'skip') { var all = parts(names); for (var i = 0; i < all.length; i++) (await api('EXISTING', dir, String(all[i].length), { lines: all[i] })).rows.forEach(function (r) { there.add(r.name); }); }
  } catch (e) { Toast.show(why(e), true); return; }
  Up.list = Up.list.filter(function (q) { return q.state !== 'done' && q.state !== 'stopped'; });
  files.forEach(function (f, i) {
    if (there.has(names[i])) return;
    /* Hai ảnh cùng tên trong một lần chọn: cái sau thêm số, không đè lên cái trước. */
    var twice = seen.has(names[i].toLowerCase());
    seen.add(names[i].toLowerCase());
    Up.list.push({ key: ++Up.seq, file: f, dir: dir, name: names[i], total: f.size, mtime: Math.max(0, Math.floor((f.lastModified || 0) / 1000)), bytes: 0, state: 'wait', how: how === 'replace' && !twice ? 'replace' : 'keep', error: null, speed: 0 });
  });
  Up.paint();
  Up.run();
};

Up.live = function (q) { return q.state === 'wait' || q.state === 'run' || q.state === 'pause'; };

/* Một yêu cầu tới /upload: các trường trả về, hoặc Fail. */
Up.call = async function (op, q, body, progress) {
  var url = '/upload?op=' + op + '&path=' + encodeURIComponent(join(q.dir, q.name)) + '&size=' + q.total + '&mtime=' + q.mtime + '&id=' + Up.me + '&at=' + q.bytes + '&how=' + q.how;
  var r = await Net.put(url, body || '', progress, function (x) { q.xhr = x; }), head;
  q.xhr = null;
  if (r[0] === 503) throw new Fail('gone');
  if (r[0] === 403) throw new Fail('forbidden');
  if (r[0] === 404 || r[0] === 413) throw new Fail('not_here');
  head = fields(String(r[1]).split('\n')[0]);
  if (r[0] !== 200 || head._ !== 'OK') {
    if (r[0] !== 200) throw new Fail('gone');
    var e = new Fail(head.error || 'other', head.detail);
    e.need = head.need; e.free = head.free; e.missing = head.missing; e.got = head.got;
    throw e;
  }
  return head;
};

Up.run = async function () {
  if (Up.on) return;
  Up.on = true;
  window.addEventListener('beforeunload', Up.warn);
  try {
    for (var q; (q = Up.list.filter(function (x) { return x.state === 'wait'; })[0]);) await Up.send(q);
  } finally { Up.on = false; window.removeEventListener('beforeunload', Up.warn); }
  Up.over();
};
Up.warn = function (e) { e.preventDefault(); e.returnValue = ''; };

Up.send = async function (q) {
  var lost = 0, stuck = 0, busy = 0, r;
  q.state = 'run'; q.error = null; q.samples = null;
  while (Up.live(q)) {
    try {
      r = await Up.call('where', q);
      if (!Up.live(q)) break;
      q.bytes = q.shown = Number(r.got); q.state = 'run'; lost = 0;
      pace(q, q.bytes);
      do {
        var from = q.bytes, blob = q.file.slice(from, from + Up.part);
        r = await Up.call('put', q, blob, function (sent) { q.shown = Math.min(q.total, from + sent); pace(q, q.shown); Up.later(); });
        q.bytes = q.shown = Number(r.got); stuck = 0;
        pace(q, q.bytes);
        Up.later();
      } while (!r.done && Up.live(q));
      if (r.done) {
        q.state = 'done'; q.path = r.path; q.file = null;
        if (Places.files.added) Places.files.added(q.dir);
      }
    } catch (e) {
      q.xhr = null;
      if (!Up.live(q)) break;
      if (!(e instanceof Fail)) e = new Fail('page', e && e.message);
      if (e.code === 'wrong_offset') { if (++stuck > 5) return Up.fail(q, e); continue; }
      /* Máy khác vừa ngừng gửi đúng tệp này: helper giữ chỗ cho nó nửa phút. */
      if (e.code === 'upload_busy' && ++busy < 12) { q.state = 'pause'; Up.paint(); await wait(3000); continue; }
      if (e.code !== 'gone') return Up.fail(q, e);
      /* Mất mạng: thử lại mãi, thưa dần tới mười giây. Helper vẫn trả lời mà gửi mãi không đi được byte nào thì là điện thoại không đọc được tệp. */
      if (q.shown > q.bytes) stuck = 0; else if (r) stuck++;
      r = null;
      if (stuck > 5) return Up.fail(q, new Fail('unreadable'));
      q.state = 'pause'; q.speed = 0; q.samples = null;
      Up.paint();
      for (var left = Math.min(10, ++lost) * 4; left > 0 && q.state === 'pause' && !Up.hurry; left--) await wait(250);
      Up.hurry = false;
    }
  }
  Up.paint();
};
Up.fail = function (q, e) { q.state = 'failed'; q.error = e; Up.paint(); };
/* Mạng vừa có lại, hoặc điện thoại vừa mở lại trang: thử ngay. */
window.addEventListener('online', function () { Up.hurry = Up.on; });
document.addEventListener('visibilitychange', function () { if (!document.hidden) Up.hurry = Up.on; });

Up.stop = function (q) {
  var was = q.state;
  q.state = 'stopped';
  if (q.xhr) q.xhr.abort();
  q.file = null;
  /* Bỏ hẳn thì bỏ cả phần dở trên PS5. */
  if (was !== 'done') setTimeout(function () { Up.call('drop', q).catch(noop).then(function () { if (Places.files.added) Places.files.added(q.dir); }); }, 60);
  Up.paint();
};
Up.again = function (q) { q.state = 'wait'; q.error = null; Up.paint(); Up.run(); };

/* Mọi tệp đã xong, đã dừng hoặc hỏng. */
Up.over = function () {
  var done = Up.list.filter(function (q) { return q.state === 'done'; }), bad = Up.list.some(function (q) { return q.state === 'failed'; });
  if (done.length && !bad) { Toast.show(done.length === 1 ? t('page.up.done_one', fileName(done[0].path || done[0].name)) : t('page.up.done', done.length)); Up.list = []; }
  else if (!bad) Up.list = [];
  readVolumes().then(function () { if (App.place === 'files') Places.files.drives(); }, noop);
  Up.paint();
};

/* ── Thẻ tiến độ, nổi trên mọi trang ── */
Up.later = function () { if (!Up.queued) { Up.queued = true; setTimeout(function () { Up.queued = false; Up.paint(); }, 250); } };
Up.sum = function () {
  var list = Up.list.filter(function (q) { return q.state !== 'stopped'; }), s = { bytes: 0, total: 0, speed: 0, count: list.length, done: 0, bad: 0, now: null };
  list.forEach(function (q) {
    s.total += q.total;
    s.bytes += q.state === 'done' ? q.total : Math.max(q.bytes, q.shown || 0);
    if (q.state === 'done') s.done++;
    if (q.state === 'failed') s.bad++;
    if (q.state === 'run' || q.state === 'pause') { s.now = q; s.speed = q.speed; }
  });
  return s;
};
Up.line = function (q) {
  if (q.state === 'failed') return q.error.code === 'unreadable' ? t('page.up.unreadable') : why(q.error);
  if (q.state === 'pause') return t(q.speed === 0 && !navigator.onLine ? 'page.up.offline' : 'page.up.paused');
  if (q.state === 'done') return t('page.job.ok');
  if (q.state === 'stopped') return t('page.job.stopped');
  if (q.state === 'wait') return t('page.up.waiting') + ', ' + size(q.total);
  var w = { bytes: Math.max(q.bytes, q.shown || 0), total: q.total, speed: q.speed };
  return t('page.job.of', size(w.bytes), size(w.total)) + (Work.rate(w) ? ', ' + Work.rate(w) : '');
};
Up.paint = function () {
  var s = Up.sum(), c = Up.card;
  if (Up.repaint) Up.repaint();
  toggle(document.documentElement, 'uploading', s.count > 0);
  if (!s.count) { if (c) { if (c.el.contains(Nav.cur())) Nav.settle(); c.el.parentNode.removeChild(c.el); Up.card = null; } return; }
  if (!c) {
    c = Up.card = { ring: ring(0), pct: h('b'), name: h('span.t'), line: h('span.s') };
    c.el = h('button.upcard.glass.pin.f', { tap: Up.sheet }, h('span.upr', null, c.ring, c.pct, icon('warn')), h('span.tx', null, c.name, c.line), icon('chevr'));
    document.getElementById('app').appendChild(c.el);
  }
  var part = s.total ? s.bytes / s.total : 1, all = { bytes: s.bytes, total: s.total, speed: s.speed }, bad = !s.now && s.bad;
  c.ring.set(part);
  setText(c.pct, Math.floor(part * 100) + '%');
  toggle(c.el, 'bad', bad);
  setText(c.name, bad ? t('page.up.failed', s.bad) : (s.count > 1 ? Math.min(s.count, s.done + 1) + '/' + s.count + '  ' : '') + (s.now || Up.list[0]).name);
  setText(c.line, bad ? t('page.up.see') : s.now && s.now.state === 'pause' ? Up.line(s.now) : Work.rate(all) || t('page.job.of', size(s.bytes), size(s.total))); /* phần trăm đã ở trong vòng: chỗ hẹp để cho tốc độ và thời gian còn lại */
};

Up.sheet = function () {
  var list = h('div'), rows = new Map(), note = h('p.note'), me = null;
  Up.repaint = function () {
    Up.list.forEach(function (q) {
      var r = rows.get(q.key), on = Up.live(q);
      if (!r) {
        r = { bar: bar(0), line: h('span.s'), stop: button(t('page.stop'), function () { Up.stop(q); if (!Up.on) Up.over(); }), again: button(t('page.retry'), function () { Up.again(q); }, 'pri') };
        r.el = h('div.job-row', null, h('span.tx', null, h('span.t', { text: q.name }), r.line, r.bar), r.again, r.stop);
        rows.set(q.key, r); list.appendChild(r.el);
      }
      setText(r.line, Up.line(q));
      r.line.className = 's' + (q.state === 'failed' ? ' bad' : '');
      r.bar.set(q.state === 'done' ? 1 : q.total ? Math.max(q.bytes, q.shown || 0) / q.total : 0);
      toggle(r.el, 'off', !on);
      var had = Nav.cur();
      setText(r.stop.firstChild, t(q.state === 'failed' ? 'page.cancel' : 'page.stop')); toggle(r.el, 'wrong', q.state === 'failed');
      r.stop.hidden = !on && q.state !== 'failed'; r.again.hidden = q.state !== 'failed';
      if ((had === r.stop || had === r.again) && had.hidden) Nav.settle(me && me.panel.querySelector('footer .f'));
    });
    /* Xong hết và danh sách đã dọn: các dòng còn lại trong bảng là những tệp đã lên đủ. */
    rows.forEach(function (r, key) { if (!Up.list.some(function (q) { return q.key === key; }) && !r.stop.hidden) { setText(r.line, t('page.job.ok')); r.bar.set(1); toggle(r.el, 'off', true); r.stop.hidden = r.again.hidden = true; } });
    setText(note, Up.on ? t('page.up.keep') : '');
  };
  Up.repaint();
  me = Sheets.open({ title: t('page.up.title'), body: [list, note], foot: button(t('page.done'), function () { me.close(); }, 'pri'), onclose: function () {
    Up.repaint = null;
    /* Đã xem lý do: các tệp hỏng rời danh sách, phần dở trên PS5 được dọn. */
    if (!Up.on) { Up.list.forEach(function (q) { if (q.state === 'failed') Up.stop(q); }); Up.list = []; Up.paint(); }
  } });
};

/* ── Tải một tệp về điện thoại: xin vé bằng POST, rồi trình duyệt tự tải bằng GET ── */
async function download(path, el) {
  await busy(el, async function () {
    var r = await Net.put('/ticket?path=' + encodeURIComponent(path), ''), head = fields(String(r[1]).split('\n')[0]);
    if (r[0] !== 200) throw new Fail(r[0] === 404 ? 'not_here' : 'gone');
    if (head._ !== 'OK') throw new Fail(head.error, head.detail);
    var a = h('a', { href: '/file/' + head.ticket + '/' + encodeURIComponent(fileName(path)), download: fileName(path), style: 'display:none' });
    document.body.appendChild(a);
    a.click();
    setTimeout(function () { document.body.removeChild(a); }, 1000);
  });
}
