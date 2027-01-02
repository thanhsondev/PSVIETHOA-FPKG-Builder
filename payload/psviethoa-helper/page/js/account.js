/* Tài khoản: mã tài khoản PSN của từng người dùng trên máy, và đăng nhập PSN giả. SPDX-License-Identifier: GPL-3.0-or-later */

/* ── Mã tài khoản, viết theo cách từng ứng dụng Remote Play hỏi ── */
var Psn = {};
Psn.none = function (hex) { return !/^[0-9a-f]{16}$/i.test(hex || '') || /^0+$/.test(hex); };
/* Trình duyệt của PS5 chưa có BigInt, còn số của JavaScript chỉ đúng tới 2^53: nhân từng chữ số như làm tính tay. */
Psn.number = function (hex) {
  var d = [0];
  hex.split('').forEach(function (c) {
    var carry = parseInt(c, 16);
    for (var i = 0; i < d.length; i++) { carry += d[i] * 16; d[i] = carry % 10; carry = Math.floor(carry / 10); }
    while (carry) { d.push(carry % 10); carry = Math.floor(carry / 10); }
  });
  return d.reverse().join('');
};
/* Tám byte, byte thấp đứng trước. */
Psn.base64 = function (hex) { return btoa(hex.match(/../g).reverse().map(function (b) { return String.fromCharCode(parseInt(b, 16)); }).join('')); };
/* PXPlay nhận tối đa 19 chữ số, tức là nhỏ hơn 2^63. */
Psn.fits = function (hex) { return parseInt(hex[0], 16) < 8; };
Psn.shorten = function (hex) { return (parseInt(hex[0], 16) & 7).toString(16) + hex.slice(1).toLowerCase(); };

/* Trang mở qua http nên không có navigator.clipboard: chép bằng một ô chữ ẩn. */
function copyText(text) {
  var box = h('textarea', { 'class': 'away', readonly: true, 'aria-hidden': 'true', tabindex: '-1' }), was = document.activeElement, ok = false;
  box.value = text;
  document.body.appendChild(box);
  box.select();
  box.setSelectionRange(0, text.length);
  try { ok = document.execCommand('copy'); } catch (e) { ok = false; }
  document.body.removeChild(box);
  if (was && was !== document.body && was.focus) was.focus();
  return ok;
}

/* Một giá trị để gõ sang máy khác. Điện thoại và máy tính: bấm là chép. Trên TV không có gì để chép: chỉ đọc. */
function valueRow(label, text, more) {
  var words = h('span.tx', null, h('span.t', { text: label }), more && h('span.s', { text: more })), val = h('span.val.ltr', { text: text, dir: 'ltr' });
  if (Nav.pad) return h('div.row.set.vr', null, words, val);
  var mark = h('span.tl', null, icon('copy')), back = 0, b = h('button.row.f.vr', { 'aria-label': label + ', ' + t('page.rp.copy'), tap: function () {
    if (!copyText(text)) { Toast.show(t('page.rp.copy_no'), true); return; }
    clear(mark); add(mark, icon('ok'));
    Toast.show(t('page.rp.copied'));
    clearTimeout(back);
    back = setTimeout(function () { clear(mark); add(mark, icon('copy')); }, 1600);
  } }, words, val, mark);
  return b;
}

Places.account = (function () {
  var P = {}, el = {}, users = null, signs = {}, turn = 0;

  P.build = function (root) {
    el.box = h('div.sets', null, h('div.card.list', null, bones(2, 'rw')), h('div.card.list', null, bones(2, 'rw')));
    add(root, [h('div.head', null, h('h1', { text: t('page.nav.account') })), el.box, h('p.note.foot-n', { text: t('page.sign.about') })]);
  };
  P.reset = function () { users = null; signs = {}; };

  function stateText(u) {
    var s = signs[u.uid];
    if (!s) return '';
    if (s.state === 'restart') return t(s.undone === '1' ? 'page.sign.undone' : 'page.sign.restart');
    if (s.state === 'on') return t(s.backup === '1' ? 'page.sign.on' : 'page.sign.other');
    return t(s.state === 'real' ? 'page.sign.real' : s.state === 'lost' ? 'page.sign.lost' : s.state === 'partly' ? 'page.sign.partly' : Psn.none(u.account) ? 'page.sign.no_account' : 'page.sign.none');
  }

  function group(u) {
    var none = Psn.none(u.account), s = signs[u.uid], id = none
      ? row({ lead: icon('user'), title: t('page.acc.none'), text: t('page.acc.activate_text'), tail: h('span.v', { text: t('page.acc.activate') }), tap: function () { activate(u, id); } })
      : row({ lead: icon('user'), title: t('page.acc.id'), text: u.account.toLowerCase(), textDir: 'ltr', tail: icon('chevr'), tap: function () { ids(u); } });
    return h('div.grp', { 'data-uid': u.uid }, h('div.lab', null, h('span', { text: u.name, dir: 'auto' }), u.front === '1' && h('span.tag', { text: t('page.acc.in_use') })), h('div.card.list', { 'data-g': 'list' }, id,
      s && row({ lead: icon('globe'), title: t('page.sign.title'), text: stateText(u), bad: s.state === 'lost' || s.state === 'partly', tail: icon('chevr'), tap: function () { signSheet(u); } })));
  }

  function paint() {
    var had = el.box.contains(Nav.cur()) ? named(Nav.cur()) : '', uid = had && Nav.cur().closest('.grp') && Nav.cur().closest('.grp').getAttribute('data-uid');
    clear(el.box);
    if (!users.length) { add(el.box, h('div.card', null, empty('user', t('page.acc.empty')))); return; }
    users.forEach(function (u) { add(el.box, h('div', null, group(u))); });
    /* Vẽ lại sau khi đổi: đứng lại ở đúng hàng của đúng người dùng. */
    if (had) { var g = uid && el.box.querySelector('[data-uid="' + uid + '"]'), all = g ? g.querySelectorAll('.f') : []; for (var i = 0; i < all.length; i++) if (named(all[i]) === had) { Nav.focus(all[i], false); return; } Nav.settle(all[0] || el.box.querySelector('.f')); }
  }

  P.show = async function () {
    var n = ++turn;
    try {
      var r = await api('USERS'), list = r.rows, got = {};
      for (var i = 0; i < list.length; i++) got[list[i].uid] = await api('SIGNIN', list[i].uid).catch(function (e) { if (e.code === 'gone') throw e; return null; }); /* một người dùng đọc không được thì chỉ thiếu dòng của người ấy */
      if (n !== turn || !el.box.isConnected) return;
      var same = users && JSON.stringify([users, signs]) === JSON.stringify([list, got]);
      users = list; signs = got;
      if (!same || !el.box.querySelector('.grp')) paint();
    } catch (e) { if (e.code === 'gone' || n !== turn) return; clear(el.box); add(el.box, h('div.card', null, broken(e, P.show))); }
    if (App.place === 'account') { prefer(P, el.box.querySelector('.f')); if (lost()) Nav.settle(el.box.querySelector('.f')); }
  };
  P.hide = function () { spot(P); };
  P.tick = function (n) { if (n % 7 === 0 && !Sheets.top()) P.show(); };

  var activate = once(async function (u, b) {
    if (!await ask({ title: t('page.acc.activate_title', u.name), text: t('page.acc.activate_text'), yes: t('page.acc.activate') })) return;
    await busy(b, async function () { await api('ACCOUNT', u.uid, 'auto'); Toast.show(t('page.acc.saved', u.name)); });
    P.show();
  });

  /* ── Mã của một người dùng ── */
  function ids(u) {
    var fits = Psn.fits(u.account), me = Sheets.open({ title: u.name, cls: 'ids', body: [
      h('div.list', { 'data-g': 'list' }, valueRow('Chiaki, chiaki-ng, Pylux', Psn.base64(u.account), 'Base64'),
        fits ? valueRow('PXPlay', Psn.number(u.account), t('page.rp.number')) : row({ title: 'PXPlay', text: t('page.rp.too_large'), tail: h('span.v', { text: t('page.rp.shorten') }), tap: async function () { if (await Accounts.shorten(u)) { me.close(); P.show(); } } }),
        valueRow(t('page.rp.hex'), u.account.toLowerCase()), row({ title: t('page.acc.change'), tail: icon('chevr'), tap: async function () { if (await change(u)) { me.close(); P.show(); } } })),
      h('p.note', { text: t('page.rp.account_info') })], foot: button(t('page.done'), function () { me.close(); }, 'pri') });
  }

  var change = once(async function (u) {
    var id = await askText({ title: t('page.acc.change_title', u.name), value: u.account.toLowerCase(), yes: t('page.rp.shorten_do'), check: function (v) { return Psn.none(v) ? t('page.acc.change_hint') : ''; } });
    if (id === null || id.toLowerCase() === u.account.toLowerCase()) return false;
    if (!await ask({ title: t('page.acc.change_title', u.name), text: [id.toLowerCase(), t('page.acc.change_text')], yes: t('page.rp.shorten_do'), danger: true })) return false;
    try { await api('ACCOUNT', u.uid, id.toLowerCase()); Toast.show(t('page.acc.saved', u.name)); return true; } catch (e) { Toast.show(why(e), true); return false; }
  });

  /* ── Đăng nhập PSN giả ── */
  function signSheet(u) {
    var box = h('div'), me = Sheets.open({ title: t('page.sign.title'), cls: 'sign', body: box, foot: [] }), foot = me.panel.querySelector('footer');
    function notes(s) {
      return ['restart', 'undo', s.linked === '1' && 'linked', 'region', 'side'].filter(Boolean).map(function (k) { return h('div.row.set', null, h('span.tx', null, h('span.t', { text: t('page.sign.note.' + k) }), h('span.s', { text: t('page.sign.note.' + k + '_text') }))); });
    }
    function draw() {
      var s = signs[u.uid] || { state: 'none' }, can = !Psn.none(u.account) && (s.state === 'none' || s.state === 'lost'), back = s.backup === '1' && s.state !== 'real' && !(s.state === 'restart' && s.undone === '1'), again = s.state === 'restart' || s.state === 'partly';
      clear(box); clear(foot);
      add(box, [h('p.lead', null, h('b', { text: u.name, dir: 'auto' }), h('span', { text: stateText(u) })), can && h('div.list', null, notes(s))]);
      var act = can ? button(t('page.sign.do'), function () { run(act, function () { return start(u); }, t('page.sign.done', u.name)); }, 'pri')
        : again ? button(t('page.power.restart'), function () { Machine.power('restart'); }, 'pri', 'upd') : null;
      var undo = back && button(t('page.sign.undo'), once(async function () { if (await ask({ title: t('page.sign.undo_title', u.name), text: t('page.sign.undo_text'), yes: t('page.sign.undo') })) run(undo, function () { return api('SIGNIN', u.uid, 'undo', { ms: 60000 }); }, t('page.sign.undo_done', u.name)); }), act ? '' : 'pri');
      add(foot, [button(t('page.close'), function () { me.close(); }), undo, act]);
      if (lost()) Nav.settle(act || undo || foot.querySelector('.f'));
    }
    async function run(b, work, said) {
      await busy(b, async function () { signs[u.uid] = await work(); Toast.show(said); });
      turn++; /* câu trả lời của lượt hỏi trước đó đã cũ */
      if (me.open) draw();
      paint();
    }
    draw();
  }

  /* Tệp phiên đăng nhập là của np-fake-signin, dự án không ghi giấy phép nên helper không mang sẵn: lấy từ GitHub của nó khi người dùng bấm, helper kiểm SHA-256 rồi giữ lại cho lần sau. */
  var SESSION = 'https://raw.githubusercontent.com/earthonion/np-fake-signin/dcc8b68d4735c53915096ddcc3aa1caded6039cb/template/auth.dat';
  async function start(u) {
    try { return await api('SIGNIN', u.uid, 'on', { ms: 60000 }); } catch (e) { if (e.code !== 'signin_no_session') throw e; }
    var blob;
    try { var r = await Net.web(SESSION); if (!r.ok) throw new Error(r.status); blob = await r.blob(); } catch (e) { throw new Fail('download', 'np-fake-signin (GitHub)'); }
    var up = await post('/inbox/' + 'auth-' + Date.now() + '.dat', blob, 60000);
    return api('SIGNIN', u.uid, 'on', up.path, { ms: 60000 });
  }
  return P;
})();

var Accounts = {};
/* Mã quá lớn cho PXPlay: bỏ bit cao nhất. Save hiện có gắn với mã cũ nên phải hỏi kỹ. */
Accounts.shorten = once(async function (u) {
  var id = Psn.shorten(u.account);
  if (!await ask({ title: t('page.rp.shorten_title', u.name), text: [t('page.rp.shorten_text', Psn.number(id)), t('page.rp.shorten_saves') + '. ' + t('page.rp.shorten_saves_text'), t('page.rp.shorten_restart') + '. ' + t('page.rp.shorten_restart_text'), t('page.rp.shorten_other') + '. ' + t('page.rp.shorten_other_text')], yes: t('page.rp.shorten_do'), danger: true })) return false;
  try { await api('ACCOUNT', u.uid, id); Toast.show(t('page.rp.shorten_done', u.name)); return true; } catch (e) { Toast.show(why(e), true); return false; }
});
