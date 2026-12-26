# Backlog

Planned features and fixes in one place. Each item points to the doc that holds its design notes or context. Last reviewed 2026-10-10.

Security findings are **not** listed here: this repository is public, so open vulnerabilities are tracked privately until they are fixed.

## Features

1. **Agent API follow-ups** (`AGENT_API_PLAN.md` → "Deferred / follow-ups")
   - Revert a changeset. The audit already stores before/after values and snapshots of deleted entities.
   - Orphan author/tag cleanup after changesets.
   - Per-entity REST endpoints, if a UI client ever needs them.
2. **Results and statistics** (`Stats_plan.md`, `SHVAGER_RESULTS.md`, `RESULTS.md` → "Deferred")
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
3. **Своя гра** (`SHVAGER_PLAN.md`)
   - Full-text search over theme titles and Форма (needs a denormalized column).
   - Remember the home-tab choice on the client.
   - One representation of the game type in the public API: the list returns a numeric `type`, the detail a string `gameType`.
4. **Import pipeline** (`PACKAGE_IMPORT.md` → "Future Improvements")
   - DOC support via conversion (Gotenberg/LibreOffice).
   - PDF with OCR.
   - Retry failed jobs from the UI.
   - Scheduled cleanup of job folders.
   - Drop host-only reading conventions and moratorium sentences from package and tour preambles at import
     («ВСТУПНА ЧАСТИНА», «[Ведучому: прочитати преамбулу …]», a bare «ПРЕАМБУЛА» heading, «Діє мораторій …»);
     the rules are in `QHUB_CONVERSION.md` → "Conventions agreed with Ivan".
5. **Accounts** (`AUTHENTICATION.md`)
   - Manual admin approval of registrations.
   - Ideas, not committed to: 2FA, account deletion (GDPR), social login.
6. **Media** (`MEDIA_SETUP.md`)
   - Thumbnails.
   - A cleanup tool for orphaned media (agent uploads can also leave a rare orphan: process death between saving the file and the commit).
   - CDN.
7. **Favorites follow-ups** (`FAVORITES_PLAN.md`)
   - Read access through the agent API / MCP («list my favorites from 2026»).
   - Export the filtered list (e.g. for a «best of the year» vote).
   - Named collections, private notes per favorite.

## Fixes and technical debt

### Defects

- **The `.qhub` export leaves out questions outside blocks** in a tour that has blocks (`QhubExporter.MapTour`), without a warning. The format has no place for both, so either extend it or put them into a block of their own.
- **Question numbers in rare forms.** The import doesn't read «16.(…», «4.Text» and a bare «16» on its own line as question numbers, so such a tour has no questions; its text is kept in the preamble with a warning. Three documents of a collection of 481.
- **Text that the import still loses without a warning:** a line like «Останній тур» alone under an empty «Залік:» starts a tour, so the accepted answer moves to its preamble and the comment below is lost; questions before the first block of a tour, a block without recognised questions next to a good block of the same tour (its picture can move to the next tour), and labelled lines before the first recognised question of a tour, such as the answer to a warmup question without a number.
- **A tour without a number between numbered ones.** «Тур 1», «Додатковий тур», «Тур 2» import as 1, 2, 2 until the first structural edit renumbers them (`PACKAGE_IMPORT.md`).
- **Excluded words in the search.** An excluded word can still be in the results («-кіт», «Амундсен -Скотт»), because the prefix and the fuzzy branch find the question without it; «--кіт» returns about fifty unrelated questions. And a search for a part of the word "mark" can break the highlighting, whose tags are `<mark>` (`SearchService`, `HighlightSanitizer`). Questions with the same rank have no fixed order: add the id to `ORDER BY`.

### Architecture

Improvements that keep the site's behaviour.

- **Unique constraints on positions.** `OrderIndex` is the one order of tours and questions (`TourOrdering`), but only blocks have a constraint. The code is ready for the others: every structural write is one transaction, and a violation is answered as a conflict (`QuestionsHubDbContext.PositionConstraints`). Add `UNIQUE … DEFERRABLE INITIALLY DEFERRED` for the tours of a package and for the blocks and questions of a tour. A deferred constraint is checked at the commit, so `PackageGraph.Save` with its two steps can go. The migration has to correct the positions once more, as `NormalizeOrder` did, because an older version can leave duplicates after a rollback. It needs a release of its own, after the one in which the editor writes through `PackageStructureService`: the version before that saves positions one by one, so with the constraint a rollback to it stops half-way in «Розділити на 2 блоки» and refuses some drags.
- **`PackageVisibilityTests` migrates a database for each of its 35 tests,** over 70 seconds, so it sets the shortest time of a parallel run. Copy a migrated template, or let the tests that only read share one database.

Not worth doing: splitting the application into several projects, a repository layer over EF Core, replacing Blazor or the raw SQL of the search, distributed locks (there is one application instance).

### Other fixes

- **Displayed times.** Use one site-wide time zone instead of server-local `ToLocalTime()`.
- **Import config.** Make `PackageImport:AllowedExtensions` explicit. `appsettings.json` lists only `.docx`, but the configuration binder appends it to the code default, so `.qhub` is in fact allowed.
- **Import job folders.** `uploads/jobs/*` (input, extracted assets, parse dumps) is never cleaned, for site and agent uploads alike. Add a retention job (e.g. delete finished jobs' folders after 30 days, keep the DB rows) and watch the volume's free space.
- **Ukrainian order of names.** The database's default collation sorts by code point, so authors whose last name starts with Є, І or Ї come before А, and Ґ after Я (`/editors` among equal counts, the author suggestions, the editor filter). `ORDER BY … COLLATE "uk-x-icu"` (`EF.Functions.Collate`) gives the right order; add such a name to `AuthorListPostgresTests`.
- **Texts that fail a whole import.** An author's first or last name over 100 characters (other long fields are cut, with a warning) and a NUL character in any text, which PostgreSQL doesn't store: the import ends with a general error. Cut the name with a warning and remove the character.
- **Home page list, details.** After a failed request the header keeps the old number of packages next to the error, and a page beyond the last one says «Поки немає пакетів…» as if the site were empty (`PackageList.razor`, `home-filters.js`).
- **Lists without an order.** The public API (`Controllers/Api/V1/PackagesController.cs`) and the favorites page (`FavoriteService`) return the editors and authors of a split query unsorted, so their order is not guaranteed. The package page sorts them by id.
- **Agent API, small things.** The MCP tools give the retry hint in two ways: `apply_changeset`, `publish_package` and `delete_package` in the text, the results tools only in the `Retry-After` header, which older clients never see, and `get_package` not at all; the text everywhere would be better, but it changes the contract. The diff of a changeset can list the `orderIndex` of a tour or a block several times (a question's is there once). A request without a body and content type gets a 415 as `application/problem+json`, not as `{ error }`. The services still take `PackagesController.ToAbsoluteUrl` and `ClaimsPrincipalExtensions` from the controllers.
- **Package editor, small things.** When saving a status or the publication date fails with an exception, the status buttons stay disabled until the page is reloaded (`PackagePublication.razor`). A second click while a results source is being deleted deletes it again, without harm. A link typed into the results field and sent with Enter is reported as missing the first time, because the key arrives before the value (`ResultsSources.razor`). When a structural change and a save outside the forms (a status, a file, the editors, tags or stage) overlap in one tab, it can show the old value until it is reloaded, because `EditorSession` holds its lock only for the forms. `ManagePackages.razor` and `AddAuthorModal.razor` have their own copies of the markup of `ConfirmDialog`.
- **Login dropdown.** The guest dropdown (Увійти / Реєстрація) has an extra gap on the left, and the selection background overflows to the right. Reported 2026-03, not re-checked.
- **Drop two unused columns.** `AspNetUsers.AuthorId` and `PackageImportJobs.ConvertedFilePath` are no longer in the model (`RemoveUnusedColumnsFromModel`), but still in the database, because the version before that migration selects them. Drop them once that version can't be rolled back to. Write the migration by hand (`DropColumn` in `Up`; `AddColumn` with `integer` and `character varying(1000)`, nullable, in `Down`): the model snapshot no longer has them, so `dotnet ef migrations add` generates an empty one.
- **Retries of an import never happen.** `LLMException` is the only import error marked as retriable, and only tests throw it. Either remove the retries or decide which errors are worth one (a lost database connection, for example).
- **Password reset asks for the email again.** The reset link carries only `code` (`ForgotPassword.razor`), so `ResetPassword.razor` makes the user retype their email and finds them with `FindByEmailAsync`. This is the stock Identity template, not a bug. Fix it the way email confirmation already works (`AuthController` link with `userId`, `ConfirmEmail.razor` → `FindByIdAsync`):
  - Add `userId` to the reset link. When it is present, look the user up by id and hide the email field.
  - Links without `userId` keep the email field, because already-sent links stay valid for 24 h.
  - A tampered id is harmless: the token is bound to the user and their security stamp, so the page shows its generic error. Show the address on the page only after `VerifyUserTokenAsync` succeeds.
  - Don't put the email itself in the URL, or it lands in proxy logs and browser history.
  - No tests cover these pages yet. Add integration tests for a valid link without a typed email, a tampered id, and a link without `userId`.
