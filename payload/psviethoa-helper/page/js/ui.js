/* Các mảnh dùng chung: nút, công tắc, bảng trượt lên, hộp game, vòng nhiệt độ, danh sách chỉ vẽ phần nhìn thấy, mã QR.
 * SPDX-License-Identifier: GPL-3.0-or-later */

/* ── Nút ── */
function button(text, tap, cls, glyph) {
  return h('button.btn.f' + (cls ? '.' + cls : ''), { tap: tap }, glyph && icon(glyph), h('span', { text: text }));
}

function round(glyph, label, tap, cls) { return h('button.rnd.f' + (cls ? '.' + cls : ''), { tap: tap, 'aria-label': label }, icon(glyph)); }

/* Đang đợi máy trả lời: nút vẫn đứng yên, chữ mờ đi, không bấm được lần hai. */
async function busy(el, work) {
  el = el || h('i'); /* không có nút nào để làm mờ: tin ngắn báo kết quả */
  if (el.classList.contains('busy')) return undefined;
  el.classList.add('busy');
  el.setAttribute('aria-busy', 'true');
  try { return await work(); } catch (e) { Toast.show(why(e), true); return undefined; } finally {
    el.classList.remove('busy');
    el.removeAttribute('aria-busy');
  }
}

/* Bấm đúp, hoặc bấm nữa trong lúc máy chưa trả lời: chỉ lượt đầu có tác dụng, không mở hai hộp hỏi chồng nhau. */
function once(work) {
  var on = false;
  return async function () {
    if (on) return undefined;
    on = true;
    try { return await work.apply(this, arguments); } finally { on = false; }
  };
}

/* Những nhãn đứng cạnh nhau: tiếng nào có chữ dài quá ô thì cả hàng nhỏ lại cùng nhau, không để chữ này đè chữ kia. */
function shrink(box, labels) {
  var f = 1;
  box.style.setProperty('--f', 1);
  while (f > .6 && labels.some(function (e) { return e.scrollWidth > e.clientWidth + 1; })) { f -= .04; box.style.setProperty('--f', f.toFixed(2)); }
}

function knob(on) { return h('i.sw' + (on ? '.on' : ''), null, h('b')); }

function check(on) { return h('i.ck' + (on ? '.on' : ''), null, icon('ok')); }

/* Một dòng bấm được: hình, tên, dòng phụ, phần bên phải. */
function row(o) {
  var el = h((o.tap ? 'button.row.f' : 'div.row') + (o.cls ? '.' + o.cls : ''), { tap: o.tap, 'aria-label': o.label },
    o.lead, h('span.tx', null, h('span.t', { text: o.title }), o.text ? h('span.s' + (o.bad ? '.bad' : '') + (o.textDir === 'ltr' ? '.ltr' : ''), { text: o.text, dir: o.textDir || null }) : null), o.tail && h('span.tl', null, o.tail));
  return el;
}

/* Chọn một trong vài: thanh có miếng trượt. */
function segment(items, value, pick) {
  var el = h('div.seg', { 'data-g': 'pick', role: 'radiogroup' }), th = h('i.th'), buttons = items.map(function (it) {
    return h('button.f', { role: 'radio', 'aria-checked': 'false', 'aria-label': it[2], tap: function () { if (value !== it[0]) { set(it[0], true); pick(it[0]); } } }, h('span', { text: it[1], style: it[3] || '' }));
  });
  add(el, [th, buttons]);
  function set(v, move) {
    var was = th.offsetWidth ? th.getBoundingClientRect() : null;
    value = v;
    items.forEach(function (it, i) { toggle(buttons[i], 'on', it[0] === v); buttons[i].setAttribute('aria-checked', it[0] === v ? 'true' : 'false'); });
    slide(th, el.querySelector('.on'), move ? was : null);
  }
  el.place = function () { set(value); };
  requestAnimationFrame(el.place);
  return el;
}

/* Miếng trượt nhảy tới chỗ mới rồi chạy từ chỗ cũ sang bằng transform. */
function slide(th, on, was) {
  if (!on) { th.style.opacity = 0; return; }
  th.style.opacity = 1;
  th.style.transition = 'none';
  th.style.transform = 'none';
  th.style.left = on.offsetLeft + 'px';
  th.style.width = on.offsetWidth + 'px';
  if (was && was.width && !App.still) {
    var now = th.getBoundingClientRect();
    if (now.width && Math.abs(now.left - was.left) + Math.abs(now.width - was.width) > 1) {
      th.style.transform = 'translateX(' + (was.left - now.left) + 'px) scaleX(' + was.width / now.width + ')';
      th.getBoundingClientRect();
      th.style.transition = '';
      th.style.transform = 'none';
    }
  }
}

/* ── Bảng trượt lên ── */
var Sheets = { list: [], top: function () { return Sheets.list[Sheets.list.length - 1]; } };

/* Mục đã mở bảng có thể vừa được vẽ lại hoặc bị xoá trong lúc bảng mở: về mục cùng tên, không còn thì về mục nằm gần chỗ cũ nhất. */
function named(el) { return el.getAttribute('aria-label') || el.textContent; }
function nearest(name, at) {
  var all = Nav.scope().querySelectorAll('.f'), best = null, low = Infinity;
  for (var i = 0; i < all.length; i++) {
    if (!Nav.visible(all[i])) continue;
    if (named(all[i]) === name) return all[i];
    var r = all[i].getBoundingClientRect(), far = Math.abs((r.left + r.right) / 2 - (at.left + at.right) / 2) + Math.abs(r.top - at.top) + (all[i].closest('.pin') ? 9999 : 0);
    if (far < low) { low = far; best = all[i]; }
  }
  return best;
}

/* Rời một trang thì nhớ đang đứng ở đâu: ○ quay lại là về đúng chỗ đó. */
function spot(P) {
  var c = Nav.current();
  P.focus = c && P.root.contains(c) ? c : null;
  if (Nav.scroll && !Nav.scroll.box) P.at = Nav.scroll.to; /* rời đi khi trang còn đang cuộn */
}
/* ○ là Back: trình duyệt tự cuộn về chỗ của mục lịch sử trước, tức là nhảy về đầu trang mỗi lần đóng một bảng. Trang tự nhớ chỗ của mình. */
try { history.scrollRestoration = 'manual'; } catch (e) { /* trình duyệt cũ */ }
/* Ô đang chọn đã mất, hoặc nằm trong phần vừa ẩn đi. */
function lost() { var c = Nav.current(); return !c || !Nav.scope().contains(c) || !Nav.visible(c); }
/* Mục nên chọn sẵn sau khi đọc xong, trừ khi đã đứng lại ở chỗ cũ. */
function prefer(P, el) { if (!P.focus || !P.focus.isConnected || P.focus !== Nav.current()) Nav.prefer(el); }

Sheets.open = function (o) {
  var from = Nav.current(), fromName = from && named(from), fromAt = from && from.getBoundingClientRect(), body = h('div.scroll'), panel = h('section.panel' + (o.cls ? '.' + o.cls : ''), { role: 'dialog', 'aria-modal': 'true', 'aria-label': o.title || o.label }), el = h('div.sheet', null, h('div.dim'), panel);
  /* Bảng không có nút ở chân thì có nút đóng ở góc: không ai phải biết trước là ○ đóng được. */
  var x = !o.foot && round('x', t('page.close'), function () { me.close(); }, 'shut');
  if (o.head) add(panel, [o.head, x]);
  else if (o.title) add(panel, h('header', null, h('h2', { text: o.title }), x));
  add(panel, body);
  add(body, o.body);
  if (o.foot) add(panel, h('footer', { 'data-g': 'foot' }, o.foot));
  var me = { el: el, body: body, panel: panel, open: true };
  me.close = function () {
    if (!me.open) return;
    me.open = false;
    Sheets.list.splice(Sheets.list.indexOf(me), 1);
    el.classList.remove('up');
    toggle(document.documentElement, 'lock', Sheets.list.length > 0);
    setTimeout(function () { if (el.parentNode) el.parentNode.removeChild(el); }, App.still ? 0 : 320);
    if (o.onclose) o.onclose();
    Nav.from = null;
    /* Bấm ✕ khi trang còn đang cuộn tới mục đó thì mục có thể nằm ngoài màn hình: đưa nó vào lại. */
    if (from && from.isConnected && Nav.scope().contains(from) && Nav.visible(from)) Nav.focus(from, Nav.key); else Nav.settle(from && nearest(fromName, fromAt));
    Back.sync();
  };
  el.firstChild.addEventListener('click', function () { Nav.back(); });
  document.body.appendChild(el);
  Sheets.list.push(me);
  document.documentElement.classList.add('lock');
  el.getBoundingClientRect();
  el.classList.add('up');
  Nav.from = null;
  Nav.focus(Nav.first(el), false);
  Back.sync();
  return me;
};

/* Hỏi lại trước khi làm. Việc không lấy lại được thì ô chọn sẵn là "Không". */
function ask(o) {
  return new Promise(function (done) {
    var answer = false, no = button(o.no || t('page.cancel'), function () { me.close(); }), yes = button(o.yes, function () { answer = true; me.close(); }, o.danger ? 'red' : 'pri');
    (o.danger ? no : yes).setAttribute('data-first', '');
    var me = Sheets.open({
      cls: 'ask', label: o.title, onclose: function () { done(answer); },
      body: h('div.askb', null, o.picture, h('div.tx', null, h('h2', { text: o.title }), (Array.isArray(o.text) ? o.text : [o.text]).filter(Boolean).map(function (p) { return h('p', { text: p }); }))), foot: [no, yes]
    });
  });
}

/* Gõ một dòng chữ: ô nhập mở bàn phím của máy. */
function askText(o) {
  return new Promise(function (done) {
    var answer = null, input = h('input.f', { type: 'text', value: o.value || '', 'aria-label': o.title, autocomplete: 'off', autocapitalize: 'off', spellcheck: 'false', 'data-first': '', maxlength: 200 });
    var note = h('p.bad'), go = function () {
      var v = input.value.trim(), wrong = o.check ? o.check(v) : v ? '' : ' ';
      if (wrong) { setText(note, wrong); return; }
      answer = v;
      me.close();
    };
    input.addEventListener('go', go);
    var me = Sheets.open({ cls: 'ask', title: o.title, onclose: function () { done(answer); }, body: [h('label.field', null, input, h('i.rg')), note], foot: [button(t('page.cancel'), function () { me.close(); }), button(o.yes, go, 'pri')] });
    me.el.classList.add('typing'); /* điện thoại: bảng nằm ở đỉnh, bàn phím không che ô nhập và nút */
    if (o.select) input.setSelectionRange(0, o.select);
  });
}

/* ── Tin ngắn ── */
var Toast = { el: null, timer: 0 };
Toast.show = function (text, bad) {
  if (!Toast.el) document.body.appendChild(Toast.el = h('div.toast.glass', { role: 'status' }));
  clear(Toast.el);
  add(Toast.el, [icon(bad ? 'warn' : 'ok'), h('span', { text: text })]);
  toggle(Toast.el, 'bad', bad);
  /* Trên TV tin nằm ở đáy, không che thanh trên cùng; có bảng đang mở thì ở đỉnh, không che nút ở chân bảng. */
  toggle(Toast.el, 'low', !App.phone && !Sheets.top());
  Toast.el.getBoundingClientRect();
  Toast.el.classList.add('up');
  clearTimeout(Toast.timer);
  Toast.timer = setTimeout(function () { Toast.el.classList.remove('up'); }, bad ? 7000 : 3600);
};

/* ── Hộp game ── */
var NoPicture = new Set();
function cover(id, src) {
  var ps4 = /^CUSA/.test(id || ''), art = h('span.art', null, use('pm', 'pm', '0 0 128.8 100')), el = h('span.case' + (ps4 ? '.p4' : ''), null, h('i'), h('span.bd', null, use('pm', 'm', '0 0 128.8 100'), use(ps4 ? 'w4' : 'w5', 'w', ps4 ? '0 0 467.9 100' : '0 0 465.5 100')), art);
  var url = src || id && Net.icon(id), tries = 0;
  if (src !== null && url && !NoPicture.has(url)) {
    var img = h('img', { alt: '', decoding: 'async', on: { load: function () { img.classList.add('lit'); }, error: function () {
      /* Không có ảnh, hoặc helper đang bận nên từ chối: thử lại hai lần rồi thôi. */
      if (!img.isConnected || ++tries > 2 || NoPicture.has(url)) { if (tries > 2) NoPicture.add(url); if (img.parentNode) img.parentNode.removeChild(img); return; }
      setTimeout(function () { if (img.isConnected) img.src = url + (url.indexOf('data:') ? (url.indexOf('?') < 0 ? '?' : '&') + 'again=' + tries : ''); }, 500 * tries + Math.random() * 400);
    } } });
    img.src = url;
    art.appendChild(img);
  }
  return el;
}

/* Bìa làm nền mờ: vẽ một lần vào ảnh 20 × 20 rồi phóng to, không dùng filter nên không tốn gì khi cuộn. */
function backdrop(id, src) {
  var c = h('canvas.blur', { width: 20, height: 20, 'aria-hidden': 'true' }), img = new Image();
  img.onload = function () {
    var x = c.getContext('2d'), small = document.createElement('canvas'), y = small.getContext('2d');
    small.width = small.height = 7;
    y.imageSmoothingQuality = x.imageSmoothingQuality = 'high';
    y.drawImage(img, 0, 0, 7, 7);
    x.drawImage(small, -2, -2, 24, 24);
    c.classList.add('lit');
  };
  img.src = src || Net.icon(id);
  return c;
}

/* ── Ảnh máy ── */
function consoleModel(model) { return /^CFI-7/.test(model) ? 'pro' : /^CFI-2/.test(model) ? 'slim' : 'fat'; }
function consoleName(model) { return { pro: 'PS5 Pro', slim: 'PS5 Slim', fat: 'PS5' }[consoleModel(model)]; }
function consolePhoto(model) { return h('span.photo.' + consoleModel(model || ''), { 'aria-hidden': 'true' }, h('i'), h('b')); }

/* ── Vòng nhiệt độ: 270 độ, đầu tròn ── */
function gauge() {
  var R = 60, len = 2 * Math.PI * R * .75, arc = function (cls) { return svg('circle', { 'class': cls, cx: 70, cy: 70, r: R, transform: 'rotate(135 70 70)', 'stroke-dasharray': len + ' 999' }); }, on = arc('on');
  var el = svg('svg', { 'class': 'gauge', viewBox: '0 0 140 140', 'aria-hidden': 'true' }, svg('defs', null, svg('linearGradient', { id: 'heat' }, svg('stop', { 'stop-color': '#ffcf5a' }), svg('stop', { offset: 1, 'stop-color': '#ff7a1a' }))), arc('off'), on);
  el.set = function (part) { on.setAttribute('stroke-dasharray', Math.max(.01, len * Math.min(1, part)) + ' 999'); };
  el.set(0);
  return el;
}

/* ── Mặt số 72 vạch của lượt cài ── */
function dial() {
  var el = svg('svg', { 'class': 'dial', viewBox: '0 0 206 206', 'aria-hidden': 'true' }), last = -1, i;
  for (i = 0; i < 72; i++) el.appendChild(svg('line', { x1: 103, y1: 5, x2: 103, y2: i % 6 ? 15 : 19, transform: 'rotate(' + i * 5 + ' 103 103)' }));
  el.set = function (part) {
    var n = Math.round(part * 72);
    if (n === last) return;
    last = n;
    for (i = 0; i < 72; i++) el.childNodes[i].setAttribute('class', i < n ? 'on' : '');
  };
  return el;
}

function ring(part) {
  var len = 2 * Math.PI * 14, on = svg('circle', { 'class': 'on', cx: 17, cy: 17, r: 14, transform: 'rotate(-90 17 17)' }), el = svg('svg', { 'class': 'ring', viewBox: '0 0 34 34', 'aria-hidden': 'true' }, svg('circle', { cx: 17, cy: 17, r: 14 }), on);
  el.set = function (p) { on.setAttribute('stroke-dasharray', len * Math.max(.02, Math.min(1, p)) + ' 999'); };
  el.set(part || 0);
  return el;
}

/* Thanh tiến độ: kéo bằng scaleX. */
function bar(part) {
  var fillEl = h('b'), el = h('i.bar', null, fillEl);
  el.set = function (p) { fillEl.style.transform = 'scaleX(' + Math.max(0, Math.min(1, p || 0)) + ')'; };
  el.set(part);
  return el;
}

/* ── Trống, lỗi, khung chờ ── */
function empty(glyph, title, text, action) {
  var el = h('div.empty', null, h('span.eg', null, icon(glyph)), h('h2', { text: title }), text && h('p', { text: text }), action);
  /* Trang trống chỉ có một việc để làm: chọn sẵn nút đó, nếu người dùng chưa đi đâu. */
  if (action) setTimeout(function () { var b = el.querySelector('.f'); if (b && el.isConnected && Nav.visible(b)) Nav.prefer(b); }, 0);
  return el;
}

function broken(e, again) {
  return empty('warn', t('page.failed'), why(e), again && button(t('page.retry'), again, 'pri'));
}

function bones(n, cls) {
  var out = [];
  for (var i = 0; i < n; i++) out.push(h('div.bone' + (cls ? '.' + cls : '')));
  return out;
}

/* Chiều cao hàng lớn theo cỡ chữ. */
function tall(rem, phone) { return function () { return (App.phone && phone || rem) * Math.max(1, STEPS[Store.get('text', 1)] || 1); }; }

/* ── Danh sách dài: chỉ dựng các ô gần vùng nhìn thấy ──
 * o.render(mục, i) → nút; o.key(mục); o.tall (rem) là chiều cao một hàng; o.cols() là số cột. */
var Lists = new Set();
function eachList(f) { return function () { Lists.forEach(function (l) { if (l.isConnected) l[f](); else Lists.delete(l); }); }; }
/* Một trình nghe cho mọi danh sách. Danh sách không còn trên trang tự rơi khỏi đây, và ghi tên lại khi được vẽ. */
window.addEventListener('scroll', eachList('later'), { passive: true });
document.addEventListener('scroll', eachList('later'), { passive: true, capture: true });
App.onsize.push(eachList('resize'));

function vlist(o) {
  var el = h('div.vl', { 'data-g': 'list' }), items = [], live = new Map(), cols = 1, high = 1, queued = false, fresh = true;
  function measure() {
    cols = o.cols ? o.cols() : 1;
    high = o.tall() * App.rem;
    el.style.height = Math.ceil(items.length / cols) * high + 'px';
  }
  function draw(all) {
    queued = false;
    if (!el.isConnected) return;
    Lists.add(el);
    if (!el.offsetWidth) return;
    var box = el.closest('.scroll'), view = box ? box.getBoundingClientRect() : { top: 0, bottom: window.innerHeight }, top = el.getBoundingClientRect().top, over = high * (fresh ? .1 : 1.3);
    var a = Math.max(0, Math.floor((view.top - over - top) / high)) * cols, z = Math.min(items.length, Math.ceil((view.bottom + over - top) / high) * cols), act = Nav.cur(), keep = new Set();
    for (var i = a; i < z; i++) keep.add(o.key(items[i]));
    live.forEach(function (n, k) {
      if (keep.has(k) && !all) return;
      if (keep.has(k)) return;
      if (n.contains(act) && items.some(function (it) { return o.key(it) === k; })) return;
      el.removeChild(n);
      live.delete(k);
      /* Nhả ngay ảnh bìa đã giải nén (1 MB mỗi ảnh), không đợi bộ dọn rác. */
      var pics = n.getElementsByTagName('img');
      for (var p = pics.length - 1; p >= 0; p--) pics[p].removeAttribute('src');
    });
    for (i = a; i < z; i++) make(i);
    /* Lượt đầu chỉ dựng phần nhìn thấy, phần sát bên để khung hình sau. */
    if (z > a && fresh) { fresh = false; later(); }
  }
  function make(i) {
    var it = items[i], k = o.key(it), n = live.get(k), part = 100 / cols, act = Nav.cur();
    if (!n) {
      n = h('div.vi', null, o.render(it, i));
      n.item = it;
      if (fresh && i < 5) { n.classList.add('rise'); n.style.animationDelay = i * 45 + 'ms'; }
      live.set(k, n);
      el.appendChild(n);
    } else if (n.item !== it) {
      n.item = it;
      var had = n.contains(act), at = had ? Array.prototype.indexOf.call(n.querySelectorAll('.f'), act) : -1;
      n.replaceChild(o.render(it, i), n.firstChild);
      if (had) Nav.focus(n.querySelectorAll('.f')[Math.max(0, at)], false);
    }
    var col = rtl() ? cols - 1 - i % cols : i % cols;
    var y = Math.floor(i / cols) * high + 'px', x = col * part + '%';
    if (n.style.top !== y) n.style.top = y;
    if (n.style.left !== x) n.style.left = x;
    n.style.width = part + '%';
    n.style.height = high + 'px';
    return n;
  }
  function later() { if (!queued) { queued = true; requestAnimationFrame(function () { draw(); }); } }
  el.set = function (list) {
    var act = Nav.cur(), i = -1;
    live.forEach(function (n, k) { if (n.contains(act)) i = items.findIndex(function (it) { return o.key(it) === k; }); });
    items = list;
    measure();
    draw(true);
    /* Ô đang chọn vừa bị xoá: chọn ô ở đúng chỗ đó. */
    if (i >= 0 && !Nav.cur().closest('.vl') && items.length) {
      var next = live.get(o.key(items[Math.min(i, items.length - 1)]));
      if (next) Nav.focus(next.querySelector('.row.f') || next.querySelector('.f'), false);
    }
  };
  el.first = function (q) { var n = items.length && live.get(o.key(items[0])); return n ? n.querySelector(q || '.f') : null; };
  /* Mục ngay dưới hoặc ngay trên, dựng ra nếu chưa có: giữ phím mũi tên thì danh sách phải theo kịp. null: hết danh sách ở phía đó. */
  el.step = function (from, dir) {
    var box = from.closest('.vi'), i = box ? items.findIndex(function (it) { return live.get(o.key(it)) === box; }) : -1;
    if (i < 0) return null;
    var j = i + (dir === 'down' ? cols : -cols), last = items.length - 1;
    if (j < 0 || j > last && Math.floor(i / cols) === Math.floor(last / cols)) return null;
    var n = make(Math.min(j, last)), same = Array.prototype.indexOf.call(box.querySelectorAll('.f'), from), all = n.querySelectorAll('.f');
    return all[Math.min(same, all.length - 1)] || null;
  };
  /* Hàng của một mục, dựng ra nếu đang ở ngoài vùng nhìn thấy. */
  el.make = function (key) { var i = items.findIndex(function (it) { return o.key(it) === key; }); return i < 0 ? null : make(i); };
  el.redraw = function () { live.forEach(function (n) { n.item = null; }); measure(); draw(true); };
  el.fresh = function () { fresh = true; };
  el.focusAt = function (key) { var n = live.get(key); if (n) Nav.focus(n.querySelector('.row.f') || n.querySelector('.f'), true); return !!n; };
  el.scrollTo = function (key) {
    var i = items.findIndex(function (it) { return o.key(it) === key; });
    if (i < 0) return false;
    var y = el.getBoundingClientRect().top + window.pageYOffset + Math.floor(i / cols) * high - window.innerHeight * .4;
    window.scrollTo(0, Math.max(0, y));
    draw();
    return el.focusAt(key);
  };
  el.later = later;
  el.resize = function () { measure(); draw(true); };
  return el;
}

/* ── Mã QR (kiểu byte, mức sửa lỗi M, cỡ 1 tới 6): đủ cho một địa chỉ trong mạng nhà ── */
function qr(text) {
  var bytes = unescape(encodeURIComponent(text)).split('').map(function (c) { return c.charCodeAt(0); });
  /* [số codeword dữ liệu, codeword sửa lỗi mỗi khối, số khối] theo ISO/IEC 18004, mức M. */
  var V = [[16, 10, 1], [28, 16, 1], [44, 26, 1], [64, 18, 2], [86, 24, 2], [108, 16, 4]], v = V.findIndex(function (x) { return bytes.length + 2 <= x[0]; }), S = 21 + v * 4, n = V[v][0], ec = V[v][1], blocks = V[v][2], i, j;
  var bits = [], push = function (val, len) { for (var b = len - 1; b >= 0; b--) bits.push(val >> b & 1); };
  push(4, 4); push(bytes.length, 8); bytes.forEach(function (b) { push(b, 8); }); push(0, Math.min(4, n * 8 - bits.length));
  while (bits.length % 8) bits.push(0);
  var data = [];
  for (i = 0; i < bits.length; i += 8) data.push(parseInt(bits.slice(i, i + 8).join(''), 2));
  for (i = 0; data.length < n; i++) data.push(i % 2 ? 17 : 236);
  var exp = [], log = [];
  for (i = 0, j = 1; i < 255; i++) { exp[i] = j; log[j] = i; j <<= 1; if (j > 255) j ^= 285; }
  var mul = function (a, b) { return a && b ? exp[(log[a] + log[b]) % 255] : 0; }, gen = [1];
  for (i = 0; i < ec; i++) { gen.push(0); for (j = gen.length - 1; j > 0; j--) gen[j] = gen[j] ^ mul(gen[j - 1], exp[i]); }
  var parts = [], each = Math.floor(n / blocks), longer = blocks - n % blocks, at = 0;
  for (i = 0; i < blocks; i++) {
    var d = data.slice(at, at += each + (i >= longer ? 1 : 0)), rem = d.concat(new Array(ec).fill(0));
    for (j = 0; j < d.length; j++) { var f = rem[j]; if (f) for (var g = 0; g < gen.length; g++) rem[j + g] ^= mul(gen[g], f); }
    parts.push([d, rem.slice(d.length)]);
  }
  var words = [];
  for (i = 0; i <= each; i++) parts.forEach(function (p) { if (i < p[0].length) words.push(p[0][i]); });
  for (i = 0; i < ec; i++) parts.forEach(function (p) { words.push(p[1][i]); });
  var m = [], fixed = [];
  for (i = 0; i < S; i++) { m.push(new Array(S).fill(0)); fixed.push(new Array(S).fill(0)); }
  var set = function (x, y, on) { if (x >= 0 && y >= 0 && x < S && y < S) { m[y][x] = on ? 1 : 0; fixed[y][x] = 1; } };
  [[3, 3], [S - 4, 3], [3, S - 4]].forEach(function (c) { for (var y = -4; y <= 4; y++) for (var x = -4; x <= 4; x++) { var r = Math.max(Math.abs(x), Math.abs(y)); set(c[0] + x, c[1] + y, r !== 2 && r !== 4); } });
  if (v > 0) { var a = S - 7; for (i = -2; i <= 2; i++) for (j = -2; j <= 2; j++) set(a + i, a + j, Math.max(Math.abs(i), Math.abs(j)) !== 1); }
  for (i = 8; i < S - 8; i++) { set(i, 6, i % 2 === 0); set(6, i, i % 2 === 0); }
  var format = function (mask) {
    var code = mask, r = code;
    for (var k = 0; k < 10; k++) r = r << 1 ^ (r >> 9) * 0x537;
    r = (code << 10 | r) ^ 0x5412;
    for (k = 0; k < 15; k++) {
      var on = r >> k & 1;
      if (k < 6) set(8, k, on); else if (k < 8) set(8, k + 1, on); else if (k === 8) set(7, 8, on); else set(14 - k, 8, on);
      if (k < 8) set(S - 1 - k, 8, on); else set(8, S - 15 + k, on);
    }
    set(8, S - 8, 1);
  };
  format(0);
  var stream = [], k = 0;
  words.forEach(function (w) { for (var b = 7; b >= 0; b--) stream.push(w >> b & 1); });
  for (var right = S - 1; right > 0; right -= 2) {
    if (right === 6) right = 5;
    for (i = 0; i < S; i++) for (j = 0; j < 2; j++) {
      var x = right - j, y = (right + 1 & 2) === 0 ? S - 1 - i : i;
      if (!fixed[y][x]) m[y][x] = stream[k++] || 0;
    }
  }
  var masks = [function (x, y) { return (x + y) % 2; }, function (x, y) { return y % 2; }, function (x) { return x % 3; }, function (x, y) { return (x + y) % 3; }, function (x, y) { return (Math.floor(x / 3) + Math.floor(y / 2)) % 2; },
    function (x, y) { return x * y % 2 + x * y % 3; }, function (x, y) { return (x * y % 2 + x * y % 3) % 2; }, function (x, y) { return ((x + y) % 2 + x * y % 3) % 2; }];
  var paint = function (q) { for (var y = 0; y < S; y++) for (var x = 0; x < S; x++) if (!fixed[y][x] && masks[q](x, y) === 0) m[y][x] ^= 1; };
  /* Chấm điểm bốn luật của chuẩn, chọn mặt nạ ít điểm phạt nhất. */
  var score = function () {
    var total = 0, dark = 0, lines = [];
    for (var y = 0; y < S; y++) { lines.push(m[y].join('')); lines.push(m.map(function (r) { return r[y]; }).join('')); for (var x = 0; x < S; x++) { dark += m[y][x]; if (x && y && m[y][x] === m[y - 1][x] && m[y][x] === m[y][x - 1] && m[y][x] === m[y - 1][x - 1]) total += 3; } }
    lines.forEach(function (l) { (l.match(/0{5,}|1{5,}/g) || []).forEach(function (r) { total += r.length - 2; }); for (var q = 0; q < l.length - 10; q++) { var w = l.substr(q, 11); if (w === '10111010000' || w === '00001011101') total += 40; } });
    return total + Math.floor(Math.abs(dark * 20 - S * S * 10) / (S * S)) * 10;
  };
  var best = 0, low = Infinity;
  for (i = 0; i < 8; i++) { format(i); paint(i); var s = score(); if (s < low) { low = s; best = i; } paint(i); }
  format(best); paint(best);
  var path = '';
  for (i = 0; i < S; i++) for (j = 0; j < S; j++) if (m[i][j]) path += 'M' + j + ' ' + i + 'h1v1h-1z';
  return svg('svg', { 'class': 'qr', viewBox: '-3 -3 ' + (S + 6) + ' ' + (S + 6), role: 'img', 'aria-label': text }, svg('path', { d: 'M-3-3h' + (S + 6) + 'v' + (S + 6) + 'h-' + (S + 6) + 'z', fill: '#fff' }), svg('path', { d: path, fill: '#000', 'shape-rendering': 'crispEdges' }));
}
