# Uploaded results — plan

Status: **planned, not started**. Implement it with the `feature` workflow.

## Why

Results of local tournaments come in arbitrary formats. Examples:

- a season table in a Word file;
- an HTML table on a club site, sometimes one that is already offline (kept only in an archive copy);
- an `.xls` sheet;
- a forum post. A post that lists only places, without points, is not covered yet (see "Deferred").

Typical shapes: a club league with one row per team per stage (answers, a tie-break such as question rating, league points), or a cup with per-tour sums per stage. A club often runs several leagues that play the same package on the same day.

Today the site loads results only from rating.chgk.info, OpenQuiz and the «Швагер-ліга» Google Sheets template (`RESULTS.md`). Anything else can only be attached as an «Other» link, and that link breaks when the site disappears.

**Decision (the owner): no per-format parsers on the site.**
- The user's agent reads the source offline, whatever its format.
- The agent converts it to **one canonical JSON** (below) and uploads that through the agent API / MCP.
- The site validates the JSON, stores it, and shows it like any loaded source.

## Scope

In:
- ЩДК packages (`PackageType.Www`).
- Standings: name, points, an optional source place, an optional tie-break value, and optional per-tour sums.
- Optional per-question answers, mapped with the existing positional `QuestionStatsMapper`.
- Several uploaded sources on one package, e.g. two leagues that played the same package on the same day: each league is its own source, and the results page's source selector already handles that.

Out (later, see "Deferred"):
- Своя гра uploads.
- Season / series standings (sums over stages).
- Uploading the JSON from the editor UI.
- Results in the `.qhub` export.

## Canonical JSON — `qh-results/1`

```json
{
  "format": "qh-results/1",
  "title": "Клубна ліга 2003-2004, етап 3, перша ліга",
  "sourceUrl": "https://example.org/results/stage-3",
  "played": { "from": "2004-01-17", "to": null },
  "provenance": "Club site archive copy, season table 2003-04 (site offline)",
  "tiebreakLabel": "Рейтинг",
  "questions": [ { "name": "1", "kind": "regular" }, { "name": "2", "kind": "regular" } ],
  "teams": [
    {
      "name": "Команда А",
      "town": "Львів",
      "captain": "І. Прізвище",
      "points": 24,
      "position": 1,
      "tiebreak": 312,
      "tourPoints": [9, 8, 7],
      "answers": [1, 0]
    }
  ],
  "notes": ["У джерелі сума балів команди X не збігається з сумою за етапами."]
}
```

| Field | Req. | Meaning / rule |
|---|---|---|
| `format` | yes | Exactly `"qh-results/1"`. |
| `title` | yes | Source title shown in the tooltip and the source selector; ≤ 500 chars. It names the tournament **and** the league/standings («…, Ліга претендентів», «…, загальний залік»). |
| `sourceUrl` | no | Public page with the original table, if one exists (an archive.org copy is fine). Becomes `Url` and `DisplayUrl`. Absent → no external link is shown. |
| `played` | no | ISO dates `from` (required inside), `to` (optional, ≥ `from`). Fills **empty** package dates only (`FillEmptyPlayedDates`), as Rating does. |
| `provenance` | no | Free text: where the data came from (file name, site, archive date). Stored, shown only to the package manager. |
| `tiebreakLabel` | no | Column header for `tiebreak` (default «Рейтинг», the usual ЩДК question rating). |
| `questions` | no | Only together with `answers`. Same meaning as `PlatformQuestion`: `name`, `kind` ∈ `regular` / `warmup` / `shootout`, in play order. |
| `teams` | yes | 1–5000 rows. |
| `teams[].name` | yes | Team name at tournament time, trimmed, ≤ 200. Unnamed teams: write the name the source uses; the agent must not invent one. |
| `teams[].town` | no | ≤ 200. Stored in `TeamResult.Town`; it is not displayed today (see the open question below). |
| `teams[].captain` | no | Kept in the raw payload only. Not stored in a column and not displayed. |
| `teams[].points` | yes | Total correct answers (decimal allowed). |
| `teams[].position` | no | The place as the source prints it. For a shared place use the averaged value (2–4 → 3), the same convention as Rating/OpenQuiz. When every row has it, it sets the order in a single-source view (see "Display → Ranking"). |
| `teams[].tiebreak` | no | Tie-break value (higher is better), e.g. the question rating that ranks equal answer counts. |
| `teams[].tourPoints` | no | Integer correct answers per regular tour, in tour order. |
| `teams[].answers` | no | One value per entry of `questions`: `1` correct, `0` wrong, `null` no data / excluded. |
| `notes` | no | Agent-side warnings (data inconsistencies in the source). Appended to the source's warnings. |

**Validation (422 with a field path, nothing stored):**
- Unknown properties are rejected, so typos like `point` fail loudly.
- `answers` lengths must equal `questions.length`.
- `answers` without `questions` (or the reverse) is an error.
- A `tourPoints` element must be a non-negative integer.

**Degradation (stored, with a warning; mirrors `QuestionStatsMapper`):**
- `tourPoints` whose length differs from the package's regular tour count is dropped for every team: «Кількість турів у результатах (N) не збігається з пакетом (M) — суми за турами не показано».
- A team whose `tourPoints` sum differs from `points` keeps its `tourPoints` and gets a warning naming the team.
- When `questions` is absent the source is standings-only: skip `QuestionStatsMapper` entirely. Today a 0-question `PlatformResults` would produce a misleading count-mismatch warning.
- When `position` contradicts the `points desc, tiebreak desc` order, one warning lists up to 5 team pairs. The source's places still win. Typical causes: a typo in the source, or a forgotten `tiebreak`. Equal points and tie-break with different positions are fine, because the source broke the tie some other way.

The 512 KB agent body limit (`ApiErrorResponses.AgentMaxBodyBytes`) is enough: 130 teams with 36 answers each is about 30 KB. Do not raise it.

## Data model

- `ResultsPlatform.Upload = 4`: «Завантажені результати».
  - `ResultsUrlParser.Detect` never yields it; only the upload endpoint creates it.
  - Add the label and badge to `ResultsDisplay` and an icon to `PlatformIcon`, using an existing sprite icon (`ICONS.md`).
- `ResultsSource` for an upload:

  | Field | Value |
  |---|---|
  | `Url` | `sourceUrl` or `""` |
  | `DisplayUrl` | `sourceUrl` |
  | `ExternalId` | null |
  | `Title` | `title` |
  | `RawPayload` | the canonical JSON as received (jsonb) |

  - `ShowExternalLink` already requires a successful load plus a URL. An empty `DisplayUrl` shows no link: verify that, it should need no change.
- Duplicate rule for uploads: same package + `Upload` + same `title` → 422 «Результати з такою назвою вже завантажено — замініть їх». `AttachSource`'s URL check does not apply, because two leagues may share one `sourceUrl` or have none.
- `TeamResult`, migration `AddUploadedResultsFields`:
  - `Tiebreak decimal(18,4)?`
  - `ResultsByTourJson jsonb?`: an int array, in regular-tour order.
  - Other platforms leave both null.
- `ResultsSource`, same migration:
  - `TiebreakLabel varchar(50)?`
  - `Provenance varchar(1000)?`

  Both are copied from the JSON at load and projected in `ResultsSourceInfo`. The results page and the editor card read them from there, because `RawPayload` is deliberately kept out of display queries.
- `PlatformTeam` gets `Tiebreak` and `TourPoints` (null for the existing loaders). `BuildWwwResults` copies them into `TeamResult`.

## Loading path

`PackageResultsService`:

- `UploadSource(packageId, json)`:
  - parse and validate (new `UploadedResultsParser` → `PlatformResults`);
  - create the source;
  - then call the same locked write as `LoadSource`.
- `LoadSource` for `Upload` re-parses the stored `RawPayload` instead of fetching anything.
  - It must branch **before** the `ResultsUrlParser.Parse(source.Platform, source.Url)` call at the top of the fetch block, because an upload's `Url` may be empty. The editor's «Оновити» button and agent `reload` then re-map after a parser fix, like Google Sheets does with its stored CSV.
- `ReplaceUpload(sourceId, json)`: the same, with a new payload. The source id, and so links and selections, stay stable.
- Keep the guarantees `LoadSource` already gives:
  - `PackageWriteLocks`;
  - an execution strategy around the transaction;
  - a failed parse never touches the old rows;
  - a full `RecomputeQuestionStats`.

Attaching results sets `hasResults`, which blocks structural changesets as for any source.

## Agent API and MCP

REST, `ManageResultsController`, under the same policies and the same write budget:
- `POST /api/v1/manage/packages/{id}/results/upload` → body is the canonical JSON → 201 with `ManageResultsSourceDto`. Platform `"upload"`; the warnings include the degradations above.
- `PUT /api/v1/manage/packages/{id}/results/{sourceId}/upload` → replace (404 when the source is not an upload).
- The existing `reload` and `DELETE` work unchanged.

MCP, `AgentMcpTools`:
- `upload_results(packageId, results)`, where `results` is the JSON object.
- `replace_uploaded_results(packageId, sourceId, results)`.
- Extend `ResultsDescription` with one paragraph on the upload path.
- Point the agent to the schema in `docs/API.md` (copy the table above there). MCP clients only see the tool description, so it needs the required fields and the 1/0/null answer encoding.

`AgentResultsService` gets `Upload` / `ReplaceUpload`, with the same access check, write permit and 422 mapping as `Attach`.

## Display

`StandingsBuilder` and the standings table in `Components/Pages/PackageResults.razor`:

1. **Tour cells fallback.** A team without per-question data whose `ResultsByTourJson` length equals `regularTours.Count` fills `TourCells` from it. Per-question data still wins when both exist.
2. **Ranking.**
   - **Single source, every row has `position`:** the source's places are authoritative. Order by `Position`. Teams share a place only when their positions are equal.
     - Why: organizers settle ties that remain after the tie-break by something the table does not record (a shoot-out, a draw), so a computed ranking cannot reproduce their places.
     - Places that contradict the points→tie-break order (usually typos in the source) produce the position-mismatch warning; the source's places are still shown.
   - **Single source, `tiebreak` on every row but no `position`:** order by `Points desc, Tiebreak desc`. Teams share a place only when both values are equal.
   - **Otherwise** (several sources shown, or a row without these fields): points-only, as today.
     - This covers the training comparison row, which has no tie-break.
     - It also covers mixed sources, whose tie-break values are not comparable. Merging two leagues that played the same package is still meaningful, because the answer counts refer to the same questions. So the default «all sources» view stays as it is; the selector shows one league with its own places.
   - Show the tie-break column whenever the shown rows carry `Tiebreak`. The header is `tiebreakLabel` (a short header «Рейт.» by default, with the full label as the tooltip).
   - `TrainingComparison.Rank` copies the builder's tie rule ("the same tie rule as StandingsBuilder"). Keep the two in step: with a trainee row the ranking is points-only, so the comparison stays consistent.
   - `TrainingOverviewService` also calls the builder. Add tests for both paths.
3. **Editor card** (`ManagePackageDetail.razor` «Результати»):
   - show the upload label, team count, warnings and `provenance`;
   - the delete and reload buttons work as for other sources;
   - no upload control in the UI (agent-only for now).

## Tests

Unit (`QuestionsHub.UnitTests`):
- the parser/validator: every rule above, plus unknown properties;
- `StandingsBuilder`: the tour fallback, tie-break ranking, the mixed-source fallback, trainee rows;
- the upload path of `PackageResultsService` (InMemory). Remember the execution-strategy lesson: InMemory does not exercise `CreateExecutionStrategy`.

Integration (`QuestionsHub.IntegrationTests`, Testcontainers):
- REST upload, replace, reload and delete;
- read-only scope → 403;
- the duplicate title rule;
- a 422 with a field path;
- the MCP tool round-trip.

## Rollout

1. Domain, migration, parser, service, unit tests.
2. REST, MCP, `docs/API.md`, integration tests.
3. Display (StandingsBuilder, results page, editor card).
4. Docs:
   - a `RESULTS.md` section «Uploaded results»;
   - a qh-upload skill step: "results in another format → convert to `qh-results/1`, upload, check the warnings";
   - remove this item from `BACKLOG.md`.

Agent-side converters (HTML/RTF/DOC table readers) stay outside the repo, next to each one-off batch.

## Open questions (the owner)

- **Show `Town`?** It is stored for Rating results too, but no page shows it. Showing it, muted after the team name, would change every ЩДК standings table. Recommendation: yes, in step 3.
- **Своя гра uploads.** Some sources only list the final places of players (a guestbook post), and public pages deliberately never show Своя гра player names. This needs a display decision first, so it stays deferred.
- **Season standings** (league points summed over stages). This needs the series/season concept already listed in `BACKLOG.md`. Until then the agent keeps those tables offline.

## Deferred

- Uploading from the editor UI (file input → the same service).
- `.qhub` export of uploaded results.
- Season standings.
- Своя гра uploads.
- Places-only sources (no points). This needs `points` to become optional and a ranking by `position` alone.
