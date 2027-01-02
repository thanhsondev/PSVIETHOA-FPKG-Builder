/* Setup Remote Play: PS5 tạo mã PIN, cạnh đó là mọi thứ phải gõ vào Chiaki, chiaki-ng, Pylux hay PXPlay. Helper tự chờ thiết bị và tự bỏ mã khi hết hạn.
 * SPDX-License-Identifier: GPL-3.0-or-later */
Places.remote = (function () {
  var P = {}, el = {}, play = null, users = [], face = '', until = 0, timer = 0, over = false, shown = '', FULL = 300;

  P.build = function (root) {
    el.card = h('div.card.side.rp', { 'data-g': 'side' }, h('div.bone.fill'));
    el.list = h('div.card.list', { 'data-g': 'list' }, bones(4, 'rw'));
    el.sw = knob(false);
    el.on = row({ lead: icon('power'), title: t('page.rp.switch'), tail: el.sw, tap: function () { send(el.on, play && play.on !== '0' && play.allowed !== '0' ? ['off'] : ['on']); } });
    el.more = h('div.rpmore', null, h('p.note', { text: t('page.rp.account_info') }), h('p.note', { text: t('page.rp.pxplay_info') }));
    add(root, [h('div.head', null, h('h1', { text: t('page.rp.title') })), h('div.two.rpg', null, el.card, h('div.main', null, h('div.lab', null, h('span', { text: t('page.rp.enter') })), el.list, el.onc = h('div.card.list.gap', { 'data-g': 'list' }, el.on), el.more))]);
    face = shown = '';
  };
  P.reset = function () { play = null; clearInterval(timer); timer = 0; };

  /* ── Trạng thái của máy thành một mặt của thẻ. Cùng thứ tự với ứng dụng trên máy tính (RemotePlayViewModel.Face). ── */
  var KNOWN = { pin: 'wrong_pin', account: 'wrong_account', network: 'network', stopped: 'stopped' };
  function off() { return play.on === '0' || play.allowed === '0'; }
  function faceNow() {
    if (play.supported === '0') return 'unsupported';
    if (play.state === 'waiting' && /^\d{8}$/.test(play.pin || '')) return 'waiting';
    if (Number(play.session) > 0) return 'connected';
    if (play.state === 'paired') return 'paired';
    if (Psn.none(play.account)) return 'no_account';
    if (play.state === 'failed') return KNOWN[play.why] || 'ended';
    if (play.state === 'expired') return 'expired';
    return off() ? 'off' : 'ready';
  }
  var GLYPH = { unsupported: 'info', connected: 'play', paired: 'ok', no_account: 'user', ended: 'info', expired: 'clock', off: 'power', ready: 'remote' };

  function card() {
    var f = faceNow(), key = f + (f === 'waiting' ? play.pin : f === 'ended' ? play.why : '');
    if (key === face) return;
    var had = el.card.contains(Nav.cur());
    face = key;
    clear(el.card);
    clearInterval(timer); timer = 0;
    if (f === 'waiting') {
      el.dial = dial(); el.left = h('span.s');
      var drop = button(t('page.cancel'), function () { send(drop, ['cancel']); });
      add(el.card, h('div.rpw', null, h('span.dw.pinw', { role: 'timer', 'aria-label': t('page.rp.pin') + ' ' + play.pin }, el.dial, h('span.pin.ltr', { dir: 'ltr' }, h('b', { text: play.pin.slice(0, 4) }), h('b', { text: play.pin.slice(4) }))), el.left, h('p.s', { text: t('page.rp.waiting') }), drop));
      over = false;
      run();
    } else {
      var bad = f.indexOf('wrong') === 0 || f === 'network' || f === 'stopped', title = f === 'ready' ? t('page.rp.pair') : t('page.rp.' + f);
      var text = f === 'off' || f === 'ready' ? t('page.rp.ready') : f === 'unsupported' ? t('page.err.unsupported') : f === 'ended' ? t('page.rp.ended_text', play.why || '') : t('page.rp.' + f + '_text');
      var act = f === 'unsupported' || f === 'connected' ? null : f === 'no_account' ? button(t('page.rp.open_accounts'), function () { go('account'); }, 'pri')
        : button(t(off() ? 'page.rp.make_on' : f === 'ready' ? 'page.rp.make' : f === 'paired' ? 'page.rp.another' : 'page.rp.make_new'), function () { send(act, off() ? ['on', 'pin'] : ['pin']); }, 'pri');
      add(el.card, h('div.rpw', null, h('span.eg' + (bad ? '.bad' : f === 'paired' ? '.good' : ''), null, icon(bad ? 'warn' : GLYPH[f] || 'remote')), h('h2', { text: title }), h('p.s', { text: text }), act));
    }
    if (had) Nav.settle(el.card.querySelector('.f') || el.list.querySelector('.f') || el.on); else prefer(P, el.card.querySelector('.f'));
  }
  /* Giây còn lại do trang tự đếm giữa hai lần hỏi, chỉ khi trang đang mở. */
  function run() { clearInterval(timer); timer = setInterval(count, 1000); count(); }
  function count() {
    if (document.hidden) return;
    var s = Math.max(0, Math.round((until - Date.now()) / 1000));
    setText(el.left, t('page.rp.left', Math.floor(s / 60) + ':' + two(s % 60)));
    el.dial.set(s / FULL);
    /* Hết giờ thì hỏi máy đúng một lần; sau đó nhịp thường của trang lo. */
    if (s === 0 && !over) { over = true; read().catch(noop); }
  }

  /* ── Những gì phải gõ ── */
  function address() {
    var at = /^(127\.|localhost$)/.test(location.hostname) ? (Phone.page && (Phone.page.ip || Phone.page.address) || '') : location.hostname;
    return at.replace(/^http:\/\//, '').replace(/[:/].*$/, '');
  }
  function list() {
    var u = users.filter(function (x) { return x.uid === play.uid; })[0], has2 = !Psn.none(play.account), who = u ? u.name : '', at = address(), pin = play.state === 'waiting' ? play.pin : '', key = [at, play.account, who, pin].join();
    if (key === shown) return;
    shown = key;
    var had = el.list.contains(Nav.cur()) ? Array.prototype.indexOf.call(el.list.querySelectorAll('.f'), Nav.cur()) : -1, by = function (form) { return who ? who + ', ' + form : form; };
    clear(el.list);
    add(el.list, [at && valueRow(t('page.rp.address'), at),
      has2 ? valueRow(t('page.rp.account'), Psn.base64(play.account), by('Base64')) : blank(t('page.rp.account'), t('page.acc.none')),
      !has2 ? blank(t('page.rp.pxplay'), t('page.acc.none')) : Psn.fits(play.account) ? valueRow(t('page.rp.pxplay'), Psn.number(play.account), by(t('page.rp.number')))
        : row({ title: t('page.rp.pxplay'), text: t('page.rp.too_large'), tail: h('span.v', { text: t('page.rp.shorten') }), tap: shorten }),
      pin ? valueRow(t('page.rp.pin'), pin) : blank(t('page.rp.pin'), t('page.rp.pin_none'))]);
    if (had >= 0) { var all = el.list.querySelectorAll('.f'); Nav.settle(all[Math.min(had, all.length - 1)] || el.card.querySelector('.f')); }
  }
  function blank(label, text) { return h('div.row.set.vr', null, h('span.tx', null, h('span.t', { text: label })), h('span.val.no', { text: text })); }

  var shorten = once(async function () {
    var u = users.filter(function (x) { return x.uid === play.uid; })[0];
    if (!u || !await Accounts.shorten({ uid: u.uid, name: u.name, account: play.account })) return;
    /* Mã PIN đang chờ là của mã tài khoản cũ. */
    if (play.state === 'waiting') await api('REMOTEPLAY', 'cancel').catch(noop);
    P.show();
  });

  function paint() {
    if (!play || !el.card.isConnected) return;
    card(); list();
    toggle(el.sw, 'on', !off()); el.on.setAttribute('aria-pressed', !off());
    el.onc.hidden = el.more.hidden = play.supported === '0';
  }

  var read = newest(function () { return api('REMOTEPLAY'); }, take);
  function take(r) { play = r; until = Date.now() + Number(r.left || 0) * 1000; paint(); }

  /* Các lệnh đi lần lượt: bật Remote Play rồi mới tạo mã. */
  async function send(b, words) {
    await busy(b, async function () {
      try { for (var i = 0; i < words.length; i++) { read.stale(); take(await api('REMOTEPLAY', words[i], { ms: 45000 })); read.stale(); } }
      catch (e) { read().catch(noop); throw e; } /* vừa bị từ chối: có thể người dùng trên PS5 đã đổi */
    });
  }

  P.show = async function () {
    paint();
    if (face.indexOf('waiting') === 0 && !timer) run();
    try {
      var r = await Promise.all([api('USERS'), Phone.page ? null : Phone.read().catch(noop)]);
      users = r[0].rows; shown = '';
      await read();
    } catch (e) { if (e.code === 'gone' || play) return; face = ''; clear(el.card); add(el.card, broken(e, P.show)); }
    if (App.place === 'remote') { prefer(P, el.card.querySelector('.f')); if (lost()) Nav.settle(el.card.querySelector('.f') || el.on); }
  };
  P.tick = function (n) { if (play && !Sheets.top() && (play.state === 'waiting' || n % 3 === 0)) read().catch(noop); };
  P.hide = function () { spot(P); clearInterval(timer); timer = 0; };
  return P;
})();
