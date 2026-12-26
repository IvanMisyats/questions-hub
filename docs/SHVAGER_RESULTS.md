# Своя гра results

Reference for the results and statistics of Своя гра packages: what can be loaded, how to attach it, how the loader reads a
table and pairs it with the package, what each warning means, and how to extend it.

- What is common to all platforms (sources, transactions, locks, re-aggregation): [RESULTS.md](RESULTS.md).
- The «Швагер-ліга» sheets themselves (where they are, their template and its quirks): [SHVAGER_RESULTS_PLAN.md](SHVAGER_RESULTS_PLAN.md).
- API and MCP contract: [API.md](API.md) → "Tournament results".

## What it does

A results **source** is one tab of a public Google Sheet, attached to a package by its link. The site downloads the tab, finds
its questions in the package by text and stores every player's marks. Then it shows:

- «Взяли в боях: 25/26 (96%) · мінусів: 4» in every question's answer spoiler;
- the results page `/package/{id}/results`: battles, players and the mean player score, the board (themes × 10…50 shaded by
  how often each question was taken) and a table per theme;
- the user's own training next to the players' mean ([TRAINING_PLAN.md](TRAINING_PLAN.md)).

A package may have several sources: two leagues with their own editions of a round, or a tab per round. Statistics are summed
over them. Player names are stored but **never shown**.

## Which tables can be loaded

One tab = one source. The tab must be a grid with

- a **row per question**, with the whole question card in one cell («20. Текст… Відповідь: …»);
- a **column per player**, players grouped into **battles** of 2–4, the battle's name above its first player;
- marks `1` (right), `-1` (wrong), blank (no answer).

Two kinds are recognized: the **«Швагер-ліга» template** («Аналіз кількості взятих», the same since 2021) and **any other grid
of that shape**, whose layout is detected from the cells. The theme order, the values, the number of themes and extra questions
may differ from the package's.

Not loadable: standings and statistics tabs (players in rows, no question texts), private sheets, «Опублікувати в Інтернеті»
links. Such a table is refused with a message. An attached link to another site is only displayed.

## Attaching a table

1. **Open the sheet and list its tabs.** Each league and each round is its own tab, and each needs its own link.
   Skip statistics, standings and rating tabs.
2. **Copy the link with the tab open**: `https://docs.google.com/spreadsheets/d/{id}/edit#gid={tab}`. The `gid` is required: it
   differs per document, and gid 0 isn't always the first tab. When the fragment and the query disagree, the fragment wins.
3. **Finish the package's structure first.** Any attached source, a failed one included, blocks structural changes (add,
   delete or move a question or theme), by the agent API and in the editor. Field edits stay allowed.
4. **Attach**: the «Результати» card of the package editor, `POST /api/v1/manage/packages/{id}/results` or the MCP tool
   `attach_results_source`. It loads before it answers.
5. **Check the source**: `loadError` is null, `statsMapped` is true, `teamsCount` (players) and `battlesCount` match the tab,
   and every line of `warnings` has an explanation (see "Messages").
6. A wrong tab: delete the source. A corrected sheet: «Оновити» / `reload_results_source`. A failed reload keeps the old data.

A sheet has no dates, so unlike a Rating tournament it doesn't fill the package's play dates.

## Pipeline

| Stage | Class (`Infrastructure/Results/`) | Result |
|---|---|---|
| Link | `ResultsUrlParser` | `ResultsPlatform.GoogleSheets`, `ExternalId` = `{id}:{gid}`. On a ЩДК package a Sheets link is «Other»; Rating and OpenQuiz links are refused on Своя гра |
| Download | `GoogleSheets/GoogleSheetsResultsClient` | `…/export?format=csv&gid=…`, anonymous, URL rebuilt from the validated ids, 5 MB cap. A 200 `text/html` answer is a private sheet. The title comes from `Content-Disposition` |
| CSV | `GoogleSheets/CsvReader` | rows of cells; at most 2000 rows, 500 columns, 20 000 characters in a cell |
| Layout | `GoogleSheets/ShvagerSheetLayout` | which rows and columns hold what |
| Parsing | `GoogleSheets/ShvagerSheetParser` | `ShvagerSheet`: themes → questions with marks, battles, players, warnings |
| Pairing | `GoogleSheets/ShvagerStatsMapper` | a package question id for every sheet question, or none; warnings |
| Storage | `PackageResultsService` | `TeamResult` rows, then the package's `QuestionStats` again from all sources |
| Counting | `ShvagerStatsAggregator` | per question: battles that took it, battles that played it, wrong answers |
| Page | `PackageResults.razor`, `ShvagerResultsView.razor`, `ShvagerBoardModel`, `ShvagerSourceSummary` | summary, board, themes table |
| Training | `../Training/ShvagerTrainingComparison` | the user's total next to the players' mean |

The sheet is untrusted input: sizes are capped, at most 300 words of a text are compared, and formula cells are used only as a
cross-check.

## Layout detection

**«Швагер-ліга» template**, recognized by «кільк. плюсів» in C1. Fixed layout: battle labels in row 1, names in row 2; value,
text and the two counts in columns A–D; battles from column F, five columns apart unless the labels show another step. «Ʃ» rows
are skipped, and the last «Ʃ всего» row is the cross-check.

**Any other grid**, in this order:

1. *Text column*: of the first 4 columns, the one with the most cells «10.»…«50.» (or «10)»). Fewer than 5 → refused.
2. *Names row*: the nearest row above the first question with 2 or more text cells to the right of the text column, not counting
   «Плюс»/«Мінус». None → refused.
3. *Count columns*: «плюс» / «мінус» in the names row or the row above it, within 3 columns after the text column. Optional.
4. *Label row*: the row above the names row. Battles start after the text and count columns.
5. *Battles*: every battle label starts one, up to the next label. A gap of several whole common gaps hides battles without a
   label. The last battle is as wide as the common gap (the smaller of equally common ones). When no cell of the row is a battle
   label, its cells still mark the borders, as a regular grid. With one label or none it is one battle up to the last named
   column. Named columns outside the battles are skipped with a warning; when they are the majority, the tab is refused.
6. The fullest battle must have 2–5 players, otherwise the borders were not found → refused. Five give a warning: a heading in a
   spacer column looks like a player.

**Battle label** in a detected layout: «Бій», «Б» + a number, «Фінал», «Малий фінал», «Півфінал», «Чвертьфінал», «Ліга», «Група»,
«Стик… бій», «Матч» or «Гра» (whole words, any case) at the start of the cell. Only that part is stored («Бій 3: Ім'я» → «Бій 3»).

**Rows** of a detected layout: a question has the «NN.» prefix, or numeric counts, or a line «Відповідь:» in its card. Any other
non-empty text is a theme header, and so is a row starting with «Тема». A theme without a header starts after five questions or
when the values start over. A question without a value takes the next one of its theme. The column left of the text is ignored:
it may hold «8.30» (theme 8, value 30), which Sheets also turns into dates.

**Players** are the named columns, plus unnamed columns with marks. A battle without any mark was not played and is dropped.

## Pairing with the package

By the words of the question text: 3+ letters, lowercase, without stress marks, brackets, the «NN.» prefix and everything from the
first «Відповідь:»/«Залік:»/«Форма:»/… line. The score is the Dice coefficient of the two word sets (0…1).

1. Every sheet theme is compared with every theme of the package. They may be the same when they share **at least 2 questions
   scoring ≥ 0.5** (one is enough when either has a single question with text).
2. Themes are paired one-to-one, the best sum of scores first; equal sums prefer the same position, then the order.
3. Inside a paired theme, questions scoring **≥ 0.5** are paired one-to-one, best first. The value doesn't matter: a question played
   at another value is the same question, shown at the package's value.
4. **Only in the «Швагер-ліга» template**, where the sheet and the package are one edition, the value helps:
   - a pair at the same value needs only **≥ 0.3**;
   - a question left over (rewritten, or a row without text) is attached by its value, with a warning, when most of its theme is
     paired by text, all those pairs have equal values, the package question is still free, and the text doesn't match another
     question of the theme.
5. A question whose text isn't found gets **no statistics**.
6. Fewer than half of the sheet's themes paired → the load fails and the old data stays.

## Messages

The texts are in Ukrainian, for the package's manager. A complete match of a clean tab gives no warning.

**Refusals** (`loadError`; the source stays attached without data, or with its previous data):

| Message starts with | Meaning → what to do |
|---|---|
| «Таблиця недоступна» | the sheet is private → its owner opens it to anyone with the link |
| «Таблицю або вкладку не знайдено» | wrong id or gid → copy the link again |
| «Вкладка має інший формат» | no question cards or no names row: a statistics tab or a table of another shape → another tab, or not loadable |
| «Не вдалося визначити межі боїв» | labels don't stand above the first player of each battle → fix the sheet (or a copy of it) |
| «Результати на цій вкладці ще не заповнено» | no marks yet → reload later |
| «Вкладка не відповідає пакету» | another round's tab or another package → check the link |

A link without `gid`, a published-to-web link and a duplicate are refused when attaching (422) and leave no source.

**Warnings about the package**:

| Message starts with | Meaning → what to do |
|---|---|
| «Тем таблиці, яких немає в пакеті» | with their order numbers. Normal when the tab covers more than the package; otherwise compare those themes |
| «Запитань таблиці, яких немає в пакеті» | theme number: values. A replaced or strongly reworded question; normal for another league's edition |
| «Запитань, текст яких відрізняється від пакета» | attached by value (template only) → check that they are the same questions |
| «Запитань з іншим номіналом» | the same questions at other values. Informational |

**Warnings about the table**. Harmless in small numbers: marks in theme headers, text instead of a mark, notes among the battle
labels, battles without a label, two right answers in one battle (it counts once). **Check the tab when you see**:

- «Кількість плюсів і мінусів у N з M…» or «Суми очок N з M…»: our count differs from the sheet's own. A few rows are usually the
  sheet's formulas; over half ends with «можливо, стовпці прочитано неправильно» and means it;
- «Боїв, де гравців більше ніж 4»: a heading was probably taken for a player;
- «Тем, у яких запитань не 5»: a theme header or a question row was misread;
- «Стовпців із підписами поза боями»: somebody's column was left out.

A tab without «Плюс»/«Мінус» columns has no cross-check: compare the numbers of players and battles with the tab by eye.

## Storage

- `ResultsSource`: `TeamsCount` = players, `BattlesCount` = played battles, `RawPayload` = the CSV as a JSON string.
- `TeamResult`, one per player of a played battle:
  - `Points`: over everything the tab has, at the tab's own values;
  - `BattleNumber`, `BattleLabel`; `Division` (А, Б1…В3, Г, Фінал, Плей-оф) comes from the label, null when unknown;
  - `ResultsByQuestionJson`: QuestionId → `1` / `-1` / `0`, with a key for **every** mapped question.
- `QuestionStat`: `CorrectCount` = battles where it was taken, `TotalTeams` = battles that played it, `WrongCount` = wrong answers.
  A battle is identified by (source, battle number).

**Names never leave `TeamResult.Name`.** The page reads a projection without it, and an integration test asserts that no public page
has a name. In some finals the names stand in the row where other tabs have battle labels, so in a detected layout anything
that isn't a battle label is stored as «(без назви)», and warnings count such cells instead of quoting them. Keep it so in
every new message.

## Results page

- **Summary**: one source → battles, players, mean score (what the league calls «складність»). Several → battles and players in
  total, then a line per source with its own mean.
- **Board cell**: percentage of battles that took the question, «✗N» wrong answers. A cell played by fewer battles than the
  fullest cell of the board also prints «боїв: N», explained in the legend.
- **Stages**: in a package divided into stages (етапи) a row with the stage name precedes its first theme that has statistics,
  in both tables.
- **Training box**: the user's total next to the players' mean over the questions the user played, at the package's values. This
  form takes one source that has all of those questions; on a finished run the mean must also equal the one in the summary, so that
  one label never carries two numbers. Otherwise there is a line per source over the common questions: «за 39 спільними
  запитаннями: ви 210, гравець у середньому 120». A source without a common question has no line. A finished
  run gets the lines too when the package has a playable spare theme that the sheet doesn't: its total isn't comparable.

## Why it works this way

- **One reader with a detected layout**, not a parser per tournament: a new tournament with a similar grid needs no code. Having an
  agent convert each table to JSON would handle any shape, but «Оновити» couldn't refetch it and every table would need an
  agent. ЩДК tables, which come in any shape, are loaded that way: [RESULTS_UPLOAD.md](RESULTS_UPLOAD.md).
- **The league template keeps a fixed layout**: all its tabs are the same, so nothing has to be guessed.
- **Text, not position or value**: editions of one round share only a part of the questions and move most of them to another value.
- **A missing number is better than a wrong one**: in the other grids a left-over question with a free package question of the same
  value was always a different question, even where the theme's other four pairs agreed in text and value.
- **Refusal by themes, not by questions**: another edition of a round shares about 60 % of the questions, too close to half, but
  2–4 in every theme.
- **The package's value is shown** for a question played at another one: storing the sheet's value per question would be a schema
  change for a footnote.
- **The mean is per source**: sources played different questions at different values, so one mean over them says nothing.
- **«боїв: N» compares with the fullest cell**, not with the total: in a package made of several rounds every cell has a part of
  the total.
- **Every mapped question counts as played in every played battle**: a battle often leaves 1–3 themes without a mark, spread evenly
  over the theme numbers, so nobody pressed the button rather than the theme wasn't played.

### Where the thresholds come from

Measured on all the league's tabs and about thirty tabs of other tournaments, each against every Своя гра package of the site:
every tab pairs with its own package and with no other.

- **0.5**: outside the league the weakest right pair scores 0.52 (the same fact asked in other words), the next one 0.61. Just
  below: a reworded question at 0.48, left without statistics, and another question about the same fact at 0.32.
- **2 shared questions**: at 0.3 foreign themes often share one question and sometimes two; at 0.5 none shares two.
- **0.3 in the template**: its right pairs start at 0.34, always at the same position and value.

Before changing a threshold, repeat the measurement with the C# mapper itself, negative pairs included
([LOCAL_DEV.md](LOCAL_DEV.md) → "Running app code over real data offline"). A reimplementation in another language splits words
differently and gives other scores.

## Extending and debugging

- **A tab is refused or read wrongly**: download `…/export?format=csv&gid=…` and run `ShvagerSheetParser.Parse` on it from a scratch
  console project. It prints nothing by itself: look at `Themes`, `Battles` and `Warnings`. After a load the same CSV is in
  `ResultsSource.RawPayload`.
- **A new grid of the same shape**: extend the detection in `ShvagerSheetLayout`, never the template's branch. Then check that all the
  league tabs still give the same ids and that every tab is still refused by foreign packages.
- **A new battle word**: `BattleLabelPattern` in `ShvagerSheetLayout`. It must not match the beginning of a surname.
- **Fixtures** (`QuestionsHub.UnitTests/TestData/Results/shvager_*.csv`) are real tabs with the players renamed «Гравець N»,
  byte-exact (`.gitattributes` `-text`). Make one with `tools/shvager/make_fixture.py`; it refuses when a full name is left outside
  the names row. Never commit a real name, nor the questions of an unpublished package. Take the expected numbers from
  the sheet or an independent count, not from the parser's own output.
- **Tests**: `ShvagerSheetParserTests` (template), `ShvagerGridParserTests` (other grids), `ShvagerStatsMapperTests`,
  `ShvagerStatsAggregatorTests`, `ShvagerBoardModelTests`, `ShvagerTrainingComparisonTests`; in the running app
  `ShvagerResultsPostgresTests` and `TrainingResultsTests`.
- **League coverage**: `tools/shvager/sheet_coverage.py` pairs every tab of every season with a site package (read-only, league
  sheets only).

## Known limitations

- A theme of another edition that shares only one question gets no statistics.
- After an edit of a question's text its statistics stay, but a reload pairs again and may lose a rewritten question, with a
  warning.
- Sources with the same title can't be told apart in the summary, and titles can't be edited.
- No results per battle with names, no split by league inside one tab, no season standings; see [BACKLOG.md](BACKLOG.md).
