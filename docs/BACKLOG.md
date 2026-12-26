# Backlog

Planned features and fixes in one place. Each item points to the doc that holds its design notes or context. Last reviewed 2026-10-10.

Security findings are **not** listed here: this repository is public, so open vulnerabilities are tracked privately until they are fixed.

## Features

1. **Package export and import through the agent API / MCP** — the next feature.
   - `.qhub` download with a token, for a local backup job of all packages.
   - Import through MCP: the user's agent converts a local DOCX to `.qhub` following the spec, and the package is uploaded as a Draft.
   - Design sketch: `AGENT_API_PLAN.md` → "Next feature".
2. **Agent API follow-ups** (`AGENT_API_PLAN.md` → "Deferred / follow-ups")
   - Revert a changeset. The audit already stores before/after values and snapshots of deleted entities.
   - Orphan author/tag cleanup after changesets.
   - Per-entity REST endpoints, if a UI client ever needs them.
3. **Results and statistics** (`Stats_plan.md`, `SHVAGER_RESULTS.md`, `RESULTS.md` → "Deferred")
   - Uploaded results (`RESULTS_UPLOAD.md` → "Known limitations"): reading an uploaded JSON back through the API, places for some
     teams only, a tie-break where lower is better, a hint that the tours changed after the upload, a warning about a likely
     duplicate table.
   - Своя гра per-game results with player names (stored already — display only), the per-league (А/Б/В) split,
     season standings (needs a season/series concept).
   - Results sources: an editable title, a warning when a reload brings fewer questions than before, dropping a source
     whose first load failed.
   - Statistics in the public API v1.
   - Results in the `.qhub` export.
   - Per-question "which teams answered" view. The data is already stored in `TeamResult.ResultsByQuestionJson`.
   - Auto-polling of embargoed tournaments.
4. **Своя гра** (`SHVAGER_PLAN.md`)
   - Full-text search over theme titles and Форма (needs a denormalized column).
   - Remember the home-tab choice on the client.
   - One representation of the game type in the public API: the list returns a numeric `type`, the detail a string `gameType`.
5. **Import pipeline** (`PACKAGE_IMPORT.md` → "Future Improvements")
   - DOC support via conversion (Gotenberg/LibreOffice).
   - PDF with OCR.
   - Retry failed jobs from the UI.
   - Scheduled cleanup of job folders.
   - Drop host-only reading conventions and moratorium sentences from package and tour preambles at import
     («ВСТУПНА ЧАСТИНА», «[Ведучому: прочитати преамбулу …]», a bare «ПРЕАМБУЛА» heading, «Діє мораторій …»);
     the rules are in `QHUB_CONVERSION.md` → "Conventions agreed with Ivan".
6. **Accounts** (`AUTHENTICATION.md`)
   - Manual admin approval of registrations.
   - Ideas, not committed to: 2FA, account deletion (GDPR), social login.
7. **Media** (`MEDIA_SETUP.md`)
   - Thumbnails.
   - A cleanup tool for orphaned media (agent uploads can also leave a rare orphan: process death between saving the file and the commit).
   - CDN.
8. **Favorites follow-ups** (`FAVORITES_PLAN.md`)
   - Read access through the agent API / MCP («list my favorites from 2026»).
   - Export the filtered list (e.g. for a «best of the year» vote).
   - Named collections, private notes per favorite.

## Fixes and technical debt

### Defects

- **Home page: the second page repeats packages.** The server renders 24 cards (`Home.razor`, `PageSize`), but `home-filters.js` asks the list endpoint for a page without a size and gets the default 21 (`PackageListController`). So page 2 shows three packages of page 1 again, and a refresh of the same address shows another set.
- **Home page: two texts for one state.** With only a tag chosen, the server writes «Пакетів на сайті» above the list and `home-filters.js` writes «Знайдено»; the text of an empty list differs too.
- **An old editor tab undoes numbers and order.** `ManagePackageDetail.razor` saves the whole form from the page's memory: `SaveTourAsync` writes the old `Tour.Number`, `SaveEditingQuestionAsync` the old `Question.Number`, `SaveBlockAsync` the old `Block.OrderIndex`. A move or a renumbering made in another tab or by an agent is undone by a save that changed only a text. `PackageCard.CopyEdits` already writes only what the user edited; do the same here. The wider risk (two people editing the same text) stays accepted: `AGENT_API_PLAN.md` → "Risks & Notes"; a concurrency token (`xmin`) on `Question` would close it.
- **Structure of a package with results (the owner decides).** The changeset engine refuses to add, delete or move questions, tours and blocks when results are attached (`RequireNoResults`), because results refer to questions by position. The editor allows it without a warning and does not take the package's write lock. Either the editor refuses too, or it warns.

### Architecture

Improvements that keep the site's behaviour, in the order worth doing them.

1. **Dependencies and warnings.** Keep versions in one place (`Directory.Packages.props`), update the packages, let Dependabot propose the next updates, and clear the analyzer warnings (about 70), so that a new one is noticed.
2. **Home page cards are written twice**, in `Home.razor` and as string templates in `home-filters.js` (`renderPackageCard`); every change of a card has to be made in both, and the two defects above come from this. Let the server return the list as an HTML fragment and the script swap it in.
3. **The package page loads its graph in one joined query** (`PackageDetail.razor`), which multiplies the rows by authors, tags and editors. The agent API already has the same graph with `AsSplitQuery` (`PackageGraph.WithEditableGraph`); share it. Median of 30 runs on a local database: 24–31 ms joined, 9–13 ms split for packages of about 60 questions.
4. **Dead code and unused columns.** `OnQuestionMoved` in the editor, `PackageListService.GetAccessiblePackageIds`, `TagService.GetAdultTagId` with its cache, `AddDbContext` next to `AddDbContextFactory`, the columns `AspNetUsers.AuthorId` and `PackageImportJobs.ConvertedFilePath`. `PROJECT_CONTEXT.md` says there are no PostgreSQL integration tests and repeats much of `CLAUDE.md` and `.github/copilot-instructions.md`.
5. **Access rules are written three times:** `PackageAccessContext`, the SQL of `SearchService`, and the public API's `PackagesController`. Keep one definition where it can be shared, and a test that compares the search with the rule for every role, access level and status.
6. **Two definitions of order.** `TourOrdering.OrderWww` sorts ЩДК tours by `Number` (package page, results, favorites, training), while the public API and the renumbering use `OrderIndex`. Questions inside blocks are numbered per block by `SplitTourIntoBlocks` and per tour by the importer. Make `OrderIndex` the only source, as the domain model says: find the packages where the two differ, normalise them in a migration, then add unique constraints.
7. **The agent API's plumbing is repeated per service.** Five exceptions that carry an HTTP status, the scope and write-budget checks copied into each service, and DTOs that the infrastructure takes from `Controllers`. One exception, one guard, one mapping for REST and one for MCP; DTOs next to the services.
8. **One write path for package edits.** The rules for editing a package live in the editor page (`ManagePackageDetail.razor`, about 3900 lines, writing to the database from its event handlers), in `PackageManagementService`, in `PackageRenumberingService` and in the changeset engine; setting a tour's type is written four times. Several methods of `PackageManagementService` are called only by tests, while the page's own handlers have none. Cover the handlers with tests first, then move them one at a time into the service (with the page's `packageId`, see `CLAUDE.md`), then put the service on the engine, and split the page into components.
9. **Database writes are tested on the InMemory provider,** which has no transactions, no constraints and no SQL, and `PackageListService` branches on the provider's name because of it. Move the tests of writes to the PostgreSQL fixture together with item 8.

Not worth doing: splitting the application into several projects, a repository layer over EF Core, replacing Blazor or the raw SQL of the search, distributed locks (there is one application instance).

### Other fixes

- **Displayed times.** Use one site-wide time zone instead of server-local `ToLocalTime()`.
- **Import config.** Make `PackageImport:AllowedExtensions` explicit. `appsettings.json` lists only `.docx`, but the configuration binder appends it to the code default, so `.qhub` is in fact allowed.
- **Import job folders.** `uploads/jobs/*` (input, extracted assets, parse dumps) is never cleaned, for site and agent uploads alike. Add a retention job (e.g. delete finished jobs' folders after 30 days, keep the DB rows) and watch the volume's free space.
- **Ukrainian order of names.** The database's default collation sorts by code point, so authors whose last name starts with Є, І or Ї come before А, and Ґ after Я (`/editors` among equal counts, the author suggestions, the editor filter). `ORDER BY … COLLATE "uk-x-icu"` (`EF.Functions.Collate`) gives the right order; add such a name to `AuthorListPostgresTests`.
- **Wildcards in the author search.** `%` and `_` typed into the search on `/editors` or into the author suggestions reach `ILIKE` unescaped and match every author (`AuthorService`). Escape them, as a tag name is matched literally in `TagService`.
- **Login dropdown.** The guest dropdown (Увійти / Реєстрація) has an extra gap on the left, and the selection background overflows to the right. Reported 2026-03, not re-checked.
- **Stale docs.** `AUTHENTICATION.md` → "Future Enhancements" still lists access levels and email sending as planned; both are implemented.
- **Password reset asks for the email again.** The reset link carries only `code` (`ForgotPassword.razor`), so `ResetPassword.razor` makes the user retype their email and finds them with `FindByEmailAsync`. This is the stock Identity template, not a bug. Fix it the way email confirmation already works (`AuthController` link with `userId`, `ConfirmEmail.razor` → `FindByIdAsync`):
  - Add `userId` to the reset link. When it is present, look the user up by id and hide the email field.
  - Links without `userId` keep the email field, because already-sent links stay valid for 24 h.
  - A tampered id is harmless: the token is bound to the user and their security stamp, so the page shows its generic error. Show the address on the page only after `VerifyUserTokenAsync` succeeds.
  - Don't put the email itself in the URL, or it lands in proxy logs and browser history.
  - No tests cover these pages yet. Add integration tests for a valid link without a typed email, a tampered id, and a link without `userId`.

## Pending manual steps

- After the agent API is merged and deployed:
  - Deploy `infra/nginx/questions.com.ua.conf` on the VPS by hand.
  - Check what the `TagsCaseInsensitiveUnique` migration merged.
  - Follow the checklist in `AGENT_API_PLAN.md` → "Deployment checklist".
