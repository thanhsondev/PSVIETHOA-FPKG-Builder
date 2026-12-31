#!/usr/bin/env python3
"""Lập lại src/PsViethoa.FpkgBuilder.Core/Ps5/CheatNames.txt: tên của những game mà mục lục các bộ cheat công khai không ghi.

Hai bộ (etaHEN, GoldHEN) có mục lục ghi tên; bộ lớn nhất (TeeKay87) chỉ có tên tệp, nên gần như mọi game PS5 chỉ hiện mã. Tên thật nằm trong từng tệp cheat.
Tệp .mc4 đã mã hoá: helper đọc giúp, nên cần bản chạy trên máy tính (cd payload/psviethoa-helper && make host).

    python3 scripts/gen-cheat-names.py
"""
import collections, html, io, json, os, re, socket, subprocess, sys, tempfile, time, urllib.parse, urllib.request, zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, 'src/PsViethoa.FpkgBuilder.Core/Ps5/CheatNames.txt')
HELPER = os.path.join(ROOT, 'payload/psviethoa-helper/build/host/psviethoa-helper-host')
TITLE = r'(?:CUSA|PPSA)\d{5}'


def get(url):
    return urllib.request.urlopen(urllib.request.Request(url, headers={'User-Agent': 'PSVIETHOA-FPKG-Builder/3'}), timeout=60).read()


def clean(name):
    return re.sub(r'\s+', ' ', re.sub('[™®©\u200b]', '', html.unescape(name))).strip(' -–|')


def text_of(data):
    return data.decode('utf-16', 'replace') if data[:2] in (b'\xff\xfe', b'\xfe\xff') else data.decode('utf-8-sig', 'replace')


def listed():
    """Mã của những game đã có tên trong hai mục lục."""
    known = set()
    for repository in ('etaHEN/PS5_Cheats', 'GoldHEN/GoldHEN_Cheat_Repository'):
        for kind in ('json', 'shn', 'mc4'):
            for line in get(f'https://raw.githubusercontent.com/{repository}/main/{kind}.txt').decode('utf-8', 'replace').splitlines():
                match = re.match(rf'\s*({TITLE})[^=]*=\s*(.*)', line)
                if match and match[2].strip() and match[1] not in match[2]:
                    known.add(match[1])
    return known


def names_of_encrypted(files):
    """Tên ghi trong các tệp .mc4, do helper giải và đọc trên một máy PS5 giả."""
    if not files or not os.path.exists(HELPER):
        return {}
    with tempfile.TemporaryDirectory(prefix='psvh-names-') as root:
        folder = os.path.join(root, 'data/psviethoa/helper/cheats/mc4')
        os.makedirs(folder)
        for name, data in files.items():
            with open(os.path.join(folder, name), 'wb') as file:
                file.write(data)
        with socket.socket() as probe:
            probe.bind(('127.0.0.1', 0))
            port = probe.getsockname()[1]
        helper = subprocess.Popen([HELPER], env={**os.environ, 'PSVH_ROOT': root, 'PSVH_PORT': str(port), 'PSVH_FTP_PORT': '0'}, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            for _ in range(60):
                try:
                    with socket.create_connection(('127.0.0.1', port), 30) as link:
                        link.sendall(b'CHEATS\ten\n')
                        reply = b''.join(iter(lambda: link.recv(65536), b''))
                    break
                except OSError:
                    time.sleep(0.1)
            else:
                return {}
        finally:
            helper.kill()
            helper.wait()
    rows = [dict(part.split('=', 1) for part in line.split('\t')[1:]) for line in reply.decode('utf-8', 'replace').splitlines() if line.startswith('TITLE\t')]
    return {row['title']: urllib.parse.unquote(row['name']) for row in rows}


def main():
    known = listed()
    archive = zipfile.ZipFile(io.BytesIO(get('https://codeload.github.com/TeeKay87/HEN-Cheats-Collection/zip/refs/heads/master')))
    votes, encrypted, wanted = collections.defaultdict(collections.Counter), collections.defaultdict(dict), set()
    for entry in archive.infolist():
        match = re.match(rf'[^/]+/cheats/(json|shn|mc4)/(({TITLE})[\w.\- ]*)$', entry.filename)
        if not match or match[3] in known or entry.file_size > 4 << 20:
            continue
        kind, file, title = match.groups()
        wanted.add(title)
        data = archive.read(entry)
        if kind == 'mc4':
            encrypted[title][file] = data
            continue
        try:
            name = json.loads(text_of(data)).get('name') if kind == 'json' else (re.search(r'\bGame\s*=\s*"([^"]*)"', text_of(data)) or [None, None])[1]
        except (ValueError, AttributeError):
            continue
        if isinstance(name, str) and clean(name) and title not in name:
            votes[title][clean(name)] += 1
    names = {title: max(count.items(), key=lambda item: (item[1], -len(item[0])))[0] for title, count in votes.items()}
    rest = {file: data for title in wanted - set(names) for file, data in list(encrypted[title].items())[:2]}
    names.update({title: clean(name) for title, name in names_of_encrypted(rest).items() if clean(name) and title not in name})
    with open(OUT, 'w', encoding='utf-8', newline='\n') as file:
        file.write('# Tên game mà mục lục của các bộ cheat không ghi. Tạo bằng scripts/gen-cheat-names.py.\n')
        file.writelines(f'{title}\t{names[title]}\n' for title in sorted(names))
    print(f'{len(names)} tên; còn thiếu {len(wanted - set(names))}: {" ".join(sorted(wanted - set(names))[:20])}')


if __name__ == '__main__':
    sys.exit(main())
