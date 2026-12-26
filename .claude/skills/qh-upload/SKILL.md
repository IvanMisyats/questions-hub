---
name: qh-upload
description: Upload a question package (DOCX or .qhub) to questions.com.ua — import it as a draft, review the parsed result against the source and fix it, then attach results (rating.chgk.info tournaments for ЩДК, Google Sheets tabs for Своя гра) and play dates. Use when Ivan says "upload this package", "завантаж пакет", "залий на сайт", or hands over a package file for questions.com.ua.
---

# qh-upload — put a package on questions.com.ua

Ivan's workflow on top of the site's Agent API. The contract is the API itself (`get_api_reference`, or
`docs/API.md` "Agent API"); the conventions live in the repo docs named below. Paths are relative to the repo root.

- **MCP server** `questions-hub` (tools `mcp__questions-hub__*`): acts as the token's user (`whoami` shows the
  scope). Use it for everything except moving file bytes.
- **Token for curl** (uploads): kept outside the repo, in the file named by the environment variable
  `QH_TOKEN_FILE` (a line `mcp_token:<token>`): `tok=$(sed -n 's/^mcp_token://p' "$QH_TOKEN_FILE" | tr -d '\r\n ')`.
  If `QH_TOKEN_FILE` is unset, ask Ivan. Never print the token, put it in files, or pass it to anything but the
  `Authorization` header.
- Every write is shown to Ivan first (changeset `dryRun`, the results mapping) and applied only after his OK.
  Read-only steps need no confirmation.

## 1. Read the source

- The file: the path Ivan gave, or ask. Extract the text with the script next to this skill (standard
  library only, no pandoc or python-docx needed):
  `python -I -X utf8 .claude/skills/qh-upload/docx_text.py "<file.docx>" --numbers`.
  Note: title, editors, date/tournament, game type, tours (themes) with question counts and numbering,
  handouts/images (`[image]`), authors per question.
- **Game type**: Своя гра (`shvager`) when it is themes of questions valued 10/20/30/40/50; otherwise ЩДК (`www`).
- **Duplicate check**: `list_packages` with `search` = a distinctive part of the title (try a shorter form and the
  year too). A match → stop and ask Ivan.

## 2. Upload

```bash
/c/Windows/System32/curl.exe -sS -H "Authorization: Bearer $tok" -F "file=@<path>" -F gameType=<www|shvager> \
  https://questions.com.ua/api/v1/manage/imports
```

- Use **Windows' `curl.exe`**: Git Bash's curl cannot open a file whose path has Cyrillic letters (exit 26).
  The Cyrillic file name reaches the site intact.

- `202` with the job. **Not idempotent**: if the response is lost, check `list_imports` before uploading again.
- Poll `get_import(jobId)` every ~5 s until `succeeded` or `failed` (`retrying` waits on its own; `nextRetryAt`).
- `failed`: report `errorMessage` (Ukrainian, from the parser). Layout problems → step 3's offline path.

## 3. Review the draft against the source

`get_package(packageId)` and compare with the source, then give Ivan a short report: what matches, what doesn't, the fix.

- The job's `warnings` (the parser's): explain each.
- Per tour (theme): question count and numbers; warmup/shootout tours.
- Each question: text/answer boundary; an answer or text containing «Коментар:», «Джерело:», «Залік:» means a
  mis-split; accepted/rejected answers; comment; source; authors. Tour/block editors.
- Handouts and images: every one in the source should be on some question. A table in the source becomes flat
  question text, and text hidden by a black highlight comes out readable: render the table as an image
  (`docs/QHUB_CONVERSION.md` → "Tables and hidden text") and upload it as the question's handout (below). A question
  with a picture handout and a text handout saying the same thing keeps only the picture (`handoutText: null`).
- Package title, preamble, dates. **Not kept in preambles** (Ivan, 2026-12-19; `updatePackage` / `updateTour`):
  - host-only reading conventions: the «ВСТУПНА ЧАСТИНА» list / «У квадратних дужках … дані вказівки ведучому;
    … наголоси …», «[Ведучому: прочитати преамбулу …]», a bare «ПРЕАМБУЛА» heading;
  - the moratorium sentence («Діє мораторій на обговорення … до <дата>»): a published package is public.
  Keep notes addressed to players and anything that explains the package (paired questions, a bonus question).
- **Fix** with `apply_changeset` — preview (`dryRun` default) with `expectedVersion`, show the diff, apply with a new
  `requestId` after OK. Conventions: `docs/AGENT_EDITS.md` (pasted text only identifies a question; theme authors).
- **Images, blocks, a broken draft** (`docs/AGENT_EDITS.md` → "Media, blocks and draft deletion"):
  - a missing or wrong image: upload it to the question (`PUT …/questions/{qid}/media/handout`, or `/comment` for
    the comment illustration, with `curl.exe`); move or remove one with a changeset (`handoutUrl` /
    `commentAttachmentUrl`);
  - a wrong grouping into blocks: `addBlock` / `deleteBlock` / `moveBlock` (ЩДК only);
  - a structure changesets can't fix: convert offline to `.qhub` (`docs/QHUB_CONVERSION.md`, format:
    `get_qhub_format`), upload that (step 2), then delete the broken draft with `delete_package` — drafts only, it
    can't be undone, so confirm the package id with Ivan first.
- **Structure before results**: attached results block structural changes, in changesets and in the editor (`hasResults`).
  Afterwards it takes deleting all sources and attaching them again: ask first, and keep the JSON of an uploaded table.

## 4. Tournaments, results, dates (ЩДК only)

```bash
python -I -X utf8 tools/rating/find_tournaments.py <packageId> --token-file "$QH_TOKEN_FILE"
```

Follow `docs/RATING_SITE.md` ("Finding the tournaments of a package", "Pitfalls", "Ivan's conventions"):
show the mapping (package → tournaments with links, editors, type, dates) and wait for OK; attach **every** version
with `attach_results_source`; check each source's `warnings`, `statsMapped`, `loadError`; fill **only empty**
`playedFrom`/`playedTo` (min start / max end, Kyiv dates) with an `updatePackage` changeset. Count mismatches are
listed for Ivan, not attached. Not on the rating → say so, don't force a match.

**Results in another format** (a club page, a Word or Excel table):

1. Convert each standings table to `qh-results/1` (`docs/API.md` → "Uploading results"); two leagues are two uploads. Leave out
   captains and players. A shared place is the average of the places it covers.
2. Show the user the mapping before the upload: which column became `points`, `position`, `tiebreak` and `tourPoints`, the number
   of teams, the first and the last three rows, and what the source leaves unclear. Wait for OK.
3. Upload with `upload_results`, or with `POST …/results/upload` when the JSON is large. After a lost response list the
   sources first.
4. Read `warnings`: they usually mean a shifted or misread column. Fix the JSON and send it with `replace_uploaded_results`.
   `playDatesFilled: true` means that the package's version changed.

## 5. Results of a Своя гра package

Results are tabs of a public Google Sheet. The reference is `docs/SHVAGER_RESULTS.md`: which tables load, and what each
warning means.

- **One tab = one source.** Every league and every round has its own tab: attach each to the package that holds its round (all
  of them to one package with stages), with the link that has its own `gid` (`…/spreadsheets/d/{id}/edit#gid={tab}`). Skip statistics and standings tabs.
- **Show the mapping first** (package → tab names with links) and wait for OK. Then `attach_results_source`, one call per tab.
- Check each source: `loadError` null, `statsMapped` true, `teamsCount` (players) and `battlesCount` as in the tab, and an
  explanation for every line of `warnings`. Another league's edition of a round shares only a part of the questions, so
  «Запитань таблиці, яких немає в пакеті» is normal there.
- «Вкладка не відповідає пакету» = another round's tab: delete the source and attach the right one. Don't edit the package's
  texts to make a tab fit.
- A sheet has no dates: set empty `playedFrom`/`playedTo` with an `updatePackage` changeset when the source material tells them.

## 6. Finish

- Links: `https://questions.com.ua/package/<id>` and the editor `https://questions.com.ua/manage/package/<id>`.
- The package stays a **Draft** unless the user asks to publish it. Then ask whether to post to the Telegram channel, check the content
  and `accessLevel` with `get_package`, and call `publish_package` with that `notify` and the `version`. For several packages suggest
  `notify: false` (each `true` is a separate post) and publish them in the wanted order: the last one comes first on the home page.
- One-paragraph summary: what was imported, fixed, attached, and anything left for Ivan.
