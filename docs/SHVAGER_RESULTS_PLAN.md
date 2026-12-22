# Своя гра (Shvager) Results — Feature Plan

Per-question statistics for Своя гра packages, loaded from the result sheets of «Швагер-ліга».
**Design record** (kept by Ivan's decision, 2026-12-14): request, research, decisions, phases, verification.
**Status:** shipped — `main` 4b400d5 (2026-12-14), deployed 2026-12-15; results attached to all 70 packages.
**How the feature works now: [SHVAGER_RESULTS.md](SHVAGER_RESULTS.md)**, the reference to read first. It covers other
tournaments' grids too, and pairs by text, which replaced the pairing by position and value described below.

## Request

Show stats of a Shvager question, starting with «Швагер-ліга», the only tournament that publishes
results (Google Sheets). ЩДК results ([RESULTS.md](RESULTS.md)) explicitly deferred Shvager.

## Research (2026-12-14)

### Sources

- **Index sheet** (organizers; id in `tools/shvager/sheet_coverage.py` → `INDEX_SHEET`), tabs «Посилання на пакети»
  (per season: round packages + an «Аналіз кількості взятих» sheet), «Результати» (per season: a
  «Загальна таблиця турніру» standings sheet), «Призери», «Якість пакетів» (editor, difficulty,
  players' rating 1–10 per round), «Складність».
  Labels are hand-typed and unreliable (e.g. «Швагер-кубок 2022» appears twice; the second is 2023).
- **13 «Аналіз кількості взятих» sheets** (Літо 2021 … Весна 2026) + the current one for Осінь 2026
  (not in the index yet — pass it to the coverage tool with `--sheet`). All public; `…/export?format=xlsx` works anonymously.
- **Standings sheets** (one per season): a tab per league (Ліга А, Б1, Б2, В1–В3, Фінали): player, city,
  ТО/ІО per round, sums, «усереднена сума ІО». Spans the 5 round packages of a season.

### Analysis-sheet template (identical across all 14 sheets, 2021–2026)

- One tab per round («Коло 1»…«Коло 5»; cups: 4 rounds) + «Фінал» (final + 6 «Стиковий бій» playoffs).
- Row 1: C «кільк. плюсів», D «кільк. мінусів», then a **battle** header every 5 columns
  («Ліга А, червоний» …; cups «А1», «Б1»…). Row 2: player names (3–4 per battle; a header with no players = unplayed).
- Per theme: a header row (B = «Тема N: title», format varies; **column A is template junk**), five
  question rows (A = value 10–50, B = full question text incl. answer, C = pluses, D = minuses, then a
  cell per player: `1` correct, `-1` wrong, blank = did not answer), then «Ʃ за тему» / «Ʃ всего» rows.
- Row 76 «Середній результат гравця на пакеті» = mean player ІО = the league's «Складність»; row 77 = mean
  plus-only score. Both are formulas (one tab has `#REF!`): **compute the mean from player totals, never read them**.
  The organizers' convention = mean over **every listed player**, including players with no marks: reproduces
  their figure exactly on 7 of 10 tabs checked. The 3 mismatches (Осінь 2026 Коло 3/5, Весна 2026 Коло 3) are
  tabs where their formulas miss the 27th «помаранчевий» battle or a blank-value row — our figure is the correct one.
- **Question rows are not always marked in column A**: Весна 2026 Коло 3 row 68 has a blank A but the text
  «30. …» and counts. Detect question rows by the block structure / the «NN.» prefix of column B, not by A alone.
  The sheet's own «Ʃ всего» ignores such a row, so its totals differ from ours by that question's value.
- 26–27 battles and ~100 players per round in recent seasons; 19–23 in 2021–2022. Battles of 3 occur;
  1–7 listed players per tab have no marks at all (most likely absent).
- **Variant**: Літо 2021 «Фінал» has no battle header (one game, names in row 2 from column C), so it
  isn't recognized as the template: it is read as any other grid. The backfill left it out.

### Fetching

- **Per-tab CSV**: `…/export?format=csv&gid={gid}` — anonymous, one redirect, ~45 KB, multi-line cells intact
  (vs a 2.5 MB xlsx of the whole workbook, which also carries no gids). So a results link = one tab.
- Different gids return different tabs (verified on Осінь 2026: gid 0 = «Коло 5», 286846599 = «Коло 1").
  **Gids differ per document and gid 0 is not necessarily the first tab** — a link must carry its gid.
- The CSV response's `Content-Disposition` `filename*` = «{document title} - {tab name}.csv» (e.g. «ШЛ26О
  Результати і пакет - Коло 5») → source title without any extra request.
- **Tab names → gids** are listed anonymously on `…/htmlview` (`{name: "Коло 1", … gid=…}`) — used by the
  backfill tooling to build per-tab links without asking anyone.
- An anonymous fetch from the production VPS works too (200 `text/csv`, checked 2026-12-14).

### Semantics & data quality

- **At most one plus per battle per question** (checked on all 5 Осінь 2026 rounds), so
  C = battles where the question was taken, and D = total wrong answers. Denominator = battles played.
- Recomputed per-player totals equal the sheet's «Ʃ всего» exactly on clean tabs (not where a blank-value row
  or an uncovered battle breaks the sheet's formulas). One typo found: a `2` instead of `1`.
- Finals are mostly empty: only Літо 2021 (the variant above), Зима 2022, and Зима 2024 have data.

### Mapping to site packages

- The site already has every season (Літо 2021 → Осінь 2026, cups 2022/2023, finals): **~70
  packages should have a matching tab** (12 league seasons × 5 rounds + 2 finals + 8 cup rounds) —
  provisional until the coverage run.
- Extra site tours are reserve themes («ЗАПАС», «Запас: …») or final tie-breaks («Перестрілка»).
- **Pair by theme and value, confirm by text.** Fuzzy-matching column B against the package's question text
  agreed with position on all 6 tabs checked (packages 262, 183, 187, 191, 168, 231; 231's apparent gap was
  the blank-value row above). An unconfirmed row gets no stat and a warning — never a misattached stat.
- **Verified so far: 6 tabs.** Cups, the 2021 seasons, and most finals are unchecked; the backfill phase
  produces the full package ↔ tab table for review before attaching anything.

## Options (business/design, ranked)

1. **Question stats + round overview, no player names (recommended v1).** Each question shows
   «Взяли в 25 з 26 боїв · мінусів 4». A results page carries the «табло» (themes × 10–50 heatmap),
   theme difficulty, and the mean player score. Per-battle/player data is stored but not shown.
2. **Option 1 + battle protocols.** Per battle (grouped by league), the players' names, ІО, and places.
   Same data load; the decision is only whether to publish named per-player results.
3. **Option 2 + season standings.** Needs a new «season/series» concept that groups the 5 rounds and the final.
   Standings live in a separate sheet per season. This is the largest option; defer.
4. **Baseline: external link only.** Attach the sheet as an «Інше» results link. This works today at zero cost, but shows no stats.

## Business decisions (approved 2026-12-14)

| # | Decision |
|---|----------|
| B1 | **Scope = option 1**: per-question stats + round overview (табло, theme difficulty, mean player score). No player names on the site. |
| B2 | **Store everything option 2 needs**: battles (label, league/group), players' names, per-player per-question +/−, per-battle ІО — revealing per-game results later must need no new data load, only UI. |
| B3 | **League split stored, not displayed.** А = strongest, Б = middle (Б1/Б2 equal status), В = lowest (В1–В3 equal status); finals/playoffs are their own kind. |
| B4 | **Backfill** all matching packages (league seasons + both cups + finals with data). |
| B5 | **Show the mean player score** (the league's «Складність») as the round's difficulty figure. |
| B6 | **No automatic re-checking**: one load + manual «Оновити». |
| B7 | **Include playoff («Стиковий бій») battles** in the final package's stats. |

## Technical options (ranked) — **option 1 chosen**

1. **Google Sheets as a new results platform; players in the existing results tables (recommended, chosen).**
   `ResultsPlatform.GoogleSheets`; the link is one tab (`…/d/{id}/…gid={gid}`). Fetch the tab as CSV (URL built
   from the parsed id+gid, size-capped), parse the template, map rows → questions (theme+value, confirmed by text),
   store the parsed grid as `RawPayload` JSON. One `TeamResult` per player (`Points` = ІО, `Position` = place in
   battle) + new nullable columns for battle label / division (А, Б1…В3, Фінал, Плей-оф) / battle number;
   `ResultsByQuestionJson` = QuestionId → 1 | −1. `QuestionStat` + nullable `WrongCount`; for Своя гра
   `CorrectCount` = battles taken, `TotalTeams` = battles played. Reuses attach/reload/delete, locks, `hasResults`,
   the manage card, agent API and MCP. Shvager branches needed: results page, «N команд» texts, the aggregator.
2. **Same loader; dedicated tables** (`ShvagerBattle`, `ShvagerPlayerResult`, own stat columns) under the same
   `ResultsSource`. Cleaner semantics, but duplicates delete/recompute/cascade/query paths (~30–40% more code).
3. **Offline converter + upload of a neutral results file.** No Google dependency on the server, format usable
   by other tournaments; but every round needs someone to run the script, and a new upload surface for untrusted files.
4. **One-off DB import.** Fastest backfill; no reload, no validation, no UI, repeat by hand every season.

---

## Architecture (option 1)

### Technical decisions

| # | Decision |
|---|----------|
| T1 | `ResultsPlatform.GoogleSheets = 3`. Allowed per game type: Rating/OpenQuiz → ЩДК only; GoogleSheets → Своя гра only; Other → both (display-only link, harmless). |
| T2 | **A source = one tab.** Link forms: `docs.google.com/spreadsheets/d/{id}/…` with `gid` in the query or fragment. **The gid is required** (gids differ per document; gid 0 is not the first tab) — without it: «відкрийте вкладку кола й скопіюйте посилання (з gid=…)». `ExternalId` = `{id}:{gid}` (column widened 50 → 100). Published-to-web links (`/d/e/2PACX…`) are rejected with a message. |
| T3 | **Fetch** `https://docs.google.com/spreadsheets/d/{id}/export?format=csv&gid={gid}` — the URL is rebuilt from the parsed id/gid, never the raw input; named client `ResultsLoader` (30 s); response capped (5 MB); an HTML answer (private sheet → sign-in page) is a clear «таблиця недоступна» error. `Title` = the response's `Content-Disposition` `filename*` minus «.csv» («ШЛ26О Результати і пакет - Коло 5»); absent → null. No other request. |
| T4 | `RawPayload` = the CSV text as a JSON string (jsonb-compatible, ~45 KB) → re-parse without re-fetch. `DisplayUrl` = canonical `…/d/{id}/edit#gid={gid}`. |
| T5 | **Player rows = `TeamResult`**: `Name` (trimmed), `Points` = ІО computed from the marks; `Position` stays null (a battle place is derivable from `Points` when per-game results are revealed; final tie-break themes are not in the sheet). Players of a played battle with no marks are stored too (organizers count them). New nullable columns: `BattleNumber` (1-based sheet order, unique within a source), `BattleLabel` (raw, ≤ 200), `Division` (≤ 50: «А», «Б1», «Б2», «В1»–«В3», «Фінал», «Плей-оф»; null when the label is not recognized, e.g. cup labels). `Town`/`ExternalTeamId` stay null. |
| T6 | **`ResultsByQuestionJson` for Своя гра** = QuestionId → `1` (correct) \| `-1` (wrong) \| `0` (played, did not answer), for every mapped question and every player **of a played battle** (≥ 1 mark by any of its players). Players of an unplayed battle (names but no marks) get `null` and are not stored at all. Same rule as ЩДК: key present ⇒ in the denominator. A question unmapped in a source has no key. |
| T7 | **`QuestionStat` for Своя гра**: `CorrectCount` = battles where some player had `1`; `TotalTeams` = played battles where the question is mapped (some player has the key); new nullable `WrongCount` = number of `-1`. Null `WrongCount` = ЩДК row. Aggregated per (source, battle), over all sources, by full re-aggregation (as today). |
| T8 | New `ResultsSource.BattlesCount` (nullable); `TeamsCount` = players for GoogleSheets, so every existing `TeamsCount > 0` gate (home icon, «Результати» button, results page) works unchanged. |
| T9 | **No player name leaves the server on public pages**: the Своя гра branch of the results page projects only `ResultsSourceId`, `BattleNumber`, `Points`, `ResultsByQuestionJson` — never `Name`. A test asserts the rendered HTML has no player name. |
| T10 | Mean player score («Середній результат гравця») = mean `Points` over the selected sources' players, computed on the fly — never read from the sheet's formula rows. |
| T11 | Test fixtures = real captured tabs with player names replaced by «Гравець N» (public repo). |

### Sheet parser (`Infrastructure/Results/GoogleSheets/`) — untrusted input, deep review

- `CsvReader`: RFC 4180 (quoted fields, `""`, CR/LF inside quotes); caps on rows (2 000), columns (500), cell length.
- `ShvagerSheetParser` → `ShvagerSheet { Themes[] { Title, Questions[] { Value, Text, Row } }, Battles[] { Number, Label, Division, Players[] { Name, Column } }, Marks[question][player] }`:
  - template check: row 1 has «плюс» in C and battle labels from column F; otherwise «таблиця має інший формат».
  - battles: labels in row 1 from column F sit on a fixed 5-column grid (all 70 tabs); a label starts a battle that
    runs to the next one. An off-grid cell is a note (Літо 2021: «не грав» above one player) — ignored with a warning,
    never a battle of its own. Players = columns with a name in row 2 **or with marks** («(без імені)» + warning).
    A battle where nobody has a mark is unplayed (an empty slot).
  - question rows: column A ∈ {10…50}, **or** column B starts with «NN.», **or** both count columns C and D are numeric
    (the template's formulas, present on every question row and on no header) — then the value is the next one in the
    theme. Marks alone don't make a question: a header may carry a stray mark (Весна 2025 Коло 4 → warning).
    A row with a value and marks but no text is a question (Осінь 2021 Коло 5); a row with neither value nor text
    (a line of battle places under the last theme) is ignored. «Ʃ …» rows close the theme.
    Theme = the run of question rows after a header row (title = header's column B minus «Тема N:»).
  - marks: number > 0 → `1` (warning when ≠ 1, e.g. the `2` typo), < 0 → `-1` (warning when ≠ −1), blank/0 → `0`,
    text → `0` + warning.
  - validation: no player has any mark → «результати ще не заповнено» (load fails, old data kept); two pluses in
    one battle on one question → warning; the sheet's own C/D counts are ignored.
  - **tripwire**: computed player totals vs the sheet's last «Ʃ всего» row → one summary warning listing how many
    players differ (expected on tabs with a blank-value row or an uncovered battle; a large count means misread columns).
  - a tab that isn't the template (e.g. Літо 2021 «Фінал») is read as any other grid, or refused with a clear message.

### Mapper (`ShvagerStatsMapper`) — deep review

- Package side: tours by `OrderIndex`, questions by `OrderIndex`, value parsed from `Number` («10»…«50»;
  merged «10-20» reserve numbers are never paired by value).
- **Pairing**: sheet theme *i* ↔ tour *i*, question by value; a pair is **confirmed** when the texts' **word-set Dice**
  (words of 3+ letters) ≥ **0.3**. Normalization: NFD minus U+0301 stress marks, drop the «NN.» prefix, cut at the first
  line starting «Відповідь/Залік/Незалік/Форма/Коментар/Джерело/Автор:», drop `[…]`, lowercase, non-letters → space.
- **Theme rule**: a theme is mapped when **most of its pairs are confirmed**; in a mapped theme an unconfirmed pair is
  still mapped by position with a warning (blitz, doublet, a rewritten question) — unless the sheet question confirms
  against another question of that tour (then unmapped + warning). A theme with most pairs unconfirmed (e.g. two
  themes swapped on the site) gets no stats. Fewer than half of the sheet's questions mapped → the load fails
  («вкладка не відповідає пакету»), nothing saved.
- **No search pass** — the coverage run found no tab needing one.
- **Calibration (Phase 2, all 70 tabs × every Своя гра package)**: character bigrams separate poorly (wrong pairs up
  to 0.77, right ones down to 0.39 — any two Ukrainian texts share bigrams). Word Dice after cutting the answer part:
  right pairs ≥ 0.34 (1st percentile 0.84), the best wrong match in the same package ≤ 0.47 (99th percentile 0.31);
  every one of the 2 799 sheet questions confirms; the runner-up package never confirms more than 1.

### Display (static SSR, no new JS)

Wording avoids numeral agreement («з 21 бою» vs «з 26 боїв»): label first, numbers after.

- **Question** (`QuestionContent`, inside the answer spoiler, after authors), when `WrongCount != null`:
  «Взяли в боях: 25/26 (96%) · мінусів: 4». ЩДК line unchanged.
- **Package header**: «Результати» button + «боїв: 26» (instead of «N команд») for Своя гра.
- **Results page** `/package/{id}/results`, Своя гра branch (ЩДК branch unchanged; the source selector is reused):
  1. Summary: «Боїв: 26 · гравців: 104 · середній результат гравця: 72».
  2. **Табло**: a table — row per theme (tours that have stats), columns 10…50; cell = «25/26» + «−4»,
     background shaded by take rate, links to `/package/{id}#question-{qid}`; legend under it. Fits 360 px.
  3. Themes: Тема | взято (of 5 × battles, %) | мінусів | середній баланс теми за бій (Σ(взяли − мінуси) × номінал / бої).
- **Manage card**: «Завантажено: гравців — 104, боїв — 26»; a hint for Своя гра packages: «посилання на вкладку
  Google Таблиці з результатами кола»; platform name «Google Таблиці» and icon.
- **Agent API / MCP**: same endpoints; DTO gains `battlesCount`; descriptions mention Google Sheets tabs.

## Phases (live checklist)

Branch `feature/shvager-results` off `main`. Each phase: build → tests → review → green → commit (on Ivan's OK) → tick here.
Deep, repeated adversarial review: Phases 2–3 (untrusted input, mapping, data lifecycle). One review: the rest.

- [x] **Phase 0 — Plan doc** (this file).
- [x] **Phase 1 — Schema & domain**: `GoogleSheets` platform, `TeamResult.BattleNumber/BattleLabel/Division`,
  `QuestionStat.WrongCount`, `ResultsSource.BattlesCount`, `ExternalId` 50 → 100; migration `AddShvagerResults`.
  Integration tests (real Postgres) green with the migration.
- [x] **Phase 2 — Fetch & parse**: URL parsing (`ResultsUrlParser`), `GoogleSheetsResultsClient`, `CsvReader`,
  `ShvagerSheetParser`; anonymized fixtures (clean round, blank-value row, 3-player battles, `2` typo, final with
  playoffs, cup labels, empty final tab). **Coverage run**: an offline tool (`tools/shvager/`) lists every
  analysis-sheet tab (via `htmlview`), pairs it with a site package, scores the text match, and produces the
  package ↔ tab table for Ivan's review; it also calibrates the mapper threshold and reports, per tab: distinct
  battle labels (incl. Latin look-alikes of А/Б/В), battle sizes outside 3–4, unplayed battles, blank-A rows,
  values other than ±1, tripwire mismatches. **Production fetch check**: one anonymous CSV export from the VPS.
  *Done.* Coverage: **70 tabs → 70 packages** (60 league rounds, 8 cup rounds, finals Зима 2022 + Зима 2024), all
  questions confirmed. VPS fetch: 200 `text/csv`. The C# parser agrees with the tool's independent Python parser on
  68/70 tabs; the 2 differences are deliberate (the off-grid note, a question row without text).
  *Deviations*: `Detect(url, packageType)` — a Google Sheets link is the new platform only for Своя гра packages and
  stays «Other» for ЩДК (review finding); links with a gid in both query and fragment use the fragment (the tab on
  screen); `/spreadsheets/u/N/d/…` links accepted; spreadsheet id ≤ 80 chars so `{id}:{gid}` fits 100. Fixtures:
  8 real tabs anonymized by `tools/shvager/make_fixture.py` (refuses if a full player name appears outside row 2),
  kept byte-exact by `.gitattributes` (`-text`: Google mixes CRLF/LF/CR inside cells). Two adversarial review rounds.
- [x] **Phase 3 — Mapping, aggregation, orchestration**: `ShvagerStatsMapper`, `ShvagerStatsAggregator`,
  `PackageResultsService` (type rules, load dispatch, recompute branch, `BattlesCount`).
  Unit tests + a Postgres integration test of attach → load → reload → delete (agent API, stubbed Google).
  *Done.* `LoadSource` is now fetch (outside the lock) → build rows per game type (inside it; a Своя гра tab that
  doesn't match is stored as the load error, old data kept) → the shared write. Battle places are **not** computed
  (`Position` null, per T5). Words normalization strips every combining mark (й/ї stay whole words). Text-less
  sheet rows don't vote on their theme and map by value. Label grid: the most common gap only when ≥ 2 gaps agree,
  else the template's 5 columns (one-battle finals); the last battle ends on the grid. Empirical check (scratch
  console over the coverage cache): **70/70 tabs map cleanly onto their packages; all 5 810 tab × wrong-package
  pairings are refused.** Until Phase 4, `/package/{id}/results` renders nothing for Своя гра (the ЩДК view would
  list players by name). Two adversarial review rounds.
- [x] **Phase 4 — Public display**: question line, header, `QuestionDetail`, results-page branch (summary,
  табло, themes) + the no-player-names test.
  *Done.* `ShvagerBoardModel` (unit-tested) + `ShvagerResultsView.razor`; the page projects player rows without
  `Name`. Native tooltips with the exact counts, legend. *Deviation*: `PackageDetail` loaded results only for ЩДК —
  now for both types.
  **Board redesign (Ivan, 2026-12-14: «numbers not clear enough»).** The first board (fraction «25/26» + «−4»,
  saturated four-step ramp, text flipping between white and dark) was replaced after comparing four mockups on real
  data (current / soft tints / neutral cell + bar / TV-board look) — Ivan chose soft tints: one text color per
  theme; the cell's number is the take rate in % (the battle count is in the summary, «25 з 26» in the tooltip);
  wrong answers as «✗N» in red; **three** tint bands (≤ 33 / 34–66 / > 66 %, plus white «nobody»). Light
  `#e8f1fd/#c4dcfa/#9fc7f5`, text `#0f172a` (≥ 10:1), ✗ `#991b1b` (≥ 4.7:1); dark `#1a2b44/#1c3a63/#1f4a83`, text
  `#f1f5f9` (≥ 8:1), ✗ `#fca5a5` (≥ 4.6:1). Ordinal checks pass (monotone, gaps ≥ 0.06, single hue) except the
  palest step vs the page (< 2:1) — accepted: every cell prints its value and has a 1px border. Four bands were
  dropped because no dark ramp with four visible steps keeps a real red at 4.5:1.
  Integration test on the real app: results page, package page and question page show the battle stats and contain
  no player name. One review round.
- [x] **Phase 5 — Manage card & agent API/MCP**: texts, hint, icon/name, `battlesCount`, descriptions.
  *Done.* The «Результати» card is shown for Своя гра too (it was ЩДК-only), with the tab-link hint;
  «Google Таблиці» badge and a neutral `i-table` sprite glyph (Bootstrap Icons) instead of Google's mark.
  Review follow-ups in the parser: a battle slot without a label on the grid becomes its own battle
  («(без назви)» + warning); a title-less theme header (template text only in A) still ends the theme.
  Kept by design: every mapped question counts as played in every played battle (all themes are read in a
  Своя гра game; the sheet can't tell «not played» from «nobody pressed»); players without marks stay in the
  player count and the mean (the organizers' convention).
- [x] **Phase 6 — Docs**: `RESULTS.md` (Своя гра section), `API.md`, `SITE_SPECIFICATION.md`, `CLAUDE.md` table, tool README.
  *Done.* The tools are documented in their docstrings and `RESULTS.md` (no separate README); `ICONS.md`
  (`i-table`), `BACKLOG.md` (what's deferred), `Stats_plan.md` (pointer) updated too.
- [x] **Verify** — full build + tests; local run: import 3–4 real packages from production (`.qhub` export), attach
  their tabs, check the pages over curl (no names in HTML, табло numbers equal the sheet's C/D counts).
  *Done 2026-12-14.* Build clean; integration 139/139; unit 1657 passed + 7 pre-existing failures, unrelated
  (they fail on `main` too, locally only — CI on `main` is green). Local run: 5 production packages (262, 231, 168, 191, 169 — clean round,
  blank-value round, final with playoffs, reserve theme, cup) imported from `.qhub`, their real tabs attached
  (live Google fetch): all loaded, titles from Google's file names, the expected warnings only. All 200 board cells
  equal the sheet's own C/D counts except the two known data quirks (the `2` typo counted once as a plus; the
  doubly-credited battle counted once). Mean scores 72/54/56 equal the organizers'; 88 vs their 86 on Весна 2026
  Коло 3 (their formula gap). 0 of 428 real player names on the results, package and question pages. Board looked
  at in light, dark and at 390 px: readable, no horizontal page scroll.
- [x] **Backfill (after deploy, read-write token)**: attach the reviewed links through the agent API, check every
  source's warnings, spot-check pages.
  *Done 2026-12-15* (deployed with e0b278c). The pairing regenerated from fresh data was identical to the reviewed
  table. 70/70 sources loaded (HTTP 201, no load error, stats mapped): 6 728 player rows, 1 708 battles; warnings
  only the known sheet quirks. Live check of all 70 results pages: every one of the 2 800 board cells equals the
  sheet's own C/D counts except the 3 known data errors; no player name on any page. Package page, question lines
  and the home-page stats icon on Своя гра cards confirmed live.

## Pre-mortem

- **Misattached stats** (wrong tab, reordered themes) → structure pairing confirmed by text, search pass, fail
  below 50 % confirmed; threshold calibrated on all real tabs before backfill.
- **Google changes the export or the sheet goes private** → a clear load error; previously loaded data kept (existing
  pipeline); raw CSV stored, so a parser fix never needs a refetch.
- **The organizers change the template** → template check fails loudly instead of misreading columns.
- **Names leak** via the results page → projection without `Name` + HTML test; per-game pages stay a later, explicit decision.
- **`hasResults` blocks structural agent changesets** on every backfilled package (existing rule) → documented;
  deleting the source unblocks.
- **InMemory tests miss the execution strategy** → the Postgres integration test covers load/delete.
- **Rate limiting by Google during backfill** (~70 tabs + ~14 htmlview requests) → sequential with a pause.
- **Agent write budget** = 20/min per token → backfill attaches one every ~4 s (~5 min total).
- **Production egress**: Google may treat the VPS differently from the dev PC (consent page, captcha) → verified in
  Phase 2 before anything depends on it.
