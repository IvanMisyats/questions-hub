# Project Context: implementation rules

What is easy to get wrong when changing the code, with the reasons. `CLAUDE.md` comes first: its rules (build and test
commands, stack, code conventions, git workflow) are not repeated here. The entities and their fields are in
`SITE_SPECIFICATION.md` → "Domain Model".

"Must" and "never" are hard constraints; when in doubt, choose the more restrictive option.

## Packages and versions

- **Versions live only in `Directory.Packages.props`** (central package management): a `PackageReference` in a project file has no `Version`, a new package gets a `PackageVersion` line there. The Dockerfile copies this file before `dotnet restore`.
- Dependabot proposes updates weekly, minor and patch versions of all packages in one pull request. What is held back and why is in the `ignore` lists of `.github/dependabot.yml`. All `Microsoft.EntityFrameworkCore.*` packages stay on one version.
- `Npgsql.EntityFrameworkCore.PostgreSQL` (database), `DocumentFormat.OpenXml` (DOCX import pipeline), `Mailjet.Api` (transactional email), `ModelContextProtocol.AspNetCore` (MCP server).
- Test libraries, **do not swap them**: `xunit` v2 (not `xunit.v3`), `FluentAssertions` 7 (the last major with a free licence), `Microsoft.EntityFrameworkCore.InMemory` for the rules of the changeset engine only (see "Tests"), `Testcontainers.PostgreSql` and `Microsoft.AspNetCore.Mvc.Testing` for integration tests.

## C#

- Never use the null-forgiving `!` operator to "fix" a nullable warning; rework the signature instead.
- `ImplicitUsings` is on: no redundant `using System;`, `System.Linq`, `System.Threading.Tasks`.
- **File-scoped namespaces** (`namespace QuestionsHub.Blazor.Infrastructure;`).
- **Constructor injection only**: no service locator, no `[Inject]` on plain C# classes. `[Inject]` is for Razor components.
- **Logging**: `ILogger<T>` with structured templates (`_logger.LogInformation("Deleting package {PackageId}", id);`), never string interpolation in the message.
- **Result objects over exceptions** for expected user-facing failures: services return small `record` results (e.g. `DeleteResult(bool Success, string? ErrorMessage)`). Their messages are Ukrainian too (`"Пакет не знайдено."`), never English.
- **The build has no warnings**, so a new one stands out: fix it or suppress it at the line with a reason. Analyzer rules that are off for the tests only are in `.editorconfig`.
- **Culture**: the app runs as uk-UA, where a culture-sensitive comparison skips zero-width characters and soft hyphens, which Word files contain; an ordinal one does not. `StartsWith`, `EndsWith`, `IndexOf` and `LastIndexOf` with a string are culture-sensitive by default: when an analyzer asks them for a `StringComparison`, use `Ordinal` only where the text can't hold such characters, otherwise `CurrentCulture`. `Contains`, `Replace`, `Equals` and `==` are ordinal already and stay so.
- **Apostrophes**: stored text uses ʼ (U+02BC), users type ' (U+0027) or ’ (U+2019). Normalize before comparing or searching: `TextNormalizer.NormalizeApostrophes`.
- Prefer readable code over clever solutions. Inline comments only when the *why* is non-obvious; do not narrate the *what*. XML doc comments (`/// <summary>`) on **public service methods**, especially ones that return result records; skip them for trivial helpers and private members.

### Naming

- Interfaces start with `I`, private fields are `_camelCase`, service classes end in `Service`.
- Razor pages: `PascalCase.razor`, one route per file.
- Partial-class parsers are split by feature suffix: `PackageParser.QuestionParsing.cs`, `PackageParser.TourParsing.cs`. Continue the pattern, do not collapse them into one file.

## Where things go

- `Components/` — Razor: `Pages/` (public and editor pages, `Pages/Admin/` for user, editor and API key management), `Account/` (sign-in, registration, profile), `Layout/` (`MainLayout`, `NavMenu`, `TopSearchBar`), `PackageEditor/` (the parts of the package editor), shared components in the root.
- `Controllers/` — `Api/V1/` the public API (its DTOs in `Api/V1/Dto/`), `Api/Manage/` the agent API, the rest serves the site's own pages.
- `Data/` — `DbContext`, migrations (`Data/Migrations/`), seed data.
- `Domain/` — POCO entities and enums only. No EF Core attributes unless unavoidable; configure through the Fluent API in the `DbContext`.
- `Infrastructure/` — services, grouped by concern (`AgentApi/`, `Api/`, `Auth/`, `Email/`, `Export/`, `Favorites/`, `Import/`, `Media/`, `RateLimiting/`, `Results/`, `Search/`, `Telegram/`, `Training/`). One service per file unless it's a partial class. Packages have several services: `PackageListService` lists and filters them, `PackageService` only deletes (a package or an import job, with the files); who saves what the editor changes is in "The package editor".
- `Utils/` — small static helpers (`TextNormalizer`, `UkrainianNameHelper`, `PlayedPeriodFormatter`). Pure functions, no DI.
- `wwwroot/` — static assets; `icons.svg` is the icon sprite, reusable JS lives in `wwwroot/*.js`.
- **Configuration**: `appsettings.json` for defaults, `appsettings.Development.json` for local overrides. **No secrets in either**: `dotnet user-secrets` locally, environment variables in production. Options are typed (`IOptions<T>` bound from a section): `MediaUploadOptions`, `EmailSettings`, `TelegramSettings`, `PackageImportOptions`, `ResultsOptions`, `RateLimitSettings`.
- **Docs in `docs/` are authoritative for features.** When a domain area changes, its doc changes in the same commit (`AUTHENTICATION.md`, `SEARCH.md`, `API.md`, `PACKAGE_FORMAT.md`, …).

**Don't touch without permission:** `uploads/` (user media and import jobs, not source), `db/dictionaries/` (updates of the Ukrainian dictionary are coordinated), any migration that is already in `main`.

## Blazor

- **Client-side JS for UI-only behaviour** (focus, scroll, clipboard, DOM, validation hints), in `wwwroot/*.js` called through `IJSRuntime`. Never a server `@onchange` for ephemeral UI state.
- **Public pages are static SSR without Blazor's script** (`blazor.web.js` needs Safari 16.4+; iOS 16.1 showed «Завантаження...» forever). Build their interactions as links/query strings, GET/POST forms (`@formname` + `<AntiforgeryToken />`) and `wwwroot/*.js`; no `[StreamRendering]`.
- **A part of a static page that a script reloads is rendered once, by the server:** a component used by the page and returned by an endpoint as `RazorComponentResult<T>`; the script fetches the HTML and swaps it in (`PackageList.razor`, `PackageListFragmentController`, `home-filters.js`). No HTML templates of the same content in JS. What makes both paths equal:
  - one parser of the query string for both (`PackageListQuery`), and the script asks for the page's own query string;
  - the endpoint is a plain controller, not an `[ApiController]`: `MapControllers().WithStaticAssets()` skips those, and then `@Assets["…"]` (every `<Icon>`) in the fragment is the address without a fingerprint;
  - `HomePackageListTests` compares the fragment with the page byte for byte, per role;
  - in the script, number the requests and drop every answer but the newest, check that the answer is the fragment (a proxy or an error page is HTML too), and put click handlers on the element that stays.
- `@rendermode InteractiveServer` is for editor/admin tools only: `App.razor` loads the script only on pages marked `@rendermode`; a static page with an interactive island (the agent-token panel on `/Account/Profile`, editors/admins only) renders `<BlazorScript />` next to it, which reaches the end of `<body>` through a `SectionOutlet`. `StaticRenderingTests` guards this and the absence of `[StreamRendering]`.
- Enhanced navigation is off (`ssr.disableDomPreservation`). So `NavigationManager.NavigateTo` must always pass `forceLoad: true` — without it an interactive page only changes the address bar (no interactive router, so nothing re-renders); `NavigateToTests` enforces it. And every navigation is a full page load that starts a new component, so state that must survive it (a list filter, the page number) lives in the URL: `/manage/packages?type=Shvager`, read with `[SupplyParameterFromQuery]`.
- **A static page takes its visitor from `HttpContext.User.ToAccessContext()`**, not from `AccessControlService`, when it has a child component that loads data. The service reads the user with the request's `DbContext`; parent and child load at the same time, and two operations on one context throw (`Home.razor`).
- Blazor Server holds a SignalR circuit per user, and large interactive components keep their state in memory: another reason for static SSR + JS on read-heavy pages.
- Pages with restricted access carry `@attribute [Authorize(Roles = "...")]`; the roles are `User`, `Editor`, `Admin` (`AUTHENTICATION.md`).
- Icons only through the `<Icon>` component (`ICONS.md`): never inline raw `<svg>` or use an icon font. Markup uses Bootstrap 5 classes; do not import another CSS framework.
- A page with a form gets `Cache-Control: no-cache, no-store` from antiforgery, which replaces the page's own `no-store, private`. Both keep it out of caches; tests can assert only `CacheControl.NoStore`.
- **Traps of the Razor compiler:**
  - A component can't share a name with one of its own members: `Training.razor` with `@inject TrainingService Training` fails with CS0542 (hence `TrainingPage.razor`).
  - Markup written in a `@code` method (`void RenderX(RenderTreeBuilder __builder) { <div>…</div> }`) must be exposed as `private RenderFragment X => RenderX;` and used as `@X`. Calling `@{ RenderX(__builder); }` inside a child component's `ChildContent` passes the **outer** builder and overflows the stack at runtime.
  - Inside an `@if` / `@foreach` block in markup you are already in C#: `@{ var x = …; }` there is RZ1010, write `var x = …;`.
  - A pattern match with braces inside an attribute value (`title="@(x is { } o ? … : "")"`) doesn't compile (CS1003, "AddAttribute takes 4 arguments"): build the string in a helper method.

## EF Core and PostgreSQL

- **Get the `DbContext` from the factory**, one context per operation:
  ```csharp
  await using var context = await _dbContextFactory.CreateDbContextAsync();
  ```
  An interactive component lives as long as its circuit, much longer than a unit of work, so it must never inject `QuestionsHubDbContext`; services use `IDbContextFactory<QuestionsHubDbContext>` as well. The scoped context that the factory registration also provides is for code whose scope is one unit of work: Identity, the health check, static pages (one request), the import worker (one scope per job).
- **Migrations** (command: `CLAUDE.md`) apply automatically when the app starts.
  - They must be **rollback-safe** (a working `Down`) and **compatible with the previous version of the app**, which runs on the new schema during a deploy and after a rollback.
  - So dropping a column takes two releases: first remove the property, with a migration that leaves the column in place (`RemoveUnusedColumnsFromModel`); drop it when the version that still selects it can't come back.
  - A migration that only corrects data may have an empty `Down` when the previous version shows the same with the corrected data; say so in it. Test it from a database at the previous migration (`PostgresFixture.CreateEmptyDatabase`, `IMigrator.MigrateAsync`), and write and read that one with SQL: the model goes on after the migration (`NormalizeOrderMigrationTests`). After a rollback the older version writes data the old way again, and the migration doesn't run a second time: the next deploy needs a new one that repeats it.
  - **A migration that needs an exclusive lock takes it in its first statement** (`LOCK TABLE … IN ACCESS EXCLUSIVE MODE`). The previous version still serves requests during a deploy; a migration that reads first and asks for the stronger lock later can deadlock with a transaction that does the same.
  - Never hand-edit a migration that has been committed: add a new one that performs the fix-up. Test a migration locally first.
- **Order:** `OrderIndex` is the source of truth, `Number` is the label derived from it and `NumberingMode`.
  - **What holds in the database:** the tours of a package have the positions 0..n-1, in a ЩДК package with the warmup first and the shootout last. The questions of a tour have 0..n-1 through the whole tour, not per block: block after block, then those outside the blocks. No constraint guards it yet, so every reader breaks ties by id. A warmup or a shootout whose number is not «0» or «П» may still stand among the regular tours, where the pages used to show it, until the next change of the package's structure.
  - **Writers:** adding, deleting and moving tours, blocks and questions and setting a tour's type exist once, in `PackageStructure`, which works on a tracked graph in memory. The package editor (`PackageStructureService`) and the changesets (`ChangesetEngine`) call it, each with its own rules about who may do what. Both end the same way, in one transaction: `PackageRenumberingService.RenumberPackageInMemory` puts the positions right (gaps, duplicates, special tours) and derives the numbers, `TotalQuestions` is counted again, and `PackageGraph.Save` saves (blocks are unique by position, so EF can't exchange two of them in one step). A `Number` or an `OrderIndex` changed without it desyncs the package.
  - **A structural write holds the package's lock** (`PackageWriteLocks`, 10 seconds at most, then "busy"), as the changesets and the results loads do. It isn't re-entrant: never take a second one, and hold none while waiting for the user. **It is refused while the package has any results source**, loaded or not, because results are attached to questions by their place; the check is inside the lock and the transaction, so a source attached a moment ago counts. The numbering mode is not structure: a ЩДК table goes by positions and tour types, never by numbers, and Своя гра has no such mode.
  - **Readers:** in memory `TourOrdering.InOrder` and `TourOrdering.QuestionsInOrder`, in SQL the position and then the id. Never by `Number`. Results are attached to questions by their place in this order, so the package page, the results page, the stats mapper and the training use the helper and nothing of their own.
  - **The import** is the only place that sorts by number: a document may have its ЩДК tours in another order than their numbers, and visitors expect them by number (`PackageDbImporter`).
- **After a failed `SaveChanges` the context goes on trying.** Inside a transaction EF returns to a savepoint, so the transaction stays usable, but the entity is still tracked, and the next save sends it again. Whoever catches the error detaches it (`TagService`).
- **A constraint that is checked at the commit** (`DEFERRABLE INITIALLY DEFERRED`) fails in `CommitAsync` with a bare `PostgresException`, not in `SaveChanges` with a `DbUpdateException`: code that turns a violation into an answer has to catch both (`PackageChangesetService`).
- `SearchVector` and `SearchTextNorm` are PostgreSQL generated columns: read-only, never computed or assigned in C#. Query them through `SearchService` (the text search configuration has to be the Ukrainian one), not with a handwritten `tsquery`.
- **Lazy loading is not enabled**: a missing `Include`/`ThenInclude` means a silently empty collection, not a query. Chains over the full hierarchy (`Package → Tours → Blocks → Questions → Authors`) fan out badly: list views project to a DTO.

## The package editor

The page (`ManagePackageDetail.razor` with its parts, below) reads and shows; it has no write of its own. The structure is changed by `PackageStructureService`; fields, editors, tags, files and a new package are saved by `PackageManagementService`; only `PackagePublisher` publishes (`PUBLISHING.md`, which also describes the forms). The page stays open for hours while other tabs, agents and results loads change the package, and what it sends comes from a browser. So for every write:

- **It takes the page's `packageId`**, and every other id is looked up in that package, never by itself. A missing one is refused with a text for the user (`EditRefusals`): it was deleted in another tab, or somebody made it up.
- **It says what the user did, not how the page looks:** "this question after that one, in this block" (null = first), "a new one at the end". The service does that to the order the database has, so what the tab doesn't know about stays where it is. A list of the whole container can't express this. When the place itself is gone (the question it was put after was moved away), the action is refused. A deleted tour is refused when it holds a question the tab never showed.
- **One transaction** (Repeatable Read, retried as a unit, the change tracker cleared for each attempt). The forms save without the lock; one that lands in between makes the attempt repeat instead of losing its text.
- **After a structural change the page reads the package again** (`PackageGraph.LoadSorted`), after a refusal too, and shows the refusal above everything, dialogs included. A dialog closes before the call, and what can happen only once (deleting this tour) ignores a second click while it runs. Only a form whose tour, block or question is gone stays as it is, so that its text can be copied.
- **Dragging:** `sortable-interop.js` sends the item, its new list and the item before it, then puts the element back where Blazor rendered it; the new order comes from the next render. With results there are no handles, the structural controls are disabled, and a note says to remove the results first.

Rules that differ from the changesets on purpose: the editor deletes a block that has questions (they stay in the tour, outside the blocks), adds questions outside the blocks, splits a tour, and moves a block to another tour. A new question gets the editors of the nearest level that has any (block, tour, shared package editors) as its authors, whichever button or changeset adds it.

### Its components

`Pages/ManagePackageDetail.razor` loads the package or says why not, shows the header with the save status and the refusals, and puts the parts of `Components/PackageEditor/` together:

| Part | What it is |
|---|---|
| `PackageDetails` | The card «Інформація про пакет»: texts, dates, access, numbering mode, editors, tags |
| `PackagePublication` | Its footer: the status buttons, publishing with its warnings, the publication date |
| `ResultsSources` | The card «Результати»: attaching, loading and deleting a source |
| `TourList` | The card «Тури» («Теми»): the list, which tours and blocks are open, adding a tour, dragging, and deleting a tour, block or question with its dialog |
| `TourEditor`, `BlockEditor` | What is inside a tour and inside a block: header, form, blocks or questions |
| `QuestionList` | The rows of questions of a tour, of a block, or outside the blocks |
| `QuestionDialog`, `QuestionFile` | The editor of a question: fields, required fields, previous, next and new question; one of its two files |
| `ConfirmDialog` | The confirmation that the parts share |

- **The state of a tab is one object, `EditorSession`** (`Infrastructure/`), which the page passes to every part: the package, its results sources, the unsaved edits with their lock, the save status, the refusal, which question is open, and the operations whose order matters (a structural change with the reading after it, the saves of the forms). Nearly every action needs most of these at once, so parameters and callbacks for each would run through three levels; and here their rules have unit tests without a page (`EditorSessionTests`). What only one part needs stays in it: which tours are open, which sources are loading, the state of an upload.
- **No part keeps the package or anything of it.** Every structural change replaces it as a whole, together with the results sources and after the last wait, and the page is rendered next: so what a part got at its last render is never older than the package when an event comes. A part gets its tour, block or question as a parameter, new at each render, and **takes what it needs from the parameter before the first `await`**. The question dialog finds its question by id. Only a confirmation keeps the object it asks about, as it was when it asked: that is what the user confirms.
- **An event in a part is handled as an event of the page.** `EditorPart`, the base of the parts, passes it to the page's own `IHandleEvent`, so the page and all its parts are rendered, as if they were one component. Otherwise Blazor renders only the component whose markup the handler is in: a title typed in the card wouldn't reach the breadcrumb, nor a save its status. (Letting each operation say what it changed is easily forgotten, and `@bind` has no place for it.) So no part calls `StateHasChanged`. In the middle of an action `EditorSession.Render` does it, and at the end of what the drag script calls, because that is no event.
- **`QuestionDialog` is always on the page** and shows nothing while no question is open: an upload may end after the dialog was closed or another question opened.
- **An item of a list that can be dragged is an element of the component that has the list,** with the item's component inside it. The script finds the lists by id (`toursAccordion`, `blocks-tour-…`, `questions-tour-…`, `questions-block-…`, `questions-orphan-…`) and puts an element back by its index among elements; if the item were the root of its own component, Blazor's comment nodes would stand between them. `TourList` alone has the `[JSInvokable]` methods, and makes the lists sortable again whenever the package was read anew.
- **CSS isolation:** a rule for an element of a child component needs `::deep` (the red border of an empty author list in `QuestionDialog.razor.css`).

## A new field of a question

The compiler finds few of the places that list the fields. To check the list below, search the code, the tests and the docs for an existing field, `AnswerForm`, ignoring case (the import and `.qhub` call it `Form`).

- **Storage:** `Domain/Question.cs`, its length in `QuestionsHubDbContext`, a migration.
- **Pages:** `QuestionContent.razor`; the search results (`SearchService`, `Search.razor`).
- **Editor:** `PackageEditor/QuestionDialog.razor`, and `QuestionForm` (`Of` and `CopyEdits`). The dialog saves only the fields listed there: a forgotten one is lost without an error.
- **Agent API:** `ManagePackageDtos` with `AgentPackageReader`, `ChangesetEngine.ApplyQuestionFields`, both lists of `ChangeRecord.cs`, the labels in `ChangeDisplay`, the texts for agents in `AgentMcpTools`, `AgentApiReference` and `API.md` → "Agent API". And `PackageGraph.Fingerprint`, the package's version: without the field there, an edit of it isn't seen as a conflict.
- **Exchange:** `QhubModels`, `QhubExporter`, `QhubExtractor`, `QuestionDto` with `PackageDbImporter`, `PACKAGE_FORMAT.md` with `package-format.schema.json`; the DOCX parsers when documents have such a field.
- **Public API:** the DTOs in `Api/V1/Dto/` with their controllers, `API.md`.
- **Tests that list the fields:** `EditorFormsTests` (`QuestionEdits` and its sample questions), `ChangesetEngineFieldTests`, `AgentApiContractTests` (the tool schemas), `QhubRoundTripPostgresTests`.

## Access control

- Visibility is decided by `PackageAccessContext` (from `AccessControlService.GetPackageAccessContext`): `CanViewPackage` for one package, `GetViewFilter` for the same rule in a query (what this user may open: archived packages and their own drafts too). Public lists, search and profiles show less, only published packages: `GetListFilter`. Editing and deleting: `CanEditPackage` and `CanDeletePackage` of `AccessControlService`, `User.CanEditPackage` in a controller, `GetEditFilter` in a query. Never re-implement these checks in a component or controller: `AccessLevel` and `PackageStatus` only mean something together. The rules, and which place follows which: `AUTHENTICATION.md` → "Package Access Control". A new place that shows packages gets a check in `PackageVisibilityTests`.
- **The public API (`Controllers/Api/V1/`) is anonymous-context only**: never expose a package, question or field that an anonymous visitor of the site couldn't see in the lists (`PackageAccessContext.Anonymous.GetListFilter()`). It authenticates with the `X-API-Key` header (`ApiKeyAuthenticationHandler`). A new endpoint gets a rate limiter policy, and its limit is documented in `API.md`.

## Security

- API keys and personal access tokens are stored hashed. Never log a raw one; it is shown once, when it is issued.
- File uploads pass through `MediaService`; extension, content type and size are enforced by `MediaSecurityOptions` and `MediaUploadOptions`. Never write to `uploads/` from anywhere but the media and import services.
- DOCX import works in a folder per job, `uploads/jobs/<guid>/working/`. Treat the parsed JSON (`extracted.json`, `package_import.json`) as **untrusted input** when reasoning about XSS and SSRF.
- HTML rendered from question content (especially the output of `SourceLinkifier`) must be sanitized. No new `MarkupString` without sanitization.
- Email goes through `MailjetEmailSender`. Never log full message bodies: they may contain reset tokens.

## Domain pitfalls

- A tour may have `Blocks` between itself and its questions (rare). Code that walks the hierarchy handles both `tour.Questions` and `tour.Blocks[].Questions`.
- The warmup tour (`IsWarmup`, `TourType.Warmup`) is numbered `"0"` and has the first position, the shootout (`"П"`) the last one. Pages rely on the position and don't look at the type.
- Code that lists the editors of a package branches on `SharedEditors`: on the package itself, or computed from its tours and blocks.

## Tests

- FluentAssertions style only (`result.Should().Be(...)`): no `Assert.*`, NUnit or Moq idioms.
- **What reads or writes through a `QuestionsHubDbContext` is tested on PostgreSQL**, in `QuestionsHub.IntegrationTests`: transactions under the retrying strategy, constraints, cascades, `jsonb` and SQL (`ILIKE`, full-text search) exist only there, and a test without them passes while the same write fails in production. CI always runs these tests; locally they are skipped when Docker is down, and a skipped test is not a passed one. Recipes and pitfalls: `LOCAL_DEV.md` → "Integration tests". Two kinds:
  - **a service** built by the test over `PostgresFixture.EmptyDatabase()`, a database without rows and with the app's options: a few milliseconds a test. The class is named `<Target>PostgresTests`. This is the default;
  - **the running app** (`QuestionsHubAppFactory`: HTTP, pages, middleware, services that depend on each other), 150 ms and more a test, on a database that all these tests share.
- **Unit tests** (`QuestionsHub.UnitTests`) need no database: build the entities in memory and call the logic. When a rule sits in a service next to its queries, test it as a static method or on the service with `null!` for the context or the factory that the method doesn't use. **Do not** mock `QuestionsHubDbContext`, `DbSet` or `IDbContextFactory<>`.
- **EF's in-memory provider holds the package graph for the rules of the changeset engine** (`QuestionsHub.UnitTests/Changesets`: which operations are accepted, what they do to the graph, what the diff says), and nothing else: it has no constraints, transactions or SQL, and it gives an entity its id before it is saved. On PostgreSQL those tests pass too, but take 6 s instead of 1. What the engine leaves to the database is in `ChangesetEnginePostgresTests` and `ChangesetServiceTests`. **The app has no code for a test provider**: no check of the provider's name, no query written so that a provider without cascades or `ExecuteDelete` can run it.
- **The package editor is tested as a page:** `EditorTab` renders it with bUnit over the app's services and PostgreSQL, and its methods are what a user does there. Two of them are two tabs: change something in one, then act in the other. It finds things as they are on the page, so moving markup between components doesn't touch the tests; only a drag is sent to the component that the script calls (`TourList`). `PackageLayout` writes and reads the structure of a package as a line (`0[w1] 1[a1 a2] 2[Б1(b1) b2]`) and fails when the positions or numbers aren't in order. No script runs there: what the drags send, and what Blazor makes of the DOM after them, needs a browser (`LOCAL_DEV.md` → "Browser checks").
- **Golden-file tests** drive the import pipeline (`ImportParsing/Golden/PackageGoldenTests.cs`); files under `TestData/` are copied to the output (`PreserveNewest`). When a parser change is intentional, regenerate the golden file rather than fudging assertions.
- Names: `MethodName_Scenario_ExpectedOutcome` or `Should_Do_X_When_Y`; files end in `Tests.cs` and are named after their target (`TagServiceTests.cs` for its logic, `TagServicePostgresTests.cs` for what it does in the database).
- `InternalsVisibleTo` opens the app's `internal` types to both test projects: don't make a type public for a test.

## CI/CD

- `ci.yml` restores, builds and runs all tests on Ubuntu, on every push and pull request to `main`. A red CI means the change is not ready.
- A push to `main` that touches only documentation (`*.md`, `docs/`, `LICENSE`) skips CI and therefore the deploy; pull requests always run it, because the check is required. Exceptions: `docs/API.md`, `docs/PACKAGE_FORMAT.md` and `docs/package-format.schema.json` are embedded into the app. When embedding another doc in `QuestionsHub.Blazor.csproj`, add it to the `paths` list in `ci.yml`. To deploy anyway, run `cd.yml` by hand (`workflow_dispatch`).
- `cd.yml` deploys to the VPS after a green CI on `main`.
- **Merging a pull request into `main`** needs the check `build-and-test`, an approval of the code owner (`.github/CODEOWNERS`), no open review conversation and no conflict; a commit after the approval takes the approval away. Squash only. Auto-merge is allowed: turned on for a pull request, it merges as soon as all of this holds. A merge is a deploy. The rules are in the GitHub settings (ruleset `main`); admins can bypass them, which direct pushes rely on.

When you find another project-specific rule worth keeping, propose adding it here; remove rules that the code makes obvious.
