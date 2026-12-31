"""Chặn những gì trình duyệt của PS5 (WebKit cỡ Safari 13) không hiểu, HTML ghép từ chuỗi, và chữ thiếu bản dịch.

    python3 page/lint.py        → in từng lỗi kèm tệp và dòng, mã thoát 1 khi có lỗi. build.py gọi check() trước khi ghép trang.

SPDX-License-Identifier: GPL-3.0-or-later"""
import glob, json, os, re, sys

here = os.path.dirname(os.path.abspath(__file__))

CSS = [
    (r':focus-visible|:focus(?!-within)', 'use .at (Nav.mark)'), (r'aspect-ratio', 'use padding-top in percent'), (r'(?<![-\w])inset\s*:', 'use top / right / bottom / left'),
    (r':(is|where|has)\(', 'not in Safari 13'), (r'(?<!-webkit-)backdrop-filter', 'write -webkit-backdrop-filter only'), (r'(?<![-\w])mask(-\w+)?\s*:', 'write -webkit-mask'),
    (r'(?<!-webkit-)user-select', 'write -webkit-user-select'), (r'container(-type|-name)?\s*:|@container|\dcq[wh]', 'no container queries'), (r'\bclamp\(', 'Safari 13.1'),
    (r'color-mix\(|okl(ab|ch)\(', 'write the colour'), (r'(?<![-\w])linear\(', 'no linear() easing'), (r'(?<![-\w])(translate|scale|rotate)\s*:', 'use transform'),
    (r'\d(dvh|svh|lvh)\b', 'use vh'), (r'@layer|@property|@scope', 'too new'), (r'text-wrap|corner-shape|accent-color', 'too new'), (r'^\s*&', 'no nesting'),
    (r'\.webp', 'Safari 13 has no WebP'), (r'outline\s*:(?!\s*(0|none))', 'focus is shown by the card itself'),
]
JS = [
    (r'\?\.(?=[\w\[(])', 'no optional chaining'), (r'\?\?', 'no ??'), (r'(\|\||&&)=', 'no logical assignment'), (r'\.at\(', 'use [length - 1]'), (r'\.replaceAll\(', 'use a regular expression'),
    (r'structuredClone', 'too new'), (r'\.(toSorted|toReversed|findLast|replaceChildren)\(', 'too new'), (r'(inner|outer)HTML|insertAdjacentHTML|document\.write', 'text goes in as text, never as HTML'),
    (r'\bResizeObserver|requestIdleCallback', 'not in Safari 13.0'), (r'\.animate\(', 'use CSS transitions'), (r'scrollIntoView|preventScroll', 'use Nav.see()'), (r'dateStyle|timeStyle|RelativeTimeFormat|ListFormat', 'too new'),
    (r'(?<![\w.])\d+_\d', 'no numeric separators'), (r'^\s*(static\s+)?#?\w+\s*=\s*[^=].*;\s*//\s*field', 'no class fields'), (r'\.webp', 'Safari 13 has no WebP'), (r'\beval\(|new Function', 'no'),
    (r'<dialog|showModal', 'no dialog element'), (r'AbortSignal\.timeout|Promise\.any', 'too new'),
]


def bare(text, js):
    """Thay chú thích bằng khoảng trắng, giữ số dòng."""
    blank = lambda m: re.sub(r'[^\n]', ' ', m[0])
    text = re.sub(r'/\*.*?\*/', blank, text, flags=re.S)
    return re.sub(r'(?m)(^|\s)//.*$', blank, text) if js else text


def check(waiting=None):
    """waiting: danh sách nhận các câu chưa dịch (tiếng ngoài en, vi). Không đưa thì câu thiếu cũng là lỗi."""
    bad = []

    def scan(path, rules, js):
        with open(path, encoding='utf-8') as f:
            text = bare(f.read(), js)
        name = os.path.relpath(path, here)
        for n, line in enumerate(text.split('\n'), 1):
            for pattern, why in rules:
                m = re.search(pattern, line)
                if m:
                    bad.append(f'{name}:{n}: "{m[0].strip()}" {why}')
        return text

    css = scan(os.path.join(here, 'page.css'), CSS, False)
    for m in re.finditer(r'([^{}]*)\{([^{}]*)\}', css):
        body = m[2]
        if re.search(r'(?<![-\w])(row-|column-)?gap\s*:', body):
            bad.append(f'page.css: {m[1].strip()[:60]}: write grid-gap (only in a grid)')
        if 'grid-gap' in body and 'display:flex' in body.replace(' ', ''):
            bad.append(f'page.css: {m[1].strip()[:60]}: no gap in a flex box, use margins')
        for prop in re.findall(r'(?:transition|animation)\s*:\s*([^;]+)', body):
            if re.search(r'(?<![-\w])(all|width|height|top|left|right|bottom|margin|padding|filter|box-shadow)(?![-\w])', prop):
                bad.append(f'page.css: {m[1].strip()[:60]}: only transform and opacity may move ({prop.strip()[:50]})')

    used = set()
    for path in sorted(glob.glob(os.path.join(here, 'js', '*.js')) + glob.glob(os.path.join(here, 'demo', '*.js'))):
        text = scan(path, JS, True)
        used |= set(re.findall(r"""['"](page\.[a-z0-9_.]*[a-z0-9_])['"]""", text, flags=re.I))

    texts = {}
    for path in sorted(glob.glob(os.path.join(here, 'text', '*.json'))):
        code = os.path.basename(path)[:-5]
        with open(path, encoding='utf-8') as f:
            pairs = json.load(f, object_pairs_hook=list)
        texts[code] = dict(pairs)
        if len(texts[code]) != len(pairs):
            bad.append(f'text/{code}.json: a key is there twice')
    main = texts.get('en', {})
    for key in sorted(used - set(main)):
        bad.append(f'text/en.json: {key} is missing')
    for code, table in texts.items():
        for key in sorted(set(main) ^ set(table)):
            if not (code != 'en' and key.endswith('.one')):  # số ít: ngôn ngữ nào không cần thì thôi
                (bad if waiting is None or code == 'vi' or key not in main else waiting).append(f'text/{code}.json: {key} is {"missing" if key in main else "not in en.json"}')
        for key in set(main) & set(table):
            if sorted(set(re.findall(r'\{\d\}', main[key]))) != sorted(set(re.findall(r'\{\d\}', table[key]))):
                bad.append(f'text/{code}.json: {key} has other placeholders')
            if '·' in table[key]:
                bad.append(f'text/{code}.json: {key} has a separator dot')
    return bad


if __name__ == '__main__':
    found = check()
    print('\n'.join(found) if found else 'lint: ok')
    sys.exit(1 if found else 0)
