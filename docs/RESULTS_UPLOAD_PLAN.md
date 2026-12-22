# Uploaded results — plan

Status: planned, not started. How results work today: [RESULTS.md](RESULTS.md).

## Goal and scope

Results of local tournaments come in arbitrary formats: a season table in a Word file, an HTML table on a club site
(sometimes offline, kept only as an archive copy), an `.xls` sheet. Today a ЩДК package loads results only from
rating.chgk.info and OpenQuiz; anything else can only be attached as an «Other» link, which shows no results and breaks
when the site disappears.

With this feature the user's agent reads the source offline, converts it to one canonical JSON and uploads it through the
agent API or MCP. The site validates the JSON, stores it and shows it like any loaded source.

In:
- ЩДК packages (`PackageType.Www`).
- Standings: team name, points; optionally the source's place, a tie-break value and per-tour sums.
- Optional per-question answers, mapped with the existing `QuestionStatsMapper`.
- Several uploads on one package: two leagues that played the same questions are two sources.

Out:
- Parsers for concrete formats, on the site or in this repo.
- Своя гра uploads, season standings, places without points, an upload control in the editor, results in the `.qhub`
  export (see "Deferred").

**Done when**
- an agent can upload, replace, reload and delete results over REST and MCP;
- a single uploaded source is shown with the source's own places, its tie-break and its per-tour sums;
- pages of packages without an upload render exactly as before.

## Decisions

| # | Decision | Reason; alternatives dropped |
|---|---|---|
| D1 | **One canonical JSON, no per-format parsers.** | Local tournaments rarely repeat a format, and an agent reads any of them. Dropped: a parser per format (each is used a few times, then maintained forever). |
| D2 | **A new platform, `Upload`; the rest of the source machinery stays.** One source = one standings table. | Statistics, the source selector, `hasResults`, reload and delete already work per source. |
| D3 | **The JSON is stored as `RawPayload`, and a reload re-parses it.** | There is nothing to refetch. After a structural or mapper fix «Оновити» is enough. |
| D4 | **When one uploaded source is shown, its places win over a computed ranking.** | Organizers settle ties by something the table doesn't hold (a shoot-out, a draw), so places can't be recomputed. Limited to uploads, so Rating and OpenQuiz pages don't change. |
| D5 | **With several sources, or with the trainee's row, ranking stays by points only, without the tie-break column.** | Tie-break values of two tables aren't comparable, and a trainee has none. Answer counts are comparable: the questions are the same. |
| D6 | **A malformed JSON is refused; a JSON that disagrees with the package or with itself is stored with a warning.** | A typo in a field name must not lose data silently. Old tables do contain errors, and they are still worth showing. |
| D7 | **No people in the format**: no captains, no players. | Nothing would show them, and some tables are of school teams. Dropped: keeping captains in the payload "for later". |
| D8 | **No dry run.** | Warnings come back with the upload, and an upload can be replaced or deleted. |
| D9 | **Agents only, no upload control in the editor.** | The JSON is produced by an agent anyway. The editor's card shows, reloads and deletes uploads. |
| D10 | **`town` is stored and not shown**, as for Rating. | One rule for all standings tables ([RESULTS.md](RESULTS.md#concepts)). |

## Contracts

### The JSON: `qh-results/1`

```json
{
  "format": "qh-results/1",
  "title": "Клубна ліга 2003-2004, етап 3, перша ліга",
  "sourceUrl": "https://example.org/results/stage-3",
  "provenance": "Archive copy of the club site, season table 2003-04",
  "played": { "from": "2004-01-17", "to": null },
  "tiebreakLabel": "Рейтинг",
  "questions": [ { "name": "1", "kind": "regular" }, { "name": "2", "kind": "regular" } ],
  "teams": [
    {
      "name": "Команда А",
      "town": "Львів",
      "points": 1,
      "position": 1,
      "tiebreak": 312,
      "tourPoints": [1, 0, 0],
      "answers": [1, 0]
    }
  ],
  "notes": ["У джерелі сума команди X не збігається з сумою за турами."]
}
```

| Field | Req. | Meaning and limits |
|---|---|---|
| `format` | yes | Exactly `qh-results/1`. |
| `title` | yes | ≤ 500 characters. Names the tournament **and** the standings («…, перша ліга», «…, загальний залік»): the source selector and the tooltip show it. |
| `sourceUrl` | no | The public page with the original table; an archive copy is fine. Absolute `http(s)` URL, ≤ 2000. Absent: no external link is shown. |
| `provenance` | no | ≤ 1000. Where the data came from. Shown only to the package's managers. |
| `played` | no | ISO dates: `from`, and `to` (null for one day, otherwise ≥ `from`). Fills the package's dates only when both are empty (`FillEmptyPlayedDates`). |
| `tiebreakLabel` | no | ≤ 30. What `tiebreak` is; default «Рейтинг». |
| `questions` | no | 1–500, in play order, only together with `answers`. `name` ≤ 50; `kind`: `regular`, `warmup` or `shootout`. |
| `teams` | yes | 1–5000 rows. The same name may occur twice. |
| `teams[].name` | yes | ≤ 200. For an unnamed team, what the source prints. |
| `teams[].town` | no | ≤ 200. |
| `teams[].points` | yes | The total the source prints: correct answers, 0–1000, decimals allowed. |
| `teams[].position` | no | The source's place, above 0. A shared place is the average (2–4 → 3), as in Rating and OpenQuiz. |
| `teams[].tiebreak` | no | Orders teams with equal points, higher is better. Up to ±1 000 000, at most 4 decimals. |
| `teams[].tourPoints` | no | Correct answers per regular tour, in tour order: whole numbers from 0. Teams without it show «—». |
| `teams[].answers` | no | One value per entry of `questions`: `1` correct, `0` wrong, `null` no data. |
| `notes` | no | ≤ 20 × 500. Problems of the source that the agent noticed; they become warnings. |

Strings are trimmed; a required one must not be empty, and control characters are refused (Postgres `jsonb` rejects
`\u0000`). `null` for an optional field means absent.

**Refused** (422, nothing stored). The message starts with the path, in English: `teams[3].points: must be a number from 0 to 1000`.
- An unknown or repeated property, a wrong type, a missing required field, a value outside its limits.
- `questions` without any `answers`, `answers` without `questions`, or a wrong number of `answers`.
- `sourceUrl` that isn't absolute `http(s)`: it is rendered as a link, so `javascript:` must never get in. Reuse
  `ResultsUrlParser.Parse(ResultsPlatform.Other, …)`.

**Stored with a warning** (Ukrainian, shown on the editor's card and returned to the agent). One line per kind, naming
at most 5 teams and then «та ще N»:

| Condition | Effect |
|---|---|
| The length of `tourPoints` differs from the package's number of regular tours for any team | No team's tour sums are stored. |
| `tourPoints` don't add up to `points` | Stored as they are. Not checked when `questions` has a `shootout`: sources differ in whether the total includes it. |
| Correct answers don't add up to `points` | Stored as they are. Not checked with a `shootout` or a `null` answer. |
| `position` contradicts the order by `points`, then `tiebreak` | The source's places are used. Equal points and tie-break with different places are fine. |
| `position` or `tiebreak` is given for some teams but not for all | Stored, not used for ranking. |
| The number of `questions` differs from the package | Standings only: the mapper's existing warning. |

Without `questions` the mapper isn't called at all: with 0 questions it would warn about a count mismatch.

### Storage

`ResultsPlatform.Upload = 4`. `ResultsUrlParser.Detect` never returns it.

One migration, `AddUploadedResults`:
- `ResultsSource`: `TiebreakLabel varchar(30)?`, `Provenance varchar(1000)?`;
- `TeamResult`: `Tiebreak decimal(18,4)?`, `ResultsByTourJson jsonb?` (an array of integers in regular-tour order).

All four are null for the other platforms.

| `ResultsSource` | Value for an upload |
|---|---|
| `Url` | `sourceUrl`, or `""` |
| `DisplayUrl` | `sourceUrl`, or null |
| `ExternalId` | null |
| `Title`, `TiebreakLabel`, `Provenance` | from the JSON |
| `RawPayload` | the JSON |

`ResultsSourceInfo` gets `TiebreakLabel` and `Provenance`: display queries never read `RawPayload`.

### Service (`PackageResultsService`)

- `UploadedResultsParser` (new, no database): JSON → `PlatformResults`, or `ResultsLoadException` with the path.
  `PlatformTeam` gets `Tiebreak` and `TourPoints`; `PlatformResults` gets `TiebreakLabel` and `Provenance`. `answers`: `1` →
  `Correct`, `0` → `Wrong`, `null` → `Excluded`. `TourSizes` is empty.
- `UploadSource(packageId, json)` parses, creates the source with its `RawPayload`, then loads it.
- `ReplaceUpload(sourceId, json)` parses, then loads the new payload into the same source: links to it stay valid.
- `LoadSource` of an upload re-parses the stored `RawPayload`.

What the existing code makes easy to get wrong:
- `LoadSource` calls `ResultsUrlParser.Parse(source.Platform, source.Url)` first, and it throws on an empty URL. An upload branches before it.
- The write creates `new TeamResult { … }` field by field inside the retried delegate: a field missing there is lost silently.
- The write keeps the old `DisplayUrl` when the new one is null, and never touches `Url`. A replacement without `sourceUrl`
  must clear both.
- `PackageWriteLocks` is not re-entrant, and `LoadSource` takes the lock itself: calling it while holding the lock deadlocks.
  See how `AgentResultsService.Attach` releases it in between.
- An upload has no slow fetch, so its payload is read under the lock. Read before it, a reload could write an old payload
  over a replacement that has just been committed.
- The write runs in an execution strategy, which InMemory tests don't exercise ([RESULTS.md](RESULTS.md#loading-pipeline-infrastructureresults)).

### Agent API

| REST (`/api/v1/manage/packages/{id}/results…`) | MCP | |
|---|---|---|
| `POST …/upload` → 201 | `upload_results(packageId, results)` | Creates a source. |
| `PUT …/{sourceId}/upload` → 200 | `replace_uploaded_results(packageId, sourceId, results)` | Replaces its content. |
| `POST …/{sourceId}/reload`, `DELETE …/{sourceId}` | as today | Unchanged. |

- The body, or `results`, is the canonical JSON. Bind it as `JsonElement` and let the parser read it: the default model
  binding ignores unknown properties.
- The response is `ManageResultsSourceDto` as it is, with `platform: "upload"`.
- Errors keep the `{ "error": "…" }` shape: 403 for a read-only token, 404 outside the token's packages, 404 when `sourceId` isn't
  an upload (`PUT`), 413 over 512 KB, 422, 429.
- 422 also for a Своя гра package, and for a title that another upload of this package already has («Результати з такою назвою
  вже завантажено — замініть їх»; a replacement may keep its own title). A shared `sourceUrl` is fine: one page often holds
  two leagues. Check and insert under the package lock.
- The write budget is the shared `AgentWrite`. The body limit stays `AgentMaxBodyBytes`: 130 teams with 36 answers take
  about 30 KB.
- The MCP tool description names the required fields and the `1`/`0`/`null` encoding, and points to `get_api_reference`. The
  field table goes into the "Agent API" section of `API.md`, which is embedded there.

### Results page

`StandingsBuilder.Build` gets a parameter that says whether the source's own ranking applies. The page passes true only
when exactly one source is selected and it is an upload; `TrainingOverviewService` never does.

- **Order when it applies:**
  1. every row has `Position`: by it, equal positions share a place;
  2. otherwise, every row has `Tiebreak`: by points, then by it, and only rows equal in both share a place;
  3. otherwise by points.

  Rows of one place are ordered by name. The printed place is computed from the order («2–4»), as today, not copied from
  `Position`.
- **When it doesn't apply:** by points, as today.
- **Tie-break column**, before «Разом»: only when the source's own ranking applies and a row has a value. Header
  «Рейт.» with the tooltip «Рейтинг»; with a `tiebreakLabel`, the label itself. A missing value is «—».
- **Tour cells:** a team without mapped answers takes them from `ResultsByTourJson` when its length equals the number of regular
  tours. This works in every view, also with several sources.
- **With the trainee's row** the table is the one `TrainingComparison` builds: by points, no tie-break column, so teams with
  equal points share a place there. Its code doesn't change; its comment about "the same tie rule" does.
- **Icon** in `PlatformIcon`: the existing `table` glyph, muted. The tooltip is the title.

### Editor card (`ManagePackageDetail.razor`)

- Badge «Завантажені результати» (`ResultsDisplay`), the title, the number of teams, the warnings, and `provenance` in muted text.
- The link is rendered only when `Url` isn't empty: an empty `href` opens the current page.
- The delete dialog names an upload by its title.
- «Оновити» and delete work as for the other platforms.

## Steps

### 1. Format, storage, loading — deep

Files: `Domain/ResultsPlatform.cs`, `ResultsSource.cs`, `TeamResult.cs`; `QuestionsHubDbContext.cs` and the migration;
`Infrastructure/Results/UploadedResultsParser.cs` (new), `PlatformResults.cs`, `ResultsSourceInfo.cs`,
`PackageResultsService.cs`; `UploadedResultsParserTests.cs` (new), `PackageResultsServiceTests.cs`, a Postgres test.

Rules:
- a refused JSON changes nothing, neither on upload nor on replace;
- a failed save keeps the old rows and statistics;
- a replacement keeps the source id and leaves nothing of the old payload, links included;
- a reload gives the same rows as the upload, and re-maps after the package changed;
- statistics are recomputed over all sources of the package;
- package dates are filled only when both are empty;
- loading Rating, OpenQuiz and Google Sheets sources doesn't change.

Done when: the tests pass, with one per refusal and one per warning; the Postgres test covers upload, replace,
reload and delete, and a reload racing a replacement.

### 2. Agent API and MCP — deep

Files: `ManageResultsController.cs`, `AgentResultsService.cs`, `ManagePackageDtos.cs` (comment), `AgentMcpTools.cs`,
`AgentApiReference.cs` (instructions), `docs/API.md`; `AgentResultsTests.cs`, `ManageResultsHttpTests.cs`, `AgentMcpTests.cs`.

Rules:
- the same access checks, scope and write budget as `Attach`; another package's `sourceId` is 404;
- REST and MCP answer the same input with the same message;
- two simultaneous uploads with one title give one source;
- attaching makes `hasResults` true and blocks structural changesets, as for the other sources.

Done when: the tests pass; the format's description in `API.md` is complete enough to build a valid JSON from it alone
(a test uploads the example printed there).

### 3. Results page — deep

Files: `StandingsBuilder.cs`, `PackageResults.razor`, `PlatformIcon.razor`, `ResultsDisplay.cs`, `TrainingComparison.cs` (comment);
`StandingsBuilderTests.cs`, `TrainingComparisonTests.cs`, `TrainingResultsTests.cs`, an HTTP test of the page.

Rules:
- one upload: its places, tie-break column and tour sums;
- an upload next to any other source, or the trainee's row: by points, no tie-break column, tour sums still shown;
- a single Rating or OpenQuiz source: the same HTML as before, even though its rows have `Position`;
- `provenance` and `notes` never reach a public page.

Done when: the tests pass; screenshots at 360 px and desktop, light and dark, with one upload and with two.

### 4. Editor card and docs — light

Files: `ManagePackageDetail.razor`; `RESULTS.md` (section «Uploaded results»), `SITE_SPECIFICATION.md`, `BACKLOG.md`,
`CLAUDE.md` (doc table), `.claude/skills/qh-upload/SKILL.md` (a step for results in another format: convert, show the
mapping, upload, check the warnings).

Done when: the build and the tests pass; the docs say what the code does.

### Finish

Full suite, final review, and an end-to-end run on a local database through the API with real tables, kept outside the repo: a
stage with per-tour sums and over 100 teams, a stage ranked by a tie-break, and two leagues on one package.

## Pre-mortem

- *The agent converts the table wrongly* (a shifted column, places as points): the sum and order warnings are the
  tripwire, and the agent shows the mapping to the user before the upload.
- *The table belongs to another package*: standings alone can't reveal it, only the number of tours can. The user's OK is
  the check.
- *A package with an upload is restructured in the editor*: the tour sums are positional and may no longer fit. A reload
  checks the number of tours again; the page ignores sums of another length.
- *An upload and a Rating source of the same tournament*: teams are listed twice, as with any two sources today.
- *A default view of two leagues* is one table by points. Each league with its own places is one click away in the
  selector, whose labels are the titles.

## Deferred

- **Своя гра uploads.** Rows are people, whose names public pages never show; the display needs a decision first.
- **Season standings** (points summed over stages): needs the season concept from [BACKLOG.md](BACKLOG.md).
- **Places without points:** `points` would become optional.
- An upload control in the editor; uploaded results in the `.qhub` export.
