/* Danh sách game trên máy: tên, cỡ, ngày cài. Dùng chung cho Trang chủ, Game, Cheat, Save, Cài PKG. SPDX-License-Identifier: GPL-3.0-or-later */
var Titles = { list: null, apps: [], map: new Map(), names: new Map(), reading: null };

function noop() {}

/* Hai mục có cùng nội dung không. */
function same(a, b) { var k = Object.keys(b); return Object.keys(a).length === k.length && k.every(function (x) { return x === 'rows' || a[x] === b[x]; }); }

/* Mục nào không đổi thì giữ đối tượng cũ: danh sách chỉ dựng lại đúng dòng đã khác. */
function keepOld(old, list, key) {
  var map = new Map((old || []).map(function (x) { return [x[key], x]; }));
  return list.map(function (n) { var was = map.get(n[key]); return was && same(was, n) ? was : n; });
}

/* fresh: cần trạng thái sau thời điểm gọi (vừa gỡ, vừa cài xong), nên lượt đọc đang dở không tính. */
Titles.read = function (fresh) {
  if (Titles.reading) return fresh ? Titles.reading.then(noop, noop).then(function () { return Titles.read(); }) : Titles.reading;
  Titles.reading = (async function () {
    try {
      if (!App.volumes.length) await readVolumes();
      var roots = App.volumes.filter(function (v) { return v.kind !== 'usb'; }).map(function (v) { return v.kind === 'internal' ? '/user/app' : v.path + '/user/app'; }), dates = new Map();
      var all = await Promise.all([api('TITLES', { ms: 60000 })].concat(roots.map(function (r) { return api('LIST', r).catch(function () { return { rows: [] }; }); })));
      all.slice(1).forEach(function (l) { l.rows.forEach(function (e) { if (e.type === 'dir') dates.set(e.name, Math.max(dates.get(e.name) || 0, Number(e.mtime))); }); });
      Titles.names = new Map(all[0].rows.map(function (g) { return [g.id, g.name || g.id]; }));
      /* Ứng dụng đứng riêng: homebrew, ứng dụng xem phim, ô chỉ mở một trang web (origin "web"). Ô của chính trang này không có ở đây: nó có công tắc riêng trong Cài đặt. */
      var games = [], apps = [];
      all[0].rows.forEach(function (g) {
        if (!g.name && !g.path || g.id === 'PSVH00001') return;
        var game = g.origin !== 'web' && g.game !== '0' && /^(PPSA|CUSA)\d{5}$/.test(g.id);
        (game ? games : apps).push({ id: g.id, name: g.name || g.id, version: g.version || '', origin: g.origin, made: g.made || '', game: game, path: g.path || '', size: Number(g.size) || 0, at: dates.get(g.id) || 0 });
      });
      var order = function (a, b) { return b.at - a.at || a.name.localeCompare(b.name); };
      Titles.list = keepOld(Titles.list, games, 'id').sort(order);
      Titles.apps = keepOld(Titles.apps, apps, 'id').sort(order);
      Titles.map = new Map(Titles.list.concat(Titles.apps).map(function (g) { return [g.id, g]; }));
      return Titles.list;
    } finally { Titles.reading = null; }
  })();
  return Titles.reading;
};

Titles.name = function (id) { return Titles.names.get(id) || id; };

/* Danh sách vừa đổi (cài xong, gỡ xong, máy khác vừa làm): trang đang mở vẽ lại phần của nó. */
Titles.changed = function () { var p = Places[App.place]; if (p && p.titles) p.titles(); };

/* Đang xem danh sách game: điện thoại (hay TV) vừa gỡ hoặc cài gì thì nửa phút sau bên này thấy. Máy có rất nhiều game thì để nhịp hai phút của Loop lo. */
Titles.follow = function (n) { if (n && n % 10 === 0 && Titles.list && Titles.list.length < 400) Titles.read().then(Titles.changed, noop); };

/* Game vừa mở từ trang này đứng đầu "Mở game". */
Titles.recent = function (n) {
  var played = Store.get('played', []), list = (Titles.list || []).filter(function (g) { return g.origin !== 'none'; }), out = played.map(function (id) { return Titles.map.get(id); }).filter(function (g) { return g && g.origin !== 'none'; });
  list.forEach(function (g) { if (out.indexOf(g) < 0) out.push(g); });
  return out.slice(0, n);
};

/* Mở game. Đang chạy game khác thì hỏi rồi đóng game đó trước. */
async function launch(id, name, el) {
  var run = App.info && App.info.running;
  if (run && run !== id) {
    if (!await ask({ title: t('page.switch.title', App.info.running_name || run, name), text: t('page.close.text'), yes: t('page.switch.yes') })) return false;
  }
  return !!await busy(el, async function () {
    if (run && run !== id) await api('CLOSE', { ms: 40000 });
    await api('LAUNCH', id, { ms: 40000 });
    Store.set('played', [id].concat(Store.get('played', []).filter(function (x) { return x !== id; })).slice(0, 12));
    Store.set('since', { id: id, at: Date.now() });
    await readInfo();
    Toast.show(t('page.launched', name));
    return true;
  });
}

async function closeGame(el) {
  if (!App.info || !App.info.running) return true;
  var name = App.info.running_name || App.info.running;
  if (!await ask({ title: t('page.close.title', name), text: t('page.close.text'), yes: t('page.close.yes'), danger: true })) return false;
  return !!await busy(el, async function () {
    await api('CLOSE', { ms: 40000 });
    await readInfo();
    return true;
  });
}
