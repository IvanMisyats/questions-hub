"""Coverage run for Своя гра results: pair every «Швагер-ліга» results-sheet tab with a site package.

Reads the organizers' index sheet (tab «Посилання на пакети») for the per-season «Аналіз кількості взятих»
sheets (plus any --sheet given), lists each sheet's tabs and gids from its public htmlview page, downloads
every tab as CSV, parses the template, and scores each tab's questions against every Своя гра package on the
site. The pairing (theme i ↔ tour i, question by value, confirmed by text similarity) is this tool's own and
enough for the league, whose tabs keep the package's order; the server pairs by text (ShvagerStatsMapper).
Read-only on both sites; never prints player names.

Usage (from the repo root):
    python -I -X utf8 tools/shvager/sheet_coverage.py --token-file <file> [--sheet ID[:label] ...]
        [--out <dir>] [--refresh] [--threshold 0.5]

--token-file: a file with "backup_token:qh_pat_..." (preferred, read-only) or a bare token; or set QH_AGENT_TOKEN.
Downloads are cached in %TEMP%/qh-shvager-cache (--refresh to refetch). Writes coverage.md and
coverage.json to --out (default: the cache dir). Background: docs/SHVAGER_RESULTS_PLAN.md.
"""
import argparse, csv, io, json, os, re, sys, tempfile, time, unicodedata, urllib.error, urllib.request

INDEX_SHEET = '1bBELr8BbAQqjSA1CDWgDHls0CfmW-L_XrGTRHTEKqQ0'
QH_API = 'https://questions.com.ua/api/v1/manage'
UA = 'questions-hub-shvager-tools/1.0'  # Cloudflare rejects Python's default User-Agent
VALUES = (10, 20, 30, 40, 50)
CACHE = os.path.join(tempfile.gettempdir(), 'qh-shvager-cache')


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    """urllib forwards the Authorization header on redirects, even to another host: refuse them instead."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise urllib.error.HTTPError(req.full_url, code, f'refusing redirect to {newurl} for an authenticated request', headers, fp)


def read_token(path):
    text = open(path, encoding='utf8').read() if path else os.environ.get('QH_AGENT_TOKEN', '')
    m = re.search(r'backup_token:\s*(qh_pat_\w+)', text) or re.search(r'(qh_pat_\w+)', text)
    if not m:
        sys.exit('No token: pass --token-file or set QH_AGENT_TOKEN.')
    return m.group(1)


def cached(name, fetch, refresh):
    # newline='' both ways: Google's CSV ends rows with \r\n, which text mode would turn into \r\r\n on Windows
    path = os.path.join(CACHE, name)
    if not refresh and os.path.exists(path):
        with open(path, encoding='utf8', newline='') as f:
            return f.read()
    text = fetch()
    with open(path, 'w', encoding='utf8', newline='') as f:
        f.write(text)
    return text


def google(url):
    time.sleep(1.0)  # be polite: sequential, paced
    with urllib.request.urlopen(urllib.request.Request(url, headers={'User-Agent': UA}), timeout=60) as r:
        return r.read().decode('utf8')


def qh(path, token):
    time.sleep(0.6)  # agent read budget is 120/min
    req = urllib.request.Request(QH_API + path, headers={'User-Agent': UA, 'Authorization': 'Bearer ' + token})
    with urllib.request.build_opener(_NoRedirect).open(req, timeout=60) as r:
        return r.read().decode('utf8')


def sheet_tabs(sheet_id, refresh):
    """[(tab name, gid)] and the document title, from the public htmlview page."""
    html = cached(f'{sheet_id}_htmlview.html', lambda: google(f'https://docs.google.com/spreadsheets/d/{sheet_id}/htmlview'), refresh)
    tabs = re.findall(r'\{name: "((?:[^"\\]|\\.)*)", pageUrl: "[^"]*?gid=(\d+)', html)
    title = re.search(r'<title>(.*?)</title>', html, re.S)
    return [(json.loads(f'"{n}"'), g) for n, g in tabs], (title.group(1).strip() if title else '')


def tab_rows(sheet_id, gid, refresh):
    text = cached(f'{sheet_id}_{gid}.csv', lambda: google(f'https://docs.google.com/spreadsheets/d/{sheet_id}/export?format=csv&gid={gid}'), refresh)
    return list(csv.reader(io.StringIO(text)))


# ---------------------------------------------------------------- template parser (approximates the server's C# ShvagerSheetParser, which is authoritative)

Q_PREFIX = re.compile(r'^\s*(\d{2})\s*[.)]')
DIVISION = [(re.compile(r'^Ліга\s+([АБВГ])(\d?)(?=[\s,]|$)'), lambda m: m.group(1) + m.group(2)),
            (re.compile(r'^Фінал'), lambda m: 'Фінал'),
            (re.compile(r'^Сти\w*\s+бій', re.I), lambda m: 'Плей-оф')]


def cell(row, i):
    return row[i] if i < len(row) else ''


def num(s):
    try:
        return float(s.replace(',', '.'))
    except ValueError:
        return None


def division(label):
    for rx, f in DIVISION:
        m = rx.match(label)
        if m:
            return f(m)
    return None


def parse_tab(rows):
    """Returns (sheet, problem). sheet = {themes, battles, marks, notes}; problem = why the tab can't be read."""
    if len(rows) < 3 or 'плюс' not in cell(rows[0], 2).lower():
        return None, 'template (no «кільк. плюсів» in C1)'
    header, names = rows[0], rows[1]
    width = max(len(r) for r in rows)
    starts = [c for c in range(5, width) if cell(header, c).strip()]
    battles = []
    for i, c in enumerate(starts):
        end = starts[i + 1] if i + 1 < len(starts) else width
        players = [k for k in range(c, end) if cell(names, k).strip()]
        battles.append({'label': cell(header, c).strip(), 'cols': players})
    notes = {'blank_a_rows': 0, 'a_prefix_conflicts': 0, 'odd_values': [], 'text_marks': 0}
    themes, current, questions = [], None, []
    for r in range(2, len(rows)):
        row = rows[r]
        a, b = cell(row, 0).strip(), cell(row, 1)
        a_val = num(a)
        a_val = int(a_val) if a_val in VALUES else None
        m = Q_PREFIX.match(b)
        b_val = int(m.group(1)) if m and int(m.group(1)) in VALUES else None
        if b.strip() and (a_val or b_val):
            if a_val is None:
                notes['blank_a_rows'] += 1
            elif b_val is not None and b_val != a_val:
                notes['a_prefix_conflicts'] += 1
            value = a_val or b_val
            if current is None:
                current = {'title': '', 'questions': []}
                themes.append(current)
            marks = []
            for bt in battles:
                for k in bt['cols']:
                    raw = cell(row, k).strip()
                    v = num(raw) if raw else 0.0
                    if v is None:
                        notes['text_marks'] += 1
                        v = 0.0
                    if v not in (0.0, 1.0, -1.0):
                        notes['odd_values'].append(v)
                    marks.append(1 if v > 0 else -1 if v < 0 else 0)
            q = {'row': r + 1, 'value': value, 'text': b, 'marks': marks}
            current['questions'].append(q)
            questions.append(q)
        elif b.strip() and not a.startswith('Ʃ'):
            current = {'title': re.sub(r'^\s*Тема\s*\d+\s*[.:]\s*', '', b.strip()), 'questions': []}
            themes.append(current)
    themes = [t for t in themes if t['questions']]
    # player index -> battle index
    owner = [bi for bi, bt in enumerate(battles) for _ in bt['cols']]
    played = [any(q['marks'][p] for q in questions for p, o in enumerate(owner) if o == bi) for bi in range(len(battles))]
    collisions = sum(1 for q in questions for bi in range(len(battles))
                     if sum(1 for p, o in enumerate(owner) if o == bi and q['marks'][p] == 1) > 1)
    # tripwire: computed totals vs the sheet's last «Ʃ всего» row
    totals_row = next((rows[r] for r in range(len(rows) - 1, 1, -1) if cell(rows[r], 0).strip() == 'Ʃ всего'), None)
    cols = [k for bt in battles for k in bt['cols']]
    mismatches = 0
    if totals_row is not None:
        for p, k in enumerate(cols):
            computed = sum(q['marks'][p] * q['value'] for q in questions)
            sheet = num(cell(totals_row, k).strip() or '0')
            if sheet is None or abs(sheet - computed) > 0.001:
                mismatches += 1
    return {'themes': themes, 'questions': questions, 'battles': battles, 'played': played,
            'owner': owner, 'notes': notes, 'collisions': collisions, 'tripwire': mismatches,
            'has_totals_row': totals_row is not None}, None


# ---------------------------------------------------------------- text similarity (mirrors the server's)

ANSWER_PART = re.compile(r'(?im)^\s*(відповідь|залік|незалік|форма|коментар|джерело|джерела|автор|автори)\s*:')


def normalize(text):
    t = ''.join(c for c in unicodedata.normalize('NFD', text or '') if unicodedata.category(c) != 'Mn')
    t = Q_PREFIX.sub('', t, count=1)
    t = ANSWER_PART.split(t)[0]
    t = re.sub(r'\[[^\]]*\]', ' ', t).lower()
    t = re.sub(r'[^\w]+|_', ' ', t).strip()
    return t


def bigrams(text):
    """Word set (words of 3+ letters) — the name is historical; word overlap separates far better than bigrams."""
    return {w for w in text.split() if len(w) >= 3}


def dice(a, b):
    return 2 * len(a & b) / (len(a) + len(b)) if a and b else 0.0


# ---------------------------------------------------------------- site packages

def site_packages(token, refresh):
    packages, page = [], 1
    while True:
        data = json.loads(cached(f'qh_list_{page}.json', lambda: qh(f'/packages?search=%D0%A8%D0%B2%D0%B0%D0%B3%D0%B5%D1%80&pageSize=50&page={page}', token), refresh))
        packages += [p for p in data['packages'] if p['gameType'] == 'shvager']
        if page * data['pageSize'] >= data['totalCount']:
            break
        page += 1
    result = []
    for p in packages:
        d = json.loads(cached(f'qh_pkg_{p["id"]}.json', lambda: qh(f'/packages/{p["id"]}', token), refresh))
        tours = []
        for t in sorted(d['tours'], key=lambda t: t['orderIndex']):
            qs = sorted(list(t.get('questions', [])) + [q for b in t.get('blocks', []) for q in b.get('questions', [])],
                        key=lambda q: q['orderIndex'])
            tours.append([{'number': (q.get('number') or '').strip(), 'bg': bigrams(normalize(q.get('text')))} for q in qs])
        result.append({'id': p['id'], 'title': p['title'], 'tours': tours,
                       'all': [q for t in tours for q in t]})
    return result


def score_pass1(sheet, package):
    """Structural pairing (theme i ↔ tour i, question by value) → list of (sheet q, package q or None, score)."""
    pairs = []
    for i, theme in enumerate(sheet['themes']):
        tour = package['tours'][i] if i < len(package['tours']) else []
        for q in theme['questions']:
            partner = next((pq for pq in tour if pq['number'] == str(q['value'])), None)
            pairs.append((q, partner, dice(q['bg'], partner['bg']) if partner else 0.0))
    return pairs


def map_tab(sheet, package, threshold):
    """The tool's rule, stricter about order than the server's. A theme is accepted when most of its paired questions are confirmed by text; in an
    accepted theme an unconfirmed pair is still mapped (with a warning) unless the sheet question confirms
    against another question of that tour. Returns (mapped count, warnings)."""
    mapped, warnings = 0, []
    for i, theme in enumerate(sheet['themes']):
        tour = package['tours'][i] if i < len(package['tours']) else []
        pairs = []
        for q in theme['questions']:
            partner = next((pq for pq in tour if pq['number'] == str(q['value'])), None)
            pairs.append((q, partner, dice(q['bg'], partner['bg']) if partner else 0.0))
        paired = [p for p in pairs if p[1] is not None]
        confirmed = sum(1 for p in paired if p[2] >= threshold)
        if not paired or confirmed * 2 <= len(paired):
            warnings.append(f'theme {i + 1}: {confirmed}/{len(paired)} confirmed — not mapped')
            continue
        for q, partner, s in pairs:
            if partner is None:
                warnings.append(f"{i + 1}/{q['value']}: no question with this value in tour {i + 1}")
            elif s >= threshold:
                mapped += 1
            elif any(dice(q['bg'], pq['bg']) >= threshold for pq in tour if pq is not partner):
                warnings.append(f"{i + 1}/{q['value']}: matches another question of the tour — not mapped")
            else:
                mapped += 1
                warnings.append(f"{i + 1}/{q['value']}: text differs ({s:.2f}) — mapped by position")
    return mapped, warnings


# ---------------------------------------------------------------- main

def index_sheets(refresh):
    tabs, _ = sheet_tabs(INDEX_SHEET, refresh)
    gid = next(g for n, g in tabs if n.startswith('Посилання'))
    sheets, season = [], None
    for row in tab_rows(INDEX_SHEET, gid, refresh):
        a, b = cell(row, 0).strip(), cell(row, 1).strip()
        if a and not b:
            season = a
        m = re.search(r'/spreadsheets/d/([\w-]+)', b)
        if a.startswith('Аналіз') and m:
            sheets.append((m.group(1), season))
    return sheets


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--token-file')
    ap.add_argument('--sheet', action='append', default=[], help='extra sheet ID[:label] (e.g. the current season)')
    ap.add_argument('--out')
    ap.add_argument('--refresh', action='store_true')
    ap.add_argument('--threshold', type=float, default=0.3)
    args = ap.parse_args()
    os.makedirs(CACHE, exist_ok=True)
    token = read_token(args.token_file)

    sheets = index_sheets(args.refresh) + [tuple((s.split(':', 1) + ['(extra)'])[:2]) for s in args.sheet]
    packages = site_packages(token, args.refresh)
    print(f'{len(sheets)} sheets, {len(packages)} Своя гра packages on the site', file=sys.stderr)

    report, positives, hard_negatives = [], [], []
    for sheet_id, season in sheets:
        tabs, doc_title = sheet_tabs(sheet_id, args.refresh)
        for name, gid in tabs:
            entry = {'season': season, 'document': doc_title, 'tab': name, 'gid': gid, 'sheet': sheet_id,
                     'link': f'https://docs.google.com/spreadsheets/d/{sheet_id}/edit#gid={gid}'}
            report.append(entry)
            sheet, problem = parse_tab(tab_rows(sheet_id, gid, args.refresh))
            if problem:
                entry['status'] = problem
                continue
            if not sheet['questions']:
                entry['status'] = 'no questions (empty tab)'
                continue
            if not any(sheet['played']):
                entry['status'] = 'no marks (not filled yet)'
                continue
            for q in sheet['questions']:
                q['bg'] = bigrams(normalize(q['text']))
            scored = []
            for p in packages:
                pairs = score_pass1(sheet, p)
                scored.append((sum(1 for _, _, s in pairs if s >= args.threshold), p, pairs))
            scored.sort(key=lambda x: -x[0])
            best_n, best, pairs = scored[0]
            runner_n = scored[1][0] if len(scored) > 1 else 0
            mapped, map_warnings = map_tab(sheet, best, args.threshold)
            labels = sorted({bt['label'] for bt in sheet['battles']})
            sizes = sorted({len(bt['cols']) for bt, pl in zip(sheet['battles'], sheet['played']) if pl})
            unknown = [l for l in labels if division(l) is None]
            latin = [l for l in labels if re.search(r'[A-Za-z]', l)]
            # calibration: positional partner score, and the best score against any other question of the package
            for q, partner, s in pairs:
                if s >= args.threshold:
                    positives.append(s)
                others = [dice(q['bg'], pq['bg']) for pq in best['all'] if pq is not partner]
                if others:
                    hard_negatives.append(max(others))
            entry.update({
                'status': 'ok',
                'questions': len(sheet['questions']), 'themes': len(sheet['themes']),
                'battles': len(sheet['battles']), 'played': sum(sheet['played']),
                'players': sum(len(bt['cols']) for bt, pl in zip(sheet['battles'], sheet['played']) if pl),
                'package': best['id'], 'package_title': best['title'], 'package_questions': len(best['all']),
                'confirmed': best_n, 'runner_up': runner_n, 'mapped': mapped, 'map_warnings': map_warnings,
                'sizes': sizes, 'unknown_labels': unknown, 'latin_labels': latin,
                'unplayed_battles': sheet['played'].count(False),
                'blank_a_rows': sheet['notes']['blank_a_rows'], 'a_prefix_conflicts': sheet['notes']['a_prefix_conflicts'],
                'odd_values': sorted(set(sheet['notes']['odd_values'])), 'text_marks': sheet['notes']['text_marks'],
                'collisions': sheet['collisions'], 'tripwire': sheet['tripwire'], 'has_totals_row': sheet['has_totals_row'],
            })
            print(f"{season} / {name}: {best_n}/{len(sheet['questions'])} → {best['id']} {best['title']}", file=sys.stderr)

    out = args.out or CACHE
    os.makedirs(out, exist_ok=True)
    with open(os.path.join(out, 'coverage.json'), 'w', encoding='utf8') as f:
        json.dump(report, f, ensure_ascii=False, indent=1)
    lines = ['| Season | Tab | Package | Mapped (confirmed) | Runner-up | Battles (played) | Players | Notes |', '|---|---|---|---|---|---|---|---|']
    for e in report:
        if e.get('status') != 'ok':
            lines.append(f"| {e['season']} | {e['tab']} | — | — | — | — | — | {e.get('status')} |")
            continue
        notes = list(e['map_warnings'])
        if e['sizes'] != [4] and e['sizes'] != [3, 4]: notes.append(f"sizes {e['sizes']}")
        if e['unknown_labels']: notes.append('labels ' + ', '.join(e['unknown_labels'][:6]) + ('…' if len(e['unknown_labels']) > 6 else ''))
        if e['latin_labels']: notes.append('LATIN ' + ', '.join(e['latin_labels']))
        if e['unplayed_battles']: notes.append(f"unplayed {e['unplayed_battles']}")
        if e['blank_a_rows']: notes.append(f"blank-A {e['blank_a_rows']}")
        if e['a_prefix_conflicts']: notes.append(f"A≠prefix {e['a_prefix_conflicts']}")
        if e['odd_values']: notes.append(f"values {e['odd_values']}")
        if e['text_marks']: notes.append(f"text marks {e['text_marks']}")
        if e['collisions']: notes.append(f"2+ pluses {e['collisions']}")
        if e['tripwire']: notes.append(f"totals≠ {e['tripwire']}")
        if not e['has_totals_row']: notes.append('no totals row')
        lines.append(f"| {e['season']} | {e['tab']} | {e['package']} {e['package_title']} ({e['package_questions']} q) | "
                     f"{e['mapped']}/{e['questions']} ({e['confirmed']}) | {e['runner_up']} | {e['battles']} ({e['played']}) | {e['players']} | {'; '.join(notes)} |")
    positives.sort()
    hard_negatives.sort()
    lines += ['', f'Calibration (threshold {args.threshold}): confirmed pairs {len(positives)}, '
                  f'lowest {positives[0] if positives else 0:.2f}, 1st percentile {positives[len(positives) // 100] if positives else 0:.2f}; '
                  f'best score against any other question of the package: max {hard_negatives[-1] if hard_negatives else 0:.2f}, '
                  f'99th percentile {hard_negatives[len(hard_negatives) * 99 // 100] if hard_negatives else 0:.2f}']
    with open(os.path.join(out, 'coverage.md'), 'w', encoding='utf8') as f:
        f.write('\n'.join(lines) + '\n')
    print(f"wrote {os.path.join(out, 'coverage.md')}", file=sys.stderr)


if __name__ == '__main__':
    main()
