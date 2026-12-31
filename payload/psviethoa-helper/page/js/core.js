/* Nền chung: gọi helper, chữ, số, dựng nút DOM. Mọi thứ đến từ máy đi vào trang bằng textContent, không bao giờ là HTML.
 * SPDX-License-Identifier: GPL-3.0-or-later */

/* ── Lưu trên máy ── */
var Store = {
  own: {}, /* trong khung không cho dùng localStorage, lựa chọn vẫn giữ tới khi đóng trang */
  get: function (key, otherwise) {
    if (key in Store.own) return Store.own[key];
    try {
      var v = localStorage.getItem('psvh.' + key);
      return v === null ? otherwise : JSON.parse(v);
    } catch (e) { return otherwise; }
  },
  set: function (key, value) {
    try { localStorage.setItem('psvh.' + key, JSON.stringify(value)); delete Store.own[key]; } catch (e) { Store.own[key] = value; }
  }
};

/* ── Mạng: mọi yêu cầu đi qua đây, bản xem thử (demo/demo.js) thay bằng dữ liệu mẫu ── */
var Net = {
  mark: '/mark.png',
  icon: function (id) { return '/icon/' + id; },
  packageIcon: function (path) { return '/icon/pkg?path=' + encodeURIComponent(path); },
  web: function (url, options) { return fetch(url, options); },
  text: async function (code) {
    var r = await fetch('/text/' + code + '.json', { cache: 'no-store' });
    if (!r.ok) throw new Fail('no_text', code);
    return r.json();
  },
  /* [mã HTTP, chữ trả về] */
  send: async function (path, body, signal) {
    var r = await fetch(path, { method: 'POST', headers: { 'X-PSVH': '1' }, body: body, signal: signal, cache: 'no-store' });
    return [r.status, await r.text()];
  }
};

/* ── Dựng nút ── */
function h(tag, props) {
  var parts = tag.split('.'), el = document.createElement(parts[0] || 'div');
  if (parts.length > 1) el.className = parts.slice(1).join(' ');
  if (parts[0] === 'button') el.type = 'button';
  for (var k in props || {}) {
    var v = props[k];
    if (v === null || v === undefined || v === false) continue;
    if (k === 'on') for (var ev in v) el.addEventListener(ev, v[ev]);
    else if (k === 'text') el.textContent = v;
    else if (k === 'style') el.style.cssText = v;
    else if (k === 'tap') el.addEventListener('click', v);
    else el.setAttribute(k, v === true ? '' : v);
  }
  for (var i = 2; i < arguments.length; i++) add(el, arguments[i]);
  return el;
}

function add(el, child) {
  if (Array.isArray(child)) child.forEach(function (c) { add(el, c); });
  else if (child !== null && child !== undefined && child !== false && child !== '') el.appendChild(typeof child === 'object' ? child : document.createTextNode(String(child)));
  return el;
}

function clear(el) {
  while (el.firstChild) el.removeChild(el.firstChild);
  return el;
}

/* Chỉ ghi khi khác: đọc lại trạng thái mỗi giây không được vẽ lại cả trang. */
function setText(el, text) {
  text = String(text);
  if (el.firstChild && el.childNodes.length === 1 && el.firstChild.nodeType === 3) {
    if (el.firstChild.data !== text) el.firstChild.data = text;
  } else el.textContent = text;
}

function toggle(el, name, on) { if (el.classList.contains(name) !== !!on) el.classList.toggle(name, !!on); }

var SVG = 'http://www.w3.org/2000/svg';

function svg(tag, props) {
  var el = document.createElementNS(SVG, tag);
  for (var k in props || {}) el.setAttribute(k, props[k]);
  for (var i = 2; i < arguments.length; i++) add(el, arguments[i]);
  return el;
}

/* Biểu tượng chỉ hướng: lật ngang khi trang đọc từ phải sang trái. */
var FLIP = { chevr: 1, chevl: 1, arrow: 1, move: 1, list: 1 };
function use(id, cls, box) { return svg('svg', { 'class': cls, viewBox: box || '0 0 20 20', 'aria-hidden': 'true' }, svg('use', { href: '#' + id })); }
function icon(name) { return use('i-' + name, FLIP[name] ? 'ic flip' : 'ic'); }

/* ── Chữ ── */
var LANGS = [['en', 'English'], ['vi', 'Tiếng Việt'], ['zh', '简体中文'], ['ko', '한국어'], ['ru', 'Русский'], ['fr', 'Français'], ['de', 'Deutsch'], ['it', 'Italiano'], ['es', 'Español'], ['ar', 'العربية']];
var RTL = { ar: 1 };
var Text = { lang: 'en', table: PAGE_EN };
function rtl() { return document.documentElement.dir === 'rtl'; }

function fill(text, args) { return text.replace(/\{(\d)\}/g, function (m, i) { return args[i] === undefined ? '' : args[i]; }); }

function has(key) { return Text.table[key] !== undefined || PAGE_EN[key] !== undefined; }

/* t('page.x', giá trị…): khoá có đuôi .one dùng khi giá trị đầu là 1. */
function t(key) {
  var args = Array.prototype.slice.call(arguments, 1), table = Text.table;
  if (Number(args[0]) === 1 && table[key + '.one'] !== undefined) return fill(table[key + '.one'], args);
  var text = table[key] !== undefined ? table[key] : PAGE_EN[key];
  return text === undefined ? key : fill(text, args);
}

async function loadLanguage(code) {
  if (code === 'en') {
    Text.lang = 'en';
    Text.table = PAGE_EN;
  } else {
    Text.table = await Net.text(code);
    Text.lang = code;
  }
  var root = document.documentElement;
  root.lang = code;
  /* Chỉ gắn dir="rtl" cho ngôn ngữ đọc từ phải sang trái; đổi sang tiếng khác thì gỡ hẳn. */
  if (RTL[code]) root.dir = 'rtl';
  else if (root.removeAttribute) root.removeAttribute('dir');
  else delete root.dir;
}

/* Mặc định tiếng Anh như app trên máy tính, không theo ngôn ngữ của máy; đã chọn trong Cài đặt thì nhớ. */
function firstLanguage() {
  var saved = Store.get('lang', 'en');
  return LANGS.some(function (l) { return l[0] === saved; }) ? saved : 'en';
}

/* ── Số ── */
function sizeParts(bytes) {
  var units = ['B', 'KB', 'MB', 'GB', 'TB'], v = Math.max(0, Number(bytes) || 0), i = 0;
  while (v >= 1000 && i < 4) { v /= 1024; i++; }
  return [i === 0 ? String(v) : v >= 100 ? String(Math.round(v)) : String(Math.round(v * 10) / 10), units[i]];
}
function size(bytes) { var s = sizeParts(bytes).join('\u00a0'); return rtl() ? '\u200e' + s + '\u200e' : s; }
function two(n) { return n < 10 ? '0' + n : String(n); }
function clock(d) { return d.getHours() + ':' + two(d.getMinutes()); }

function date(seconds) {
  var d = new Date(seconds * 1000), now = new Date(), day = function (x) { return new Date(x.getFullYear(), x.getMonth(), x.getDate()).getTime(); }, ago = Math.round((day(now) - day(d)) / 864e5);
  if (ago === 0) return t('page.date.today', clock(d));
  if (ago === 1) return t('page.date.yesterday', clock(d));
  var en = Text.lang === 'en', east = Text.lang === 'zh' || Text.lang === 'ko';
  if (east) return d.getFullYear() + '-' + two(d.getMonth() + 1) + '-' + two(d.getDate());
  if (en) return d.getDate() + ' ' + ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'][d.getMonth()] + ' ' + d.getFullYear();
  return two(d.getDate()) + (Text.lang === 'de' || Text.lang === 'ru' ? '.' : '/') + two(d.getMonth() + 1) + (Text.lang === 'de' || Text.lang === 'ru' ? '.' : '/') + d.getFullYear();
}

/* "1 giờ 12 phút", "3 ngày 4 giờ". */
function span(seconds) {
  var m = Math.floor(seconds / 60), hours = Math.floor(m / 60), days = Math.floor(hours / 24);
  if (days) return t('page.time.days', days, hours % 24);
  if (hours) return t('page.time.hours', hours, m % 60);
  return t('page.time.minutes', Math.max(1, m));
}

function left(seconds) { return seconds < 60 ? t('page.time.soon') : t('page.time.left', span(seconds)); }

/* "01.004.000" → "1.004". Chỉ bỏ phần .000 cuối: 01.010.000 là 1.010, không phải 1.01. */
function version(v) { return String(v || '').replace(/^0+(?=\d)/, '').replace(/(\.\d+)\.0+$/, '$1'); }
function fileName(path) { return path.slice(path.lastIndexOf('/') + 1); }
function parent(path) { return path.slice(0, Math.max(1, path.lastIndexOf('/'))) || '/'; }
function join(a, b) { return (a === '/' ? '' : a) + '/' + b; }
function plain(s) { return String(s).normalize('NFD').replace(/[\u0300-\u036f]/g, '').replace(/đ/g, 'd').replace(/Đ/g, 'D').toLowerCase(); }
function wait(ms) { return new Promise(function (done) { setTimeout(done, ms); }); }

/* ── Helper ── */
function Fail(code, detail, sony) { this.code = code; this.detail = detail || ''; this.sony = sony || ''; }

/* Byte không phải UTF-8 trong tên tệp đi qua trang dưới dạng một nửa ký tự (U+DC80…) để gửi trả đúng y như cũ. */
function decode(s) {
  return s.indexOf('%') < 0 ? s : s.replace(/(%[0-9A-Fa-f]{2})+/g, function (run) {
    try { return decodeURIComponent(run); } catch (e) {
      return run.slice(1).split('%').map(function (x) { var b = parseInt(x, 16); return String.fromCharCode(b < 128 ? b : 0xdc00 + b); }).join('');
    }
  });
}

function encode(s) {
  var out = '';
  s = String(s);
  for (var i = 0; i < s.length; i++) {
    var c = s.charCodeAt(i), half = c >= 0xdc80 && c <= 0xdcff && !(i > 0 && s.charCodeAt(i - 1) >= 0xd800 && s.charCodeAt(i - 1) < 0xdc00);
    if (half) c -= 0xdc00;
    out += half || c < 32 || c === 37 || c === 127 ? '%' + (c < 16 ? '0' : '') + c.toString(16).toUpperCase() : s[i];
  }
  return out;
}

function fields(line) {
  var out = {}, parts = line.split('\t');
  out._ = parts[0];
  for (var i = 1; i < parts.length; i++) {
    var at = parts[i].indexOf('=');
    if (at > 0) out[parts[i].slice(0, at)] = decode(parts[i].slice(at + 1));
  }
  return out;
}

var Api = { ok: true, onchange: null };

function reachable(ok) {
  if (Api.ok === ok) return;
  Api.ok = ok;
  if (Api.onchange) Api.onchange(ok);
}

async function post(path, body, ms) {
  var stop = new AbortController(), timer = setTimeout(function () { stop.abort(); }, ms || 30000), r;
  try {
    /* 503: helper chỉ làm tám việc một lúc, mà TV và điện thoại mỗi bên mở tới sáu kết nối. Bận thì đợi một nhịp ngắn rồi hỏi lại, không phải helper mất. */
    for (var again = 1; ; again++) {
      r = await Net.send(path, body, stop.signal);
      if (r[0] !== 503 || again > 8) break;
      await wait(120 * again + Math.random() * 120);
    }
  } catch (e) {
    /* Chỉ lệnh ngắn mới nói lên điều gì về helper: lệnh dài bị cắt có thể do chính lệnh đó. */
    if (!stop.signal.aborted) reachable(false);
    throw new Fail(stop.signal.aborted ? 'slow' : 'gone');
  } finally { clearTimeout(timer); }
  var text = r[1];
  if (r[0] === 403) throw new Fail('forbidden');
  if (r[0] === 503) throw new Fail('busy');
  if (r[0] === 413) throw new Fail('too_many_paths');
  if (r[0] !== 200 || !text) { reachable(false); throw new Fail('gone'); }
  reachable(true);
  var lines = text.replace(/\n$/, '').split('\n'), head = fields(lines[0]);
  if (head._ !== 'OK') throw new Fail(head.error || 'other', head.detail, head.code);
  head.rows = [];
  for (var i = 1; i < lines.length; i++) if (lines[i]) head.rows.push(fields(lines[i]));
  return head;
}

/* Hai lượt hỏi cùng một thứ chồng nhau: câu trả lời của lượt hỏi trước mà tới sau thì không được ghi đè cái mới. */
function newest(work, take) {
  var sent = 0, got = 0, f = async function () {
    var n = ++sent, r = await work.apply(null, arguments);
    if (n > got) { got = n; take(r); }
    return r;
  };
  /* Vừa đổi gì đó trên máy: mọi câu trả lời còn đang trên đường đều đã cũ. */
  f.stale = function () { got = sent; };
  return f;
}

/* api('LIST', '/data'): các tham số được mã hoá ở đây. Tham số cuối kiểu {lines, ms} là các dòng gửi kèm và thời hạn. */
function api() {
  var args = Array.prototype.slice.call(arguments), more = typeof args[args.length - 1] === 'object' ? args.pop() : {};
  var body = args.map(encode).join('\t') + '\n';
  if (more.lines) body += more.lines.map(encode).join('\n') + '\n';
  return post('/api', body, more.ms);
}

/* Một yêu cầu tới helper dài tối đa 64 KB: danh sách dài (chọn hết 2.000 tệp) đi thành nhiều phần. */
function parts(lines) {
  var out = [[]], bytes = 0;
  lines.forEach(function (l) {
    var n = new Blob([encode(l)]).size + 1;
    if (bytes + n > 48000 && out[out.length - 1].length) { out.push([]); bytes = 0; }
    out[out.length - 1].push(l);
    bytes += n;
  });
  return out;
}

/* Lệnh cheat báo trên TV bằng tiếng Việt hoặc tiếng Anh. */
function cheat(command) {
  var rest = Array.prototype.slice.call(arguments, 1);
  return api.apply(null, [command, Text.lang === 'vi' ? 'vi' : 'en'].concat(rest));
}

/* Câu lỗi: nói chuyện gì và làm gì tiếp. Mã lạ thì hiện nguyên mã để còn hỏi được. */
function why(e) {
  if (!(e instanceof Fail)) return t('page.err.page', e && e.message ? e.message : String(e));
  var parts = String(e.detail).split('|'), code = e.code === 'sony' || e.sony ? 'page.sony.' + String(e.sony || (/0x([0-9a-f]{8})/i.exec(e.detail) || [])[1] || '').toUpperCase() : '';
  if (code && has(code)) return t(code);
  if (e.code === 'cheat_bad_cheat' && has('page.bad.' + parts[0])) return t('page.err.cheat_bad_cheat', t('page.bad.' + parts[0], parts[1] || ''));
  if (e.code === 'no_space' && Number(e.need) > 0) return t('page.err.no_space_by', size(e.missing || e.need - e.free));
  if (has('page.err.' + e.code)) return t.apply(null, ['page.err.' + e.code].concat(parts));
  if (e.code === 'sony') return t('page.err.sony', (code.slice(10) || e.detail));
  return t('page.err.other', e.code);
}
