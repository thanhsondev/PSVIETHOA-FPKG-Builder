/* Tệp: các ổ, thư mục, chọn nhiều mục, chép sang ổ khác. Việc chạy trong helper. SPDX-License-Identifier: GPL-3.0-or-later */
function roots() {
  return App.volumes.map(function (v) { return { path: v.kind === 'internal' ? '/data' : v.path, name: volumeName(v), v: v }; }).concat([{ path: '/', name: t('page.files.system') }]);
}
function rootOf(path) {
  var best = null;
  roots().forEach(function (r) { if (path === r.path || path.indexOf(r.path === '/' ? '/' : r.path + '/') === 0) if (!best || r.path.length > best.path.length) best = r; });
  return best || { path: '/', name: '/' };
}
function isFolder(e) { return e.type === 'dir' || e.type === 'link' && e.link_dir === '1'; }
/* Mỗi loại một hình: thư mục, gói cài, payload, ảnh đĩa, tệp nén, còn lại. */
function glyphOf(e) {
  var n = e.name;
  return isFolder(e) ? 'dir' : /\.f?pkg$/i.test(n) ? 'box' : /\.(elf|bin)$/i.test(n) ? 'bolt' : /\.(exfat|ffpfsc?|ffpkg|iso|img)$/i.test(n) ? 'disc' : /\.(zip|rar|7z|tar|gz|tgz|xz|zst)(\.\d+)?$/i.test(n) ? 'zip' : 'doc';
}
/* Thư mục nằm trên ổ USB cắm ngoài có màu riêng, để lúc nào cũng biết mình đang ở ổ nào. Trong /mnt máy luôn có sẵn usb0 tới usb7: cổng nào thật sự có ổ thì nói ổ
 * gì, còn trống bao nhiêu; cổng chưa cắm gì thì mờ đi. */
function dirLook(full) {
  var v = App.volumes.filter(function (x) { return x.kind !== 'internal' && (full + '/').indexOf(x.path + '/') === 0; })[0], port = /^\/mnt\/(usb|ext)\d$/.test(full);
  return { glyph: v && v.kind === 'usb' ? 'dirusb' : 'dir', off: port && !v, note: !port ? '' : v ? volumeName(v) + ', ' + t('page.home.free', size(v.free)) : t('page.games.gone') };
}
/* Tệp đang được tải lên: chưa hiện. Quá mười phút không ai ghi tiếp thì hiện ra để còn xoá được. */
function arriving(e) { return /^\..*psvh-(part|[0-9a-f]{16}\.part)\.\d+\.\d+$/.test(e.name) && Date.now() / 1000 - e.mtime < 600; }
/* Như trình quản lý tệp trên máy tính: "Game 2" đứng trước "Game 10", hoa thường như nhau. */
var Names = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });
function byName(a, b) { return Names.compare(a.name, b.name) || (a.name < b.name ? -1 : a.name > b.name ? 1 : 0); }
function badName(v) { return !v || v === '.' || v === '..' || /[\/\\]/.test(v) ? t('page.files.bad_name') : ''; }

Places.files = (function () {
  var P = {}, el = {}, path = '', entries = [], picked = new Map(), by = Store.get('order', { by: 'name', down: false }), turn = 0, measured = {}, shown = '', came = null, slow = 0, dragOff = null, clearDrop = noop;

  P.build = function (root) {
    el.drives = h('div.chips', { 'data-g': 'pick' });
    el.up = Nav.pad ? null : round('upl', t('page.up.menu'), function () { Up.menu(path); }, 'upl');
    el.tools = h('div.ftools.stick', { 'data-g': 'tools' }, el.up, round('newf', t('page.files.new'), newFolder), round('upd', t('page.reload'), function () { load(true); }));
    el.path = h('div.crumbs', { 'data-g': 'crumbs' });
    el.all = h('button.ckf.rnd.f', { 'aria-label': t('page.files.all'), tap: all }, check(false));
    el.heads = {};
    var head = function (id, text) { return el.heads[id] = h('button.lnk.hc.f', { tap: function () { arrange(id); } }, h('span', { text: text }), icon('up')); };
    el.head = h('div.fh', { 'data-g': 'head' }, el.all, h('span.nm', null, head('name', t('page.files.name'))), h('span.dt', null, head('date', t('page.files.date'))), h('span.sz', null, head('size', t('page.files.size'))));
    el.top = h('div.fhd.stick', null, el.path, el.head);
    el.list = vlist({ key: function (e) { return e.name; }, tall: tall(6, 8.8), render: item });
    el.body = h('div.fb', null, bones(6, 'rw'));
    el.card = h('div.card.tbl', null, el.top, el.body);
    el.bar = h('div.pickbar.glass.pin', { 'data-g': 'bar', hidden: true });
    /* Thanh việc nằm ngoài trang: hiệu ứng mở trang dùng transform, sẽ kéo theo mọi thứ position: fixed bên trong. */
    document.getElementById('app').appendChild(el.bar);
    /* Điện thoại: nút tròn "+" để thêm, giữ lâu một mục để chọn. */
    el.add = Nav.pad ? null : round('plus', t('page.files.add'), plus, 'fab.pin');
    if (el.add) { document.getElementById('app').appendChild(el.add); el.add.hidden = true; }
    if (!Nav.pad && Net.put) setupDrop();
    hold(el.list);
    add(root, [el.tools, el.drives, el.card]);
    heads();
  };

  /* Kéo thả tệp hoặc thư mục khi mở trên máy tính: thả vào trang thì vào thư mục đang mở, thả trúng một dòng thư mục thì vào thư mục đó. */
  function setupDrop() {
    var dragRow = null;
    el.drop = h('div.dropbar.glass', { hidden: true }, icon('upl'), h('span'));
    document.getElementById('app').appendChild(el.drop);
    function hasFiles(e) { var types = e.dataTransfer && e.dataTransfer.types; return !!(types && Array.prototype.indexOf.call(types, 'Files') >= 0); }
    function target(e) {
      var vi = e.target && e.target.closest ? e.target.closest('.vi') : null;
      if (vi && vi.item && isFolder(vi.item) && shown === path) {
        var to = join(path, vi.item.name);
        return Up.can(to) ? { dir: to, row: vi.firstChild } : null;
      }
      return Up.can(path) ? { dir: path, row: null } : null;
    }
    clearDrop = function () {
      if (dragRow) { dragRow.classList.remove('drop-row'); dragRow = null; }
      if (el.card) el.card.classList.remove('drop-on');
      if (el.drop) { el.drop.classList.remove('up'); el.drop.hidden = true; }
    };
    function show(at) {
      if (dragRow && dragRow !== at.row) { dragRow.classList.remove('drop-row'); dragRow = null; }
      if (at.row) { dragRow = at.row; dragRow.classList.add('drop-row'); el.card.classList.remove('drop-on'); }
      else el.card.classList.add('drop-on');
      setText(el.drop.lastChild, t('page.up.drop', place(at.dir)));
      if (el.drop.hidden) { el.drop.hidden = false; el.drop.getBoundingClientRect(); }
      el.drop.classList.add('up');
    }
    var over = function (e) {
      if (App.place !== 'files' || Sheets.top() || !hasFiles(e)) return;
      e.preventDefault();
      var at = target(e);
      if (!at) { clearDrop(); if (e.dataTransfer) e.dataTransfer.dropEffect = 'none'; return; }
      if (e.dataTransfer) e.dataTransfer.dropEffect = 'copy';
      show(at);
    };
    var leave = function (e) { if (!e.relatedTarget || !document.documentElement.contains(e.relatedTarget)) clearDrop(); };
    var ondrop = function (e) {
      if (App.place !== 'files' || Sheets.top() || !hasFiles(e)) return;
      e.preventDefault();
      var at = target(e);
      clearDrop();
      if (!at) { Toast.show(t('page.up.no_dest'), true); return; }
      Up.drop(e.dataTransfer, at.dir);
    };
    document.addEventListener('dragenter', over);
    document.addEventListener('dragover', over);
    document.addEventListener('dragleave', leave);
    document.addEventListener('drop', ondrop);
    document.addEventListener('dragend', clearDrop);
    dragOff = function () {
      clearDrop();
      document.removeEventListener('dragenter', over);
      document.removeEventListener('dragover', over);
      document.removeEventListener('dragleave', leave);
      document.removeEventListener('drop', ondrop);
      document.removeEventListener('dragend', clearDrop);
    };
  }
  /* Phần nút ở góc dính lại khi cuộn, đè lên dòng đường dẫn: số mục nhường chỗ. */
  window.addEventListener('scroll', function () { if (App.place === 'files' && el.top) toggle(el.top, 'stuck', window.pageYOffset > 2 && el.top.getBoundingClientRect().top < 10.6 * App.rem); }, { passive: true });

  function drives() {
    var here = rootOf(path).path, had = el.drives.contains(Nav.cur()) ? Nav.cur().dataset.p : '';
    clear(el.drives);
    roots().forEach(function (r) { add(el.drives, h('button.chip.btn.f' + (r.path === here ? '.on' : ''), { tap: function () { open(r.path); }, 'aria-current': r.path === here && 'true', 'data-p': r.path, 'aria-label': r.name + (r.v ? ', ' + t('page.files.free', size(r.v.free)) : '') }, icon(r.v ? r.v.kind === 'usb' ? 'usb' : 'drive' : 'gear'), h('span', { text: r.name }), r.v && h('span.s', { text: size(r.v.free) }))); });
    if (had) Nav.settle(el.drives.querySelector('[data-p="' + had + '"]') || el.drives.querySelector('.f'));
  }
  function crumbs() {
    var root = rootOf(path), at = root.path, rest = path.slice(root.path.length).split('/').filter(Boolean), up = round('up', t('page.files.up'), function () { open(parent(path), fileName(path)); }), out = round('house', t('page.files.system'), function () { open('/'); });
    /* Ngôi nhà ra thẳng thư mục gốc của máy, nơi thấy cả data lẫn mnt. */
    up.disabled = out.disabled = path === '/';
    clear(el.path);
    add(el.path, [up, out]);
    var steps = [[root.path, root.name]].concat(rest.map(function (n) { at = join(at, n); return [at, n]; })), show = steps.length > 4 ? [steps[0], null].concat(steps.slice(-3)) : steps;
    show.forEach(function (c, i) {
      if (i) add(el.path, icon('chevr'));
      add(el.path, !c ? h('span.here.s', { text: '…' }) : i === show.length - 1 ? h('span.here', { text: c[1], dir: 'auto' }) : h('button.lnk.f', { tap: function () { open(c[0]); } }, h('span', { text: c[1], dir: 'auto' })));
    });
    add(el.path, [el.count = h('span.cnt.s'), round('list', t('page.files.arrange'), sorting, 'more')]);
    if (el.up) el.up.hidden = !Up.can(path);
    if (el.add) el.add.hidden = App.place !== 'files' || !Net.put && path === '/';
  }

  function item(e) {
    var on = picked.has(e.name), folder = isFolder(e), when = Number(e.mtime) ? date(Number(e.mtime)) : '', big = folder ? t('page.files.path') : size(e.size), look = folder && dirLook(join(path, e.name)), glyph = icon(look ? look.glyph : glyphOf(e));
    return h('div.fr' + (on ? '.sel' : '') + (look && look.off ? '.pale' : ''), null, h('button.ckf.rnd.f', { 'aria-label': t('page.files.select', e.name), 'aria-pressed': String(on), tap: function () { pick(e); } }, check(on)),
      h('button.row.f', { tap: function () { act(e); } }, h('i.k.k-' + glyphOf(e), null, glyph),
        h('span.nm', null, h('span.t', { text: e.name, dir: 'auto' }), look && look.note && h('span.s.to', { text: look.note }), e.type === 'link' && h('span.s.to', null, rtl() ? '← ' : '→ ', h('span.ltr', { text: e.target || '', dir: 'ltr' })), h('span.s.sub', { text: look && look.note || [folder ? '' : big, when].filter(Boolean).join(', ') })), h('span.dt.s', { text: when }), h('span.sz.s', { text: big }), folder && h('span.go', null, icon('chevr'))));
  }
  /* Trong lúc thư mục mới còn đang đọc, các dòng của thư mục cũ vẫn hiện: không được bấm nhầm vào chúng. */
  function act(e) {
    if (shown !== path) return;
    if (picked.size && document.documentElement.dataset.input === 'touch') pick(e);
    else if (isFolder(e)) open(join(path, e.name));
    else details(e);
  }
  function mark(e) {
    var n = Array.prototype.filter.call(el.list.children, function (x) { return x.item && x.item.name === e.name; })[0], on = picked.has(e.name);
    if (!n) return;
    toggle(n.firstChild, 'sel', on); toggle(n.querySelector('.ck'), 'on', on);
    n.querySelector('.ckf').setAttribute('aria-pressed', String(on));
  }
  function pick(e, only) {
    if (shown !== path) return;
    if (picked.has(e.name)) { if (only) return; picked.delete(e.name); } else picked.set(e.name, e);
    mark(e);
    side();
  }
  function all() {
    if (shown !== path) return;
    if (picked.size === entries.length) picked.clear(); else entries.forEach(function (e) { picked.set(e.name, e); });
    entries.forEach(mark);
    side();
  }
  function none() { var was = Array.from(picked.values()); picked.clear(); was.forEach(mark); side(); }

  /* Giữ ngón tay trên một mục gần nửa giây là chọn nó. Cú bấm mà trình duyệt gửi ngay sau đó không tính. */
  function hold(list) {
    var timer = 0, x = 0, y = 0, block = false, off = function () { clearTimeout(timer); };
    list.addEventListener('touchstart', function (e) {
      off();
      var box = e.target.closest('.vi'), f = e.touches[0];
      block = false;
      if (!box || e.touches.length > 1) return;
      x = f.clientX; y = f.clientY;
      timer = setTimeout(function () { block = true; pick(box.item, true); if (navigator.vibrate) navigator.vibrate(12); }, 420);
    }, { passive: true });
    list.addEventListener('touchmove', function (e) { var f = e.touches[0]; if (Math.abs(f.clientX - x) > 10 || Math.abs(f.clientY - y) > 10) off(); }, { passive: true });
    list.addEventListener('touchend', function () { off(); if (block) setTimeout(function () { block = false; }, 400); });
    list.addEventListener('touchcancel', off);
    list.addEventListener('click', function (e) { if (block) { e.preventDefault(); e.stopPropagation(); block = false; } }, true);
  }
  function plus() {
    if (!Up.can(path)) { newFolder(); return; }
    var me = Sheets.open({ title: t('page.files.add'), body: h('div.list', { 'data-g': 'list' },
      row({ lead: icon('upl'), title: t('page.up.files'), text: place(path), tap: function () { Up.pick(path, false); me.close(); } }),
      row({ lead: icon('folder'), title: t('page.up.folder'), text: place(path), tap: function () { Up.pick(path, true); me.close(); } }),
      row({ lead: icon('newf'), title: t('page.files.new'), tap: function () { me.close(); newFolder(); } })) });
  }
  /* Điện thoại không có hàng tiêu đề cột: xếp và chọn hết nằm trong một bảng. */
  function sorting() {
    var me = Sheets.open({ title: t('page.files.arrange'), body: h('div.list', { 'data-g': 'list' }, ['name', 'date', 'size'].map(function (id) {
      return row({ title: t('page.files.' + id), tail: by.by === id && h('span.way' + (by.down ? '.down' : ''), null, icon('up')), tap: function () { arrange(id); me.close(); } });
    }), row({ lead: icon('ok'), title: t('page.files.all'), tap: function () { me.close(); picked.clear(); all(); } }), row({ lead: icon('upd'), title: t('page.reload'), tap: function () { me.close(); load(true); } })) });
  }

  /* ── Xếp theo cột ── */
  function heads() {
    for (var k in el.heads) {
      toggle(el.heads[k], 'on', by.by === k); toggle(el.heads[k], 'down', by.by === k && by.down);
      el.heads[k].setAttribute('aria-sort', by.by !== k ? 'none' : by.down ? 'descending' : 'ascending');
    }
  }
  /* Bấm cột khác: tên từ A, ngày từ mới nhất, dung lượng từ lớn nhất. Bấm lại cột đó thì đảo chiều. */
  function arrange(id) {
    by = { by: id, down: by.by === id ? !by.down : id !== 'name' };
    Store.set('order', by);
    order(); heads();
    el.list.set(entries.slice());
  }
  function order() {
    var way = by.down ? -1 : 1;
    entries.sort(function (a, b) {
      var d = isFolder(b) - isFolder(a);
      if (d) return d;
      if (by.by === 'date') d = a.mtime - b.mtime; else if (by.by === 'size') d = isFolder(a) ? 0 : a.size - b.size; else return byName(a, b) * way;
      return d * way || byName(a, b);
    });
  }

  /* ── Thanh việc của các mục đang chọn ── */
  function side() {
    var n = picked.size, list = Array.from(picked.values()), one = n === 1 ? list[0] : null, cur = Nav.cur(), was = el.bar.contains(cur) ? cur.dataset.a : '';
    if (el.count) setText(el.count, shown === path ? t('page.files.count', entries.length) : '');
    toggle(el.all.firstChild, 'on', n > 0); toggle(el.all.firstChild, 'part', n > 0 && n < entries.length);
    el.all.disabled = !entries.length;
    toggle(document.documentElement, 'picking', n > 0 && App.place === 'files');
    el.bar.hidden = !n || App.place !== 'files';
    clear(el.bar);
    if (!n) { if (was) Nav.settle(rowOf(came) || el.list.first('.row.f') || el.tools.querySelector('.f')); return; }
    var B = function (id, text, glyph, tap, cls) { text = text.replace(/\s*(…|\.\.\.)$/, ''); return h('button.btn.f' + (cls ? '.' + cls : ''), { tap: tap, 'data-a': id, 'aria-label': text }, icon(glyph), h('span', { text: text })); };
    var known = list.reduce(function (s, e) { return isFolder(e) ? s + (measured[join(path, e.name)] || 0) : s + Number(e.size); }, 0), unknown = list.filter(function (e) { return e.type === 'dir' && measured[join(path, e.name)] === undefined; });
    add(el.bar, [h('span.sum2', { text: t('page.files.picked', n, unknown.length ? '…' : size(known)) }), h('div.acts2', null, B('copy', t('page.files.copy'), 'copy', function () { send(false); }, 'pri'), B('move', t('page.files.move'), 'move', function () { send(true); }), one && B('name', t('page.files.rename'), 'pen', function () { rename(one); }),
      one && !isFolder(one) && saving() && B('down', t('page.files.download'), 'save2', function () { download(join(path, one.name), el.bar.querySelector('[data-a=down]')); }),
      B('del', t('page.delete'), 'trash', function () { erase(list); }, 'red'), B('none', t('page.files.none'), 'x', none))]);
    if (unknown.length) measure(unknown[0]);
    if (was) Nav.settle(el.bar.querySelector('[data-a=' + was + ']') || el.bar.querySelector('.f'));
  }

  /* Có máy khác để tải về không: trên chính PS5 thì không. */
  function saving() { return !Nav.pad && !!Net.put; }

  /* ── Đi bằng nút mũi tên ──
   * Lên xuống đi từng hàng. Từ một hàng: trái là ô chọn, phải là các nút (thanh việc khi đang chọn, không thì nút ở góc), rồi trái hoặc xuống là về đúng hàng vừa rời. */
  function rowOf(at) {
    if (!at || !el.list.isConnected) return null;
    var n = el.list.make(at.name);
    return n && (at.check ? n.querySelector('.ckf') : n.querySelector('.row.f'));
  }
  P.arrow = function (cur, dir) {
    /* Trong chế độ phải-sang-trái, ô chọn nằm bên phải và nút công cụ nằm bên trái: mũi tên đi theo đúng hướng nhìn thấy. */
    var sideways = dir === 'left' || dir === 'right', start = rtl() ? 'right' : 'left', end = rtl() ? 'left' : 'right', all, i;
    if (el.list.contains(cur)) {
      var box = cur.closest('.fr'), ck = cur.classList.contains('ckf');
      if (dir === start) return ck ? false : box.firstChild;
      if (dir === end) {
        if (ck) return box.lastChild;
        came = { name: box.parentNode.item.name };
        return (picked.size ? el.bar : el.tools).querySelector('.f:not([hidden])');
      }
      return el.list.step(cur, dir) || (dir === 'down' ? false : ck ? el.all : el.heads[by.by]);
    }
    if (el.bar.contains(cur) || el.tools.contains(cur)) {
      var bar = el.bar.contains(cur);
      if (bar && !came) came = { name: Array.from(picked.keys())[0] };
      all = Array.prototype.slice.call((bar ? el.bar : el.tools).querySelectorAll('.f:not([hidden])')); i = all.indexOf(cur);
      if (dir === end) return all[i + 1] || false;
      if (dir === start && i) return all[i - 1];
      if (bar || came && dir !== 'up') return rowOf(came) || el.list.first('.row.f') || undefined;
      return undefined;
    }
    came = null;
    if (el.head.contains(cur)) {
      all = Array.prototype.slice.call(el.head.querySelectorAll('.f')); i = all.indexOf(cur);
      if (sideways) return all[i + (dir === end ? 1 : -1)] || false;
      if (dir === 'down') return el.list.isConnected ? el.list.first(i ? '.row.f' : '.ckf') || false : false;
    }
    /* Từ đường dẫn xuống: cột đang xếp; danh sách trống thì hết đường. */
    if (el.path.contains(cur) && dir === 'down') return el.list.isConnected ? el.heads[by.by] : false;
    return undefined;
  };
  /* Phần nhìn thấy của danh sách: dưới tiêu đề dính, trên thanh việc. */
  P.edges = function (x) {
    var rem = App.rem;
    if (App.phone || !el.list.contains(x)) return null;
    return [10.4 * rem + el.top.offsetHeight + .8 * rem, (picked.size ? 13 : 2.4) * rem, (el.list.getBoundingClientRect().top + window.pageYOffset) * .5];
  };
  /* Trở lại bằng L1, R1: vẫn ở hàng cũ. */
  P.start = function () { var last = Nav.memory.get(el.list); return last && last.isConnected && Nav.visible(last) ? last : el.list.isConnected ? el.list.first('.row.f') : null; };
  P.hide = function () { clearDrop(); el.bar.hidden = true; if (el.add) el.add.hidden = true; document.documentElement.classList.remove('picking'); };

  async function measure(e) {
    var p = join(path, e.name);
    if (measured[p] !== undefined || measure.on) return;
    measure.on = true;
    var into = measured;
    try { into[p] = Number((await api('DU', p, { ms: 40000 })).bytes); } catch (x) { into[p] = 0; } finally { measure.on = false; }
    if (App.place === 'files' && picked.size) side();
  }

  async function open(to, want) {
    path = to; picked.clear(); entries = []; measured = {}; came = null;
    drives(); crumbs(); side();
    /* Thư mục nhỏ mở xong trong chớp mắt: khung chờ chỉ hiện khi máy trả lời chậm. */
    clearTimeout(slow);
    slow = setTimeout(function () { clear(el.body); add(el.body, bones(6, 'rw')); }, el.list.isConnected ? 180 : 0);
    await load(false, want);
  }

  async function load(quiet, want) {
    var run = ++turn, at = path, inList = el.body.contains(Nav.cur());
    try {
      var r = await api('LIST', at, { ms: 60000 });
      if (run !== turn) return;
      clearTimeout(slow);
      entries = keepOld(at === shown ? entries : [], r.rows.filter(function (e) { return e.name !== '.' && e.name !== '..' && e.name.slice(0, 2) !== '._' && e.name !== '.DS_Store' && !arriving(e); }), 'name');
      var fresh = at !== shown;
      shown = at;
      order();
      picked.forEach(function (e, n) { var now = entries.filter(function (x) { return x.name === n; })[0]; if (now) picked.set(n, now); else picked.delete(n); });
      if (fresh) window.scrollTo(0, 0);
      toggle(el.card, 'none', !entries.length);
      if (!entries.length) { clear(el.body); add(el.body, empty('folder', t('page.files.empty'))); } else {
        if (!el.list.isConnected) { clear(el.body); add(el.body, el.list); el.list.fresh(); }
        el.list.set(entries.slice());
      }
      side();
      if (App.place !== 'files' || Sheets.top()) return;
      if (want && el.list.isConnected && el.list.scrollTo(want)) return;
      if (!quiet || inList && !el.body.contains(Nav.cur())) Nav.settle(el.list.isConnected ? el.list.first('.row.f') : el.path.querySelector('.f:not([disabled])') || el.tools.querySelector('.f'));
    } catch (e) {
      if (run !== turn) return;
      clearTimeout(slow);
      if (e.code === 'gone') return;
      shown = '';
      clear(el.body); add(el.body, broken(e, function () { load(false); }));
      if (App.place === 'files') Nav.settle(el.body.querySelector('.f'));
    }
  }

  P.up = function () {
    if (path === rootOf(path).path) return false;
    var name = fileName(path);
    open(parent(path), name);
    return true;
  };
  P.back = function () {
    if (picked.size) { none(); return true; }
    return P.up();
  };

  P.show = async function (to) {
    if (!App.volumes.length) { try { await readVolumes(); } catch (e) { if (e.code !== 'gone' && App.place === 'files') { clear(el.body); add(el.body, broken(e, P.show)); } return; } }
    if (to || !path || !alive()) await open(to || '/data');
    else { drives(); crumbs(); side(); load(true); }
  };
  P.reset = function () { path = ''; shown = ''; picked.clear(); if (dragOff) { dragOff(); dragOff = null; } clearDrop = noop; if (el.bar) { el.bar.parentNode.removeChild(el.bar); if (el.add) el.add.parentNode.removeChild(el.add); if (el.drop) el.drop.parentNode.removeChild(el.drop); el.bar = el.add = el.drop = null; el.top = null; } };
  /* Một tệp vừa tới bằng đường tải lên. */
  P.added = function (dir) { if (App.place === 'files' && path === dir) load(true); };
  /* Ổ chứa thư mục đang mở còn cắm không. */
  function alive() { var m = /^\/mnt\/(usb|ext)\d+/.exec(path); return !m || App.volumes.some(function (v) { return v.path === m[0]; }); }
  P.drives = function () {
    if (alive()) { drives(); if (path === '/mnt' && el.list.isConnected) el.list.redraw(); return; }
    var name = rootOf(path).name === t('page.files.system') ? t('page.drive.' + (/usb/.test(path) ? 'usb' : 'extended')) : rootOf(path).name;
    Toast.show(t('page.files.drive_gone', name), true);
    open('/data');
  };
  /* Điện thoại hoặc máy tính có thể vừa đổi gì đó ở đây: nửa phút đọc lại một lần, khi người dùng không làm dở việc gì. */
  P.tick = function (n) { if (n % 10 === 0 && path && !picked.size && !Sheets.top() && entries.length < 1000 && el.list.isConnected) load(true); };

  /* ── Việc với tệp ── */
  /* Số mục đứng giữa câu ("Chép 3 mục tới USB"): nhiều tiếng chia khác với khi đứng riêng. */
  function what(list) { return list.length === 1 ? list[0].name : t('page.files.some', list.length); }
  function paths(list) { return list.map(function (e) { return join(path, e.name); }); }
  function after() { if (App.place === 'files') load(true); readVolumes().then(function () { if (App.place === 'files') drives(); }, function () {}); }

  async function send(move, only) {
    var list = only || Array.from(picked.values()), from = path, to = await Picker.ask(t(move ? 'page.files.move_title' : 'page.files.copy_title', what(list)), t(move ? 'page.files.move_here' : 'page.files.copy_here'), from);
    if (!to) return;
    if (move && to === from) { Toast.show(t('page.err.same_path'), true); return; }
    try {
      var how = to === from ? 'keep' : await clash(to, list.map(function (e) { return e.name; }));
      if (!how) return;
      await Work.run(t(move ? 'page.job.move' : 'page.job.copy', what(list), rootOf(to).path === to ? rootOf(to).name : fileName(to)), [move ? 'move' : 'copy', to, how], list.map(function (e) { return join(from, e.name); }), after);
      if (path === from) none();
      Toast.show(t('page.files.started'));
    } catch (e) { Toast.show(why(e), true); }
  }

  async function erase(list) {
    if (!await ask({ title: list.length === 1 ? t('page.files.delete_one', list[0].name) : t('page.files.delete_many', list.length), text: t(list.some(isFolder) ? 'page.files.delete_folder' : 'page.files.delete_text'), yes: t('page.delete'), danger: true })) return;
    try { await Work.run(t('page.job.delete', what(list)), ['delete'], paths(list), after); none(); } catch (e) { Toast.show(why(e), true); }
  }

  async function rename(e) {
    var dot = isFolder(e) ? 0 : e.name.lastIndexOf('.'), name = await askText({ title: t('page.files.rename'), value: e.name, select: dot > 0 ? dot : e.name.length, yes: t('page.files.rename'), check: badName });
    if (!name || name === e.name) return;
    try { await api('RENAME', join(path, e.name), join(path, name)); none(); await load(true, name); } catch (x) { Toast.show(why(x), true); }
  }

  async function newFolder() {
    var name = await askText({ title: t('page.files.new'), yes: t('page.files.create'), check: badName });
    if (!name) return;
    try { await api('MKDIR', join(path, name)); await load(true, name); } catch (x) { Toast.show(why(x), true); }
  }

  function details(e) {
    var p = join(path, e.name), pkg = /\.f?pkg$/i.test(e.name), elf = /\.(elf|bin)$/i.test(e.name), then = function (f) { return function () { me.close(); f(); }; };
    var me = Sheets.open({ title: e.name, body: [h('div.facts.one', null, [[t('page.files.size'), size(e.size), false], [t('page.files.date'), Number(e.mtime) ? date(Number(e.mtime)) : '–', false], [t('page.files.path'), parent(p), true]].map(function (f) { return h('div.fact', null, h('span', { text: f[0] }), h(f[2] ? 'span.ltr' : 'span', { text: f[1], dir: f[2] ? 'ltr' : null })); })),
      h('div.list', { 'data-g': 'list' }, pkg && row({ lead: icon('save2'), title: t('page.files.install'), tap: then(function () { Places.install.pick(p); go('install'); }) }), elf && row({ lead: icon('bolt'), title: t('page.payload.run'), tap: then(function () { runPayload(p); }) }), saving() && row({ lead: icon('save2'), title: t('page.files.download'), tap: function () { download(p, null); me.close(); } }),
        row({ lead: icon('copy'), title: t('page.files.copy'), tap: then(function () { send(false, [e]); }) }), row({ lead: icon('move'), title: t('page.files.move'), tap: then(function () { send(true, [e]); }) }), row({ lead: icon('pen'), title: t('page.files.rename'), tap: then(function () { rename(e); }) }), row({ lead: icon('trash'), title: t('page.delete'), cls: 'danger', tap: then(function () { erase([e]); }) }))] });
  }
  return P;
})();

/* Mục trùng tên ở nơi đến: hỏi một lần cho cả việc. Trả null khi thôi. */
async function clash(to, names) {
  var r = { rows: [] }, all = parts(names);
  for (var i = 0; i < all.length; i++) r.rows = r.rows.concat((await api('EXISTING', to, String(all[i].length), { lines: all[i] })).rows);
  if (!r.rows.length) return 'skip';
  return new Promise(function (done) {
    var answer = null, pick = function (v) { return function () { answer = v; me.close(); }; };
    var me = Sheets.open({ cls: 'ask', title: r.rows.length === 1 ? t('page.files.clash_one', r.rows[0].name) : t('page.files.clash_many', r.rows.length), onclose: function () { done(answer); }, body: h('div.list', { 'data-g': 'list' },
      row({ title: t('page.files.keep_both'), text: t('page.files.keep_both_text'), tap: pick('keep') }), row({ title: t('page.files.skip'), text: t('page.files.skip_text'), tap: pick('skip') }), row({ title: t('page.files.replace'), text: t('page.files.replace_text'), tap: pick('replace'), cls: 'danger' })), foot: button(t('page.cancel'), function () { me.close(); }) });
  });
}

/* Chọn nơi đến: mọi ổ ở trên, thư mục ở dưới. stay: mở ngay thư mục đang đứng (dùng khi đổi nơi lưu tải lên). */
var Picker = {};
Picker.ask = function (title, yes, start, stay) {
  return new Promise(function (done) {
    var path = '', answer = null, chips = h('div.chips', { 'data-g': 'pick' }), body = h('div.list', { 'data-g': 'list' }), here = h('p.note.ltr', { dir: 'ltr' }), ok = button(yes, function () { answer = path; me.close(); }, 'pri'), turn = 0;
    var me = Sheets.open({ title: title, cls: 'tall full', body: [chips, here, body], foot: [button(t('page.cancel'), function () { me.close(); }), button(t('page.files.new'), async function () {
      var name = await askText({ title: t('page.files.new'), yes: t('page.files.create'), check: badName });
      if (name) try { await api('MKDIR', join(path, name)); await open(join(path, name)); } catch (e) { Toast.show(why(e), true); }
    }), ok], onclose: function () { done(answer); } });
    async function open(to) {
      var run = ++turn, root = rootOf(to);
      path = to;
      clear(chips);
      roots().forEach(function (r) { if (r.path !== '/') add(chips, h('button.chip.btn.f' + (r.path === root.path ? '.on' : ''), { tap: function () { open(r.path); }, 'data-p': r.path }, icon(r.v.kind === 'usb' ? 'usb' : 'drive'), h('span', { text: r.name }), h('span.s', { text: t('page.files.free', size(r.v.free)) }))); });
      setText(here, to === root.path ? '' : to.slice(root.path.length + 1).split('/').join(' / '));
      clear(body); add(body, bones(4, 'rw'));
      try {
        var rows = (await api('LIST', to)).rows.filter(function (e) { return isFolder(e) && e.name[0] !== '.'; }).sort(byName);
        if (run !== turn || !me.open) return;
        clear(body);
        if (to !== root.path) add(body, row({ lead: icon('up'), title: t('page.files.up'), tap: function () { open(parent(to)); } }));
        rows.slice(0, 400).forEach(function (e) { var look = dirLook(join(to, e.name)); add(body, row({ lead: icon(look.glyph), title: e.name, text: look.note, cls: look.off ? 'pale' : '', tail: icon('chevr'), tap: function () { open(join(to, e.name)); } })); });
        if (!body.firstChild) add(body, h('p.hint', { text: t('page.files.no_folders') }));
        ok.disabled = stay ? !Up.can(to) : false;
      } catch (e) { if (run === turn) { clear(body); add(body, h('p.hint.bad', { text: why(e) })); ok.disabled = true; } }
      Nav.settle(body.querySelector('.f') || ok);
    }
    /* Mặc định sang ổ khác với nơi đang đứng: chép giữa các ổ là việc hay làm nhất. Khi chọn nơi lưu (stay) thì đứng ngay ở thư mục đang mở. */
    if (stay) open(Up.can(start) && rootOf(start).path !== '/' ? start : '/data');
    else {
      var own = rootOf(start).path, other = roots().filter(function (r) { return r.path !== own && r.path !== '/'; });
      open((other.filter(function (r) { return r.v.kind === 'usb'; })[0] || other[0] || { path: own }).path);
    }
  });
};
