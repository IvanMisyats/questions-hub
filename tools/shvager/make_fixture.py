"""Turn a captured results-sheet tab (CSV) into a unit-test fixture with the player names anonymized.

Player names live only in the second CSV record (row 2 of the sheet). Every non-empty cell of that record from
column C on becomes «Гравець N»; all other bytes — including Google's mixed line endings inside cells — stay
as captured, so the fixture exercises the real CSV shape. The repo is public: never commit real player names.

Usage (from the repo root; the CSV usually comes from the sheet_coverage.py cache):
    python -I -X utf8 tools/shvager/make_fixture.py <captured.csv> <fixture.csv>
"""
import csv, io, re, sys


def main():
    src, dst = sys.argv[1], sys.argv[2]
    raw = open(src, 'rb').read()
    first = raw.index(b'\r\n')
    second = raw.index(b'\r\n', first + 2)
    names_line = raw[first + 2:second].decode('utf8')
    cells = next(csv.reader(io.StringIO(names_line)))
    # The byte split assumes rows 1–2 hold no line breaks inside quotes: check against a real CSV parse
    parsed = list(csv.reader(io.StringIO(raw.decode('utf8'), newline='')))
    if parsed[1] != cells or parsed[0] != next(csv.reader(io.StringIO(raw[:first].decode('utf8')))):
        sys.exit('refusing: rows 1-2 contain line breaks inside cells — anonymize this tab by hand')
    real = [c.strip() for c in cells[2:] if c.strip()]
    n = 0
    for i in range(2, len(cells)):
        if cells[i].strip():
            n += 1
            cells[i] = f'Гравець {n}'
    out = io.StringIO()
    csv.writer(out, lineterminator='').writerow(cells)
    result = raw[:first + 2] + out.getvalue().encode('utf8') + raw[second:]
    # The rest of the tab must not mention a player (question authors who also played are reported, not removed)
    rest = raw[second:].decode('utf8')
    # Every full name as written in row 2, short ones included, as a whole word. (A first name or surname alone is
    # not checked: question texts are full of «Андрій», «Олександр» as authors and characters.)
    leaks = sorted({name for name in real if re.search(rf'(?<!\w){re.escape(name)}(?!\w)', rest)})
    if leaks:
        # Checked before writing: a refused fixture must never land in TestData
        sys.exit(f'refusing: {len(leaks)} player name(s) appear outside row 2 — inspect the tab; nothing written')
    open(dst, 'wb').write(result)
    print(f'{dst}: {n} players anonymized', file=sys.stderr)


if __name__ == '__main__':
    main()
