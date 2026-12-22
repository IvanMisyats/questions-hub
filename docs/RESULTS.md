# Tournament Results & Question Statistics

How Questions Hub loads tournament results from external platforms, computes per-question
statistics, and displays them. Design history and the phased plan live in
[Stats_plan.md](Stats_plan.md) (ЩДК) and [SHVAGER_RESULTS_PLAN.md](SHVAGER_RESULTS_PLAN.md) (Своя гра).
Що?Де?Коли? packages load Rating/OpenQuiz results; Своя гра packages load Google Sheets tabs —
see [Своя гра (Google Sheets)](#своя-гра-google-sheets) for everything specific to them.

## Concepts

- **ResultsSource** — one attached link per play of a package on a platform
  (`ResultsPlatform`: `Other = 0`, `Rating = 1`, `OpenQuiz = 2`, `GoogleSheets = 3`). Rating/OpenQuiz
  (ЩДК) and GoogleSheets (Своя гра) sources are loaded into the DB; «Other» is display-only. A package may have several sources (played on
  2–3 platforms, or twice on one platform); statistics are summed over all of them.
- **TeamResult** — a team's standing within a source (name at tournament time, town, points,
  source-reported position, platform team id via `ExternalTeamId`, and `ResultsSourceId` →
  platform) plus `ResultsByQuestionJson`: a jsonb dict `QuestionId → 0|1` (Своя гра: one row per
  player, `1|-1|0` — see the Своя гра section). Key present ⇒ the team is in that question's
  denominator; `1` ⇒ correct. Shoot-out non-participants and Rating
  `?`/`X` mask positions are omitted; teams without per-question data have `null`. `Town` and
  `ExternalTeamId` are stored but the town is **not displayed** — kept for a future
  «all results of a team» page (queryable by `ExternalTeamId` + source platform). A team can't
  play the same package twice within one tournament, but the same name can recur across
  sources, so team rows are never deduplicated by name.
- **QuestionStat** — precomputed `CorrectCount`/`TotalTeams` per question (PK = `QuestionId`),
  aggregated over **all** sources. Rebuilt by full re-aggregation inside the load/delete
  transaction — never incrementally — so reloading one platform can't corrupt another's
  contribution. This precalculation keeps the package view page fast; the results page, which
  lets the user filter sources, recomputes on the fly instead (see below).

## Loading pipeline (`Infrastructure/Results/`)

> **Transactions must run inside an execution strategy.** The app enables
> `EnableRetryOnFailure` (Program.cs), so a bare `BeginTransactionAsync` throws
> `InvalidOperationException`. `LoadSource`/`DeleteSource` wrap their transaction in
> `db.Database.CreateExecutionStrategy().ExecuteAsync(...)` (same as `PackageDbImporter`) and
> clear the change tracker at the start of each attempt so a retried delegate is re-entrant.
> InMemory unit tests do **not** exercise the retrying strategy — this path needs a real-Postgres check.

`PackageResultsService.AttachSource` validates the URL (`ResultsUrlParser.Detect(url, packageType)`), rejects
duplicates and Rating/OpenQuiz links on Своя гра packages. `LoadSource` (synchronous, triggered from the manage
UI) — the ЩДК path below; the Своя гра path is in its own section:

1. Re-parses the stored URL (tokens are not stored separately — the URL is the source of truth).
2. Fetches via the platform client (named HttpClient `ResultsLoader`, 30 s timeout).
3. Maps platform answers onto package questions (`QuestionStatsMapper`).
4. In one transaction: replaces the source's `TeamResults`, updates the source
   (`LoadedAt`, `TeamsCount`, `StatsMapped`, `WarningsJson`, `RawPayload`, `DisplayUrl`),
   re-aggregates `QuestionStats`.
5. If the package has **no play dates** (`PlayedFrom` and `PlayedTo` both empty), fills them from
   the tournament (Rating `dateStart`/`dateEnd` as Kyiv dates; `PlayedTo` stays null for a one-day
   tournament). Dates already set, by hand or by an earlier source, are never changed, so with
   several tournaments the first one loaded wins. A load that fails because the results are
   embargoed or not uploaded yet fills them too (under the package lock). The editor page shows
   the filled dates after a load, and its blur-save writes each date only when it was edited
   there, so an open tab never undoes dates filled through the agent API.

`DeleteSource` takes the same per-package lock (`PackageWriteLocks`) as the mapping/write part of
`LoadSource`, and `LoadSource` re-checks that its source still exists once it holds the lock: a source
deleted during the platform fetch ends in «Джерело результатів не знайдено», not in a crash.

Any failure before the commit leaves previously loaded data intact; the error lands in
`ResultsSource.LoadError` (embargo date in `ResultsAvailableAfter`). The raw platform JSON is
persisted (`RawPayload`, jsonb) so results can be re-parsed after code changes without
re-fetching («load external results only once»); a refetch happens only on explicit «Оновити».

### Rating (rating.chgk.info)

- Official API, **anonymous** (auth exists but does not bypass the results embargo, so it is
  not used). Base URLs in `ResultsOptions` (`Results` config section).
- `GET /tournaments/{id}` → `questionQty` (per-tour counts), `hideResultsTo` (embargo),
  `dateStart`/`dateEnd` (UTC instants of organizers' local midnights — converted to Kyiv dates).
- `GET /tournaments/{id}/results?includeMasksAndControversials=1` → per team: `team.name`,
  `town`, `position` (float, ties share averaged), `questionsTotal`, `mask` — one char per
  question in play order: `0` wrong, `1` correct, `?` pending controversial, `X` removed
  question. `?`/`X` are excluded from stats denominators (with a warning for `?`).
- **Embargo**: until `hideResultsTo`, masks/positions/points are `null` (team list visible).
  Surfaced as a typed error with the date; the manager reloads after it passes.
- Accepted URL forms: `https://rating.chgk.info/tournament/{id}[/...]`,
  `https://api.rating.chgk.info/tournaments/{id}`, or a bare tournament id.

### OpenQuiz (open-quiz.com)

- **Unofficial** (no API docs; reverse-engineered from github.com/usix79/openquiz). Results are
  a static file: `GET /static/{quizId}-{resultsToken}/results.json` (`?nocache={ticks}` to skip
  the CDN). The `token` of a public results link IS the results token.
- An audience link (`app/index.html?who=aud&quiz=…&token=…`) carries a listen token instead;
  it is exchanged via the Fable.Remoting API: `POST /api/ISecurityApi/login` (body
  `[{"Token":"","Arg":{"AudUser":{"QuizId":N,"Token":"…"}}}]`) → JWT →
  `POST /api/IAudApi/getQuiz` → `RT` (results token) + `QN` (quiz name). The public results
  URL is then stored as `DisplayUrl` — the aud link itself is never displayed.
- results.json shape: `Questions[]` in play order (`Name` display string, `EOT` = last
  question of a tour) + `Teams[]` (`TeamName`, `Points` decimal, `PlaceFrom/To`, `Details` map
  keyed by **stringified compact JSON** `{"TourIdx":0,"QwIdx":0}` → `{Result}`; `Result > 0`
  correct, `null`/`0` wrong, key absent = no answer submitted). `Questions[].Score` is a
  difficulty score, **not** the correct count.
- Question classification by `Name`: `"0"` → warm-up (skipped), integer ≥ 100 → shoot-out,
  anything else (including `"8.1"` slips) → regular.

## Mapping rules (`QuestionStatsMapper`)

Positional, in two independent groups:

- **Regular**: i-th platform regular question ↔ i-th question of the package's `Regular` tours
  (tours in ЩДК display order, questions by `OrderIndex`). Count mismatch ⇒ that source loads
  **standings only** + warning — stats are never misattached (safer than best-effort).
- **Shoot-out**: mapped the same way onto `Shootout` tours when the platform provides such
  questions; degrades independently of the regular group. `NoAnswer` on a shoot-out question
  means «did not participate» (out of the denominator); on a regular question it counts as a miss.
- Warm-up questions never get stats (either side).
- Extra sanity warning when the per-tour breakdown differs between platform and package even
  though the totals match (guards against silently shifted numbering).

## UI surfaces

- **Agent API** (`/api/v1/manage/packages/{id}/results` and MCP): the same attach, synchronous load/reload, list and delete operations through `PackageResultsService`; see [API.md](API.md#tournament-results).

- **Home page** (`Home.razor` + `home-filters.js`): each package card shows a stats bar-chart icon
  (`Icon Name="bar-chart"`, tooltip «Є статистика») when the package has at least one loaded source
  (`LoadedAt != null && TeamsCount > 0` — same gate as the detail page's «Результати» button).
  The whole card links to the package page, so the icon can't be a nested `<a>`; instead it is a
  `.package-stats-link` span whose click is intercepted (`setupPackageCardClicks`, same mechanism
  as the tag badges) to navigate to the results page (`/package/{id}/results`).
  Computed as `PackageCardDto.HasResults` via an `EXISTS` on `ResultsSources` in
  `PackageListService.SearchPackages`; also surfaced in the public list API (`hasResults`). The
  card is rendered twice — server-side in the Razor and client-side in `renderPackageCard` — so
  both templates must stay in sync.
- **Package page** (`PackageDetail.razor`): header gets a primary «Результати» button
  (internal page, preferred) + secondary external icon links — a shared `PlatformIcon`
  component renders each platform's favicon (`wwwroot/images/platform-*`) or a generic
  external-link icon, linking to `DisplayUrl` in a new tab. Each icon's tooltip is the fetched
  tournament title (`ResultsSource.Title`), falling back to the platform name. Each question
  shows «Взяли: X/Y (Z%)» inside the answer spoiler after the authors (only when a stat exists).
- **Results page** (`/package/{id}/results`, `PackageResults.razor`, static SSR; same access
  gate): loaded-source platform icons (tooltip = tournament title). When a package has more than
  one loaded source, a **source selector** (checkbox per source, all checked by default) lets the
  user narrow the view. It is a GET form that `forms.js` submits on change:
  `?sources=selected&source=3&source=5`, where `sources=selected` tells "none ticked" apart from
  "all by default". The difficulty chart **and**
  the standings recompute in-memory for the selected subset (`QuestionStatsAggregator` +
  `StandingsBuilder` over the selected sources' team rows — the persisted `QuestionStat` table
  is not used here). One source → no selector. The chart comes first (server-rendered inline
  SVG, `DifficultyChart.razor` + `DifficultyChartModel`: one bar per question % correct,
  alternating tour bands, bars link to question anchors, zero-correct = red sliver), then the
  standings re-ranked by points across the selected sources (ties share «3–4», per-tour correct
  counts, «П» shoot-out column; city not shown). Use case: the same package played in two
  languages is two Rating tournaments = two distinct sources, so an editor can compare
  per-language question difficulty by toggling.
- **Training comparison** on the results page (design: [TRAINING_PLAN.md](TRAINING_PLAN.md) §6, §7, §11): when the
  signed-in user has a training of the package, and only on that user's own page. ЩДК: a summary box, the trainee row
  «Мої результати (тренування)» in the standings (`TrainingComparison`; an unfinished run re-scores each team on the
  played questions its row holds, a finished one keeps the ordinary standings and slots the trainee in by points) and
  ✓/✗ marks under the chart (`DifficultyChartModel.Build(groups, marks)`). Своя гра: statistics only — the total next
  to the mean player score over the same questions at the package's values (with several sources, or a source that played
  only a part of them, a line per source over the common questions; `ShvagerTrainingComparison`), a chip
  per played board cell and «Ваші очки» per theme (`ShvagerBoardRow.Mine`). `?mine=0` hides the row, marks and chips
  (the summary stays). The page is `no-store` for signed-in users; integration tests check that another user and an
  anonymous visitor get none of it.
- **Manage page** (`ManagePackageDetail.razor`, «Результати» card): a single URL field — the
  platform is auto-detected from the link (`ResultsUrlParser.Detect`); different URL forms of
  one tournament (…/13098, …/13098/statistics, …/13098/tours) dedupe by external id.
  Synchronous load/reload with spinner, delete with confirmation, status line and mapping
  warnings per source; failed loads expose a collapsed «Технічні деталі помилки» section
  (`ResultsSource.LoadErrorDetail`, the stored exception text). Gated by `CanEditPackage`
  (owner/admin).

## Debugging

- `ResultsSources.RawPayload` (jsonb) holds the exact platform response of the last successful
  load — re-parse offline instead of re-fetching.
- `WarningsJson` — user-facing mapping/load warnings shown on the manage page.
- Unit-test fixtures under `QuestionsHub.UnitTests/TestData/Results/` are real captures
  (Rating tournament 13097; OpenQuiz quizzes 25795 incl. shoot-out, 26130 incl. warm-up) —
  golden values in the tests were cross-checked against the live sites.
- Reproduce a load in a test via `FakeResultsHandler` (routes URL substrings to fixture bodies).

## Risks & limits

- OpenQuiz is unofficial: a redeploy may change the URL scheme. The loader is isolated in
  `OpenQuizResultsClient`; failures never destroy loaded data.
- Positional mapping trusts play order; the per-tour warning is the tripwire. When in doubt the
  manager sees a warning and stats are simply absent, never wrong.
- Question edits after a load: stats stay attached to the `QuestionId` (renumbering keeps stats
  with the question); deleting a question cascades its stat; a reload re-maps against the
  current structure.
- No rate limiting observed on either platform; loads are manual and 1–3 requests each.

## Своя гра (Google Sheets)

`ResultsPlatform.GoogleSheets` (3), for Своя гра packages only. Two kinds of tab are read, both with question cards in
rows and players in columns grouped by battle:

- the **«Швагер-ліга» template** («Аналіз кількості взятих»: one public spreadsheet per season, one tab per round +
  «Фінал»), unchanged since 2021, recognized by «кільк. плюсів» in C1. Research, calibration and decisions:
  [SHVAGER_RESULTS_PLAN.md](SHVAGER_RESULTS_PLAN.md);
- **any other grid of that shape**, whose layout is detected from its content. Decisions, calibration and the exact
  detection rules: [SHVAGER_SHEETS_PLAN.md](SHVAGER_SHEETS_PLAN.md).

Tables of another shape (players in rows, no question texts) are refused with a message.

- **Link = one tab**: `docs.google.com/spreadsheets/d/{id}/…` with `gid` (fragment preferred over query; `/u/N/`
  accepted; published-to-web links rejected). The gid is **required** — gids differ per document and gid 0 isn't
  the first tab. `ExternalId` = `{id}:{gid}`. `ResultsUrlParser.Detect(url, packageType)`: a Sheets link is the
  loadable platform only for Своя гра; for ЩДК it stays «Other». Rating/OpenQuiz links are refused on Своя гра.
- **Fetch** (`GoogleSheetsResultsClient`): `…/export?format=csv&gid=…` (anonymous, ~45 KB), URL rebuilt from the
  validated id/gid, 5 MB cap, a 200 `text/html` answer = private sheet. Title from `Content-Disposition`
  («ШЛ26О Результати і пакет - Коло 5»). `RawPayload` = the CSV as a JSON string.
- **Parse** (`CsvReader` + `ShvagerSheetLayout` + `ShvagerSheetParser`): marks `1`/`-1`/blank, players = names or
  columns with marks, unplayed battle slots (no marks) dropped. Formula cells are never trusted except as a tripwire
  warning (computed totals vs the sheet's own).
  - *League template*: battles from row 1 labels on a 5-column grid (an off-grid cell is a note), question rows by value
    in A / «NN.» prefix / numeric count columns C–D; tripwire «Ʃ всего».
  - *Other grids*: the text column, the names row, optional «Плюс»/«Мінус» columns and the battle borders are found from
    the cells; a battle has 2–5 players. A label is stored only when it starts with a battle word («Бій 3», «Фінал»),
    since some tabs have names there. Tripwire: marks per question vs the count columns.
- **Map** (`ShvagerStatsMapper`), by word-set Dice on the question part of the text: themes first (≥ 2 shared questions
  at ≥ 0.5, the best total wins), then the questions inside a paired theme (≥ 0.5), one-to-one. So a tab may have another
  theme order, other values, extra questions, or cover a part of the package. A question whose text isn't found gets no
  statistics. Only the league template, where the sheet and the package are one edition, also accepts a weak match
  (≥ 0.3) at the same value and attaches a rewritten question by its value. Fewer than half of the tab's themes paired →
  the load fails («Вкладка не відповідає пакету») and old data stays. One warning line per kind.
- **Store**: one `TeamResult` per player of a played battle — `Points` = ІО (all the tab's questions),
  `BattleNumber`/`BattleLabel`/`Division` (А, Б1…В3, 2021's Г, Фінал, Плей-оф; null for cups),
  `ResultsByQuestionJson` = QuestionId → `1`/`-1`/`0` for every mapped question. Names are stored for a future
  per-game view and **never shown** on public pages. `ResultsSource.BattlesCount`; `TeamsCount` = players.
- **Aggregate** (`ShvagerStatsAggregator`, per (source, battle)): `QuestionStat.CorrectCount` = battles where it was
  taken, `TotalTeams` = battles that played it, `WrongCount` = wrong answers. Two pluses in one battle count once.
- **Display**: «Взяли в боях: 25/26 (96%) · мінусів: 4» in the answer spoiler; header «боїв: N»; results page =
  summary (battles, players, mean player score = the league's «складність», over every listed player like the
  organizers' sheet) + the board (`ShvagerBoardModel`, themes × 10…50 shaded by take rate) + a themes table. The
  page projects player rows without `Name`; an integration test asserts no name on any public page.
- **Several sources** (two leagues with their own editions of a round, a tab per round of one package): the board sums
  them, and a cell that fewer battles played than the fullest one prints «боїв: N». The mean player score is given per
  source (`ShvagerSourceSummary`), never over all: they played different questions at different values.
- **Tools** (`tools/shvager/`): `sheet_coverage.py` (league sheets only) pairs every tab of every season with a site package by text
  (read-only; caches in `%TEMP%/qh-shvager-cache`) — the basis of the backfill; `make_fixture.py` anonymizes a
  captured tab into a test fixture (refuses if a player's full name appears outside the names row; `--names-row` and
  `--first-column` for other grids).
- **Fixtures**: `TestData/Results/shvager_*.csv` are real tabs with players renamed «Гравець N», byte-exact
  (`.gitattributes` `-text`). Golden values come from the Python parser, an independent implementation.

## Deferred

Public API exposure of stats, `.qhub` export of results, per-question team list UI (data already stored),
auto-polling embargoed tournaments. Своя гра: per-game results with player names (data stored, display only),
the per-league (А/Б/В) split, season standings, tables of another shape (see
[RESULTS_UPLOAD_PLAN.md](RESULTS_UPLOAD_PLAN.md)). For any platform: an editable source title, a warning when a reload
brings fewer questions than before, dropping a source whose first load failed.
