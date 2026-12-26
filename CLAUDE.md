# CLAUDE.md — Questions Hub

Online database of Ukrainian intellectual-game questions: "Що?Де?Коли?" (tours of numbered questions) and "Своя гра"/Shvager (themes of 5 questions valued 10–50). Every package has a `PackageType`. All UI is in **Ukrainian (uk-UA)**.

## Build & Run

```bash
dotnet restore && dotnet build --no-restore && dotnet test --no-build
# Integration tests (QuestionsHub.IntegrationTests) need Docker (Testcontainers PostgreSQL); they skip locally without it, never on CI
# All tests in parallel, with a build (needs Docker, 1.5 min): tools/run-tests.sh
# Local dev: .\start-dev-db.ps1 then run from IDE (https://localhost:5001)
# Migrations: cd QuestionsHub.Blazor && dotnet ef migrations add <Name> --output-dir Data/Migrations  (then strip the BOM EF writes into the two new migration files)
```

## Tech Stack

C# 13, ASP.NET Core 10, Blazor Server, PostgreSQL 16 (Ukrainian FTS), EF Core, Bootstrap 5, Docker Compose, GitHub Actions CI/CD.

## Project Layout

- `QuestionsHub.Blazor/` — main app (Components, Controllers, Controllers/Api/V1, Data, Domain, Infrastructure, wwwroot)
- `QuestionsHub.UnitTests/`, `QuestionsHub.IntegrationTests/` — tests
- `db/` — PostgreSQL scripts and Ukrainian dictionary files
- `docs/` — detailed documentation (read on demand)

## Domain Model

**Package → Tours → (optional) Blocks → Questions**. Each entity has `OrderIndex` (0-based, ordering source of truth) and `Number` (display string). Key flags: `NumberingMode` (Global/PerTour/Manual), `SharedEditors`, `IsWarmup`, `Stage` (Своя гра: the name of the stage that starts at this theme), `AccessLevel` (All/RegisteredOnly/EditorsOnly), `PackageStatus` (Draft/Published/Archived).

## Testing

- **Always run the related tests** when modifying code in `QuestionsHub.Blazor/`: logic in `QuestionsHub.UnitTests/`, what a service does in the database in `QuestionsHub.IntegrationTests/` (`<Service>PostgresTests`, with Docker running). Do not consider a change complete until tests pass.
- When adding new service methods or modifying existing ones, add or update their tests; which kind: `docs/PROJECT_CONTEXT.md` → "Tests".

## Code Conventions

The implementation rules with their reasons (EF Core and migrations, access control, security, Blazor, tests) are in `docs/PROJECT_CONTEXT.md`: read the section before changing that code.

- UTF-8 without BOM
- No `Async` suffix on method names
- Nullable reference types for optional fields
- **Prefer client-side JS over Blazor server roundtrips** for UI-only interactions
- **Public pages are static SSR without `blazor.web.js`** (it needs Safari 16.4+): links/query strings, GET/POST forms, `wwwroot/*.js`; no `[StreamRendering]`. `@rendermode InteractiveServer` only for editor/admin tools — `App.razor` loads the script only on `@rendermode` pages (a static page with an interactive island renders `<BlazorScript />` next to it), with enhanced navigation off, so **`NavigateTo` always needs `forceLoad: true`** and state that must survive a navigation (filters, page) lives in the URL (details: `docs/PROJECT_CONTEXT.md`)
- Icons: `<Icon Name="check" Class="text-success" />` (SVG sprite in `wwwroot/icons.svg`)
- **Browser JS calling a cookie-auth JSON endpoint:** follow the favorites pattern (`docs/FAVORITES_PLAN.md` → "Authentication & CSRF": cookie-only policy, `[ValidateAntiForgeryToken]`, token from the layout's logout form sent as the `RequestVerificationToken` header)
- **`[JSInvokable]` handlers take ids from the browser**, where anyone with the page open can send any: every id must belong to the page's package. Check it in the service, which takes the page's package id next to them (`MoveTour(packageId, tourId, …)`), so that a unit test covers the refusal
- **No local paths in tracked files** (code, docs, comments): no OS username, no local folder (`C:\…`, OneDrive, the checkout path) — use `<repo>`, `/tmp`, an env var or a placeholder like `<user>`, or just say "kept outside the repo"
- **No realistic-looking secrets in docs examples** — write `qh_pat_…` / `<token>`. A random 32-hex example token in `docs/API.md` was reported by a secret scanner as a leaked bearer token (2026-10). Test fixtures use obvious patterns (`qh_pat_000…`, `0123…`)

## Git Workflow

- **Always squash-merge**
- **Commit without asking**, on a feature branch or directly on `main`
- **Never push** (no `git push`, no remote branches): the owner pushes
- Stage files by name (`git add <path>`), never `git add -A` / `git add .`; branch names are informal
- **Never amend commits that have been pushed to origin** — create a new commit instead
- **One-off jobs leave nothing in git** (a batch import, a backfill, a data fix): their plans and notes stay next to the job's files outside the repo. Commit only generic, reusable knowledge (how to search a site, a converter pitfall)

## Key Docs (read when needed)

| Doc | Content |
|-----|---------|
| `docs/PROJECT_CONTEXT.md` | Implementation rules with their reasons: versions, C#, folders, Blazor and Razor compiler traps, EF Core and migrations, the package editor, where a new question field goes, access control, security, tests, CI |
| `docs/SITE_SPECIFICATION.md` | Complete feature spec (both game types), domain model with all fields, routes, UI details |
| `AboutGame.md` | ЩДК terminology in Ukrainian: what a package and a question consist of, with sample questions |
| `docs/SHVAGER_PLAN.md` | Своя гра (Shvager) feature: design decisions, subsystem designs, phased implementation plan |
| `docs/shvager.md` | Своя гра game rules and DOCX source-format reference |
| `docs/SHVAGER_STAGES.md` | Stages (етапи) of a Своя гра package, the reference: which rounds go into one package, where the names are shown, the rules when themes move, storage and exchange, decisions |
| `docs/AUTHENTICATION.md` | Roles, access control, registration flow |
| `docs/PACKAGE_FORMAT.md` | `.qhub` interchange format schema |
| `docs/PACKAGE_IMPORT.md` | DOCX import pipeline |
| `docs/IMPORT_DEBUGGING.md` | Debugging imports: job artifacts, replaying the parser offline, numbering-cascade failure mode |
| `docs/QHUB_CONVERSION.md` | Converting external packages (DOCX/TXT/SIGame JSON, old DOC/PDF ЩДК packages) to `.qhub` offline: harness, "bot" layout normalization, 3-way verification, the owner's conventions (a package per round, authors, file names) |
| `docs/LOCAL_DEV.md` | Headless run/verification: ports, dev DB via bash, curl smoke-testing (Cyrillic URLs, SSR encoding), bin locks, Playwright + old-iOS checks, faking external platforms in integration tests, CI's floating .NET patch, end-to-end with real production packages (`.qhub` export + temporary dev token), query times at production size (rebuilding the database from `.qhub`, spotting JIT), running app code over real data offline, keeping a local run away from the Telegram channel |
| `docs/RESULTS.md` | Tournament results & question statistics: shared model and loading pipeline, Rating/OpenQuiz loaders, uploaded tables, mapping rules, debugging |
| `docs/RESULTS_UPLOAD.md` | Uploaded ЩДК results, the reference: tables an agent converts to the `qh-results/1` JSON and uploads (`ResultsPlatform.Upload`), pipeline, what each warning means, storage, ranking and display, decisions, limitations |
| `docs/SHVAGER_RESULTS.md` | Своя гра results from Google Sheets, the reference: which tables load, attaching a tab, layout detection, pairing by text, what each warning means, storage, results page, extending the loader |
| `docs/SHVAGER_RESULTS_PLAN.md` | «Швагер-ліга» sheets (design record): where they are, the template and its quirks, decisions, backfill (`tools/shvager/`) |
| `docs/RATING_SITE.md` | rating.chgk.info: API, finding the tournaments a package was played at (`tools/rating/find_tournaments.py`), pitfalls, the owner's conventions for attaching results and play dates |
| `docs/Stats_plan.md` | Results/statistics feature: design decisions and phased plan |
| `docs/SEARCH.md` | FTS implementation details |
| `docs/ICONS.md` | Icon system and available icons |
| `docs/BACKUPS.md` | Backup system overview, schedule, storage, IaC |
| `docs/API.md` | Public API reference (endpoints, auth, rate limits) and the **Agent API** (`/api/v1/manage`, changesets, media upload, publishing a draft, MCP at `/mcp`) |
| `docs/AGENT_API_PLAN.md` | Agent write access on behalf of users: personal access tokens, changeset engine, audit/history, rate limiting, MCP — decisions, phases, review notes |
| `docs/AGENT_EDITING_PLAN.md` | Agent API: media upload, block operations, draft deletion — decisions, contracts, steps |
| `docs/PUBLISHING.md` | Publishing a package, the reference: the rules shared by the editor and the agent API, publish warnings, the Telegram post, how an old editor tab is kept from undoing it, tests, decisions, limitations |
| `docs/AGENT_EDITS.md` | Applying editors' corrections to production packages with the agent token: workflow, the owner's conventions (pasted text only identifies; theme authors), Cloudflare/Python gotchas, acceptance-testing the MCP server with a fresh agent |
| `.claude/skills/qh-upload/` | Claude Code skill: upload a package (DOCX or .qhub), review the import against the source, fix it, attach rating results |
| `docs/FAVORITES_PLAN.md` | Favorites (Обране): hearts on questions/tours/blocks/packages, `/favorites` page — decisions, indexes/performance, phased plan |
| `docs/TRAINING_PLAN.md` | Training mode (Режим тренування): solo play with the game's timer, answer judging, private comparison with the tournament (ЩДК standings row, Своя гра board), «Мої тренування» — rules, decisions, phased plan |
| `docs/BACKLOG.md` | Planned features and fixes with pointers to their design notes (public repo: no open security findings there) |
| `docs/CLOUDFLARE.md` | Cloudflare proxy settings, Blazor gotchas, origin protection, how the site is kept out of search engines and AI training (`robots.txt`, `X-Robots-Tag`, block rules), response times per page from the analytics API, e-mail (Email Routing for admin@, Mailjet sending, the single SPF record) |
