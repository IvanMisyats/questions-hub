# Public API Reference

Two APIs share the `/api/v1` prefix:

- **Public read API** (this section up to "Agent API") — read-only, for external clients (mobile apps, integrations), authenticated with an `X-API-Key`.
- **[Agent API](#agent-api)** (`/api/v1/manage`) — lets an AI agent read and edit packages **on behalf of a site user**, authenticated with that user's personal access token.

**Base URL**: `https://questions.com.ua/api/v1`

---

## Authentication

All requests require an API key via the `X-API-Key` header:

```
GET /api/v1/packages HTTP/1.1
Host: questions.com.ua
X-API-Key: qh_live_a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4
```

Keys are created by the site admin at `/admin/api-keys`. Each key is shown **once** at creation — store it securely.

### Key format

`qh_live_<32 hex chars>` (40 characters total).

---

## Rate Limits

| Layer | Scope | Limit |
|-------|-------|-------|
| Nginx | Per IP | 30 req/min on `/api/v1/` (burst 10) |
| ASP.NET, before authentication | Per IP | 60 req/min on all public API endpoints |
| ASP.NET, after authentication | Per API key | 60 req/min (general endpoints) |
| ASP.NET, after authentication | Per API key | 30 req/min (`/packages/{id}`) |
| ASP.NET, after authentication | Per API key | 20 req/min (`/search`) |

Each key has its own budget; the per-IP layer bounds requests with missing or invalid keys. All ASP.NET limits are sliding one-minute windows, configurable in the `RateLimits` section of `appsettings.json`.

When exceeded, the API returns `429 Too Many Requests` with a `Retry-After` header (seconds).

---

## Access Rules

Only **published** packages with access level **All** (public) are visible through the API. Draft, archived, and restricted-access packages are not returned.

---

## Endpoints

### `GET /api/v1/packages`

Browse and filter packages with pagination.

| Parameter | Type | Default | Description |
|-----------|------|---------|-------------|
| `search` | string | — | Title search (case-insensitive, partial match) |
| `editor` | int | — | Filter by editor ID |
| `tag` | int | — | Filter by tag ID |
| `type` | string | — | Game-type filter: `www` (Що?Де?Коли?) or `shvager` (Своя гра). Omit for both. Invalid values → `400` |
| `sort` | string | `publicationDate` | Sort field: `publicationDate` or `playedFrom` |
| `dir` | string | `desc` | Sort direction: `asc` or `desc` |
| `page` | int | 1 | Page number (1-based) |
| `pageSize` | int | 20 | Results per page (1–50) |

**Response:**

```json
{
  "packages": [
    {
      "id": 42,
      "title": "Кубок Львова 2025",
      "type": 0,
      "description": "Опис пакету...",
      "publicationDate": "2025-12-15T10:30:00Z",
      "playedFrom": "2025-12-01",
      "playedTo": "2025-12-02",
      "toursCount": 6,
      "questionsCount": 72,
      "editors": [
        { "id": 1, "firstName": "Іван", "lastName": "Петренко" }
      ],
      "tags": [
        { "id": 5, "name": "2025" }
      ],
      "hasResults": true
    }
  ],
  "totalCount": 150,
  "totalPages": 8,
  "currentPage": 1
}
```

`type` in list items is numeric: `0` = Що?Де?Коли?, `1` = Своя гра. `toursCount` is the number of tours (ЩДК) or themes (Своя гра). `hasResults` is `true` when the package has at least one loaded tournament-results source.

---

### `GET /api/v1/packages/{id}`

Full package detail with tours, blocks, and questions.

Returns `404` if the package does not exist or is not public.

**Response:**

```json
{
  "id": 42,
  "title": "Кубок Львова 2025",
  "gameType": "www",
  "description": "Опис пакету...",
  "preamble": "Редактори дякують тестерам...",
  "playedFrom": "2025-12-01",
  "playedTo": "2025-12-02",
  "publicationDate": "2025-12-15T10:30:00Z",
  "questionsCount": 72,
  "numberingMode": "global",
  "editors": [
    { "id": 1, "firstName": "Іван", "lastName": "Петренко" }
  ],
  "tags": [
    { "id": 5, "name": "2025" }
  ],
  "isAdult": false,
  "tours": [
    {
      "id": 101,
      "number": "1",
      "title": null,
      "stage": null,
      "type": "regular",
      "preamble": null,
      "comment": null,
      "editors": [
        { "id": 2, "firstName": "Олена", "lastName": "Коваленко" }
      ],
      "blocks": [],
      "questions": [
        {
          "id": 501,
          "number": "1",
          "hostInstructions": "Перед запитанням роздайте аркуші",
          "text": "Текст запитання...",
          "answer": "Відповідь",
          "handoutText": "Текст роздатки",
          "handoutUrl": "https://questions.com.ua/media/handout_q501.jpg",
          "acceptedAnswers": "Залік",
          "rejectedAnswers": null,
          "answerForm": null,
          "comment": "Коментар з поясненням",
          "commentAttachmentUrl": null,
          "source": "Вікіпедія",
          "authors": [
            { "id": 3, "firstName": "Марія", "lastName": "Шевченко" }
          ]
        }
      ]
    }
  ]
}
```

#### Field notes

| Field | Values | Description |
|-------|--------|-------------|
| `gameType` | `www`, `shvager` | Game type: Що?Де?Коли? or Своя гра |
| `numberingMode` | `global`, `perTour`, `manual` | How question numbers are assigned (ЩДК only; ignore for Своя гра) |
| `tours[].title` | string or `null` | Theme title (Своя гра). `null` for ЩДК tours |
| `tours[].type` | `regular`, `warmup`, `shootout` | Tour type. Warmup is always first, shootout always last. Always `regular` for Своя гра |
| `questions[].number` | string | Question number (ЩДК) or value `"10"`–`"50"` (Своя гра) |
| `questions[].answerForm` | string or `null` | «Форма» hint (Своя гра). `null` for ЩДК |
| `isAdult` | boolean | `true` if package is tagged "18+" |
| `handoutUrl`, `commentAttachmentUrl` | absolute URL or `null` | Media files (images, video, audio) |
| `hostInstructions` | string or `null` | Instructions for the game host |

#### Structure

- **Tours** are ordered by `orderIndex` (warmup first, shootout last, regular tours in between)
- **Blocks** are optional sub-divisions within a tour. When present, questions belong to blocks
- **Questions** at the tour level (`questions` array) are questions **not** inside any block
- Questions inside blocks appear in `blocks[].questions`

---

### `GET /api/v1/search`

Full-text search across questions from published public packages.

| Parameter | Type | Default | Description |
|-----------|------|---------|-------------|
| `q` | string | **required** | Search query |
| `limit` | int | 50 | Max results (1–100) |
| `type` | string | — | Game-type filter: `www` (Що?Де?Коли?) or `shvager` (Своя гра). Omit for both. Invalid values → `400` |

**Query syntax:**

| Syntax | Example | Meaning |
|--------|---------|---------|
| `word1 word2` | `сепульки антарктида` | AND — both words required |
| `word1 OR word2` | `кіт OR собака` | OR — either word |
| `"exact phrase"` | `"чорний кіт"` | Phrase — exact word sequence |
| `-word` | `тварина -кіт` | Exclude word |

The first 15 `OR`s and excluded words are used, counted together; what repeats doesn't count.

Supports Ukrainian morphology (word forms), accent-insensitive matching, prefix search, and typo tolerance.

**Response:**

```json
{
  "query": "сепульки",
  "count": 2,
  "results": [
    {
      "questionId": 501,
      "tourId": 101,
      "packageId": 42,
      "packageTitle": "Кубок Львова 2025",
      "gameType": "www",
      "tourNumber": "1",
      "tourTitle": null,
      "questionNumber": "3",
      "text": "Текст запитання...",
      "answer": "Відповідь",
      "handoutText": null,
      "handoutUrl": null,
      "acceptedAnswers": null,
      "rejectedAnswers": null,
      "answerForm": null,
      "comment": "Коментар",
      "commentAttachmentUrl": null,
      "source": "Лем С. Зоряні щоденники",
      "textHighlighted": "Текст <mark>сепульки</mark>...",
      "answerHighlighted": "Відповідь",
      "handoutTextHighlighted": null,
      "acceptedAnswersHighlighted": null,
      "rejectedAnswersHighlighted": null,
      "commentHighlighted": "Коментар",
      "sourceHighlighted": "Лем С. Зоряні щоденники",
      "authors": [
        { "id": 3, "firstName": "Марія", "lastName": "Шевченко" }
      ],
      "isAdult": false,
      "rank": 1.85
    }
  ]
}
```

Highlighted fields contain `<mark>` tags around matched terms. Use these for rendering search result previews.

For Своя гра results (`"gameType": "shvager"`): `tourTitle` holds the theme name, `questionNumber` holds the value (`"10"`–`"50"`), and `answerForm` holds the «Форма» hint. These fields are `null` for Що?Де?Коли? results.

---

### `GET /api/v1/editors`

List editors of the published packages that are open to everyone. Use for filter dropdowns.

| Parameter | Type | Default | Description |
|-----------|------|---------|-------------|
| `search` | string | — | Filter by name (partial, case-insensitive) |

**Response:**

```json
{
  "editors": [
    { "id": 1, "fullName": "Іван Петренко" }
  ]
}
```

---

### `GET /api/v1/tags/popular`

Most popular tags across the published packages that are open to everyone.

| Parameter | Type | Default | Description |
|-----------|------|---------|-------------|
| `count` | int | 10 | Max results (1–50) |

**Response:**

```json
{
  "tags": [
    { "id": 5, "name": "2025" }
  ]
}
```

---

## Error Responses

All errors return JSON:

```json
{ "error": "Description of the error." }
```

| Status | Meaning |
|--------|---------|
| `400` | Bad request (e.g., missing required `q` parameter) |
| `401` | Missing or invalid API key |
| `404` | Package not found or not public |
| `429` | Rate limit exceeded (check `Retry-After` header) |

---

<!-- agent-reference:start — from here to agent-reference:end is served to agents by the MCP tool get_api_reference -->
## Agent API

Lets an agent (Claude Code, Codex, an MCP client, a script) edit packages **as a site user**: same rights as the user, narrowed by the token.

**Over MCP** (`/mcp`) the endpoints listed in the MCP table are tools (see the table in [MCP](#mcp)) taking the same fields as arguments. HTTP errors become tool errors whose text is the `error` message described here — e.g. `Operation 2: …` for an invalid operation (`422`), a stale `expectedVersion` for a conflict (`409`).

### Getting a token

Editors and admins create tokens on their profile page (`/Account/Profile` → «Токени доступу для агентів»): name, scope (`read` / `readWrite`), expiry (7, 30, 90 or 365 days) and — by default — the packages the token may touch. The token (`qh_pat_` + 32 hex) is shown **once**. Revoke it there (admins can revoke anyone's on `/admin/api-keys`).

```
GET /api/v1/manage/me HTTP/1.1
Host: questions.com.ua
Authorization: Bearer qh_pat_…
```

- The token acts with the user's **current** rights on every request: an admin token can edit any package, an editor token only the user's own packages; the token's package list narrows that further. Revocation, expiry, lockout and role changes apply to the next request.
- Session cookies and `X-API-Key` are **not** accepted on `/api/v1/manage`.
- Everything outside the token's rights — another user's package, a package not in the token's list, a missing package — is `404`.

### Rate limits

| Layer | Scope | Limit |
|-------|-------|-------|
| Nginx | Per IP | 150 req/min on `/api/v1/manage/` and `/mcp` (burst 50) |
| ASP.NET, before authentication | Per IP | 150 req/min |
| ASP.NET, after authentication | Per token | 120 requests/min (except exports) |
| Shared write budget | Per token | 40 calls/min across changesets (applies **and** dry runs), media uploads (one each, its changeset included), results attach/upload/replace/reload/delete, draft deletions and publications, REST and MCP combined |
| Media uploads in progress | Per user (all tokens share it) and per server | At most 2 per user and 4 on the server at once (`429` / `503`, `Retry-After: 5`); the body must arrive within 10 minutes (`408`) |
| Import uploads | Per user (all tokens share it) | 10/hour, counted only for uploads that pass the checks (scope, package list, unfinished jobs); at most 3 unfinished jobs (queued, running, waiting for retry, or still uploading); the body must arrive within 10 minutes (`408`) |
| Exports | Per token | 60/min on `GET /packages/{id}/export` (304s included), instead of the 120/min budget |

`429` responses carry `Retry-After` (seconds); all errors, including the proxy's own 429/413, are JSON.

### Endpoints

| Method & path | Scope | Purpose |
|---|---|---|
| `GET /api/v1/manage/me` | read | The user (id, name, roles) and the token (name, scope, expiry, package list) |
| `GET /api/v1/manage/packages?status=&search=&page=&pageSize=` | read | Packages the token can edit (drafts included), newest first; `status` = `draft`/`published`/`archived`; `search` = part of the title (case-insensitive); `pageSize` ≤ 50 |
| `GET /api/v1/manage/packages/{id}` | read | The full editable tree and its `version` |
| `DELETE /api/v1/manage/packages/{id}?expectedVersion=` | readWrite | Delete a **draft** permanently, with its media, import job and history (see [Deleting a draft](#deleting-a-draft)) |
| `POST /api/v1/manage/packages/{id}/publish` | readWrite | Publish a **draft**, with or without a post to the Telegram channel (see [Publishing a draft](#publishing-a-draft)) |
| `GET /api/v1/manage/packages/{id}/export` | read | The package as a `.qhub` archive (see [Export](#export-qhub)) |
| `POST /api/v1/manage/imports` | readWrite, unrestricted | Upload a DOCX or `.qhub` → 202 with the import job and `Location` |
| `GET /api/v1/manage/imports/{jobId}` | read, unrestricted | The user's import job (admins too: owner only) |
| `GET /api/v1/manage/imports` | read, unrestricted | Latest 20 of the user's jobs, newest first: `{ "imports": […] }` |
| `GET /api/v1/manage/authors?search=` | read | Authors whose first or last name starts with `search` (≤ 20) |
| `GET /api/v1/manage/tags?search=` | read | Matching tags (≤ 20) |
| `POST /api/v1/manage/packages/{id}/changesets` | readWrite | Apply or preview a changeset |
| `GET /api/v1/manage/packages/{id}/changesets?page=&pageSize=` | read | Applied changesets, newest first (see [History](#history)) |
| `GET /api/v1/manage/packages/{id}/changesets/{changesetId}` | read | One changeset: operations, diff, warnings |
| `PUT /api/v1/manage/packages/{id}/questions/{questionId}/media/{target}` | readWrite | Upload a file to a question's Роздатка (`handout`) or Ілюстрація до коментаря (`comment`), applied as a changeset (see [Media upload](#media-upload)) |
| `GET /api/v1/manage/packages/{id}/results` | read | Results sources, oldest first |
| `POST /api/v1/manage/packages/{id}/results` | readWrite | Attach a source and synchronously load supported platforms |
| `POST /api/v1/manage/packages/{id}/results/upload` | readWrite | Upload a results table as JSON (see [Uploading results](#uploading-results)) |
| `PUT /api/v1/manage/packages/{id}/results/{sourceId}/upload` | readWrite | Replace the content of an uploaded table |
| `POST /api/v1/manage/packages/{id}/results/{sourceId}/reload` | readWrite | Synchronously reload a source |
| `DELETE /api/v1/manage/packages/{id}/results/{sourceId}` | readWrite | Delete a source and recompute statistics |

Enum values are camelCase strings (`www`/`shvager`, `draft`, `global`/`perTour`/`manual`, `regular`/`warmup`/`shootout`, `read`/`readWrite`).

#### `GET /api/v1/manage/packages/{id}`

Like the public detail, plus everything needed to address changes: ids, `orderIndex`, `blockId`, `status`, `accessLevel`, `numberingMode`, `sharedEditors`, package `editors` and `tags` with ids, author ids, `hasResults`, and `version` — a SHA-256 fingerprint of the editable content. Questions inside blocks are listed under `tours[].blocks[].questions`; `tours[].questions` holds the questions outside blocks. A question's `orderIndex` runs through the whole tour, block after block, while the `position` of an operation counts within one block.

#### Package model

- **Game types.** «Що? Де? Коли?» (ЩДК, `gameType: "www"`): tours of numbered questions; one tour may be the warmup (`type: "warmup"`, розминка, always first) and one the shootout (`"shootout"`, перестрілка, always last). «Своя гра» (`"shvager"`): every tour is a theme — its `title` is the theme name and a question's `number` is its value, set by position (normally five questions: 10, 20, 30, 40, 50; a sixth would be 60). Non-numeric values such as a reserve question's `10-30` are kept as they are.
- **Stages (Своя гра).** A package may be divided into stages («Етап 1», «Фінал»), as a ЩДК package is into tours. `stage` on a theme is the name of the stage that starts at it; the stage lasts until the next theme with a `stage`, or the end of the package. It is `null` on the other themes and in packages without stages. Theme numbers run through the whole package.
- **Structure.** Package → tours → optional blocks → questions. A tour either has blocks (then every question belongs to one) or none. `numberingMode` (ЩДК): `global` (numbers run through the regular tours and the shootout), `perTour` (restart at 1 in each tour) or `manual` (numbers are typed by hand and never recomputed). The warmup always restarts at 1 and does not advance the global count, so a package can have both a warmup question 1 and a regular question 1 — identify a question by its tour as well.
- **Finding what to change.** People name questions by tour and displayed number («тур 2, питання 17», «тема "Річки", 30»). Look the `id` up in the package tree — never guess ids.
- **Question fields** (label in the editor → field): Текст → `text`; Відповідь → `answer`; Залік → `acceptedAnswers`; Незалік → `rejectedAnswers`; Коментар → `comment`; Джерело → `source`; Автори → `authors`; Роздатка → `handoutText` (its picture: `handoutUrl`); Вказівка ведучому → `hostInstructions` (ЩДК); Форма → `answerForm` (Своя гра); Ілюстрація до коментаря → `commentAttachmentUrl`. Media URLs are absolute in the tree; a changeset can remove, move or copy them ([Media fields](#media-fields)), a new file is uploaded separately ([Media upload](#media-upload)).
- **People.** Question `authors`; tour (theme) and block `editors`; package `editors`. The package-level `editors` list is the one the site shows only when `sharedEditors` is `true`; when it is `false` the site shows the editors of the tours and blocks, so change those (`setTourEditors`, `setBlockEditors`) — the stored package list may be empty or outdated then.
- **Text.** Content is Ukrainian; keep the wording exactly as given (the API normalizes apostrophes, dashes and whitespace itself). Stress marks (a combining acute accent, U+0301, as in «о́піки») are part of the text: kept exactly as sent, never added or removed by the API.
- **Editing a field.** `set` replaces a field's whole value. To add to a field — another accepted answer, a sentence in a comment — send the current value with the addition. `acceptedAnswers` (Залік) and `rejectedAnswers` (Незалік) are free text: variants separated by `; `, ending with a period. «точна відповідь.» in Залік means that only the exact answer is accepted, so it no longer applies once another variant is accepted.
- **Своя гра and `numberingMode`.** The returned `numberingMode` does not control Своя гра numbering and `setNumberingMode` is rejected: a theme's values follow the positions of its questions, except non-numeric values (such as `10-30`), which stay as they are.

### Export (`.qhub`)

`GET /api/v1/manage/packages/{id}/export` returns the package as a `.qhub` archive (`application/zip`, `package.json` + `assets/`; the format is [PACKAGE_FORMAT.md](PACKAGE_FORMAT.md)) — the same file as the export in the package editor. Any scope; packages the token can edit, drafts included. There is no MCP tool for it: download with `curl`.

```bash
curl -fsS -H "Authorization: Bearer $QH_TOKEN" -o package.qhub \
  https://questions.com.ua/api/v1/manage/packages/512/export
```

- **Incremental downloads.** The response carries a weak `ETag`. Send it back as `If-None-Match` and an unchanged package answers **304** with no body (`curl -H 'If-None-Match: W/"…"'`). The tag covers the whole archive: `package.json` and the presence, size and modification time of every media file. `Cache-Control: private, no-cache`.
- Media files missing on the server are left out of the archive; the `X-Qhub-Missing-Assets` header gives their number.
- Not in the archive: the owner, status, access level and publication date, tournament results, and the content behind external media URLs. Importing the archive re-creates the content as a new draft; external media URLs are downloaded then (a dead link is dropped with a warning). With the default limits an archive over 50 MiB, or over 100 MiB unpacked, cannot be imported (`PackageImport` settings).
- Errors: `404` outside the token's packages, `503` busy (`Retry-After: 5`), `429` with `Retry-After`.

### Import

Upload with a token **without a package allowlist**:

```bash
curl -fsS -H "Authorization: Bearer $QH_TOKEN" -F "file=@package.docx" -F gameType=www https://questions.com.ua/api/v1/manage/imports
```

Exactly one `file` (`.docx` or `.qhub`, ≤ 50 MiB) and one `gameType` (`www`/`shvager`, case-insensitive) are required. For `.qhub`, the file's own game type wins; a mismatch produces a warning. The whole request is limited to 55 MiB.

The **202** response and polling `GET /imports/{jobId}` return `jobId`, `fileName`, `requestedGameType`, `status`, `currentStep`, `progress`, `createdAt`, `startedAt`, `finishedAt`, `nextRetryAt`, `packageId`, `errorMessage`, and `warnings` (always a string array). Dates are UTC. Poll the `Location` every few seconds until `succeeded` or `failed`; `queued`, `running` and `retrying` are unfinished. `retrying` means a failed attempt has a retry scheduled and attempts left. Warnings are the parser's Ukrainian messages; review them even on success.

A successful import creates a **Draft owned by the user** (while it runs, the job also shows in the site's import list). Read it with `get_package` (`GET /packages/{packageId}`), compare it with the source, and fix it with changesets. A missing or wrong image (or audio, video) is fixed in place: upload the file to its question with [Media upload](#media-upload); move or remove one with a changeset ([Media fields](#media-fields)). Blocks are added, removed and reordered with changesets too (`addBlock`, `deleteBlock`, `moveBlock`). If an import came out too broken to fix and a corrected file was imported again, delete the broken draft yourself ([Deleting a draft](#deleting-a-draft)) — only a draft you are sure is the broken one. **Fix structure before attaching results.** The package stays a draft until the user publishes it or asks you to ([Publishing a draft](#publishing-a-draft)).

The POST is **not idempotent**: after a lost response, check `GET /imports` before retrying.

Errors are JSON `{ "error": "…" }`: **400** malformed/non-multipart form, missing/duplicate fields or invalid game type; **403** restricted token (all three routes) or read-only upload; **404** unknown/foreign job; **408** the body took over 10 minutes, and no job is created; **413** request too large; **422** invalid extension, empty file or file over 50 MiB (Ukrainian validation message); **429** hourly budget or unfinished-job limit (`Retry-After`). Parser failures after acceptance appear in the job's `errorMessage`, not as HTTP errors.

### Media upload

Puts a new file (an image, video or audio) on one question — its Роздатка (`handout` → field `handoutUrl`) or Ілюстрація до коментаря (`comment` → `commentAttachmentUrl`) — replacing the file it had. REST only (a tool call cannot carry a file), `readWrite` scope.

```bash
curl -fsS -X PUT -H "Authorization: Bearer $QH_TOKEN" -F "file=@table.png" -F expectedVersion=… \
  https://questions.com.ua/api/v1/manage/packages/512/questions/501/media/handout
```

`PUT /api/v1/manage/packages/{id}/questions/{questionId}/media/{target}`, `target` = `handout` or `comment` (case-insensitive), body `multipart/form-data` with these parts and no others:

| Part | Meaning |
|---|---|
| `file` | Required, exactly one: the file with its name — the extension sets the type |
| `expectedVersion` | Optional, recommended: the package `version`; if the package changed since → `409`, nothing is saved |
| `summary` | Optional (≤ 500 chars), shown in the history. Default: the field and the file's name, e.g. «Роздатка: table.png» / «Ілюстрація до коментаря: table.png» |

- **Files.** Images `.jpg`/`.jpeg`, `.png`, `.gif`, `.webp` up to 10 MiB; video `.mp4`, `.webm` up to 50 MiB; audio `.mp3`, `.ogg`, `.wav` up to 20 MiB; the whole request up to 55 MiB. A text part over 4096 characters is refused (`400`) without reading the rest of it. The content must match the extension: the file's first bytes are checked (a JPEG named `.png`, or text named `.png`, is refused) — convert or rename the file to its real type.
- **One changeset.** The file is saved under a new random name and set on the question by a one-operation changeset — `{ "op": "updateQuestion", "questionId": 501, "set": { "handoutUrl": "/media/<name>" } }` — with the usual lock, version check and history entry. The file the question had is then deleted if no other question uses it. If the changeset is refused, the new file is deleted.
- **Checks first.** Scope, the package (`404` outside the token's rights), the question (`404` unless it is in this package), the uploads in progress (at most 2 per user across all tokens, 4 on the server) and the write budget are checked before the body is read; a refused upload does not use the budget. The body must arrive within 10 minutes.
- **Not idempotent** (there is no `requestId`): a retry uploads the file again and replaces the image with the same content. Send `expectedVersion`, so a retry after a lost response gets `409` instead; then re-read the package — if the question has a new file and the history the upload's summary, the first attempt went through.
- Allowed when results are attached (a field edit). Move, copy or remove a file with a changeset ([Media fields](#media-fields)).

Response **200** — the file's absolute URL and the [changeset response](#response) (its `versionAfter` is the next `expectedVersion`):

```json
{
  "mediaUrl": "https://questions.com.ua/media/3f9c…e1.png",
  "changeset": {
    "changesetId": 43, "dryRun": false, "replayed": false, "versionBefore": "a3f9…", "versionAfter": "7c21…",
    "changes": [ { "operationIndex": 0, "entity": "question", "id": 501, "label": "Тур 1, запитання 3", "field": "handoutUrl",
      "before": null, "after": "/media/3f9c…e1.png", "kind": null, "snapshot": null } ],
    "created": [], "warnings": [], "totalQuestions": 37
  }
}
```

Errors are JSON `{ "error": "…" }`: **400** not `multipart/form-data`, a malformed form, a missing, duplicate or unknown part, a text part over 4096 characters, `summary` over 500 characters, or a `target` other than `handout`/`comment`; **401** missing or invalid token; **403** read-only token; **404** package outside the token's rights, or a question not in this package; **408** the body took over 10 minutes; **409** stale `expectedVersion`; **413** request over 55 MiB; **422** the file is refused (Ukrainian message: type, empty, too large, content not matching the extension), or the changeset refused its operation (`operationIndex`, e.g. the question was deleted meanwhile); **429** write budget (`Retry-After`), or 2 uploads of the user already in progress (`Retry-After: 5`); **500** the file could not be saved; **503** busy: 4 uploads in progress on the server, or another change being applied to the package (`Retry-After: 5`).

### Deleting a draft

`DELETE /api/v1/manage/packages/{id}` (MCP: `delete_package`) deletes a **draft** permanently. `readWrite` scope.

```bash
curl -fsS -X DELETE -H "Authorization: Bearer $QH_TOKEN" \
  "https://questions.com.ua/api/v1/manage/packages/512?expectedVersion=a3f9…"
```

- **Drafts only.** A published or archived package is refused with `409`: its owner deletes it in the package editor.
- **Irreversible.** The package goes with its tours, blocks and questions, its import job, any attached results and its **change history** (the deletion itself is only recorded in the server log). Its media files are deleted from the server, except a file that a question of another package also uses.
- **`expectedVersion`** (optional query parameter, recommended): the package `version` from `get_package`. If the package changed since → `409` and nothing is deleted. An empty value never matches.
- **Typical use:** an import came out too broken to fix with changesets, the corrected file was imported as a new draft, and the broken draft has to go. Delete only a draft you are sure is the broken one — its id from that import job (`packageId`), checked with `get_package`; when in doubt, ask the user.
- Every call with a `readWrite` token counts against the shared write budget, also one refused with `404`, `409` or `503`.

Response **204** with no body. Errors are JSON `{ "error": "…" }`: **401** missing or invalid token; **403** read-only token; **404** package outside the token's rights (or missing); **409** not a draft, or a stale `expectedVersion`; **429** write budget (`Retry-After`); **503** busy — another change is being applied to the package (`Retry-After: 5`).

### Publishing a draft

`POST /api/v1/manage/packages/{id}/publish` (MCP: `publish_package`) publishes a **draft**, as «Опублікувати» in the package editor does. `readWrite` scope. **Publish only what the user asked to publish**, never everything `list_packages` returns as `draft`: an admin's token also sees other people's unfinished drafts.

```bash
curl -fsS -X POST -H "Authorization: Bearer $QH_TOKEN" -H "Content-Type: application/json" \
  -d '{ "notify": false, "expectedVersion": "a3f9…" }' \
  https://questions.com.ua/api/v1/manage/packages/512/publish
```

| Field | Meaning |
|---|---|
| `notify` | **Required**, no default: `true` also posts to the site's Telegram channel, `false` publishes silently. Ask the user: a post can't be taken back, and it can't be sent later, because a second call changes nothing |
| `expectedVersion` | Optional, recommended: the package `version` you reviewed. If the package changed since → `409`. An empty value never matches |
| `ignoreWarnings` | Optional, default `false`: publish although the package has publish warnings |

- **It can't be undone here.** Visitors see the package at once, as far as its `accessLevel` allows. Returning it to the drafts, archiving it and changing its access level are done in the package editor. An imported package always has the access level `all`: a restricted one is set by the owner in the editor before the publication.
- **Drafts only.** An archived package is refused with `409`. A published one answers **200** with `changed: false`, whatever the other fields say: nothing is written and nothing is posted, so repeating the call after a lost response is safe. That answer has `notification: "off"` even when the first call did post: if the first answer was lost, ask the user to look at the channel.
- **Publish warnings** (ЩДК: a package or a tour without questions; Своя гра: a package without themes, a theme without a title, a theme without exactly 5 questions that isn't a reserve theme, stages that look unintended) → `422` with the list, and nothing is published. Show them to the user, and repeat the call with `ignoreWarnings: true` only if they agree.
- **Several packages:** use `notify: false`, unless the user wants a separate post for each. Make one call after another in the wanted order: the publication date is the moment of the call, and the home page shows the last published package first. A package that was published before and returned to the drafts keeps its old date, and so its old place.
- An unknown, repeated or wrongly typed field is a `400` and doesn't use the budget. Every later refusal counts against the shared write budget.
- A publication isn't a changeset: it isn't in the package's history, and the package's `version` stays the same.

Response **200**:

```json
{
  "id": 512, "title": "Клубна ліга 2003-2004. Етап 3", "status": "published", "accessLevel": "all",
  "publicationDate": "2026-01-17T18:05:12Z", "changed": true, "notification": "off", "warnings": []
}
```

`warnings` lists what `ignoreWarnings` overrode. `notification`:

| Value | Meaning |
|---|---|
| `off` | `notify` was false, or nothing changed |
| `sent` | Telegram accepted the post |
| `notConfigured` | The server has no Telegram bot: nothing was sent |
| `failed` | Telegram refused, or didn't answer within 10 seconds. The package **is** published, and the post may still have arrived: ask the user to look at the channel. Another call never posts |

Errors are JSON `{ "error": "…" }`: **400** no `notify`, a wrong type, an unknown or repeated field; **401** missing or invalid token; **403** read-only token; **404** package outside the token's rights (or missing); **409** an archived package, or a stale `expectedVersion`; **422** publish warnings, `{ "error": "…", "warnings": ["Тема 3 не має назви"] }`; **429** write budget (`Retry-After`); **503** busy — another change is being applied to the package, or the server is reading the maximum number of packages (`Retry-After: 5`).

### Tournament results

The Agent API exposes the same results operations as the package editor's «Результати» card.
Attach with `POST /api/v1/manage/packages/{id}/results` and body
`{"url":"https://rating.chgk.info/tournament/13097"}`. Which links load depends on the package's game type:

- **Що?Де?Коли?**: Rating tournament links and OpenQuiz results/audience links.
- **Своя гра**: one tab of a public results Google Sheet with question cards in rows and players in columns, grouped by
  battle, marked `1` / `-1` — the «Швагер-ліга» template («Аналіз кількості взятих») or a similar grid of another tournament:
  `https://docs.google.com/spreadsheets/d/{id}/edit#gid={tab}`. **The `gid` is required** (copy the link with the
  round's tab open; gids differ per document). Attach every tab (league, round) as its own source. A Google Sheets link on a ЩДК package is a display-only link.

Supported links load **synchronously** before the response. Other HTTP(S) links attach as display-only sources.
Attach returns **201**, reload returns **200**, both with a source DTO:

```json
{
  "id": 42, "platform": "rating",
  "url": "https://rating.chgk.info/tournament/13097", "displayUrl": "https://rating.chgk.info/tournament/13097",
  "title": "Назва турніру на платформі", "loadedAt": "2026-10-13T18:40:12Z", "teamsCount": 57, "statsMapped": true,
  "warnings": [], "loadError": null, "resultsAvailableAfter": null, "battlesCount": null,
  "playDatesFilled": false
}
```

`platform` is `rating`, `openQuiz`, `googleSheets`, `upload` or `other`; dates are UTC. For a `googleSheets` source
`teamsCount` is the number of **players** and `battlesCount` the number of played battles (games of 2–4 players);
`battlesCount` is `null` for other platforms. `GET` returns **200** with
`{"sources":[…]}` in attachment order (oldest first); `warnings` is always a string array.
Delete returns **204**. Raw platform payloads and technical exception details are never returned.
For an OpenQuiz audience link the listen token in `url` is masked (`token=***`): it is a credential for open-quiz.com. Once loaded, `displayUrl` holds the public results link.

A failed load is **not an HTTP error**: the source remains attached, `loadError` explains the failure,
and `resultsAvailableAfter` carries an embargo date when applicable. Reload failures preserve previously loaded data.
Loading a Rating tournament into a package **without play dates** also sets `playedFrom`/`playedTo` from the tournament
(Kyiv dates; also when the results are embargoed or not uploaded yet), and an uploaded table sets them from its `played`. Dates already
set are never changed. `playDatesFilled` is `true` when this request set them: the package `version` changed too, so read it again
before the next changeset. In a list it is always `false`.
Invalid/unsupported URLs (a Google Sheets link without `gid`, a Rating/OpenQuiz link on a Своя гра package),
duplicate sources and reloading `other` return **422**
`{"error":"…"}` with the results service's message. Missing packages, packages outside the user's rights
or token allowlist, and sources outside the addressed package return **404** `{"error":"…"}`.
Read-only writes return **403**; exhausted write budgets return **429** with `Retry-After: 60`.

ЩДК per-question statistics map **positionally** in regular and shoot-out groups. When question counts
differ, the affected group degrades to standings-only with a warning. Review `warnings` and `statsMapped`.
Своя гра statistics are per battle (taken / played / wrong answers). Themes, then the questions inside each paired theme,
are paired **by text**, so their order and values may differ from the package's. A question whose text isn't in the
package gets no statistics (in the «Швагер-ліга» template a rewritten question is still attached by its value). A tab
with fewer than half of its themes in the package (e.g. another round's) fails with `loadError` «Вкладка не відповідає
пакету…» and keeps any previous data. `warnings` has at most one line per kind: themes not in the package (their order
numbers in the tab), questions not in the package and questions attached by value (theme number: values), and the count
of questions with another value.
Any attached source (including a failed load or display-only link) makes `hasResults` true and blocks
structural changes, in changesets and in the package editor; field edits remain allowed. Deleting all sources removes that
restriction.

### Uploading results

A ЩДК results table that no supported platform holds (a club's web page, a Word or Excel file) can be uploaded: convert it
to the canonical JSON below and send it. One upload is **one standings table**: two leagues that played the same questions
are two uploads with different titles.

- `POST /api/v1/manage/packages/{id}/results/upload` creates a source → **201**.
- `PUT /api/v1/manage/packages/{id}/results/{sourceId}/upload` replaces the whole content of an uploaded source and keeps
  its id → **200**. Send the complete JSON, not only the changes.

Both answer with the source DTO above (`platform: "upload"`; `url` is `""` without a `sourceUrl`). The request body is the
JSON itself (over MCP, the `results` argument):

```bash
curl -X POST -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  --data-binary @results.json https://questions.com.ua/api/v1/manage/packages/42/results/upload
```

```json
{
  "format": "qh-results/1",
  "title": "Клубна ліга 2003-2004, етап 3, перша ліга",
  "sourceUrl": "https://example.org/results/stage-3",
  "provenance": "Archive copy of the club site, season table 2003-04",
  "played": { "from": "2004-01-17", "to": null },
  "tiebreakLabel": "Рейтинг",
  "questions": [
    { "name": "1", "kind": "regular" },
    { "name": "2", "kind": "regular" },
    { "name": "3", "kind": "regular" }
  ],
  "teams": [
    { "name": "Команда А", "town": "Львів", "points": 2, "position": 1, "tiebreak": 312, "tourPoints": [1, 1], "answers": [1, 0, 1] },
    { "name": "Команда Б", "points": 1, "position": 2.5, "tiebreak": 280, "tourPoints": [1, 0], "answers": [1, 0, 0] },
    { "name": "Команда В", "points": 1, "position": 2.5, "tiebreak": 280 }
  ],
  "notes": ["У джерелі не вказано міста двох команд."]
}
```

(A package of two tours with 2 and 1 questions. Most tables have no per-question data: then leave out `questions` and
`answers`.)

| Field | Required | Meaning and limits |
|---|---|---|
| `format` | yes | Exactly `qh-results/1`. |
| `title` | yes | ≤ 500 characters. The tournament **and** the standings («…, перша ліга», «…, загальний залік»): visitors choose a table by it. Unique among the package's uploads. |
| `teams` | yes | 1–5000 rows. The same name may occur twice. |
| `teams[].name` | yes | ≤ 200. For an unnamed team, what the source prints. |
| `teams[].points` | yes | The total the source prints: correct answers, a number from 0 to 1000, decimals allowed. |
| `teams[].town` | no | ≤ 200. Stored, not shown. |
| `teams[].position` | no | The source's place, above 0. A shared place is the average of the places it covers: 2–4 → `3`, 2–3 → `2.5`. Give it for every team or for none. |
| `teams[].tiebreak` | no | A number that orders teams with equal points, **higher is better**: from −1 000 000 to 1 000 000, at most 4 decimals. Give it for every team or for none. |
| `teams[].tourPoints` | no | Correct answers per regular tour of the package, in tour order: up to 500 whole numbers from 0 to 1000. |
| `teams[].answers` | no | One value per entry of `questions`, in the same order: `1` correct, `0` wrong, `null` no data (a removed question, an unknown answer). |
| `questions` | with `answers` | 1–500, in play order. Both properties are required: `name` (≤ 50, a string) and `kind`: `regular`, `warmup` or `shootout`. Only the regular questions count towards `points` and the package's statistics. |
| `sourceUrl` | no | The public page with the original table (an archive copy is fine): an absolute `http(s)` URL, ≤ 2000. Shown to every visitor, so no links with a token in them. Attaching the same address as a source of its own is then refused as a duplicate. |
| `provenance` | no | ≤ 1000. Where the data came from. Shown only to the package's managers. |
| `played` | no | ISO dates from 1970-01-01 to today: `from` (required) and `to` (not before `from`; `null` or absent for one day). They fill the package's play dates only when both are empty (`playDatesFilled` in the response). |
| `tiebreakLabel` | no | ≤ 30. What `tiebreak` is; default «Рейтинг». |
| `notes` | no | ≤ 20 non-empty strings of ≤ 500. Problems of the source that you noticed; they come back as warnings. |

There is no field for people: leave captains and players out. Strings are trimmed; control characters (line breaks, tabs)
and text-direction overrides are refused. Numbers are plain decimals of at most 30 characters without an exponent, not strings. `null` for an optional field means absent.

**Refused**, and nothing is stored (**422**): an unknown or repeated property, a wrong type, a missing required field, a
value outside its limits, `answers` without `questions` or the other way round, a wrong number of `answers`. The message starts with the path:
`teams[3].points: must be a number from 0 to 1000`. Also refused: a Своя гра package, and a title that another upload of the package has —
replace that upload, or give this table its own title. After a lost response, list the sources first: the upload may be there.
`PUT` on a source that isn't an upload is **404**. A body over 512 KB is **413**.

**Stored with a warning**, so review `warnings` (in Ukrainian) — they usually mean a shifted or misread column:

- the number of `tourPoints` differs from the package's regular tours: no team's tour sums are stored;
- `tourPoints`, or the correct answers to the regular questions, don't add up to `points` (not checked when there is a
  `shootout`, nor the answers of a team with a `null` among them);
- `position` contradicts the order by `points`, then by `tiebreak`;
- `position` or `tiebreak` is missing for some teams: it isn't used for ranking;
- the number of `questions` differs from the package: standings only, `statsMapped` is `false`.

The site keeps the JSON but doesn't give it back, so keep your copy: a deleted upload returns only by uploading it again. Reloading an upload maps it onto the package again — do it after the package's tours or
questions changed.

### Changesets

A changeset is an ordered list of operations applied **atomically**: all of them or none.

```http
POST /api/v1/manage/packages/512/changesets
Authorization: Bearer qh_pat_…
Content-Type: application/json

{
  "requestId": "6f1c4b6e-0d3a-4b8e-9d2f-1a2b3c4d5e6f",
  "expectedVersion": "a3f9…",
  "summary": "Виправлення за листом редактора від 08.10",
  "dryRun": false,
  "operations": [
    { "op": "updateQuestion", "questionId": 501, "set": { "text": "…", "comment": null } },
    { "op": "setQuestionAuthors", "questionId": 501, "authors": [ { "id": 3 }, { "firstName": "Марія", "lastName": "Шевченко" } ] }
  ]
}
```

| Field | Meaning |
|---|---|
| `requestId` | Client-generated UUID, **required to apply**. Retrying with the **same token, package, `requestId` and body** never applies the changeset twice: the stored result comes back with `"replayed": true`. The same `requestId` with a different body (or package) → `409`. Ids are scoped to the token: if you lost a response and must continue with a *different* token, re-read the package (or its history) to find out whether the changeset was applied — or always send `expectedVersion`, which makes a second application fail with `409`. |
| `expectedVersion` | Optional: `version` from `GET /packages/{id}`, or `versionBefore` of a dry run. If the package changed since — through the API or the editor — the changeset is rejected with `409`; re-read and rebuild. |
| `summary` | Optional description (≤ 500 chars), shown in the package history. |
| `dryRun` | `true` previews: the response shows exactly what would change, nothing is saved (no `requestId` needed). |
| `operations` | 1–200 operations, applied in order. Body ≤ 512 KB. |

**Recommended workflow:** `GET` the package → build operations → `dryRun: true` with `expectedVersion` → check the diff → apply with the same `expectedVersion` and a fresh `requestId` (retry with the same id on network errors).

> **Close the package editor while an agent works.** An editor tab opened before the agent's changes goes on showing the old content. It saves only the fields edited in it, but such an edit replaces the agent's text of the same field, and dragging or adding questions and blocks there works from the old order. `expectedVersion` protects the agent from overwriting newer edits, not a stale editor tab from overwriting the agent's. Reload the editor after an agent finished; every applied changeset is listed in the package history.

#### Operations

Common rules (violations → `422` with the operation index):

- `set` objects: a key that is absent leaves the field unchanged; `null` clears an optional field; at least one key; unknown or duplicate keys are rejected (names are case-insensitive).
- Author references (≤ 20 per array): `{ "id": n }` or `{ "firstName", "lastName" }` — both names required, trimmed; an existing author with exactly that name is reused, otherwise one is created. Duplicates are ignored.
- `authors`, `editors` and `tags` **replace the whole list**; `[]` clears it. To add one co-author or tag, send the current entries (ids from the package tree) plus the new one; to remove one, send the rest. Example — keep author 3 and add a new co-author: `{ "op": "setQuestionAuthors", "questionId": 501, "authors": [ { "id": 3 }, { "firstName": "Олена", "lastName": "Коваленко" } ] }`.
- Ids are positive integers. Unknown operation names and properties are rejected.
- Text: question fields, Своя гра theme titles and stages are normalized like in the editor (apostrophes, dashes, special whitespace; `source` keeps apostrophes for URLs); package fields, tour preamble/comment and block fields are trimmed. Whitespace-only optional text is stored as `null`.
- Lengths: package `title` 500, `description` 2000; author names 100 each; tag 100; tour `title` 200, `stage` 100, `comment` 2000; block `name` 200; question `number` 20; `answer`, `hostInstructions`, `acceptedAnswers`, `rejectedAnswers`, `answerForm` 1000 each.

| Operation | Fields | Notes |
|---|---|---|
| `updatePackage` | `set`: `title`, `description`, `preamble`, `playedFrom`, `playedTo` (`yyyy-MM-dd`) | `title` cannot be empty |
| `setPackageEditors` | `authors` | Своя гра: also fills author-less questions whose theme/block has no editors |
| `setSharedEditors` | `value` (bool) | Turning on with no package editors copies the editors in use |
| `setNumberingMode` | `mode`: `global` / `perTour` / `manual` | ЩДК only; renumbers |
| `setTags` | `tags`: names (≤ 30) | Case-insensitive reuse of existing tags |
| `updateTour` | `tourId`, `set`: `title` (Своя гра theme name only), `stage` (Своя гра only), `preamble`, `comment` | `stage`: the name of the stage that starts at this theme; `null` = none starts here, its themes join the previous stage. Allowed with results attached |
| `setTourEditors` | `tourId`, `authors` | Своя гра: a theme that had no editor fills its author-less questions |
| `updateBlock` | `blockId`, `set`: `name`, `preamble` | |
| `setBlockEditors` | `blockId`, `authors` | |
| `updateQuestion` | `questionId`, `set`: `text`, `answer`, `hostInstructions` (ЩДК), `handoutText`, `acceptedAnswers`, `rejectedAnswers`, `answerForm` (Своя гра), `comment`, `source`, `number`, `handoutUrl`, `commentAttachmentUrl` | `text`/`answer` cannot be `null` (use `""`, which warns). `number` only in ЩДК packages with `manual` numbering. Media URLs: see [Media fields](#media-fields). |
| `setQuestionAuthors` | `questionId`, `authors` | |
| `addQuestion` | `tourId`, `blockId`?, `position`?, `set`?, `authors`? | `set` takes the fields of `updateQuestion`, media included. `blockId` is required for (and must belong to) a tour with blocks, forbidden otherwise. Without `authors` it gets the editors of the nearest level that has any: the block, the tour, the package when its editors are shared. `authors: []` creates it without authors. |
| `deleteQuestion` | `questionId` | Media files are kept |
| `moveQuestion` | `questionId`, `tourId`, `blockId`?, `position`? | Across tours and blocks |
| `addTour` | `position`?, `type`?, `set`?, `editors`?, `questions`? (≤ 30 × `{ set?, authors? }`) | A new tour/theme with its questions in one operation. A second warmup/shootout is rejected (use `setTourType`). |
| `deleteTour` | `tourId` | Deletes its blocks and questions; media files are kept. A stage that started at the theme starts at its next theme; a stage with no other theme disappears |
| `moveTour` | `tourId`, `position` (required) | Reported as `orderIndex` changes. Stage names stay in their places (below) |
| `setTourType` | `tourId`, `type`: `regular` / `warmup` / `shootout` | At most one warmup and one shootout: the tour that had the type becomes regular. Своя гра themes are always regular. |
| `addBlock` | `tourId`, `position`?, `set`? (`name`, `preamble`), `editors`?, `questionIds`? (≤ 200) | ЩДК only. A tour **without** blocks: the new block takes all of the tour's questions in order (numbers unchanged), and `questionIds` must be omitted. A tour **with** blocks: the block takes the listed questions of this tour (also ones a block added earlier in the changeset took), keeping their order in the tour; omitted = an empty block. `position` is 0-based among the tour's blocks. Question authors are not changed. |
| `deleteBlock` | `blockId` | The tour's only block: its questions return to the tour, numbers unchanged. Any other block must be empty: move its questions to another block first (`moveQuestion`) or delete them. |
| `moveBlock` | `blockId`, `position` (required) | Reorders the tour's blocks; its questions are renumbered in the new order. Reported as `orderIndex` changes |

Positions are 0-based within the target container (a tour's questions outside blocks, or one block); omitted (where optional) = append; past the end = append. After structural operations questions and tours are renumbered (warmup first, shootout last; Своя гра values follow positions, ranges like `10-30` are kept). In `manual` numbering existing numbers are kept and a new question gets `"0"` unless `set.number` is given. Entities created by a changeset cannot be referenced by later operations of the same changeset — use `addTour.questions` to create a theme with its questions, and `addBlock.questionIds` to fill a new block (no later `addQuestion` or `moveQuestion` can name it).

**Stages when themes move.** A stage's name stays where it is, and what it changes is reported as `stage` changes of the same operation: a theme that started a stage and is moved away leaves the name to the next theme of the stage; the only theme of a stage takes the name along. A theme put right before a stage's first theme joins the previous stage; a theme that starts no stage itself, put before the package's first theme, takes over the stage that starts there. To start a stage at another theme, set `stage` on it and clear the old one.

**Structural operations** (`addQuestion`, `deleteQuestion`, `moveQuestion`, `addTour`, `deleteTour`, `moveTour`, `setTourType`, `addBlock`, `deleteBlock`, `moveBlock`) are rejected when tournament results are attached to the package (`hasResults: true`): per-question statistics are mapped by position. The package editor refuses them too. When one is needed, ask the user, delete all results sources (see "Tournament results"), make the change and attach the results again. The site can't fetch an uploaded table again: keep its JSON.

#### Media fields

`handoutUrl` (the file of Роздатка) and `commentAttachmentUrl` (Ілюстрація до коментаря) are set like other fields, in `updateQuestion`, `addQuestion` and `addTour.questions[]`:

- `null` removes the file from the question.
- Any other value must be the URL of a media file already used in this package (by any question of it, in either field, when the changeset started): as the package tree shows it (`https://questions.com.ua/media/<name>`) or as the path `/media/<name>`. So one changeset can move an image (set it on the new question, `null` on the old one), copy it or swap two, also from a question deleted earlier in the same changeset. Anything else → `422`. The diff shows the stored path `/media/<name>`; an external URL kept from an import can only be removed.
- Once the changeset is applied, a file it replaced or removed is deleted from the server if no question uses it any more (a dry run deletes nothing). `deleteQuestion` and `deleteTour` keep media files.
- A **new** file is uploaded to one question with `PUT /api/v1/manage/packages/{id}/questions/{questionId}/media/handout` (or `…/media/comment`): REST only, with the same token (see [Media upload](#media-upload)).
- Media edits are field edits: allowed when results are attached.

#### Response

```json
{
  "changesetId": 42,
  "dryRun": false,
  "replayed": false,
  "versionBefore": "a3f9…",
  "versionAfter": "7c21…",
  "changes": [
    { "operationIndex": 0, "entity": "question", "id": 501, "label": "Тур 1, запитання 3", "field": "text",
      "before": "…", "after": "…", "kind": null, "snapshot": null },
    { "operationIndex": 1, "entity": "question", "id": 501, "label": "Тур 1, запитання 3", "field": "authors",
      "before": [ { "id": 3, "name": "Марія Шевченко" } ],
      "after": [ { "id": 3, "name": "Марія Шевченко" }, { "id": 17, "name": "Нова Авторка" } ], "kind": null, "snapshot": null },
    { "operationIndex": 2, "entity": "question", "id": 777, "label": "Тур 1, запитання 4", "field": null,
      "before": null, "after": null, "kind": "added", "snapshot": { "id": 777, "text": "…", "authors": [ … ], … } },
    { "operationIndex": null, "entity": "question", "id": 503, "label": "Тур 1, запитання 5", "field": "number",
      "before": "4", "after": "5", "kind": null, "snapshot": null }
  ],
  "created": [ { "operationIndex": 2, "entity": "question", "id": 777 } ],
  "warnings": [],
  "totalQuestions": 37
}
```

Every property is always present (`null` when not applicable).

- Every change is listed with the operation that caused it; renumbering side effects have `operationIndex: null`. A question's `orderIndex` is listed at most once, with its value before and after the whole changeset (for a question deleted later in the changeset: the value in its deletion snapshot) and the last operation that renumbered the questions of its block, or those outside blocks; `null` when it only moved along with the rest of the tour. Diffs stored by earlier versions can list it several times. Question moves (also into or out of a block by `addBlock`/`deleteBlock`) have `field: "location"` with `{ tourId, blockId, position }`; tour and block moves show as `orderIndex` changes. In a dry run a block that `addBlock` creates has no id yet: its snapshot shows `id: null`, and so does the `blockId` of each question moved into it (the snapshot's `questionIds` lists them). The applied changeset shows the real id.
- Added entities have `kind: "added"` and a `snapshot` of their final state; deleted ones `kind: "deleted"` and a full `snapshot` of what was removed. Ids of new entities are `null` in a dry run. A question's snapshot has all its fields with `tourId`, `blockId` and `authors`; a tour's has its fields, `editors`, `blocks` and `questions`; a block's is `{ id, tourId, orderIndex, name, preamble, editors, questionIds }` — its questions by id, in order (a deleted block's questions are not deleted).
- `created` lists new questions, tours and blocks. Authors and tags that a changeset creates (referenced by a name that does not exist yet) are reported in `warnings` — `New author 'Ім'я Прізвище' will be created …` — so check their spelling in the preview.
- `versionAfter` is the package `version` after the changeset (`null` on a dry run; `changesetId` is `null` too) — use it as the next `expectedVersion`. For a dry run use `versionBefore`.

#### History

`GET /api/v1/manage/packages/{id}/changesets?page=1&pageSize=20` (page ≥ 1, pageSize 1–100; beyond the last page → empty list), newest first (`createdAt`, then `id`, descending):

```json
{
  "changesets": [
    { "id": 42, "createdAt": "2026-10-08T21:40:00Z", "userDisplayName": "Іван Петренко", "tokenName": "Claude — пакет 512",
      "summary": "Виправлення за листом редактора", "operationCount": 7, "versionBefore": "a3f9…", "versionAfter": "7c21…" }
  ],
  "totalCount": 1, "page": 1, "pageSize": 20
}
```

`GET /api/v1/manage/packages/{id}/changesets/{changesetId}` returns `{ "changeset": { …summary… }, "operations": [ …as sent… ], "changes": [ …as in the response… ], "warnings": [ … ], "totalQuestionsAfter": 37 }`. A changeset of another package, or a missing one, is `404`.

#### Errors

| Status | Meaning |
|---|---|
| `400` | An empty body, malformed JSON or a wrong type (e.g. `"dryRun": "yes"`, a `requestId` that is not a UUID) — `{ "error": "…", "details": { field: [messages] } }`; no or too many operations; missing `requestId` when applying; `summary` too long |
| `401` | Missing, invalid, expired or revoked token |
| `403` | The token's scope does not allow changes (`read`) |
| `404` | Package not found, or outside the token's rights |
| `409` | `expectedVersion` is stale; `requestId` reused for another request; a concurrent change created the same author/tag (retry); a concurrent change took the same place in the order (re-read and retry) |
| `413` | Body over 512 KB |
| `415` | `Content-Type` is not `application/json` |
| `422` | An operation is invalid: `{ "error": "…", "operationIndex": 3 }` — nothing was saved. Results endpoints: a refused link or upload, `{ "error": "…" }` |
| `429` | Rate limit (`Retry-After`) |
| `503` | Busy: another change is being applied to this package, or the server is processing the maximum number of changesets (or full package reads) at once (`Retry-After: 5`) |

All errors are JSON `{ "error": "…" }` (400 binding errors add `details`). Every applied changeset is recorded in the package history (who, which token, summary, the full diff), visible to the package's editors.

### MCP

The same API as MCP tools at `https://questions.com.ua/mcp` (Streamable HTTP, stateless), with the same token, rights, limits and rules. The server is self-describing: it sends usage instructions when a client connects, `apply_changeset` lists every operation with its fields, and `get_api_reference` (also the resource `questions-hub://docs/agent-api`) returns this whole "Agent API" section. Connect Claude Code with:

```bash
claude mcp add --transport http questions-hub https://questions.com.ua/mcp \
  --header "Authorization: Bearer qh_pat_…"
```

| Tool | REST equivalent |
|---|---|
| `whoami` | `GET /me` |
| `list_packages` (`status`?, `search`?, `page`?, `pageSize`?) | `GET /packages` |
| `get_package` (`packageId`) | `GET /packages/{id}` |
| `delete_package` (`packageId`, `expectedVersion`?) | `DELETE /packages/{id}` (readWrite; drafts only) |
| `publish_package` (`packageId`, `notify`, `expectedVersion`?, `ignoreWarnings` = false) | `POST /packages/{id}/publish` (readWrite; drafts only; the warnings are in the error text) |
| `search_authors` (`search`), `search_tags` (`search`) | `GET /authors`, `GET /tags` |
| `apply_changeset` (`packageId`, `operations`, `dryRun` = **true** by default, `requestId`?, `expectedVersion`?, `summary`?) | `POST /packages/{id}/changesets` |
| `list_changesets` (`packageId`, `page`?, `pageSize`?), `get_changeset` (`packageId`, `changesetId`) | history endpoints |
| `list_results_sources` (`packageId`) | `GET /packages/{id}/results` |
| `attach_results_source` (`packageId`, `url`) | `POST /packages/{id}/results` (readWrite) |
| `upload_results` (`packageId`, `results`) | `POST /packages/{id}/results/upload` (readWrite) |
| `replace_uploaded_results` (`packageId`, `sourceId`, `results`) | `PUT /packages/{id}/results/{sourceId}/upload` (readWrite) |
| `reload_results_source` (`packageId`, `sourceId`) | `POST /packages/{id}/results/{sourceId}/reload` (readWrite) |
| `delete_results_source` (`packageId`, `sourceId`) | `DELETE /packages/{id}/results/{sourceId}` (readWrite) |
| `list_imports`, `get_import` (`jobId`) | `GET /imports`, `GET /imports/{jobId}` |
| `get_api_reference` | this section of the documentation |
| `get_qhub_format` (also the resource `questions-hub://docs/qhub-format`) | the `.qhub` format and the JSON Schema of `package.json` |

**Files do not go through MCP**: a tool call cannot carry a local file. Upload an import, upload a question's image (or audio, video) and download an export with REST and the same token (`curl`, see [Import](#import), [Media upload](#media-upload) and [Export](#export-qhub)); follow the import with `get_import`, check a media upload with `get_package`.

Unlike REST, `apply_changeset` previews unless `dryRun: false` is passed. Results are returned both as JSON text and as structured content. Failures are tool errors carrying the REST error message (operation errors contain `Operation N: …`); `apply_changeset` and the other writing tools with a read-only token are tool errors. Bodies are capped at 512 KB like the REST changeset endpoint.
<!-- agent-reference:end -->

### Agent API implementation

Design, decisions and review notes: `docs/AGENT_API_PLAN.md`.

| Component | Location |
|-----------|----------|
| Tokens (service, auth handler, policies, access helpers) | `Infrastructure/AgentApi/` |
| Changeset parser, engine, transactional service | `Infrastructure/AgentApi/Changesets/` |
| Endpoints | `Controllers/Api/Manage/` (read side shared with MCP: `Infrastructure/AgentApi/AgentPackageReader.cs`) |
| Imports, exports | `Infrastructure/AgentApi/AgentImportService.cs`, `AgentPackageExporter.cs`; `Infrastructure/Import/` (pipeline, `ImportJobLifecycle`, limits), `Infrastructure/Export/QhubExporter.cs` |
| Media upload | `Controllers/Api/Manage/ManageMediaController.cs` (reads the form only after the checks), `Infrastructure/AgentApi/AgentMediaService.cs` (checks, save, changeset via `ExecutePrecharged`), `Infrastructure/Media/MediaSignature.cs` |
| Draft deletion | `ManagePackagesController.Delete`, `Infrastructure/AgentApi/AgentPackageDeleter.cs` (package lock; checks and row delete in one Repeatable Read transaction); the deletion itself is `PackageService.StagePackageDeletion` + `CompletePackageDeletion` (files, caches), shared with the editor's delete |
| Publishing | `ManagePackagesController.Publish`, `Infrastructure/AgentApi/AgentPackagePublisher.cs` (strict request body, rights, budget, statuses, log line); the publication itself is `Infrastructure/PackagePublisher.cs`, shared with the editor's «Опублікувати»: package lock, checks and save in one Repeatable Read transaction, then the caches and the Telegram post outside the lock. See [PUBLISHING.md](PUBLISHING.md) |
| MCP tools | `Infrastructure/AgentApi/Mcp/AgentMcpTools.cs` (mapped by `MapAgentMcp`) |
| Entities | `Domain/PersonalAccessToken.cs`, `Domain/PackageChangeset.cs` |
| Token UI | `Components/Account/AgentTokens.razor`, `Components/Pages/Admin/AgentTokensAdmin.razor` |

---

## Implementation

| Component | Location |
|-----------|----------|
| API controllers | `Controllers/Api/V1/` |
| API key auth handler | `Infrastructure/Api/ApiKeyAuthenticationHandler.cs` |
| API key service | `Infrastructure/Api/ApiKeyService.cs` |
| ApiClient entity | `Domain/ApiClient.cs` |
| Rate limiting (both layers) | `Infrastructure/RateLimiting/` (`RateLimitingExtensions.AddRateLimiting`, `ClientRateLimiter`) |
| Nginx rate limiting | `infra/nginx/questions.com.ua.conf` |
| Admin key management | `Components/Pages/Admin/ApiKeys.razor` |
