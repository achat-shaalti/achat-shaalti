"""מביא לתיקייה optional-plugins את התוספים שנארזים בתוך הגשר, לפי optional-plugins/bundled.json.
כל מקור מוצמד: ל-commit (ארכיון של GitHub) או לקובץ בשחרור עם SHA-256. לכן הבנייה חוזרת על עצמה, ואי אפשר להחליף תוסף בלי שינוי בריפו.
  python3 tools/bundle-plugins.py            — הורדה לפי ההצמדה (כך ב-CI)
  python3 tools/bundle-plugins.py --update   — הצמדה לגרסאות האחרונות (לפני כל שחרור), ואז commit
אצל המשתמש התוספים מתעדכנים גם בלי שחרור חדש: HomeCatalog בודק ב-GitHub לפני ההתקנה."""
import hashlib, io, json, os, re, subprocess, sys, urllib.parse, urllib.request, zipfile
from pathlib import Path
D = Path(__file__).resolve().parent.parent / 'optional-plugins'; F = D / 'bundled.json'
def get(u):
    h = {'User-Agent': 'achat-shaalti-build'}
    t = os.environ.get('GH_TOKEN')
    if t and u.startswith('https://api.github.com/'): h['Authorization'] = 'Bearer ' + t
    return urllib.request.urlopen(urllib.request.Request(u, headers=h), timeout=300).read()
L = json.loads(F.read_text(encoding='utf8')); up = '--update' in sys.argv
for p in L:
    if 'asset' in p:
        if up:
            best = None
            for r in json.loads(get(f"https://api.github.com/repos/{p['repo']}/releases?per_page=60")):
                for a in r['assets']:
                    m = re.match(p['asset'], a['name'])
                    if m and not r['draft'] and not r['prerelease']:
                        v = tuple(map(int, m.group(1).split('.')))
                        if best is None or v > best[0]: best = (v, a['browser_download_url'])
            p['url'] = best[1]
        b = get(p['url']); h = hashlib.sha256(b).hexdigest()
        if up: p['sha256'] = h
        elif h != p['sha256']: sys.exit(f"{p['file']}: ה-SHA-256 אינו תואם להצמדה")
    else:
        if up:
            o = subprocess.run(['git', 'ls-remote', 'https://github.com/' + p['repo'], 'refs/heads/' + p['ref']], capture_output=True, text=True, check=True).stdout
            p['commit'] = o.split()[0]
        z = zipfile.ZipFile(io.BytesIO(get(f"https://codeload.github.com/{p['repo']}/zip/{p['commit']}"))); root = z.namelist()[0].split('/')[0] + '/' + (p['dir'] + '/' if p['dir'] else '')
        o = io.BytesIO()
        with zipfile.ZipFile(o, 'w', zipfile.ZIP_DEFLATED) as w:
            for n in sorted(z.namelist()):
                if n.startswith(root) and not n.endswith('/') and not n[len(root):].startswith('.git'):
                    i = zipfile.ZipInfo(n[len(root):], (2026, 1, 1, 0, 0, 0)); i.compress_type = zipfile.ZIP_DEFLATED; w.writestr(i, z.read(n))
        b = o.getvalue()
    m = json.loads(zipfile.ZipFile(io.BytesIO(b)).read('manifest.json').decode('utf-8-sig'))
    if m['id'] != p['id']: sys.exit(f"{p['file']}: מזהה לא צפוי {m['id']}")
    if up: p['version'] = m['version']
    (D / p['file']).write_bytes(b); print(p['file'], m['version'], len(b) // 1024, 'KB')
if up: F.write_text(json.dumps(L, ensure_ascii=False, indent=2) + '\n', encoding='utf8')
