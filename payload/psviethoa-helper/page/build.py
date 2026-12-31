"""Ghép trang thành một tệp HTML: CSS, JavaScript, biểu tượng và ảnh nằm bên trong, bỏ chú thích và khoảng trắng thừa.

    python3 page/build.py          → build/page/index.html, build/page/text/<mã>.json; in cỡ sau khi nén gzip
    python3 page/build.py --demo   → thêm build/page/demo.html: một tệp tự đủ với dữ liệu mẫu (demo/), không gọi mạng, để bấm thử trên máy tính và điện thoại

    python3 page/build.py --out-c build/page_data.c   → thêm các mảng C mà Makefile của helper biên dịch vào ELF

Chỉ dùng thư viện có sẵn của Python 3. SPDX-License-Identifier: GPL-3.0-or-later"""
import base64, glob, gzip, json, os, re, sys

here = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, here)
sys.dont_write_bytecode = True
import lint  # noqa: E402

KINDS = {'.png': 'image/png', '.jpg': 'image/jpeg', '.woff2': 'font/woff2'}


def read(*path):
    with open(os.path.join(here, *path), encoding='utf-8') as f:
        return f.read()


def data_uri(m):
    path = os.path.join(here, m[1])
    with open(path, 'rb') as f:
        return f'url(data:{KINDS[os.path.splitext(path)[1]]};base64,{base64.b64encode(f.read()).decode()})'


def css(text):
    text = re.sub(r'/\*.*?\*/', '', text, flags=re.S)
    text = re.sub(r'\s+', ' ', text)
    text = re.sub(r' ?([{};,>]) ?', r'\1', text)
    text = re.sub(r'([{;][-\w]+): ', r'\1:', text).replace(';}', '}')
    return re.sub(r'url\((img/[^)]+)\)', data_uri, text).strip()


def js(text):
    """Bỏ chú thích, thụt đầu dòng và dòng trống; giữ nguyên chuỗi, mẫu chuỗi và biểu thức chính quy. Giữ xuống dòng nên không đổi nghĩa."""
    out, i, n, last = [], 0, len(text), ''
    while i < n:
        c = text[i]
        two = text[i:i + 2]
        if two == '//':
            i = text.find('\n', i)
            i = n if i < 0 else i
            continue
        if two == '/*':
            i = text.index('*/', i) + 2
            continue
        if c in '"\'`' or c == '/' and (not last or last in '(,=:[!&|?{};+-*%<>~^\n' or re.search(r'\b(return|typeof|case|in|of)\s*$', ''.join(out[-12:]))):
            j, cls = i + 1, False
            while text[j] != c or cls:
                if text[j] == '\\':
                    j += 1
                elif c == '/' and text[j] in '[]':
                    cls = text[j] == '['
                j += 1
            out.append(text[i:j + 1])
            last, i = c if c != '/' else ')', j + 1
            continue
        out.append(c)
        if not c.isspace() or c == '\n' and last == '':
            last = c
        i += 1
    return '\n'.join(l.strip() for l in ''.join(out).split('\n') if l.strip())


def demo():
    """Dữ liệu của bản xem thử: bìa, dấu hiệu và mọi thứ tiếng nằm trong trang."""
    def uri(*path):
        with open(os.path.join(here, *path), 'rb') as f:
            return f'data:{KINDS[os.path.splitext(path[-1])[1]]};base64,{base64.b64encode(f.read()).decode()}'

    data = {'mark': uri('demo', 'mark.png'), 'covers': {f[:-4]: uri('demo', 'covers', f) for f in sorted(os.listdir(os.path.join(here, 'demo', 'covers'))) if f.endswith('.jpg')},
            'text': {os.path.basename(p)[:-5]: json.loads(read('text', os.path.basename(p))) for p in glob.glob(os.path.join(here, 'text', '*.json')) if not p.endswith('en.json')}}
    return 'var DEMO=' + json.dumps(data, ensure_ascii=False, separators=(',', ':')).replace('</', '<\\/') + ';\n'


def page(sample=False):
    html = read('index.html')
    html = re.sub(r'<!--(?!\[).*?-->', '', html, flags=re.S)
    html = re.sub(r'<link rel="stylesheet" href="([^"]+)">', lambda m: '<style>' + css(read(m[1])) + '</style>', html)
    html = html.replace('<sprite/>', re.sub(r'>\s+<', '><', read('img', 'sprite.svg')).strip())
    english = json.dumps(json.loads(read('text', 'en.json')), ensure_ascii=False, separators=(',', ':')).replace('</', '<\\/')
    names = re.findall(r'<script src="([^"]+)"></script>', html)
    if sample:
        names.insert(names.index('js/begin.js'), 'demo/demo.js')
        html = re.sub(r'<link rel="icon"[^>]*>', '', html)
    code = '(function(){"use strict";\nvar PAGE_EN=' + english + ';\n' + (demo() if sample else '') + '\n'.join(js(read(n)) for n in names) + '\n})();'
    assert '</script' not in code
    html = re.sub(r'(<script src="[^"]+"></script>\s*)+', lambda m: '<script>' + code + '</script>', html, count=1)
    return re.sub(r'>\s*\n\s*<', '><', html)


def c_arrays(path, body):
    """build/page_data.c cho Makefile của helper: trang, các thứ tiếng và ảnh, đã nén gzip (mtime=0 để cùng nguồn ra cùng byte)."""
    def array(name, data):
        return f'const unsigned char {name}[] = {{{",".join(map(str, data))}}};\nconst unsigned int {name}_len = {len(data)}u;\n'

    pack = lambda data: gzip.compress(data, 9, mtime=0)
    parts = ['/* Do page/build.py sinh ra. */\n', array('psvh_page_index_gz', pack(body)), array('psvh_page_css_gz', pack(b'')), array('psvh_page_js_gz', pack(b''))]
    for name in sorted(os.listdir(os.path.join(here, 'text'))):
        if name.endswith('.json') and name != 'en.json':
            parts.append(array(f'psvh_page_text_{name[:-5]}_gz', pack(json.dumps(json.loads(read('text', name)), ensure_ascii=False, separators=(',', ':')).encode())))
    with open(os.path.join(here, 'icon0.png'), 'rb') as f:
        icon = f.read()
    parts += [array('psvh_page_icon0', icon), array('psvh_page_mark', icon)]
    with open(path, 'w', encoding='utf-8') as f:
        f.write(''.join(parts))


def main():
    waiting = []
    bad = lint.check(waiting)
    if waiting:  # trang vẫn chạy (câu đó hiện bằng tiếng Anh); lint.py chạy riêng thì coi là lỗi, trước khi phát hành phải hết
        print(f'{len(waiting)} texts wait for their translation: ' + ', '.join(sorted({w.split(": ")[1].split(" ")[0] for w in waiting})), file=sys.stderr)
    if bad:
        print('\n'.join(bad), file=sys.stderr)
        sys.exit(1)
    out = os.path.join(here, '..', 'build', 'page')
    os.makedirs(os.path.join(out, 'text'), exist_ok=True)
    body = page().encode()
    with open(os.path.join(out, 'index.html'), 'wb') as f:
        f.write(body)
    with open(os.path.join(here, 'icon0.png'), 'rb') as f, open(os.path.join(out, 'mark.png'), 'wb') as g:
        g.write(f.read())
    if '--out-c' in sys.argv:
        c_arrays(sys.argv[sys.argv.index('--out-c') + 1], body)
    print(f'index.html {len(body) / 1024:.0f} KiB, gzip {len(gzip.compress(body, 9)) / 1024:.1f} KiB')
    if '--demo' in sys.argv:
        body = page(True).encode()
        with open(os.path.join(out, 'demo.html'), 'wb') as f:
            f.write(body)
        print(f'demo.html {len(body) / 1024:.0f} KiB: {os.path.abspath(os.path.join(out, "demo.html"))}')
    for path in sorted(glob.glob(os.path.join(here, 'text', '*.json'))):
        name = os.path.basename(path)
        if name == 'en.json':
            continue
        small = json.dumps(json.loads(read('text', name)), ensure_ascii=False, separators=(',', ':')).encode()
        with open(os.path.join(out, 'text', name), 'wb') as f:
            f.write(small)
        print(f'text/{name} {len(small) / 1024:.0f} KiB, gzip {len(gzip.compress(small, 9)) / 1024:.1f} KiB')


if __name__ == '__main__':
    main()
