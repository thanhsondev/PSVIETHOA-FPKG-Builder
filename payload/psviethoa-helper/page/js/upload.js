/* Tải tệp hoặc cả thư mục từ điện thoại hoặc máy tính lên PS5. Tệp lớn (>= 8 MB) đi từng cái một, mỗi đoạn 32 MB lấy thẳng từ đĩa (Blob.slice) nên tệp
 * vài chục GB không vào bộ nhớ; tệp nhỏ (< 8 MB) gửi thẳng "put" (tối đa ba tệp cùng lúc) để hàng nghìn tệp nhỏ nhanh và không treo trang. Mất mạng thì đợi
 * rồi hỏi helper đã nhận tới đâu và gửi tiếp từ đó; đóng trang rồi chọn lại đúng tệp ấy cũng nối tiếp. SPDX-License-Identifier: GPL-3.0-or-later */
var Up = { list: [], seq: 0, on: false, xhr: null, part: 32 * 1024 * 1024, small: 8 * 1024 * 1024, maxSmall: 3, wake: 0, card: null };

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

/* Tệp rác của macOS và Windows: bỏ qua khi tải thư mục. */
Up.junk = function (name) {
  var s = String(name || ''), low = s.toLowerCase();
  return s === '.DS_Store' || s.slice(0, 2) === '._' || low === 'thumbs.db' || low === 'desktop.ini';
};

/* Làm sạch từng đoạn của một đường dẫn tương đối. */
Up.cleanParts = function (segs) {
  var out = [];
  for (var i = 0; i < segs.length; i++) {
    var s = String(segs[i] || '');
    if (!s || s === '.' || s === '..') continue;
    out.push(Up.name(s));
  }
  return out;
};

/* Chỉ giữ các thư mục lá: MKDIR ... parents cho thư mục lá tự tạo luôn các thư mục cha, mỗi thư mục một lần. */
Up.leafDirs = function (list) {
  var unique = new Set(list.filter(Boolean)), inner = new Set();
  unique.forEach(function (d) { for (var at = d.lastIndexOf('/'); at > 0; at = d.lastIndexOf('/', at - 1)) { var up = d.slice(0, at); if (inner.has(up)) break; inner.add(up); } });
  return Array.from(unique).filter(function (d) { return !inner.has(d); }).sort();
};

/* Định dạng số lượng tệp theo ngôn ngữ hiện tại (ví dụ 1.234 ở tiếng Việt). */
Up.num = function (n) {
  n = Math.max(0, Math.floor(Number(n) || 0));
  return n < 1000 ? String(n) : n.toLocaleString(Text.lang || undefined);
};

/* Đóng gói danh sách tệp từ <input> thành kế hoạch chung cho tệp lẻ hoặc cây thư mục. */
Up.planFiles = function (files, folder) {
  var hasRel = files.some(function (f) { return f.webkitRelativePath && f.webkitRelativePath.indexOf('/') >= 0; });
  var items = [], dirs = [], total = 0;
  for (var i = 0; i < files.length; i++) {
    var f = files[i], raw = hasRel && f.webkitRelativePath ? f.webkitRelativePath.split(/[\/\\]/).filter(Boolean) : [f.name];
    if (!raw.length) continue;
    if ((hasRel || folder) && Up.junk(raw[raw.length - 1])) continue;
    var seg = Up.cleanParts(raw);
    if (!seg.length) continue;
    var sz = Number(f.size) || 0;
    total += sz;
    items.push({ file: f, parts: seg, total: sz, mtime: Math.max(0, Math.floor((f.lastModified || 0) / 1000)) });
    if (seg.length > 1) dirs.push(seg.slice(0, -1).join('/'));
  }
  return Up.makePlan(items, dirs, total, hasRel);
};

Up.makePlan = function (items, dirs, total, tree) {
  var topFolders = [], topFolderSet = new Set(), topNames = [], topNameSet = new Set(), i;
  for (i = 0; i < dirs.length; i++) {
    var root = dirs[i].split('/')[0];
    if (root && !topFolderSet.has(root)) { topFolderSet.add(root); topFolders.push(root); }
    if (root && !topNameSet.has(root)) { topNameSet.add(root); topNames.push(root); }
  }
  for (i = 0; i < items.length; i++) {
    var first = items[i].parts[0];
    if (items[i].parts.length > 1 && !topFolderSet.has(first)) { topFolderSet.add(first); topFolders.push(first); }
    if (first && !topNameSet.has(first)) { topNameSet.add(first); topNames.push(first); }
  }
  var isTree = !!(tree || topFolders.length > 0);
  var label = topNames.length === 1 ? topNames[0] : t('page.files.some', Up.num(topNames.length));
  return { tree: isTree, files: items, dirs: Up.leafDirs(dirs), topFolders: topFolders, topNames: topNames, total: total, label: label };
};

/* Đọc mục kéo thả bằng webkitGetAsEntry (giữ nguyên cây và cả thư mục trống). */
Up.readDrop = async function (entries, fallbackFiles) {
  if (!entries.length) return Up.planFiles(fallbackFiles || [], false);
  var items = [], dirs = [], total = 0, hasDir = entries.some(function (e) { return e && e.isDirectory; });
  function readAll(reader) {
    return new Promise(function (done, fail) {
      var all = [];
      (function next() {
        reader.readEntries(function (batch) {
          if (!batch || !batch.length) { done(all); return; }
          for (var i = 0; i < batch.length; i++) all.push(batch[i]);
          next();
        }, fail);
      })();
    });
  }
  function getFile(entry) {
    return new Promise(function (done, fail) { entry.file(done, fail); });
  }
  async function walk(entry, prefix) {
    if (!entry) return;
    if (entry.isDirectory) {
      var next = prefix.concat([entry.name]), clean = Up.cleanParts(next);
      if (clean.length) dirs.push(clean.join('/'));
      var children = await readAll(entry.createReader());
      for (var i = 0; i < children.length; i++) await walk(children[i], next);
    } else if (entry.isFile) {
      if ((prefix.length > 0 || hasDir) && Up.junk(entry.name)) return;
      var f = await getFile(entry), seg = Up.cleanParts(prefix.concat([entry.name]));
      if (!seg.length) return;
      var sz = Number(f.size) || 0;
      total += sz;
      items.push({ file: f, parts: seg, total: sz, mtime: Math.max(0, Math.floor((f.lastModified || 0) / 1000)) });
      if (seg.length > 1) dirs.push(seg.slice(0, -1).join('/'));
    }
  }
  for (var i = 0; i < entries.length; i++) await walk(entries[i], []);
  return Up.makePlan(items, dirs, total, hasDir);
};

/* Nhận sự kiện thả từ trang Tệp: phải đọc dataTransfer.items đồng bộ ngay trong hàm này. */
Up.drop = function (dt, dir) {
  if (!dt) return;
  if (!Up.can(dir)) { Toast.show(t('page.up.no_dest'), true); return; }
  var entries = [], files = [];
  if (dt.items && dt.items.length) {
    for (var i = 0; i < dt.items.length; i++) {
      var it = dt.items[i];
      if (it.kind !== 'file') continue;
      var ent = it.webkitGetAsEntry ? it.webkitGetAsEntry() : null;
      if (ent) entries.push(ent);
      else { var f = it.getAsFile && it.getAsFile(); if (f) files.push(f); }
    }
  } else if (dt.files && dt.files.length) {
    files = Array.prototype.slice.call(dt.files);
  }
  if (!entries.length && !files.length) return;
  Up.readDrop(entries, files).then(function (plan) {
    if (!plan.files.length && !plan.dirs.length) { Toast.show(t('page.up.empty'), true); return; }
    Up.prepare(plan, dir);
  }, function (e) { Toast.show(why(e), true); });
};

/* Bảng chọn tệp hay thư mục trên máy tính. */
Up.menu = function (dir) {
  if (!Up.can(dir)) { Toast.show(t('page.up.no_dest'), true); return; }
  var me = Sheets.open({ cls: 'ask', title: t('page.up.menu'), body: h('div.list', { 'data-g': 'list' },
    row({ lead: icon('upl'), title: t('page.up.files'), text: place(dir), tap: function () { Up.pick(dir, false); me.close(); } }),
    row({ lead: icon('folder'), title: t('page.up.folder'), text: place(dir), tap: function () { Up.pick(dir, true); me.close(); } })) });
};

/* Hộp chọn tệp hoặc thư mục của máy. Phải gọi ngay trong cú chạm. */
Up.pick = function (dir, folder) {
  var props = { type: 'file', multiple: true, tabindex: '-1', style: 'display:none', on: { change: function () {
    var files = Array.prototype.slice.call(input.files || []);
    if (input.parentNode) input.parentNode.removeChild(input);
    if (!files.length) return;
    var plan = Up.planFiles(files, !!folder);
    if (!plan.files.length && !plan.dirs.length) { Toast.show(t('page.up.empty'), true); return; }
    Up.prepare(plan, dir);
  } } };
  if (folder) { props.webkitdirectory = ''; props.directory = ''; }
  var input = h('input', props);
  if (folder) input.webkitdirectory = true;
  if (Up.input && Up.input.parentNode) Up.input.parentNode.removeChild(Up.input);
  document.getElementById('app').appendChild(Up.input = input);
  input.click();
};

/* Bảng nhỏ xác nhận nơi lưu trước khi bắt đầu tải lên: cho đổi nơi lưu bằng Picker.ask, chặn ổ hệ thống. */
Up.confirm = function (plan, initialDir) {
  return new Promise(function (done) {
    var dest = initialDir, answer = null, me = null;
    var summaryTitle = plan.tree ? plan.label : (plan.files.length === 1 ? plan.files[0].parts[0] : t('page.up.items_size', Up.num(plan.files.length), size(plan.total)));
    var summaryText = plan.tree ? (plan.files.length ? t('page.up.items_size', Up.num(plan.files.length), size(plan.total)) : t('page.up.empty_folder')) : (plan.files.length === 1 ? size(plan.total) : '');
    var ok = button(t('page.up.go'), function () {
      if (!Up.can(dest)) { Toast.show(t('page.up.no_dest'), true); return; }
      answer = dest;
      me.close();
    }, 'pri');
    ok.setAttribute('data-first', '');
    ok.disabled = !Up.can(dest);
    var destRow = row({
      lead: icon('folder'),
      title: t('page.up.to'),
      text: Up.can(dest) ? place(dest) : t('page.up.no_dest'),
      bad: !Up.can(dest),
      tail: [h('span.use', { text: t('page.up.change') }), icon('chevr')],
      tap: async function () {
        var to = await Picker.ask(t('page.up.pick_dest'), t('page.up.save_here'), dest, true);
        if (!to) return;
        if (!Up.can(to)) { Toast.show(t('page.up.no_dest'), true); return; }
        dest = to;
        var sub = destRow.querySelector('.s');
        if (sub) { setText(sub, place(dest)); sub.classList.remove('bad'); }
        ok.disabled = false;
      }
    });
    var infoRow = row({ lead: icon(plan.tree ? 'dir' : 'upl'), title: summaryTitle, text: summaryText });
    me = Sheets.open({
      cls: 'ask',
      title: t('page.up.menu'),
      body: h('div.list', { 'data-g': 'list' }, infoRow, destRow),
      foot: [button(t('page.cancel'), function () { me.close(); }), ok],
      onclose: function () { done(answer); }
    });
  });
};

Up.prepare = async function (plan, dir) {
  var to = await Up.confirm(plan, dir);
  if (!to || !Up.can(to)) return;
  if (plan.tree) await Up.addTree(plan, to);
  else await Up.addPlanFiles(plan, to);
};

/* Hỏi helper các tên nào đã có trong một thư mục (tách thành nhiều lượt nếu danh sách quá 48 KB). */
async function existingSet(dir, names) {
  var there = new Set();
  if (!names.length) return there;
  var all = parts(names);
  for (var i = 0; i < all.length; i++) (await api('EXISTING', dir, String(all[i].length), { lines: all[i] })).rows.forEach(function (r) { there.add(r.name); });
  return there;
}

/* Tìm tên thư mục mới chưa trùng dạng "Tên (2)", "Tên (3)" như files_unique_path của helper. */
async function freeFolderName(dir, name, used) {
  for (var start = 2; start < 10000; start += 50) {
    var batch = [];
    for (var i = 0; i < 50 && start + i < 10000; i++) batch.push(name + ' (' + (start + i) + ')');
    var taken = await existingSet(dir, batch);
    for (var j = 0; j < batch.length; j++) if (!taken.has(batch[j]) && !used.has(batch[j].toLowerCase())) return batch[j];
  }
  return name + ' (' + Date.now() + ')';
}

/* Thêm các tệp lẻ vào hàng đợi (giữ nguyên hành vi cũ). */
Up.add = async function (files, dir) {
  var plan = Up.planFiles(files, false);
  if (plan.files.length) await Up.addPlanFiles(plan, dir);
};

Up.addPlanFiles = async function (plan, dir) {
  var names = plan.files.map(function (x) { return x.parts[0]; }), how, there = new Set(), seen = new Set();
  try {
    how = await clash(dir, names);
    if (!how) return;
    if (how === 'skip') there = await existingSet(dir, names);
  } catch (e) { Toast.show(why(e), true); return; }
  Up.list = Up.list.filter(function (q) { return q.state !== 'done' && q.state !== 'stopped'; });
  plan.files.forEach(function (x) {
    var name = x.parts[0];
    if (there.has(name)) return;
    /* Hai ảnh cùng tên trong một lần chọn: cái sau thêm số, không đè lên cái trước. */
    var twice = seen.has(name.toLowerCase());
    seen.add(name.toLowerCase());
    Up.list.push({ key: ++Up.seq, kind: 'file', file: x.file, dir: dir, name: name, total: x.total, mtime: x.mtime, bytes: 0, shown: 0, state: 'wait', how: how === 'replace' && !twice ? 'replace' : 'keep', error: null, speed: 0, xhr: null });
  });
  Up.paint();
  Up.run();
};

/* Thêm cả cây thư mục thành MỘT dòng duy nhất trong hàng đợi. */
Up.addTree = async function (plan, dir) {
  var how, existingTop;
  try {
    existingTop = await existingSet(dir, plan.topNames);
    if (existingTop.size) {
      how = await clash(dir, plan.topNames);
      if (!how) return;
    } else {
      how = 'replace';
    }
  } catch (e) { Toast.show(why(e), true); return; }

  var remap = {}, used = new Set();
  plan.topNames.forEach(function (n) { if (!existingTop.has(n)) used.add(n.toLowerCase()); });

  try {
    if (existingTop.size && how === 'keep') {
      for (var i = 0; i < plan.topFolders.length; i++) {
        var name = plan.topFolders[i];
        if (!existingTop.has(name)) continue;
        var next = await freeFolderName(dir, name, used);
        remap[name] = next;
        used.add(next.toLowerCase());
      }
    }
  } catch (e) { Toast.show(why(e), true); return; }

  /* Áp dụng tên mới nếu chọn "Giữ cả hai" cho thư mục trùng tên. */
  var mappedDirs = plan.dirs.map(function (d) {
    var seg = d.split('/');
    if (remap[seg[0]]) seg[0] = remap[seg[0]];
    return join(dir, seg.join('/'));
  });
  var mappedFiles = plan.files.map(function (x) {
    var seg = x.parts.slice();
    if (seg.length > 1 && remap[seg[0]]) seg[0] = remap[seg[0]];
    return { file: x.file, seg: seg, total: x.total, mtime: x.mtime };
  });

  /* Chọn "Bỏ qua": hỏi EXISTING theo từng thư mục đã có để bỏ qua đúng các tệp trùng. */
  if (existingTop.size && how === 'skip') {
    var byDir = new Map();
    mappedFiles.forEach(function (x) {
      if (x.seg.length === 1) return;
      if (!existingTop.has(x.seg[0])) return;
      var d = join(dir, x.seg.slice(0, -1).join('/'));
      if (!byDir.has(d)) byDir.set(d, []);
      byDir.get(d).push(x.seg[x.seg.length - 1]);
    });
    var skipByDir = new Map();
    try {
      var entries = Array.from(byDir.entries());
      for (var k = 0; k < entries.length; k++) skipByDir.set(entries[k][0], await existingSet(entries[k][0], entries[k][1]));
    } catch (e) { Toast.show(why(e), true); return; }
    mappedFiles = mappedFiles.filter(function (x) {
      if (x.seg.length === 1) return !existingTop.has(x.seg[0]);
      var d = join(dir, x.seg.slice(0, -1).join('/')), s = skipByDir.get(d);
      return !s || !s.has(x.seg[x.seg.length - 1]);
    });
  }

  var leafDirs = Up.leafDirs(mappedDirs), seen = new Set(), items = [], totalBytes = 0;
  mappedFiles.forEach(function (x) {
    var fdir = x.seg.length > 1 ? join(dir, x.seg.slice(0, -1).join('/')) : dir;
    var fname = x.seg[x.seg.length - 1];
    var lowKey = fdir + '/' + fname.toLowerCase();
    var twice = seen.has(lowKey);
    seen.add(lowKey);
    /* Tệp trong thư mục mới (hoặc thư mục vừa được thêm số): dùng replace để nối lại sau mất mạng không đẻ thêm bản "(2)". Tệp lẻ ở ngoài khi "keep" vẫn giữ "keep". */
    var fhow = twice ? 'keep' : (x.seg.length === 1 && how === 'keep' ? 'keep' : 'replace');
    totalBytes += x.total;
    items.push({ file: x.file, dir: fdir, name: fname, rel: x.seg.join('/'), total: x.total, mtime: x.mtime, bytes: 0, shown: 0, state: 'wait', how: fhow, twice: twice, error: null, xhr: null });
  });

  if (!items.length && !leafDirs.length) { Toast.show(t('page.up.done_one', plan.label)); return; }

  var label = plan.topNames.length === 1 ? (remap[plan.topNames[0]] || plan.topNames[0]) : plan.label;
  Up.list = Up.list.filter(function (q) { return q.state !== 'done' && q.state !== 'stopped'; });
  Up.list.push({
    key: ++Up.seq, kind: 'folder', dir: dir, name: label, dirs: leafDirs, made: new Set(), items: items,
    total: totalBytes, totalFiles: items.length, doneFiles: 0, failedFiles: 0, bytes: 0, shown: 0,
    state: 'wait', error: null, fails: [], speed: 0, samples: null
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
    for (var q; (q = Up.list.filter(function (x) { return x.state === 'wait'; })[0]);) {
      if (q.kind === 'folder') await Up.sendFolder(q);
      else await Up.sendOne(q, null);
    }
  } finally { Up.on = false; window.removeEventListener('beforeunload', Up.warn); }
  Up.over();
};
Up.warn = function (e) { e.preventDefault(); e.returnValue = ''; };

/* Cập nhật tiến độ trong O(1) để thư mục nhiều nghìn tệp không phải cộng lại mỗi khung hình. */
function setShown(q, val, batch) {
  var next = Math.min(q.total, Math.max(0, val));
  if (batch) { batch.shown += next - (q.shown || 0); pace(batch, batch.shown); }
  q.shown = next;
  if (!batch) pace(q, q.shown);
}
function setBytes(q, val, batch) {
  var next = Math.min(q.total, Math.max(0, val));
  if (batch) batch.bytes += next - (q.bytes || 0);
  q.bytes = next;
  setShown(q, next, batch);
}

Up.sendOne = async function (q, batch) {
  var lost = 0, stuck = 0, busy = 0, r = null, owner = batch || q;
  /* Tệp nhỏ hơn 8 MB: gửi thẳng "put" ở vị trí 0, gặp wrong_offset hoặc mất mạng mới hỏi "where". */
  var direct = q.total < Up.small && q.bytes === 0;
  q.state = 'run'; q.error = null;
  if (!batch) q.samples = null;
  while (Up.live(owner) && Up.live(q)) {
    try {
      if (direct) {
        direct = false;
        r = await Up.call('put', q, q.total ? q.file : '', function (sent) { if (batch && batch.state === 'pause') { batch.state = 'run'; Up.paint(); } setShown(q, sent, batch); Up.later(); });
        if (!Up.live(owner) || !Up.live(q)) break;
        setBytes(q, Number(r.got), batch); q.state = 'run'; stuck = 0; lost = 0;
        if (batch && batch.state === 'pause') { batch.state = 'run'; Up.paint(); }
        Up.later();
      } else {
        r = await Up.call('where', q);
        if (!Up.live(owner) || !Up.live(q)) break;
        setBytes(q, Number(r.got), batch); q.state = 'run'; lost = 0;
        if (batch && batch.state === 'pause') { batch.state = 'run'; Up.paint(); }
        Up.later();
      }
      while (!r.done && Up.live(owner) && Up.live(q)) {
        var from = q.bytes, blob = q.total ? q.file.slice(from, from + Up.part) : '';
        r = await Up.call('put', q, blob, function (sent) { setShown(q, from + sent, batch); Up.later(); });
        if (!Up.live(owner) || !Up.live(q)) break;
        setBytes(q, Number(r.got), batch); stuck = 0; lost = 0;
        Up.later();
      }
      if (r.done) {
        q.state = 'done'; q.path = r.path; q.file = null;
        setBytes(q, q.total, batch);
        if (batch) { batch.doneFiles++; Up.later(); }
        else if (Places.files.added) Places.files.added(q.dir);
      }
    } catch (e) {
      q.xhr = null;
      if (!Up.live(owner) || !Up.live(q)) break;
      if (!(e instanceof Fail)) e = new Fail('page', e && e.message);
      if (e.code === 'wrong_offset') { direct = false; if (++stuck > 5) return Up.fail(q, e, batch); continue; }
      /* Máy khác vừa ngừng gửi đúng tệp này: helper giữ chỗ cho nó nửa phút. */
      if (e.code === 'upload_busy' && ++busy < 12) { q.state = 'pause'; owner.state = 'pause'; Up.paint(); await wait(3000); if (Up.live(owner) && Up.live(q)) { q.state = 'run'; owner.state = 'run'; } continue; }
      if (e.code !== 'gone') return Up.fail(q, e, batch);
      /* Mất mạng: thử lại mãi, thưa dần tới mười giây. Helper vẫn trả lời mà gửi mãi không đi được byte nào thì là điện thoại không đọc được tệp. */
      if (q.shown > q.bytes) stuck = 0; else if (r) stuck++;
      r = null;
      direct = false;
      if (stuck > 5) return Up.fail(q, new Fail('unreadable'), batch);
      q.state = 'pause'; owner.state = 'pause'; owner.speed = 0; owner.samples = null;
      Up.paint();
      var mark = Up.wake;
      for (var left = Math.min(10, ++lost) * 4; left > 0 && Up.live(owner) && Up.live(q) && Up.wake === mark; left--) await wait(250);
    }
  }
  if (!batch) Up.paint();
};

Up.sendFolder = async function (batch) {
  batch.state = 'run'; batch.error = null; batch.samples = null;
  Up.paint();
  /* Tạo các thư mục lá một lần bằng MKDIR ... parents; mất mạng thì đợi rồi thử lại. */
  for (var i = 0; i < batch.dirs.length && Up.live(batch); i++) {
    var d = batch.dirs[i];
    if (batch.made.has(d)) continue;
    var lost = 0;
    while (Up.live(batch)) {
      try {
        await api('MKDIR', d, 'parents');
        batch.made.add(d);
        if (batch.state === 'pause') { batch.state = 'run'; Up.paint(); }
        break;
      } catch (e) {
        if (!Up.live(batch)) break;
        if (!(e instanceof Fail)) e = new Fail('page', e && e.message);
        if (e.code !== 'gone' && e.code !== 'busy' && e.code !== 'slow') { batch.state = 'failed'; batch.error = e; Up.paint(); return; }
        batch.state = 'pause'; batch.speed = 0; batch.samples = null; Up.paint();
        var mark = Up.wake;
        for (var left = Math.min(10, ++lost) * 4; left > 0 && Up.live(batch) && Up.wake === mark; left--) await wait(250);
      }
    }
  }
  if (!Up.live(batch)) { Up.paint(); return; }
  if (Places.files.added) Places.files.added(batch.dir);

  /* Tệp nhỏ (< 8 MB, không trùng tên nội bộ) chạy song song tối đa ba tệp; tệp lớn và tệp trùng tên nội bộ đi từng cái một. */
  var small = [], seq = [];
  batch.items.forEach(function (it) {
    if (it.state !== 'wait') return;
    if (it.total < Up.small && !it.twice) small.push(it); else seq.push(it);
  });
  var next = 0;
  async function worker() {
    while (Up.live(batch)) {
      var idx = next++;
      if (idx >= small.length) break;
      await Up.sendOne(small[idx], batch);
    }
  }
  if (small.length) {
    var pool = [], count = Math.min(Up.maxSmall, small.length);
    for (var w = 0; w < count; w++) pool.push(worker());
    await Promise.all(pool);
  }
  for (var j = 0; j < seq.length && Up.live(batch); j++) await Up.sendOne(seq[j], batch);

  if (Up.live(batch)) {
    if (batch.failedFiles > 0) batch.state = 'failed';
    else { batch.state = 'done'; batch.items.forEach(function (it) { it.file = null; }); }
  }
  if (Places.files.added) Places.files.added(batch.dir);
  Up.paint();
};

Up.fail = function (q, e, batch) {
  q.state = 'failed'; q.error = e;
  if (!batch) { Up.paint(); return; }
  batch.failedFiles++;
  if (batch.fails.length < 40) batch.fails.push({ name: q.rel || q.name, error: e });
  /* Lỗi của cả ổ (hết chỗ, cấm ghi): dừng luôn cả lượt để báo ngay thay vì thử tiếp hàng nghìn tệp. */
  if (e.code === 'no_space' || e.code === 'protected' || e.code === 'forbidden') {
    batch.error = e;
    batch.state = 'failed';
    batch.items.forEach(function (it) { if (it.xhr) it.xhr.abort(); });
  }
  Up.paint();
};

/* Mạng vừa có lại, hoặc điện thoại vừa mở lại trang: đánh thức mọi luồng đang đợi. */
window.addEventListener('online', function () { if (Up.on) Up.wake++; });
document.addEventListener('visibilitychange', function () { if (!document.hidden && Up.on) Up.wake++; });

Up.stop = function (q) {
  var was = q.state;
  q.state = 'stopped';
  if (q.kind === 'folder') {
    var active = [];
    q.items.forEach(function (it) {
      var itWas = it.state;
      if (it.xhr) { active.push(it); it.xhr.abort(); it.xhr = null; }
      else if (itWas === 'run' || itWas === 'pause') active.push(it);
      if (itWas !== 'done') { it.state = 'stopped'; it.file = null; }
    });
    if (active.length) setTimeout(function () { Promise.all(active.map(function (it) { return Up.call('drop', it).catch(noop); })).then(function () { if (Places.files.added) Places.files.added(q.dir); }); }, 60);
    else if (was !== 'done' && Places.files.added) Places.files.added(q.dir);
  } else {
    if (q.xhr) q.xhr.abort();
    q.file = null;
    /* Bỏ hẳn thì bỏ cả phần dở trên PS5. */
    if (was !== 'done') setTimeout(function () { Up.call('drop', q).catch(noop).then(function () { if (Places.files.added) Places.files.added(q.dir); }); }, 60);
  }
  Up.paint();
};
Up.again = function (q) {
  q.state = 'wait'; q.error = null;
  if (q.kind === 'folder') {
    q.failedFiles = 0; q.fails = [];
    q.items.forEach(function (it) { if (it.state !== 'done') { it.state = 'wait'; it.error = null; } });
  }
  Up.paint();
  Up.run();
};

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
    if (q.state === 'failed') s.bad += q.kind === 'folder' && q.failedFiles ? q.failedFiles : 1;
    if (q.state === 'run' || q.state === 'pause') { s.now = q; s.speed = q.speed; }
  });
  return s;
};
Up.line = function (q) {
  if (q.state === 'failed') return q.error ? (q.error.code === 'unreadable' ? t('page.up.unreadable') : why(q.error)) : t('page.up.failed', Up.num(q.failedFiles));
  if (q.state === 'pause') return t(q.speed === 0 && !navigator.onLine ? 'page.up.offline' : 'page.up.paused');
  if (q.state === 'done') return t('page.job.ok');
  if (q.state === 'stopped') return t('page.job.stopped');
  if (q.state === 'wait') return t('page.up.waiting') + ', ' + (q.kind === 'folder' ? t('page.up.items_size', Up.num(q.totalFiles), size(q.total)) : size(q.total));
  var w = { bytes: Math.max(q.bytes, q.shown || 0), total: q.total, speed: q.speed };
  var head = q.kind === 'folder' && q.totalFiles ? t('page.up.files_of', Up.num(q.doneFiles), Up.num(q.totalFiles)) + ', ' : '';
  return head + t('page.job.of', size(w.bytes), size(w.total)) + (Work.rate(w) ? ', ' + Work.rate(w) : '');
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
  var now = s.now || Up.list[0], part = s.total ? s.bytes / s.total : (now && now.kind === 'folder' && now.totalFiles ? now.doneFiles / now.totalFiles : 1);
  var all = { bytes: s.bytes, total: s.total, speed: s.speed }, bad = !s.now && s.bad;
  c.ring.set(part);
  setText(c.pct, Math.floor(part * 100) + '%');
  toggle(c.el, 'bad', bad);
  setText(c.name, bad ? t('page.up.failed', s.bad) : (s.count > 1 ? Math.min(s.count, s.done + 1) + '/' + s.count + '  ' : '') + now.name);
  var rate = Work.rate(all) || t('page.job.of', size(s.bytes), size(s.total));
  setText(c.line, bad ? t('page.up.see') : s.now && s.now.state === 'pause' ? Up.line(s.now) : s.now && s.now.kind === 'folder' && s.now.totalFiles ? t('page.up.files_of', Up.num(s.now.doneFiles), Up.num(s.now.totalFiles)) + ', ' + rate : rate); /* phần trăm đã ở trong vòng: chỗ hẹp để cho số tệp, tốc độ và thời gian còn lại */
};

Up.sheet = function () {
  var list = h('div'), rows = new Map(), note = h('p.note'), me = null;
  Up.repaint = function () {
    Up.list.forEach(function (q) {
      var r = rows.get(q.key), on = Up.live(q);
      if (!r) {
        r = { bar: bar(0), line: h('span.s'), fails: h('div.fails'), stop: button(t('page.stop'), function () { Up.stop(q); if (!Up.on) Up.over(); }), again: button(t('page.retry'), function () { Up.again(q); }, 'pri') };
        r.el = h('div.job-row', null, h('span.tx', null, h('span.t', { text: q.name }), r.line, r.bar, r.fails), r.again, r.stop);
        rows.set(q.key, r); list.appendChild(r.el);
      }
      setText(r.line, Up.line(q));
      r.line.className = 's' + (q.state === 'failed' ? ' bad' : '');
      var part = q.state === 'done' ? 1 : q.total ? Math.max(q.bytes, q.shown || 0) / q.total : (q.kind === 'folder' && q.totalFiles ? q.doneFiles / q.totalFiles : 0);
      r.bar.set(part);
      if (!on && q.kind === 'folder' && q.fails && q.fails.length && !r.fails.firstChild) q.fails.slice(0, 12).forEach(function (f) { add(r.fails, h('p.s', { text: f.name + ': ' + why(f.error) })); });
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
