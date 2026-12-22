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
3. **Results and statistics** (`Stats_plan.md`, `SHVAGER_RESULTS_PLAN.md`, `RESULTS.md` → "Deferred")
   - **Uploaded results** — the next results feature. Results in any format (club archives, HTML/Word/xls tables) are converted offline by an agent to one canonical JSON and uploaded through the agent API / MCP; standings with a tie-break and per-tour sums. Spec: `RESULTS_UPLOAD_PLAN.md`.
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

- **Concurrency for the editor's own saves** (e.g. `xmin` on `Question`). An editor tab left open while an agent works can overwrite the agent's changes. The risk is accepted for now and the history panel warns about it (`AGENT_API_PLAN.md` → "Risks & Notes").
- **One implementation of the save rules.** Move `ManagePackageDetail.razor` onto the changeset engine; today the engine re-implements the editor's rules.
- **Tour drag shows a wrong order until a reload** (found 2026-12-19). In the package editor, dragging a tour saves the right order, but the page then shows the tours in a wrong one: «Тур 3, Тур 1, Тур 2» after moving tour 3 to the top, or the old order with the new numbers after a downward drag. A reload shows the saved order. Up and down drags are both affected.
  - **Cause:** the same one as the block drag fixed on the same day. `initToursSortable` (`sortable-interop.js`) leaves the dragged DOM in place, and the tour items (`.accordion-item` in `ManagePackageDetail.razor`) have no `@key`. Blazor then patches them in place by position.
  - **Fix:** `@key="tour.Id"` on the tour item, like blocks and questions. Separately, the shared undo step in `sortable-interop.js` (`insertBefore(item, children[oldIndex])`) is a no-op for upward moves: remove the item first, then insert it before `children[oldIndex] ?? null`.
  - **Check:** in Playwright, drag up and down and compare the page with the database (`LOCAL_DEV.md` → "The package editor").
- **Displayed times.** Use one site-wide time zone instead of server-local `ToLocalTime()`.
- **Import config.** Make `PackageImport:AllowedExtensions` explicit. `appsettings.json` lists only `.docx`, but the configuration binder appends it to the code default, so `.qhub` is in fact allowed.
- **Import job folders.** `uploads/jobs/*` (input, extracted assets, parse dumps) is never cleaned, for site and agent uploads alike. Add a retention job (e.g. delete finished jobs' folders after 30 days, keep the DB rows) and watch the volume's free space.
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
