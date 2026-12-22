# Своя гра results from other tournaments' sheets

Design record: how the Своя гра results loader reads Google Sheets of any tournament that uses a similar grid, not only the
«Швагер-ліга» template. What the site does with the results: [RESULTS.md](RESULTS.md#своя-гра-google-sheets). The league
template itself: [SHVAGER_RESULTS_PLAN.md](SHVAGER_RESULTS_PLAN.md).

## Scope

- One reader that finds the layout of a tab from its content: the «Швагер-ліга» template, and grids with battles in columns
  and whole question cards in rows.
- Pairing with the package by text: the sheet may have another theme order, other values for the same questions, questions
  the package doesn't have, and may cover only a part of the package.
- Several sources per package that played different sets of questions (two leagues with their own editions of a round, a tab
  per round of one package), shown without misleading numbers.

Not covered: tables of another shape (players in rows, no question texts) are refused with a message. A canonical JSON for
them ([RESULTS_UPLOAD_PLAN.md](RESULTS_UPLOAD_PLAN.md)) doesn't take Своя гра yet.

## Decisions

| # | Decision | Reason; alternatives dropped |
|---|---|---|
| D1 | **One reader with a detected layout**, not a parser per tournament. The layout (which rows and columns hold what) is found first; the rest of the reading code is shared. | A new tournament with a similar grid needs no code. Dropped: a parser per format (grows with every tournament); an agent converting every table to JSON (works for anything, but «Оновити» can't refetch, and each table needs an agent). |
| D2 | **The «Швагер-ліга» template keeps a fixed layout**, recognized by «кільк. плюсів» in C1, which every league tab has. A bare «Плюс» there belongs to the other grids. | The league's tabs need no guessing; detection by content is only for the rest. |
| D3 | **A source is one tab.** | The source selector already separates leagues, and attach, reload and delete need nothing new. |
| D4 | **Pairing by text; themes first, then questions inside the paired theme.** Position and value support a weak match only in the «Швагер-ліга» template. | Editions of one round share only a part of the questions and move most of them to another value. See «Calibration». |
| D5 | **A question whose text isn't found in the package gets no statistics**; the manager sees which ones. Attaching by value stays only in the league template, where the sheet and the package are one edition. | Never attach statistics to the wrong question. In the calibration tabs every left-over question with a free package question of the same value was a different question, even where the theme's other four pairs agreed in text and value. |
| D6 | **A question played at another value is the same question**, shown at the package's value. | The manager gets one line with the count. Dropped: storing the sheet's value per question (a schema change for a footnote). |
| D7 | **All sources are shown together by default.** A cell played by fewer battles than the fullest cell of the board prints its battle count. | Percentages of 8 and 29 battles must not look alike. Compared with the fullest cell, not with the total: in a package made of several rounds every cell has a part of the total. |
| D8 | **The mean player score is per source** when more than one source is shown. | Sources played different questions at different values, so one mean over them means nothing. |
| D9 | **Every mapped question counts as played in every played battle.** | A battle often leaves 1–3 themes without a mark, spread evenly over the theme numbers: nobody pressed, rather than not played. |
| D10 | **Names never leave `TeamResult.Name`**: in a detected layout only a label from a fixed list of battle words is stored, anything else becomes «(без назви)»; warnings count cells and give theme numbers instead of quoting them. Labels of the league template are stored whole (cups have «А1»). | In some finals the names stand in the first row, where other tabs have the battle labels. |

## Calibration

The mapping rules were run over all the league's tabs and about thirty tabs of other tournaments, each against every Своя гра
package of the site (word-set Dice as in `ShvagerStatsMapper`). Every tab pairs with its own package and with no other.

- **Threshold 0.5.** Outside the league the weakest right pair scores 0.52 (the same fact asked in other words), the next one
  0.61. The closest pairs below: a reworded question at 0.48, left without statistics, and another question about the same
  fact at 0.32.
- **Two shared questions per theme.** At 0.3, foreign themes often share one question and sometimes two (0.44 + 0.39); at 0.5
  none shares two.
- **0.3 at the same value, in the league template only.** Its right pairs start at 0.34, always at the same position and value.
- **Refusal below half of the themes, not of the questions.** Another edition of a round shares about 60 % of the questions,
  2–4 in every theme: too close to half for questions, clear for themes.

Measure with the C# mapper itself: a reimplementation of the word split in another language gave other scores.

## Contracts

### Layout (`ShvagerSheetLayout`)

- **League template**: names in row 2, battle labels in row 1; values, texts and counts in columns A–D; battles from column F
  in steps of five columns when the labels don't tell; «Ʃ» rows skipped, «Ʃ всего» as the tripwire.
- **Detected**, in this order:
  1. *Text column*: of the first 4 columns, the one with the most cells «10.»…«50.» (or «10)»); at least 5, otherwise the
     tab is refused.
  2. *Names row*: the nearest row above the first question with 2 or more text cells to the right of the text column, not
     counting «Плюс»/«Мінус». None → refused.
  3. *Count columns*: «плюс» / «мінус» in the names row or the row above it, within 3 columns after the text column. Optional.
  4. *Label row*: the row above the names row. Battles start after the text and count columns.
  5. *Battles*: every battle label starts one, up to the next label. A gap of several whole common gaps hides battles without
     a label; the last battle is as wide as the common gap (the smaller of equally common ones). When no cell of the label
     row is a battle label, its cells still mark the borders, as a regular grid. With one label or none: one battle up to the
     last named column. Named columns outside the battles are skipped with a warning; when they are the majority, the tab is
     refused.
  6. The fullest battle must have 2–5 players, otherwise the borders were not found → refused. Five give a warning: a heading
     in a spacer column looks like a player.
- **Rows**: a question has the «NN.» prefix, or numeric counts, or a line «Відповідь:» in its card; any other non-empty text is
  a theme header, and so is a row starting with «Тема». A theme without a header starts after five questions or when the
  values start over. Themes with another number of questions than five give a warning. A question without a value takes the
  next one of its theme. The column left of the text is ignored: it may hold «8.30» (theme 8, value 30), which Sheets also
  turns into dates.
- **Tripwire**: marks summed per question against the count columns → one warning with the number of rows that differ; over
  half → «можливо, стовпці прочитано неправильно». A tab without count columns has none: the manager checks the numbers of
  players and battles.
- **Battle labels** of a detected layout: only the battle part of the cell is stored («Бій 3: Ім'я» → «Бій 3»). It starts with
  «Бій», «Б» + a number, «Фінал», «Малий фінал», «Півфінал», «Чвертьфінал», «Ліга», «Група», «Стик… бій», «Матч» or «Гра» (whole
  words, any case).

### Mapping (`ShvagerStatsMapper`)

1. Every sheet theme × every tour: one-to-one question pairs, best Dice first. A theme pair is a candidate with **at least
   2 pairs ≥ 0.5** (one is enough when the sheet theme or the tour has a single question with text).
2. Candidates are taken by the sum of their scores, one-to-one; equal sums prefer the same position, then the order.
3. Inside a paired theme a question pair counts when Dice ≥ **0.5**; in the league template also when ≥ **0.3** with the same
   value on both sides. One-to-one, best first.
4. In the league template only: a question left over (rewritten, or a row without text) is attached by its value, with a
   warning, when most of its theme is paired by text, all those pairs have equal values, the package question is still free,
   and the text doesn't match another question of the theme.
5. Fewer than half of the sheet's themes paired → `ResultsLoadException`, old data stays.
6. Warnings, one line per kind: themes not in the package (their order numbers), questions not in the package and questions
   attached by value (theme number: values), questions with another value (count). A full match gives none.

At most 300 words of a text are compared, a bound for hostile cells.

### Storage

`TeamResult` per player (`Points` from the sheet's own values over everything played), `ResultsByQuestionJson` with a key per
mapped question, `BattlesCount`, the CSV in `RawPayload`.

### Results page

- **Board cell**: when `Battles` < the board's largest `Battles`, a third line «боїв: 8», explained in the legend.
- **Summary**: one source → battles, players, mean score. More → battles and players in total, then a line per source with its
  own mean score.
- **Training box**: the user's total next to the players' mean over the questions the user played, at the package's values.
  It takes one source that has all of those questions; on a finished run also only when that mean is the one printed in the
  summary, so one label never carries two numbers. Otherwise a line per source over the common questions: «за 39 спільними
  запитаннями: ви 210, гравець у середньому 120». A source with no common question has no line. A finished run of a package
  with a playable spare theme that the sheet doesn't have gets the line too: its total isn't comparable.
- The rows come from a projection without `Name`.

## Known limitations

- A theme of another edition that shares only one question gets no statistics: a missing number is better than a wrong one.
- After an edit of a package text the statistics stay with the question, but a reload pairs again and may lose a rewritten
  question, with a warning.
- Sources with the same title can't be told apart in the summary; titles can't be edited (see [BACKLOG.md](BACKLOG.md)).
