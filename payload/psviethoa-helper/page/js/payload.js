/* Payload: tệp .elf / .bin trên các ổ, và những gì đang chạy. SPDX-License-Identifier: GPL-3.0-or-later */
var SYSTEM = /^(Sce|orbis|mini-|Gnm|sys|fs_|kernel|idle|init|audiod|dhcpcd|webrtc|vsh|decid|swagner|swreset|becore)/i;

async function runPayload(path, el) {
  if (!await ask({ title: t('page.payload.ask', fileName(path)), text: t('page.payload.trust'), yes: t('page.payload.run') })) return;
  await busy(el || document.body, async function () { await api('PAYLOAD_RUN', path, { ms: 60000 }); Toast.show(t('page.payload.sent', fileName(path))); await wait(1500); if (App.place === 'payload') Places.payload.show(); });
}

Places.payload = (function () {
  var P = {}, el = {}, files = null, turn = 0;
  P.build = function (root) {
    el.files = h('div.card.list', { 'data-g': 'list' }, bones(3, 'rw')); el.run = h('div.card.list', { 'data-g': 'list' }, bones(4, 'rw'));
    add(root, h('div.sets', null, h('div', null, h('div.lab', null, h('span', { text: t('page.payload.files') })), el.files), h('div', null, h('div.lab', null, h('span', { text: t('page.payload.running') })), el.run)));
  };
  P.reset = function () { files = null; };

  async function processes() {
    try {
      if (!Titles.list) await Titles.read().catch(function () {});
      var list = (await api('PROCESSES')).rows.filter(function (p) { return p.self === '1' || p.title || !SYSTEM.test(p.name); }).sort(function (a, b) { return b.self - a.self || a.name.localeCompare(b.name); });
      var key = list.map(function (p) { return p.pid + p.name + Math.round(p.memory / 1048576); }).join();
      if (key === el.key && el.run.querySelector('.row')) return;
      el.key = key;
      clear(el.run);
      list.forEach(function (p) { add(el.run, row({ title: p.self === '1' ? 'PSVIETHOA Helper' : p.title ? Titles.name(p.title) : p.name, text: 'PID ' + p.pid, tail: Number(p.memory) > 0 && h('span.v', { text: size(p.memory) }) })); });
      if (!list.length) add(el.run, h('p.hint', { text: t('page.payload.nothing') }));
    } catch (e) { if (e.code !== 'gone') { clear(el.run); add(el.run, broken(e, processes)); } }
  }

  async function find() {
    clear(el.files); add(el.files, bones(3, 'rw'));
    try {
      if (!App.volumes.length) await readVolumes();
      var n = ++turn, all = [];
      for (var i = 0; i < 2; i++) all = all.concat(await findAll('*', i ? '*.bin' : '*.elf', { stop: function () { return n !== turn; } }));
      if (n !== turn) return;
      files = all;
      /* .bin là đuôi của nhiều thứ: chỉ nhận tệp cỡ payload, ngoài thư mục game và hệ thống. */
      files = files.filter(function (f) { return f.type === 'file' && f.name[0] !== '.' && Number(f.size) > 1000 && Number(f.size) < 134217728 && !/^\/(user\/(app|patch|addcont|home|appmeta|download|temp)|system)/.test(f.path.replace(/^\/mnt\/ext\d/, '')) && !/psviethoa-helper/i.test(f.name) && !/\/(sce_sys|sce_module)\//.test(f.path) && (/\.elf$/i.test(f.name) || Number(f.size) < 33554432 && !/^eboot\.bin$/i.test(f.name)); });
      files.sort(function (a, b) { return a.name.localeCompare(b.name); });
      clear(el.files);
      if (!files.length) add(el.files, empty('bolt', t('page.payload.none'), t('page.payload.none_text')));
      files.slice(0, 200).forEach(function (f) {
        var b = row({ lead: icon('bolt'), title: f.name, text: size(f.size) + ', ' + place(parent(f.path)), tail: h('span.use', { text: t('page.payload.run') }), tap: function () { runPayload(f.path, b); } });
        add(el.files, b);
      });
    } catch (e) { if (e.code !== 'gone') { clear(el.files); add(el.files, broken(e, find)); } }
    if (App.place === 'payload') { prefer(P, el.files.querySelector('.f')); if (lost()) Nav.settle(el.files.querySelector('.f')); }
  }
  P.show = function () { processes(); if (!files) find(); };
  P.drives = find;
  P.hide = function () { spot(P); };
  P.tick = function (n) { if (n % 5 === 0) processes(); };
  return P;
})();
