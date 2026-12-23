# Agent API: complete package editing (media, blocks, draft deletion) — Plan

Goal: a local agent with a personal access token can do everything to a package that the package editor does, except
publishing (added since: `AGENT_API_PLAN.md` → "Publishing a draft"). Motivating case (2026-12-19): an agent had to attach a table image to an existing question. The Agent API
could not change media, so it re-imported the whole package as a new draft and asked the owner to delete two drafts by hand.
The API could not delete them either.

Branch: `feature/agent-editing`. This document is the source of truth: decisions, contracts, steps, progress log.
Background: `AGENT_API_PLAN.md` (engine, audit, locks) and `API.md` → "Agent API" (the contract served to agents).

## Decisions (2026-12-19)

| # | Topic | Decision |
|---|-------|----------|
| 1 | Media | **Design A:** one REST call uploads a file to one question field, applied as a normal one-operation changeset (lock, `expectedVersion`, history, write budget). Changesets also accept `handoutUrl` / `commentAttachmentUrl`: `null` removes, or a media URL already used in the same package (move/copy). No staging table. Rejected: staged uploads (table, expiry, sweeper, orphan files) |
| 2 | Package delete | REST + MCP, **drafts only** |
| 3 | Blocks | Now: `addBlock`, `deleteBlock`, `moveBlock` changeset operations |
| 4 | Write budget | `agent.write` 20 → **40**/min |
| 5 | `MediaController` | Unused (`/api/media/...`, cookie auth, no callers): delete |
| 6 | Out of scope | Publishing a draft (it posts to Telegram; added since: `AGENT_API_PLAN.md` → "Publishing a draft"); archive/unpublish, access level, publication date; creating an empty package (import covers it); media of deleted questions (kept, as in the editor) |

## Shared contracts

### Media fields in changesets (Step 1)

- `set` of `updateQuestion`, `addQuestion` and `addTour.questions[]` accepts `handoutUrl` and `commentAttachmentUrl`.
- `null` clears the field. A string must normalize to `/media/<name>`: either that path, or an absolute `http(s)` URL
  (what `get_package` returns) whose path is used. `<name>` must pass `MediaSecurityOptions.IsAllowedMediaFileName`.
- A non-null value must be **(a)** a URL that a question of this package used **when the changeset started** (either
  field; so an image can be moved, copied or swapped, also away from a question deleted in the same changeset), or
  **(b)** in the set of new URLs the calling service allows for this request (only the upload endpoint passes one).
  Anything else → 422: `'handoutUrl' must be null or the URL of a media file already used in this package. Upload a
  new file with PUT /api/v1/manage/packages/{id}/questions/{questionId}/media/handout.`
- Diff and snapshots show stored (relative) values. Media edits are field edits: allowed on packages with results.
- **Released media:** the engine reports every old URL that a `set` replaced or cleared. After a **confirmed commit**
  of a fresh apply (not a dry run, not a replay), the changeset service calls `MediaService.DeleteIfUnreferenced` for
  each, still under the package lock. A failure there is logged, never returned. Deleting questions or tours keeps
  their media files (unchanged).
- The editor's question save does not write media fields, so a stale editor tab cannot undo an agent's media change.

### Media upload (Step 2)

`PUT /api/v1/manage/packages/{packageId}/questions/{questionId}/media/{target}`, `target` = `handout` | `comment`
(case-insensitive; anything else → 400 JSON from the controller: a route-constraint miss would not reach it and so
could not answer in the API's JSON error shape).

- Auth: `AgentWrite` policy semantics — read-only token → 403. Package outside the token's rights, or a question not in
  that package → 404. **All checks and the write-budget charge happen before the body is read** (follow
  `ManageImportsController`: no action parameters that bind the form).
- Body: `multipart/form-data` with exactly one `file` part, optional text parts `expectedVersion` and `summary`
  (≤ 500). Anything else → 400. `[RequestSizeLimit]` 55 MiB, `FormOptions.MultipartBodyLengthLimit` the same.
- Validation → 422 with the editor's Ukrainian messages: `MediaService.ValidateFile` (extension, empty, per-type size:
  image 10 MB, video 50 MB, audio 20 MB) plus a **content signature check** matching the extension's type (PNG, JPEG,
  GIF, WEBP `RIFF…WEBP`, MP4 `ftyp` at offset 4, WebM `1A45DFA3`, MP3 `ID3` or a frame sync, OGG `OggS`, WAV `RIFF…WAVE`).
- Flow: save the file (`MediaService.UploadAsync`, random name) → run the changeset
  `[{ "op": "updateQuestion", "questionId": Q, "set": { "handoutUrl": "/media/<new>" } }]` (or `commentAttachmentUrl`)
  with a server-generated `requestId`, the given `expectedVersion`/`summary`, and the new URL as allowed → if the result
  is not a fresh successful apply, delete the new file. The old file goes through "released media" (Step 1).
- The write budget is charged **once** per upload (the changeset execution must not charge it again).
- Not idempotent (no `requestId`): a retry uploads again and replaces the image with the same content; with
  `expectedVersion` a retry after a lost response gets 409 instead. Documented.
- Response 200: `{ "mediaUrl": "<absolute URL>", "changeset": <changeset response as for POST …/changesets> }`.
  Errors are JSON `{ "error": "…" }`: 400, 403, 404, 409 (stale `expectedVersion`), 413, 422, 429 (`Retry-After`), 503.
- nginx: `/api/v1/manage/` caps bodies at 1 MB; widen the imports regex location (55m, `proxy_request_buffering off`)
  to also match this route. Manual deploy (human gate); until then files over 1 MB get nginx's 413.
- MCP: no upload tool (a tool call cannot carry a file). The server instructions, `apply_changeset` description and
  `docs/API.md` explain: upload with REST + the same token; move/remove with `apply_changeset`.
- `MediaController` and the DTOs only it uses (`Controllers/Dto/MediaDto.cs`) are deleted; drop its mentions in
  `docs/MEDIA_SETUP.md` (endpoint table) and `docs/SITE_SPECIFICATION.md` (internal endpoints, controller list).

### Block operations (Step 3)

Що?Де?Коли? only (Своя гра → 422). Structural: rejected when results are attached (the guard's message names blocks).
New blocks cannot be referenced by id later in the same changeset; their questions are given inline.

| Operation | Properties | Semantics |
|---|---|---|
| `addBlock` | `tourId`, `position`?, `set`? {`name`, `preamble`}, `editors`?, `questionIds`? | Tour **without** blocks: the new block takes all of the tour's questions in order; `questionIds` must be omitted. Tour **with** blocks: the block takes the listed questions (existing ids, all in this tour; also ones in a block added earlier in this changeset), keeping their current order; omitted = empty block. `position` is 0-based among the tour's blocks, omitted = append. No author changes. |
| `deleteBlock` | `blockId` | The tour's **only** block: its questions return to the tour (order kept). Otherwise the block must be empty → 422 «move its questions first (moveQuestion) or delete them». Remaining blocks reindexed. |
| `moveBlock` | `blockId`, `position` (required) | Reorders blocks within the tour. |

Diff: blocks `kind: "added"` (snapshot: id, orderIndex, name, preamble, editors, question ids) / `"deleted"` (frozen
snapshot); questions that change block get a `location` record; block `orderIndex` changes recorded; renumbering
side effects as usual. `created` lists new blocks. History UI (`ChangeDisplay`) describes added/deleted blocks.

Engine invariant to respect: **unsaved entities have id 0 under Npgsql** (two new blocks share id 0). Containers and
ordering must use the `Question.Block` reference for new blocks, never `BlockId`; `PackageRenumberingService`
(`GetOrderedQuestions`, shared with the editor) must not build a dictionary keyed by block id over unsaved blocks.
Saving must give every moved question the right `BlockId` — a **Postgres integration test** with two new blocks in one
tour proves it.

### Draft deletion (Step 4)

`DELETE /api/v1/manage/packages/{id}?expectedVersion=…` (optional) and MCP tool `delete_package` (`packageId`,
`expectedVersion`?; `Destructive = true`).

- Read-only token → 403; outside the token's rights → 404; status not `draft` → 409 «Only drafts can be deleted through
  the API…»; stale `expectedVersion` → 409; busy → 503. Success → 204 (MCP: a short confirmation text).
- Under `PackageWriteLocks` (no interleaving with a changeset or results load); status, rights and version checked
  inside the lock. Charges `agent.write`.
- Reuses the deletion of `PackageService.DeletePackage` (refactored into an authorization-free core used by both the
  UI path and the agent path): media files, the package's upload folder, its import job, the row (tours, questions,
  changesets and results cascade). A media file is deleted only if no question **outside** this package uses it.
- Logged at Information: user id, token id, package id and title. The package's change history is deleted with it.
- Package-list cache invalidated.

### Write budget (Step 5)

`RateLimits:AgentWritePerMinute` 20 → 40 (`appsettings.json`, docs).

## Steps

Each step: implementer → (deep: reviewer on another model, ≤ 2 rounds) → commit on the branch with its log line.
Related tests per step; the full suite and a clean build at the end. Docs that the reference test keeps in step
(`AgentApiReferenceTests`: parser operation list ↔ `docs/API.md` ↔ `ApplyChangesetDescription`) change in the same step.

1. **Media fields in changesets** — deep.
   Files: `Changesets/ChangesetEngine.cs`, `PackageChangesetService.cs` (allowed-new-media parameter on an internal
   execute overload, released-media cleanup after commit), `Mcp/AgentMcpTools.cs` (description), `Mcp/AgentApiReference.cs`
   (instructions: drop "Media cannot be changed here"), `docs/API.md` (fields, rules), tests.
   Exit: unit (InMemory engine: null/existing/move/swap/absolute URL/invalid name/foreign URL/addQuestion and
   addTour media/dry run releases nothing) + Postgres (`ChangesetServiceTests`-style: released file deleted after
   commit, kept while another question uses it, untouched on failure and dry run) + `AgentApiReferenceTests`.
2. **Media upload endpoint** — deep.
   Files: new controller under `Controllers/Api/Manage/`, a service under `Infrastructure/AgentApi/` (or `Media/`),
   signature checker in `Infrastructure/Media/`, delete `Controllers/MediaController.cs` + `Controllers/Dto/MediaDto.cs`,
   `infra/nginx/questions.com.ua.conf`, `docs/API.md`, MCP instructions, tests. Also the image half of the stale
   "re-import to add images" guidance: `docs/API.md` → Import ("Changesets cannot create media or blocks…") and the
   Importing paragraph of `AgentApiReference.Instructions` ("Changesets cannot add images or blocks…").
   Exit: unit (signature checker per type, mismatches) + HTTP integration (happy path: file on disk, question updated,
   history row, version changed; replace deletes the old file; comment target; read-only 403 and outside rights 404
   without the body being read; question of another package 404; non-multipart/extra parts 400; bad extension, empty,
   oversized, wrong signature 422; stale `expectedVersion` 409 leaves no new file; budget 429).
3. **Block operations** — deep.
   Files: `ChangesetOperations.cs` (parser, `OperationNames`), `ChangesetEngine.cs`, `ChangeRecord.cs` (block
   snapshots, location by reference), `ChangeDisplay.cs`, `PackageRenumberingService.cs` (unsaved-block safety),
   MCP description, `docs/API.md` (incl. the blocks half of the Import paragraph and of the server instructions'
   Importing paragraph), tests.
   Exit: unit (engine: each op and its 422s, Своя гра, results guard, renumbering, diff/`created`, dry run; renumbering
   service: editor path unchanged) + Postgres (two new blocks in one tour saved with correct `BlockId`s; delete
   last block; move) + `AgentApiReferenceTests` + `ChangeDisplay` tests.
4. **Draft deletion** — deep.
   Files: `PackageService.cs` (core split), new endpoint (in `ManagePackagesController` or its own), a service in
   `Infrastructure/AgentApi/`, `Mcp/AgentMcpTools.cs`, `docs/API.md`, tests.
   Exit: HTTP integration (draft → 204, rows and files gone; published/archived → 409; read-only → 403; other user's /
   outside allowlist → 404; stale `expectedVersion` → 409; MCP tool) + existing `PackageService` tests.
5. **Write budget + docs** — light.
   `appsettings.json`, `docs/API.md` (limits), `docs/AGENT_EDITS.md` (attach an image: render, upload, verify),
   `docs/BACKLOG.md` + `AGENT_API_PLAN.md` deferred lists (media/blocks/delete done), `docs/QHUB_CONVERSION.md`
   and `docs/PACKAGE_IMPORT.md` statements that changesets cannot add images/blocks.
6. **Finish** — full suite + clean build; final review of `git diff main...HEAD` (fresh reviewer); end-to-end on a
   local run (curl + MCP: upload, replace, move, remove, blocks, delete a draft; history panel; public page shows the
   image); /learn; squash-merge on the owner's OK.

## Human gates

- **Push** `main` after the squash-merge (the owner). CI runs on pushes to `main` and on pull requests, not on
  branch pushes; CD deploys only when that CI run passes.
- **nginx** after the deploy: copy `infra/nginx/questions.com.ua.conf` to the VPS and reload (commands in
  `VPS_DEPLOYMENT.md`). Until then uploads over 1 MB get 413. Prepared in the private ops repo (kept outside this
  repo, 2026-12-19): a pending-deploy entry with the exact commands and the updated upload-limits table
  (the `MediaController` row goes; the agent media upload's 55 MiB comes in).
- **The `qh-upload` skill** (done 2026-12-19): moved into the repo as `.claude/skills/qh-upload/`; it now fixes
  images, blocks and broken drafts with the operations above.

## Risks

- **Orphaned new file** if the process dies between saving the file and the changeset commit. Rare; bounded to one file;
  the media-orphan cleanup tool in the backlog covers it.
- **Uncertain commit** (connection lost after commit, confirmed by replay): released media of that attempt are not
  deleted. Rare; same backlog item.
- **History after deletion:** a deleted draft takes its change history with it; the log line is the only record.
- **Block engine:** id-0 aliasing of unsaved blocks (see contract) — the Postgres test is mandatory.
- **Editor media handlers vs a changeset (accepted, narrow):** the editor's upload/delete handlers do not take
  `PackageWriteLocks`. A changeset that copies image A to another question can commit after the editor cleared A on
  the original question and deleted the file (`DeleteIfUnreferenced` saw no committed reference) → a reference to a
  missing file. `expectedVersion` cannot catch it (different rows). Mitigation today: "close the editor while an agent
  works". Fix if it ever bites: take the package lock in the two editor handlers.

## Progress log

- 2026-12-19 — Plan written; decisions above. Branch created from `main` (`ea0793e`).
- 2026-12-19 — Step 1 (media fields in changesets): Engine accepts handoutUrl/commentAttachmentUrl (null, URL already in the package, or caller-allowed new URL); released media deleted after a confirmed fresh commit under the package lock; ExecutePrecharged (no budget charge, allowed new media) for Step 2. Review: 1 round, agree; should-fix → stale import guidance moved to Steps 2/3, editor-handler race recorded in Risks (accepted).
- 2026-12-19 — Step 2 (media upload endpoint): PUT …/questions/{id}/media/handout|comment → one changeset via ExecutePrecharged; checks + write budget before the body is read; MediaSignature content check; bad target → 400 JSON (no route constraint); MediaController/MediaDto deleted; nginx regex location widened (55m). Review: 1 round, agree; nits fixed: exception-path cleanup, summary file-name sanitizing, form value limits, MiB in docs.
- 2026-12-19 — Step 3 (block operations): addBlock/deleteBlock/moveBlock (ЩДК only, structural). Engine keys containers by the Question.Block reference (unsaved blocks share id 0), PlaceInBlock sets the reference through the change tracker; location diff values resolve ids at formatting time; block snapshots; renumbering tolerates unsaved blocks. Deviation: PackageGraph.Save saves in two phases because the unique index (TourId, OrderIndex) on blocks makes EF report a circular dependency for any reorder. Review: 2 rounds — blocking (moveQuestion then addBlock saved the question in the old block) fixed + Postgres coverage added; agree. Found: the editor's block drag-reorder likely hits the same index cycle (pre-existing; asked the owner).
- 2026-12-19 — Step 4 (draft deletion): DELETE /api/v1/manage/packages/{id}?expectedVersion= + MCP delete_package (destructive). Rights, draft status, expectedVersion and the row delete in one Repeatable Read transaction under the execution strategy, inside PackageWriteLocks (a concurrent editor publish → 40001 → retry → 409). PackageService core split into StagePackageDeletion / CompletePackageDeletion (post-commit, uncancellable: unreferenced media only, folders, list cache — the editor's delete now invalidates the cache too). Review: 2 rounds — should-fix: atomic draft check, cleanup after client disconnect; agree.
- 2026-12-19 — Step 5 (write budget + docs): agent.write 20 → 40/min; AGENT_EDITS.md media/blocks/draft-delete runbook; BACKLOG, AGENT_API_PLAN deferred lists, CLAUDE.md docs table updated. Light review by the orchestrator. (`QHUB_CONVERSION.md`/`PACKAGE_IMPORT.md` needed no change: no stale statement.)
- 2026-12-19 — Branch rebased onto `main`: a commit from a concurrent session in the same checkout had landed on the branch; `main` already had the identical patch, so the rebase dropped it.
- 2026-12-19 — Finish: clean build; unit 1969 passed (2 skipped, pre-existing), integration 209 passed. Final review (whole branch): no blocking; should-fix → media upload gets the imports' upload deadline (408) and in-flight caps (2 per user → 429, 4 per server → 503); the token page and `AUTHENTICATION.md` say readWrite tokens can delete drafts. Also: the editor's package delete now removes every import job of the package (not just the first) and deletes only `/media/…` files no other question uses. Re-check: agree.
- 2026-12-19 — End-to-end on a local run against the dev DB, with a temporary token, on a draft copy of a real ЩДК package with blocks: upload a 2 MB handout; replace a comment illustration (the old file is deleted); a stale `expectedVersion` gives 409 and leaves no file; move an image by its absolute URL from `get_package` (normalized; the file is kept); a URL from another package gives 422; remove an image (the file is deleted); addBlock / moveBlock / deleteBlock, including the only-block and empty-block rules (the tour restored exactly); the public page shows the new blocks and images; delete refused while published (409) and with a stale version (409), then 204: rows, history, import job and all 43 files gone, the source package's files intact. Doc fixes: a dry run shows `blockId: null` for a block added in the same changeset; Git Bash's curl turns a Cyrillic upload `summary` into `???` (use `curl.exe`). Not checked: the editor's history panel was not opened at all (the stored records were read through the API; `ChangeDisplayTests` cover the text helper, not the markup). Gate before the merge: open an added-block and a deleted-block changeset in the panel.
- 2026-12-19 — History panel checked in Chromium (Playwright) on a draft with four agent changesets (image upload, added block, moved block, deleted block): every entry opens, the block snapshots expand to name, preamble, editors and questions, no page errors, and the live connection survives the clicks. Editor block reorder fixed (the owner's decision): `ReorderBlocks` gives every block of the tour a fresh position and saves through `PackageGraph.Save` in one transaction (`BlockReorderPostgresTests` reproduce the old "circular dependency" failure); the drag handler calls it and reloads on failure. Block cards got `@key`: the drag script does not undo an upward move, so without it the page kept showing the old order after a successful save. Up and down drags checked in the browser against the database.
- 2026-12-19 — Final suite after the editor fix: clean build; unit 1969 passed (2 skipped, pre-existing), integration 213 passed.
