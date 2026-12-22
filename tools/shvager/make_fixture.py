"""Turn a captured results-sheet tab (CSV) into a unit-test fixture with the player names anonymized.

Player names live only in the names row (row 2 in most sheets; --names-row 1 for a final without battle labels).
Every non-empty cell of that record from --first-column on (default C) becomes «Гравець N», except the «Плюс»/«Мінус»
headings; all other bytes — including Google's mixed line endings inside cells — stay as captured, so the fixture
exercises the real CSV shape. The repo is public: never commit real player names, nor the questions of a package
that isn't published yet.

Usage (from the repo root; the CSV usually comes from the sheet_coverage.py cache):
    python -I -X utf8 tools/shvager/make_fixture.py <captured.csv> <fixture.csv> [--names-row 2] [--first-column C]
"""
import argparse, csv, io, re, sys


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('src')
    ap.add_argument('dst')
    ap.add_argument('--names-row', type=int, choices=(1, 2), default=2)
    ap.add_argument('--first-column', default='C', type=lambda v: ord(v.upper()) - ord('A'))
    args = ap.parse_args()
    raw = open(args.src, 'rb').read()
    row = args.names_row - 1
    ends = [-2]
    for _ in range(row + 1):
        ends.append(raw.index(b'\r\n', ends[-1] + 2))
    start, end = ends[-2] + 2, ends[-1]
    cells = next(csv.reader(io.StringIO(raw[start:end].decode('utf8'))))
    # The byte split assumes the rows up to the names hold no line breaks inside quotes: check against a real CSV parse
    parsed = list(csv.reader(io.StringIO(raw.decode('utf8'), newline='')))
    before = [next(csv.reader(io.StringIO(raw[ends[i] + 2:ends[i + 1]].decode('utf8')))) for i in range(row)]
    if parsed[row] != cells or parsed[:row] != before:
        sys.exit('refusing: the rows up to the names contain line breaks inside cells — anonymize this tab by hand')
    is_name = lambda c: c.strip() and c.strip().lower() not in ('плюс', 'мінус')
    real = [c.strip() for c in cells[args.first_column:] if is_name(c)]
    n = 0
    for i in range(args.first_column, len(cells)):
        if is_name(cells[i]):
            n += 1
            cells[i] = f'Гравець {n}'
    out = io.StringIO()
    csv.writer(out, lineterminator='').writerow(cells)
    result = raw[:start] + out.getvalue().encode('utf8') + raw[end:]
    # The rest of the tab must not mention a player (question authors who also played are reported, not removed)
    rest = (raw[:start] + raw[end:]).decode('utf8')
    # Every full name as written in the names row, short ones included, as a whole word. (A first name or surname alone is
    # not checked: question texts are full of «Андрій», «Олександр» as authors and characters.)
    leaks = sorted({name for name in real if re.search(rf'(?<!\w){re.escape(name)}(?!\w)', rest)})
    if leaks:
        # Checked before writing: a refused fixture must never land in TestData
        sys.exit(f'refusing: {len(leaks)} player name(s) appear outside the names row — inspect the tab; nothing written')
    open(args.dst, 'wb').write(result)
    print(f'{args.dst}: {n} players anonymized', file=sys.stderr)


if __name__ == '__main__':
    main()
