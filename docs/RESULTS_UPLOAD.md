# Uploaded results

Reference for ЩДК results uploaded as JSON: what can be uploaded, how to do it, how the site checks, stores and shows a table,
what each message means, and why it works this way.

- What is common to all platforms (sources, transactions, locks, statistics): [RESULTS.md](RESULTS.md).
- **The format `qh-results/1`**, field by field, and the endpoints: [API.md](API.md#uploading-results). That section is also what an
  agent gets from `get_api_reference`, so the field table lives only there.

## What it does

Results of local tournaments come in arbitrary formats: a season table in a Word file, an HTML table on a club site (sometimes
only an archive copy), a spreadsheet. The user's agent reads the source offline, converts it to one canonical JSON and uploads
it through the agent API or MCP. The site validates the JSON, stores it and shows it like any loaded source.

- ЩДК packages only (`PackageType.Www`).
- A table holds each team's name and points; optionally the source's place, a tie-break value, sums per tour, and answers per
  question.
- **One upload is one standings table.** Two leagues that played the same questions are two uploads on one package.
- With answers, the questions get statistics («Взяли: X/Y (Z%)») like those of a Rating tournament; without them the table is
  standings only.
- The editor's card shows, reloads and deletes uploads. Uploading and replacing is for agents only.

There are no parsers for concrete formats, on the site or in this repo.

## Uploading a table

1. **Finish the package's structure first.** Any attached source blocks structural changesets of the agent API, and tour sums
   and answers are matched to the package by position.
2. **Convert** each standings table to its own JSON. The title names the tournament **and** the standings («…, перша ліга»,
   «…, загальний залік»): visitors choose a table by it. Leave captains and players out.
3. **Show the mapping to the user** (package, which column became what, the first rows) and wait for an OK. Standings alone
   can't reveal that they belong to another package: this is the check.
4. **Upload**: `POST /api/v1/manage/packages/{id}/results/upload` or the MCP tool `upload_results`. After a lost response, list
   the sources before repeating: the upload may be there.
5. **Read `warnings`** (see "Messages"). They usually mean a shifted or misread column. Fix the JSON and send it with `PUT
   …/{sourceId}/upload` / `replace_uploaded_results`.
6. **Keep the JSON.** The site doesn't give it back, and a deleted upload returns only by uploading it again.

After the package's tours or questions change, «Оновити» / `reload_results_source` maps the stored JSON onto the package as it is
now.

## Pipeline

| Stage | Class | Result |
|---|---|---|
| Endpoint | `ManageResultsController`, `AgentMcpTools` | the body as a raw `JsonElement`: the default model binding would ignore unknown properties. `DeclareResultsAsObject` tells MCP clients that `results` is an object |
| Access | `AgentResultsService` | the same scope, package list and write budget as attaching a link; a source that isn't an upload is 404 for a replacement |
| Parsing | `UploadedResultsParser` (no database) | `PlatformResults`, or `ResultsLoadException` with the path of the problem |
| Mapping | `PackageResultsService.BuildUploadedResults` | answers through `QuestionStatsMapper`, exactly like a platform's; tour sums kept only when they fit the package's tours |
| Write | `PackageResultsService.MapAndSave` | shared by all platforms: rows, source, empty play dates and the package's statistics in one transaction |

`UploadSource` creates a source, `ReplaceUpload` puts a new JSON into the same source (links to it stay valid), and `LoadSource` of
an upload parses the stored JSON again.

What must hold:

- A refused JSON changes nothing. A failed save of a replacement or a reload keeps the old rows, statistics and JSON.
- **The JSON is the whole truth**: a replacement without a link, a tie-break label or a provenance clears the old one. For the
  other platforms a missing title or link keeps the previous value.
- **The package lock is held from the title check to the write.** It keeps two simultaneous uploads from getting one title, and
  the package's layout from changing under the mapping. `PackageWriteLocks` isn't re-entrant: never call `LoadSource` while
  holding the lock.
- **A reload reads the stored JSON under the lock.** Read earlier, it could overwrite a replacement committed meanwhile.
- After the source row is inserted, an upload can't be cancelled: a client that disconnects must not leave a source without rows.
- The write creates each `TeamResult` field by field inside a retried delegate (`EnableRetryOnFailure`): a new field has to be added
  there too, or it is lost silently. In-memory tests don't run the retry strategy, the Postgres tests do.
- Without `questions` the mapper isn't called: it would warn that 0 questions don't match the package.
- `playDatesFilled` in the response tells the agent that the package itself changed (its `version` too). It is true for any
  platform's load that filled the empty dates, and always false in a list.

## Messages

**Refusals** (422, nothing is stored). A problem in the JSON is reported in English and starts with its path:
`teams[3].points: must be a number from 0 to 1000`. The others:

| Message | Meaning → what to do |
|---|---|
| «Результати з такою назвою вже завантажено — замініть їх.» | another upload of the package has this title → replace it, or name the standings in the title |
| «Завантажити таблицю результатів можна лише до пакета «Що?Де?Коли?».» | a Своя гра package |
| «Це джерело вже додано до пакету.» | when attaching a link that an upload cites as its `sourceUrl` → delete the upload first |

**A failed reload** (`loadError`, the old rows stay): «Збережені результати не відповідають формату — замініть їх.» plus the path.
The format's rules became stricter than the stored JSON, which must not happen (see "Why it works this way").

**Warnings** (stored, shown on the editor's card and returned to the agent). One line per kind, naming at most 5 teams and
then «та ще N». The JSON's own `notes` are shown among them.

| Message starts with | Effect; when it isn't checked |
|---|---|
| «Кількість сум за турами не збігається з кількістю основних турів у пакеті» | no team's tour sums are stored. Often a table of another package, or a column of totals taken for a tour |
| «Сума за турами не збігається із загальною кількістю очок» | stored as it is. Not checked when `questions` has a `shootout`: sources differ in whether the total includes it |
| «Кількість правильних відповідей не збігається із загальною кількістю очок» | stored as it is. Not checked with a `shootout`, nor for a team with a `null` answer to a regular question |
| «Місця з джерела суперечать порядку за очками» | the source's places are shown. Different places of teams equal in everything are fine; one place shared by teams that differ is not. The tie-break takes part only when every team has one |
| «Місце вказано не для всіх команд», «Додатковий показник вказано не для всіх команд» | stored, not used for ranking |
| «Кількість запитань на платформі (N) не збігається…» | standings only (`statsMapped` is false) |
| «Перестрілка: кількість запитань не збігається» | no statistics of the shoot-out |

## Storage

`ResultsPlatform.Upload = 4`; `ResultsUrlParser.Detect` never returns it. The columns in the lower half are null for the other
platforms.

| Column | Value |
|---|---|
| `ResultsSource.Url` | `sourceUrl`, or `""` |
| `ResultsSource.DisplayUrl` | `sourceUrl`, or null |
| `ResultsSource.ExternalId` | null |
| `ResultsSource.Title` | the JSON's title, unique among the package's uploads |
| `ResultsSource.RawPayload` | the JSON |
| `ResultsSource.TiebreakLabel` | what the tie-break is; null means «Рейтинг» |
| `ResultsSource.Provenance` | where the data came from; managers only, never on a public page |
| `TeamResult.Tiebreak` | the tie-break value |
| `TeamResult.ResultsByTourJson` | correct answers per regular tour, an array in tour order |

Display queries read `ResultsSourceInfo`, never `RawPayload`. The town is stored and not shown, as for Rating.

## Results page

**Order** (`StandingsBuilder`). When exactly one source is selected and it is an upload, its own ranking applies:

1. every team has a place: by it, equal places are shared;
2. otherwise, every team has a tie-break value: by points, then by it, and only teams equal in both share a place;
3. otherwise by points.

The printed place is computed from the order («2–4»), not copied from the JSON. Teams of one place are ordered by name.

In every other case (several sources, the trainee's row) teams are ranked by points only, and the tie-break isn't shown.

- **Tie-break column**, before «Разом»: when the upload's own ranking applies and some team has a value. The header is the
  JSON's label, or «Рейт.» with the tooltip «Рейтинг». A missing value is «—».
- **Tour columns.** A team without mapped answers shows the source's tour sums, in every view, unless their number differs from
  the package's regular tours. When only uploads are selected and no row has anything per tour, the columns are left out: dashes
  would push «Разом» off a phone's screen. Next to another platform they always stay.
- **Title.** When an upload is the only source, its title is printed next to the icon: it says which standings these are, and a
  phone has no tooltips. With several sources the titles are the labels of the source selector.
- **The trainee's row** ([TRAINING_PLAN.md](TRAINING_PLAN.md)). The table is by points, so over an upload with its own ranking a
  muted line says «Місця тут — за кількістю правильних відповідей. Місця турніру — у таблиці без вас.»

**Editor card** («Результати»): the badge «Завантажені результати», the title, the number of teams, the warnings and the provenance. The
delete dialog names the table by its title and says that the site can't fetch it again.

## Why it works this way

- **One canonical JSON, no parser per format**: local tournaments rarely repeat a format, so a parser would be used a few times and
  maintained forever, while an agent reads any of them.
- **An upload is a platform like the others**: statistics, the source selector, `hasResults`, reload and delete already work per
  source.
- **The stored JSON is parsed again on a reload**: there is nothing to refetch, and after a change of the package or a fix of the
  mapper «Оновити» is enough.
- **The rules of `qh-results/1` may only get looser.** A table accepted under older rules would fail to reload under stricter
  ones, and the site can't give its JSON back. A stricter rule needs `qh-results/2`, with version 1 still read by its own rules.
- **A malformed JSON is refused, a contradictory one is stored with a warning**: a typo in a property name must not lose data
  silently, while old tables do contain errors and are still worth showing.
- **The source's places win over a computed ranking**: organizers settle ties by something the table doesn't hold (a shoot-out, a
  draw). Only for uploads, so the pages of Rating and OpenQuiz tournaments don't depend on it.
- **Points only with several sources or a trainee**: tie-break values of two tables aren't comparable, and a trainee has none.
  Numbers of correct answers are comparable, because the questions are the same.
- **No people in the format**: nothing would show them, and some tables are of school teams.
- **No dry run**: the warnings come back with the upload, and an upload can be replaced or deleted.
- **No upload control in the editor**: the JSON comes from an agent anyway.
- **A link that an upload cites can't be attached as well**: for a Rating or OpenQuiz link both sources would list every team
  twice, and for a plain link it would only add a second icon to the same page.
- **Limits on strings and numbers** come from Postgres and from the page. `jsonb` rejects `\u0000` and a lone surrogate, and it stores
  a number as sent, so `1e-20000` overflows although it parses as 0. Line breaks and direction overrides would garble a
  table cell. Soft hyphens and emoji joiners are common in real sources and stay.
- **`sourceUrl` must be `http(s)`**: it is rendered as a link, so `javascript:` must never get in.

## Extending and debugging

- **A new optional field**: `UploadedResultsParser` (`RootFields`/`TeamFields`, limits), `PlatformResults`, the write in
  `PackageResultsService`, `ResultsSourceInfo` when a page shows it, and the table in `API.md`. A test uploads the example printed
  in `API.md`, so keep the example valid.
- **A wrong table on the page**: compare `ResultsSource.RawPayload` with the source first. The page shows the JSON's numbers as
  they are.
- **Fixtures** use made-up teams and tournaments. Never commit a real table.
- **Tests**: `UploadedResultsParserTests` (one per refusal and per warning), `PackageResultsServiceTests`, `StandingsBuilderTests`,
  `AgentResultsTests`; in the running app `UploadedResultsPostgresTests` (retries, races, failed saves), `UploadedResultsPageTests`,
  `ManageResultsHttpTests` and `AgentMcpTests`.

## Known limitations

- **Своя гра tables can't be uploaded.** Their rows are people, whose names public pages never show: the display needs a decision
  first. A grid with question texts loads from Google Sheets ([SHVAGER_RESULTS.md](SHVAGER_RESULTS.md)).
- **Season standings** (points summed over stages) need a season concept ([BACKLOG.md](BACKLOG.md)).
- **Points are required**: a table with places only can't be uploaded.
- **One team without a place** switches the source's places off for the whole table, with a warning.
- **A tie-break where lower is better** has to be negated in the JSON, and the page shows it negated.
- An upload and a Rating source of the same tournament list every team twice; nothing warns about it.
- After a change of the package's tours the sums may no longer fit. If their number differs, the page ignores them until a
  reload; if only the tours' order changed, nothing shows it.
- By default two leagues are shown as one table by points. Each league with its own places is one click away in the selector.
- Uploaded results aren't part of the `.qhub` export, and the API doesn't return an uploaded JSON.
