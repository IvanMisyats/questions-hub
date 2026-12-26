# Local Dev & Headless Verification

Facts for running and smoke-testing the app without an IDE (e.g. from an agent shell).
Captured 2026-07 during the Shvager feature work.

## Running the app headlessly

- `dotnet run` (from `QuestionsHub.Blazor/`) uses the **first launch profile → http://localhost:5018**.
  The `https://localhost:5001` address in CLAUDE.md applies to IDE runs; there are also
  `https://localhost:7290;http://localhost:5019` profiles and `--reset-db` variants in
  `Properties/launchSettings.json`.
- The app **auto-applies EF migrations on startup** (`Program.cs` → `MigrateAsync`) and seeds
  roles + sample packages when the database is empty.
- Run in the background with output to a file, then poll the port:
  ```bash
  ASPNETCORE_ENVIRONMENT=Development dotnet run --no-build > /tmp/app.log 2>&1 &
  until curl -s -o /dev/null -w '%{http_code}' http://localhost:5018/ | grep -q 200; do sleep 2; done
  ```
  Do **not** pipe `dotnet run` through `head`/`grep` — the pipe closes after N lines and the
  log capture silently stops.
- **A running app locks `bin/`** — rebuilds fail with MSB3026/MSB3027. Stop it first:
  `taskkill //IM QuestionsHub.Blazor.exe //F` (Git Bash needs the doubled slashes).
  A running-under-**debugger** app locks both `QuestionsHub.Blazor.exe` *and*
  `QuestionsHub.Blazor.dll` (the error names the VS Debug Adapter as the holder).
- **Build/test WITHOUT stopping the app** by redirecting output away from the locked `bin/`:
  ```bash
  dotnet test QuestionsHub.UnitTests/QuestionsHub.UnitTests.csproj \
    -p:BaseOutputPath=/tmp/qh-testbin/ -p:UseAppHost=false
  ```
  `BaseOutputPath` is a global property, so it flows to every referenced project (the Blazor
  DLL included) and nothing is written to the real `bin/`. Must end with a slash. `UseAppHost=false`
  skips the apphost `.exe` copy (belt-and-suspenders). The test host runs from the scratch dir;
  the full suite passes there. Use this instead of killing a debug session you didn't start.
  - **Redirect `BaseOutputPath` only — do NOT also set `BaseIntermediateOutputPath`.** Redirecting
    `obj/` too makes the compiler see the generated `AssemblyInfo`/`AssemblyAttributes` twice and
    the build dies with `CS0579`/`CS0101` duplicate-attribute errors. `bin/` is what's locked; `obj/`
    isn't, so leave it at the default.
  - Often only the apphost **`.exe`** is locked (a plain `dotnet run`, not a debugger), not the
    `.dll` — in that case `-p:UseAppHost=false` **alone** lets the build/test succeed.
  - A one-off `CS2012: Cannot open '…\obj\Debug\net10.0\QuestionsHub.Blazor.dll' for writing`
    while the app is running is transient, so just rerun the same command. It is a brief clash
    with another build, not a lock to work around (2026-10-02: it passed on the next try, with the
    app still running).
- **Cleanest fallback: a detached git worktree** — fully isolates `bin/` *and* `obj/`, so it always
  works regardless of what's locked. Commit first (a worktree checks out a committed state):
  ```bash
  git worktree add --detach /tmp/qh-wt HEAD
  dotnet test /tmp/qh-wt/QuestionsHub.UnitTests/QuestionsHub.UnitTests.csproj --filter ...
  git worktree remove /tmp/qh-wt --force
  ```
  Non-disruptive: the user's running app / debug session is untouched.

## Verifying a UI change when the user's app is already running

The already-running app was started **before** your commits and does **not** hot-reload `.razor`/`.cs`
changes — driving `:5018` shows the *stale* UI/service, so an admin card or new endpoint you just
added simply won't be there. Don't kill their app. Instead run a **second live instance** from a
detached worktree on a **separate port**, against the **same dev Postgres** (Development connection
string → same DB, so seeded/test rows are visible to both):

```bash
git worktree add --detach /tmp/qh-verify HEAD          # commit first; worktree checks out HEAD
mkdir -p /tmp/qh-verify/uploads/handouts               # REQUIRED — see gotcha below
cd /tmp/qh-verify/QuestionsHub.Blazor
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5019 \
  dotnet run --no-launch-profile > /tmp/qh-verify.log 2>&1 &
# then drive http://127.0.0.1:5019 in a browser
```

- **Startup gotcha:** `Program.cs` `ConfigureMediaFileServing` **throws** `Handouts folder not found
  at '<root>/uploads/handouts'` if that dir is missing. `uploads/` lives outside the repo (gitignored,
  bind-mounted in real dev) so a fresh worktree lacks it → `mkdir -p uploads/handouts` in the worktree
  root first, or the app dies on boot.
- Different port = different origin = **separate auth cookie**; log in again on `:5019`.
- Port 5040 is often taken on Windows, by the service CDPSvc.
- Cleanup: kill only the `:5019` PID (`netstat -ano | grep 127.0.0.1:5019` → `taskkill //PID <pid> //F`;
  never the user's `:5018`), then `git worktree remove /tmp/qh-verify --force`.
- **Leaving the app up for Ivan to test by hand:** a Bash-tool `run_in_background` server is stopped at the
  task's timeout (30 min by default), so it is gone by the time he tests. Start it detached instead, from a
  scratch `start-app.ps1` run with `powershell -NoProfile -ExecutionPolicy Bypass -File start-app.ps1`:
  ```powershell
  $env:ASPNETCORE_ENVIRONMENT = 'Development'; $env:ASPNETCORE_URLS = 'http://127.0.0.1:5019'
  Start-Process -FilePath 'dotnet' -ArgumentList 'run','--no-build','--no-launch-profile' `
    -WorkingDirectory '<repo>\QuestionsHub.Blazor' -WindowStyle Hidden `
    -RedirectStandardOutput "$PSScriptRoot\app.log" -RedirectStandardError "$PSScriptRoot\app.err"
  ```
  Build first (`--no-build` runs whatever is in `bin/`), curl it once it returns, and tell him the stop command
  (`taskkill /IM QuestionsHub.Blazor.exe /F`). Rebuilding later needs that process stopped (it locks `bin/`).
- The interactive admin merge uses a native `confirm()` — browser automation freezes on it. Override
  `window.confirm = () => true` via the JS tool *before* clicking, so the Blazor `JS.InvokeAsync<bool>("confirm", …)` returns true and proceeds.

## Dev database without the PowerShell script

`start-dev-db.ps1` is just env vars + compose; the bash equivalent:

```bash
POSTGRES_HOST_AUTH_METHOD=trust POSTGRES_ROOT_PASSWORD=dev_root_password \
QUESTIONSHUB_PASSWORD=dev_password_123 docker compose --profile dev up -d
```

Direct SQL access (seeding test data, inspecting join tables):

```bash
docker exec -i questions-hub-db psql -U questionshub -d questionshub
```

Useful when hand-seeding: many-to-many join tables use EF conventional names/columns, e.g.
`"TourEditors"("EditorsId", "ToursId")`, `"QuestionAuthors"("AuthorsId", "QuestionsId")`.

## Smoke-testing rendered pages with curl

- **Percent-encode Cyrillic URL path segments.** `curl http://localhost:5018/search/жереб`
  sends raw bytes — the route param doesn't bind and the page renders as if no query was
  given (no error, easy to misread as "0 results"). Encode first:
  `/search/%D0%B6%D0%B5%D1%80%D0%B5%D0%B1`.
- **Blazor SSR output mixes two encodings.** Text from C# expressions (`@tour.Title`,
  `@SomeMethod()`) is HTML-entity-encoded (`&#x416;&#x435;...`), while literal Cyrillic in
  the `.razor` markup stays raw UTF-8. When grepping rendered HTML for markers, try both
  forms before concluding something is missing.
- Public pages are not streamed (no `[StreamRendering]`), so the response is the final HTML.
  The `<script type="importmap">` in the head lists `_framework/blazor.web.js` on every page; only a
  `<script src="_framework/blazor.web.js"` tag means the page actually loads it. The import map lists
  **every** fingerprinted `wwwroot` script, so `grep -c <name>.js` counts 2 for a script the page loads
  once. That's not a duplicate tag.
- Scoped-CSS adds `b-xxxxxxxxxx` attributes to elements of components that have a `.razor.css`
  file — `grep '<strong>2</strong>'` misses `<strong b-xe4fulzb96>2</strong>`; use
  `<strong[^>]*>` patterns.

## Signing in from curl (dev)

Captured 2026-10-11 (favorites end-to-end check).

- **The dev admin's password does not match** `AdminCredentials` in `appsettings.Development.json`:
  the admin row was seeded earlier with other credentials, so the login returns `error=invalid`.
  Don't fall back to the `.env` admin credentials, which may be real ones. **Register a throwaway user
  instead:** in Development with no `Email:ApiKey`, `POST /api/Auth/register` auto-confirms the user
  and signs them in.
  ```bash
  tok() { grep -o 'name="__RequestVerificationToken" value="[^"]*"' | head -1 | sed 's/.*value="//;s/"$//'; }
  RT=$(curl -s -c jar -b jar http://localhost:5018/Account/Register | tok)   # HTML-unescape it if it contains &amp;
  curl -s -o /dev/null -c jar -b jar -w '%{http_code} %{redirect_url}\n' \
    --data-urlencode firstName=Test --data-urlencode lastName=User --data-urlencode "email=$EMAIL" \
    --data-urlencode "password=$PASS" --data-urlencode "confirmPassword=$PASS" \
    --data-urlencode "__RequestVerificationToken=$RT" http://localhost:5018/api/Auth/register   # 302 → / = signed in
  ```
  Keep the names ASCII: Git Bash's curl sends Cyrillic arguments as `?` (use `curl.exe` if you need them).
  Delete the user afterwards (its rows cascade):
  `DELETE FROM "AspNetUsers" WHERE "Email" LIKE '<prefix>%';`
- **The auth cookie is `Secure`**, so over `http://localhost:5018` curl stores it in the jar but never
  sends it back. Build the header yourself:
  `C=$(awk '!/^#/ || /^#HttpOnly_/ {sub(/^#HttpOnly_/,""); if (NF>=7) printf "%s=%s; ", $6, $7}' jar)`,
  then `curl -H "Cookie: $C" …`.
- **JSON endpoints called by page JS** (e.g. `/api/favorites`) need the antiforgery token as the
  `RequestVerificationToken` header. Scrape it from any page you load while signed in; the logout form
  in the layout carries one.
- Claude-in-Chrome cannot open `localhost` on this machine ("blocked by your organization's policy"),
  so check the UI with curl, or with Playwright (next section).

## Browser checks with Playwright (and old iOS)

Captured 2026-11-09 (static public pages for iOS before 16.4).

- **Playwright's own browsers can open localhost** (the policy only blocks Claude-in-Chrome). Set it up in
  a scratch dir, not the repo: `npm init -y && npm i --no-audit --no-fund playwright && npx playwright
  install webkit chromium`. Run headless against `:5018`. Use `devices['iPhone 13']` on WebKit for the
  phone layout; there the home filters are folded behind `#filter-toggle`.
  - **Skip the browser download:** browsers are cached in `%LOCALAPPDATA%\ms-playwright`
    (`chromium-1200`, `webkit-2227` as of 2026-11). `npm i playwright@1.57.0` uses those revisions,
    so `playwright install` isn't needed. Another version would download its own.
  - **External links** (footer t.me, Monobank): stub the destination with
    `context.route('https://t.me/**', r => r.fulfill({ body: 'stub' }))`, then
    `Promise.all([context.waitForEvent('page'), link.click()])` and check `popup.url()`. Never call
    the real service from a test. For "works typed in, fails from the site" bugs, compare
    `page.goto(url, { referer })` with and without a referrer.
- **Roles:**
  1. Register a throwaway user (through `/Account/Register`, or the curl recipe above).
  2. Grant the role in SQL:
     ```sql
     INSERT INTO "AspNetUserRoles" ("UserId", "RoleId")
     SELECT u."Id", r."Id" FROM "AspNetUsers" u, "AspNetRoles" r
     WHERE u."Email" = '<email>' AND r."Name" = 'Editor';   -- or 'Admin'
     ```
  3. **Sign in again**: the cookie gets its roles at sign-in.

  So run the script in phases (public → grant Editor → editor → grant Admin → admin), signing in fresh in each phase.
- **Playwright's WebKit is current WebKit.** It parses `blazor.web.js`, so it cannot reproduce iOS 16.1's
  endless «Завантаження...». Guard old browsers like this instead:
  - **Anonymous pages:** no `<script src="_framework/blazor.web.js"`, no `<!--Blazor:` markers and no
    `<blazor-ssr>`. `StaticPagesUiTests` checks this; use curl for ad-hoc checks.
  - **Public scripts:** the `wwwroot/*.js` files that public pages load must parse as ES2020, because
    Safari 16.1 lacks ES2022 class static blocks. In a scratch dir run `npm i acorn@8.14.0`, then
    `require('acorn').parse(src, { ecmaVersion: 2020 })` on each file.
  - **A tool page on an old Safari:** make the script fail to parse, then expect the "newer browser"
    banner instead of dead buttons:
    `page.route('**/_framework/blazor.web.js', r => r.fulfill({ contentType: 'text/javascript', body: 'class A { static {' }))`.
  - **After deploy:** check on a real iPhone running iOS 15 or 16.1.
- **Timers, tabs and the clipboard** (training mode, 2026-12-16; scripts kept no longer than the session):
  - `await page.clock.install()` before the first `goto`. The fake clock survives reloads and navigations and
    is shared by every page of the context, so a second tab runs on the same time, and `localStorage`
    `storage` events reach it as in a real browser.
  - `clock.fastForward(ms)` moves time **and** fires the due timers (the page's ticks). `clock.setSystemTime(t)`
    moves `Date.now()` **without** firing them: that is how to hit "the deadline has passed, the next tick hasn't
    run yet" races. Then `clock.runFor(ms)` lets the ticks run.
  - A form the page posts by itself: `await Promise.all([page.waitForURL(/#answer$/), page.clock.fastForward(12000)])`.
  - A page that may reload twice (a `storage`-driven reload): `page.content()` throws "page is navigating", so
    poll `page.locator('[data-locked-question]').count()` inside a try/catch.
  - Clipboard: `context.grantPermissions(['clipboard-read', 'clipboard-write'], { origin: BASE })`, click, then
    `page.evaluate(() => navigator.clipboard.readText())`.
  - Dark theme: `localStorage.setItem('theme', 'dark')` and reload.
  - A fake clock in headless Chromium **cannot** show real background-tab throttling or iOS's tap-to-unlock audio:
    leave those to a real device and say so.
- **The package editor** (interactive, 2026-12-19):
  - Wait for the circuit before clicking: `page.waitForFunction(() => window.Blazor !== undefined)`, then about
    1.5 s. Earlier clicks do nothing.
  - **Wait for a state, not for a time:** the dialog itself, the new order, the row in the database. A fixed pause is too short right
    after a cold start, and the text of the save status may still be the one of the step before.
  - Tours start collapsed: click the tour's `.accordion-button` first, or its blocks and questions are hidden.
  - Drag-and-drop uses SortableJS with `forceFallback`, so plain mouse events drive it: `mouse.down()` on the
    `.block-drag-handle` (or `.question-drag-handle`), a small first move, `mouse.move(x, y, { steps: 25 })`
    onto the target (its top edge to drop above, its bottom edge to drop below), then `mouse.up()`. Read the coordinates
    only when the list stands still: opening a tour and the render after a drag are animated.
  - Then compare the page's order with the database. Before blocks had `@key`, an upward drag saved but the
    page still showed the old order.
  - **First check that the drag happened:** exactly one `.sortable-drag` right before `mouse.up()`, and what the page sent. To record
    that, wrap `sortableInterop.save` in the page and keep its arguments (`OnQuestionMoved`, the question, the tour, the block, the
    previous question). A target outside the viewport takes no drop: the order stays as it was, the page equals the database, and the
    check passes for nothing. A viewport of 1300×4200 needs no scrolling for a small package.
  - **Old tabs:** open two tabs of one package, change the same place in one, then in the other, and compare the positions in the
    database, the order on the page and the numbers after each step. The server side of this (what each action does, refusals) is in
    the integration tests, over the real page (`EditorTab`); a browser adds what the drag scripts send, the drop-down lists after a
    refusal, the focus and the dialogs.
  - **A busy package:** in a transaction of your own, `SELECT … FROM "Packages" WHERE "Id" = … FOR UPDATE`. A structural change in the
    first tab waits for it and holds the package's lock; one in the second tab gives up after 10 seconds.
  - **Try two drags in a row** without waiting in between. SortableJS keeps the drag in progress in variables shared by all
    lists, so destroying any instance breaks it and leaves a ghost item. That is why `sortable-interop.js` keeps an instance
    while its element is the same (`create`) and lets no drag start during a save (`save`).
  - To run several scripts at once, give each its own user and packages. Seed a package with one SQL call (a `DO` block):
    every `docker exec` takes a noticeable part of a second.
- **Sign-ins are limited to 5 requests a minute per IP** (`/api/Auth/*`, `RateLimits:IpAuthPerMinute`), and registering counts too. Scripts run
  back to back get a `429` page, whose URL also passes a "no longer on the login page" check; the editor page then never loads its script.
  Start the app with `RateLimits__IpAuthPerMinute=1000`.
- **`Tab` doesn't leave a date field:** it moves between day, month and year. Use `locator.blur()` to trigger a save on blur.
- **`selectOption` doesn't focus the list,** so nothing is left and a save on blur never comes: `focus()`, `selectOption`, then `Tab`.
- **`page.request` doesn't send the `Secure` sign-in cookie over `http`** and gets the login page with status 200. Use `page.goto`.
- **Check the page after JS has changed it, not only the server HTML.** `home-filters.js` replaces the home list
  after every change of a filter. The list is the server's own rendering, but its handlers, the dates, the address and
  the history depend on the script: click a filter, then a tag on a card, the pager, "back" and "refresh".
  - **Overlapping requests:** delay the first answer with `page.route(…)` and change the filter again meanwhile; then
    compare the list with the same address opened directly.
  - **Card links are nested** (editors inside the card's link), so the parser splits a card into several elements:
    count `h5.card-title`, not `.package-card`.

## Integration tests

- **Build the whole solution before a commit** (`dotnet build` in the repo root), not one test project: a changed constructor compiles in the
  project you build and breaks the other one, which builds the same class by hand.
- They **skip silently** (they don't fail) when Docker isn't running. Docker Desktop is often stopped on
  this PC: start it, and wait until `docker info` answers before trusting a green run. The dev DB
  container `questions-hub-db` comes up with it.
- **Services that call `AccessControlService`'s parameterless methods** (e.g.
  `PackageService.DeletePackage` → `CanDeletePackage`) throw outside a Razor component ("Do not call
  GetAuthenticationStateAsync outside of the DI scope for a Razor component"). In a test, sign a user in for the
  scope: `((IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
  .SetAuthenticationState(…)` (`PackageVisibilityTests`, `EditorTab`). A component that a controller returns as `RazorComponentResult`
  sees the signed-in user without it.
- Cookie-auth HTTP tests: `TestBrowser.Login` + `TestBrowser.GetAntiforgeryToken(browser, url)`.
- **A test of a service builds the service itself** over `database.EmptyDatabase("owner", …)`: the app's schema and options, no rows
  but the named users (what `OwnerId` and the like point to), ids that start at 1. It is one database, emptied at each call in 2–3 ms, so
  call it once, in the constructor or a field initializer, before anything else. `contexts.With(interceptor)` sees the same database
  through an interceptor. Give every tour, block and question a position of its own, and every author and tag a name of its own: the
  unique indexes are real.
- **All tests that start the app share one database**, including the seeded admin (`TestData.AdminId`).
  Assert about the rows your test created ("the list does not contain this job"), never that a user's
  list is empty — it passes alone and fails in the full run when another test owns rows too. For an admin's
  token create an admin (`TestBrowser.CreateUser(factory, "Admin")`): a user may have 10 active tokens, so tokens
  of the seeded admin run out in the full run. `TestData.CreateToken` refuses that user.
- To **simulate "PostgreSQL committed, then the client got an error"** (a lost commit acknowledgement),
  add a `DbTransactionInterceptor` whose `TransactionCommittedAsync` throws once, via the factory's
  `configureServices: services => services.AddDbContext<QuestionsHubDbContext>(o => o.AddInterceptors(…))`
  (`ImportCommitOutcomeTests`).
- To **fake an external platform** (Rating, OpenQuiz, Google Sheets) in the real app, replace the named
  client's handler through the same hook:
  `configureServices: s => s.AddHttpClient(PackageResultsServiceExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub)`
  (`ShvagerResultsPostgresTests`; the stub can change its answer between calls to test a reload).
- **Results without a platform stub:** when the test is about what the site does with loaded results (not about
  loading them), write the `ResultsSource` (`LoadedAt` set, `TeamsCount > 0`) and its `TeamResults` straight to the
  DB. Своя гра rows also need `BattleNumber` and a `ResultsByQuestionJson` of `QuestionId → 1 | -1 | 0`
  (`TrainingResultsTests.SeedShvagerWithResults`).
- **Assert on a marker only that element has.** `Contain("+20")` passed on a page whose badge was broken, because
  the score panel also printed «+20»; `Contain("training-dot wrong")` matched another question's dot. Pin the
  element: its class (`class="training-result taken"`), the exact chip (`board-mine minus">−20<`), a `current`
  suffix, or a regex anchored on the surrounding label.
- **`IDbContextFactory<QuestionsHubDbContext>` is scoped** in this app: `factory.Services.GetRequiredService`
  of it throws "Cannot resolve scoped service … from root provider". Use
  `using var scope = factory.Services.CreateScope();` and `scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>()`.
- **A test that's red on `main` locally may be red on CI too:** the workflow installs `dotnet-version: '10.0.x'`,
  i.e. the newest servicing patch, so behavior can change with no code change. Before calling `main` green,
  check the latest run (`gh run list --branch main`) and the runtime its "Setup .NET" step installed; compare
  patches locally with `dotnet exec --fx-version <ver> <app.dll>` (any version from `dotnet --list-runtimes`).

- **The whole suite in parallel: `tools/run-tests.sh`.** It builds, then runs the unit tests and the integration tests in ten
  parts at once, a minute and a half in all instead of seven for the integration tests in one process: there all tests share a
  collection and one database. Each part has its own container and its own copy of the output folder; why, and how a new class finds
  its part, is in the script.
  - `PackageVisibilityTests` is a part of its own, because each of its tests migrates a database.
  - To check the total: `--list-tests` has one line for `SavePackageCard_FromAnOldTab…`, a theory of 8 cases, so it lists 7 fewer
    than what runs.
  - **It doesn't replace the single run before a merge:** with a database per process it misses a limit that the tests only reach
    together. CI runs the suite in one process, `dotnet test QuestionsHub.IntegrationTests`.
- **Pin an order with rows inserted out of it.** PostgreSQL usually returns rows as they were inserted, so a test that adds them in
  the expected order passes without any `ORDER BY`. Insert the link rows with the greater id first.
- **A "top N" or "the most popular" list needs a database of its own** (`CreateEmptyDatabase`, passed as `connectionString`): rows of
  other tests push the test's own out of the list.
- **A concurrency test needs a wider window.** Two calls started together rarely overlap where it matters, and the test passes
  without the lock too. Hold one of them at the critical point with an interceptor (`SaveChangesInterceptor`, `DbCommandInterceptor`),
  let the other one run, and check once that the test fails without the lock.
- **Changing a signed-in user during a test** (an unverified e-mail, a lost role): set `SecurityStampValidatorOptions.ValidationInterval`
  to zero, and the claims are read anew for each request (`PackageVisibilityTests`). It also hides a clash on the request's `DbContext`
  (`PROJECT_CONTEXT.md` → "Blazor"), because the user is loaded before the page: test signed-in pages with the default interval too.
- **What only a real socket shows** (a slow or broken upload, an aborted connection): `factory.UseKestrel(0)` and
  `factory.StartServer()`, then the address from `IServerAddressesFeature` (`SlowUploadTests`).
- **Headers of MCP answers** need a request of protocol `2026-07-28` (`AgentApiContractTests.Rpc`). For an older client the answer
  starts before the tool runs, so a header set by the tool never leaves.
- **Script calls in a page test:** bUnit's `JSInterop.Invocations` groups them by identifier, not by time, and the page may be adding
  one right now. Read them inside `Page.InvokeAsync`, and count what is new per identifier (`EditorTab`).

## Linux check in a container

CI and production run on Linux. What differs there shows without a push: paths with `\`, the case of file names, line endings, and
files that exist only on this PC, because the container gets what is committed and nothing else:

```bash
git archive --format=tar HEAD | MSYS_NO_PATHCONV=1 docker run --rm -i mcr.microsoft.com/dotnet/sdk:10.0-alpine \
  sh -c 'mkdir /src && cd /src && tar xf - && dotnet build && dotnet test QuestionsHub.UnitTests --no-build'
```

- **Pull the image first** (`docker pull`): the local `10.0-alpine` stays at the patch of the day it was downloaded, while CI takes
  the newest one. `Qhub_ForgedLength_IsTruncatedByRuntime` fails on .NET before 10.0.16.
- The integration tests need Docker inside the container, so they run in CI only.

## Comparing two versions of the site

For a change that must not alter what people see (a refactoring, a migration, a faster query): run both versions and compare every
page. It finds what no test asks about.

1. **One throwaway container, two databases.** Start `postgres:16-alpine` as in "Query times at production size", fill one database
   from the dev database (`pg_dump … | docker exec -i … psql`), add the test users to it, one per role, and a token and an API key
   for the APIs. Then `CREATE DATABASE new TEMPLATE old`: both versions see the same ids and passwords. Remove it with
   `docker rm -f -v`. Never point a version under test at the dev database: it would migrate it.
2. **Both versions published,** so that no build disturbs them: `git worktree add --detach <dir> main` for the old one, and
   `dotnet publish QuestionsHub.Blazor -c Release -o <dir>` for each. Start each from its own folder: in Development it looks
   for `../uploads/handouts` from there. Give each its own port and database, an empty Telegram token, and higher limits
   (`RateLimits__IpAuthPerMinute`, `RateLimits__IpManagePerMinute`, `RateLimits__AgentReadPerMinute` and so on).
3. **Ask for everything, as every kind of visitor:** all packages, their results and editor pages, questions, authors, filters, the
   search with operators, exports, both APIs. Take the addresses from the database.
4. **Compare the status, the redirect, the words, and the links, values, `disabled` and `selected` of the elements.** Drop what differs by
   design: the port, antiforgery tokens, Blazor's comments (the component state), fingerprints in file names, the import map,
   `b-…` attributes, trace ids; in an exported archive the date and the order of the files.
5. **Group the differences by their form,** with numbers replaced: a hundred pages with one cause are then one line.
6. **Prove that the comparison can fail.** Include a page that has to differ. Shuffle the link tables of the copy before cloning it, or a
   list without an order looks sorted in both. A signed-in check that got the login page twice finds no difference either, so look for
   something that only this user sees.

**The same is the check of a rollback:** start the old version on the migrated database and compare it with itself on the old one,
writes included: the old version must be able to save what its pages offer.

**Other things worth comparing:**
- **CSS after a clean-up:** the computed styles of every element (`getComputedStyle`), not screenshots. Skip the `--*` properties, allow
  0.1 px, and keep the mouse away. If it must be screenshots, take them one at a time with animations off.
- **A query's parameters:** when only the text that goes to PostgreSQL changes (the search parser), compare the strings that the old
  and the new code send. It needs no database.
- **Times:** Development logs every SQL statement, which slows a page with many of them down: start both versions with
  `--Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command=Warning`. From Windows a round trip to the container takes about
  0.5 ms, on the containers' own network 0.1 ms, so a page with many small queries looks worse here than it is.

## Comparing a local page with the live one

A regression check for a change that must not alter existing pages: load the same package into the local app (next section), curl
the page from both sites and compare the visible text. Before comparing, drop what differs by design: ids in links and anchors,
`b-…` scoped-CSS attributes, the hash in `icons.<hash>.svg`, HTML comments, whitespace between tags; then `html.unescape`. An
empty diff on a page with real data says more than a green fixture test. One request per page is enough: don't loop over the live site.

## Telegram: a local run must not post

The channel id in `appsettings.json` is the real one, so only an empty bot token keeps a local run silent. «Опублікувати» in the editor always
posts. Before a run that publishes, check that no token is configured (`dotnet user-secrets list`, the environment), or start the app with
`Telegram__BotToken=` and `Telegram__ChannelId=@no_such_channel`. With `--Logging:LogLevel:QuestionsHub.Blazor.Infrastructure.Telegram=Debug` (an
argument of the app: bash can't export a variable with dots in its name) every attempt logs "Telegram bot token is not configured": counting these lines counts the posts that a server with a token would have sent.

The integration tests can't post: `QuestionsHubAppFactory` sets an empty token and a dummy channel, and its Telegram client has no network.
A test that needs an answer from Telegram registers a `TelegramStub`.

## End-to-end check with real production packages

Captured 2026-12-14 (Своя гра results). Real content exercises what fixtures don't, without touching production:

1. **Export** the packages from production with the read-only agent token:
   `curl -H "Authorization: Bearer $TOKEN" -A qh-cli/1.0 -o p<ID>.qhub https://questions.com.ua/api/v1/manage/packages/<ID>/export`
   (read the token into the variable from the secrets file; never print it).
2. **A temporary local token** for the dev admin, straight into the dev DB — the app stores the SHA-256 hex
   of the raw token (`qh_pat_` + 32 hex), `Scope` 1 = readWrite:
   ```bash
   RAW="qh_pat_$(python -I -c 'import secrets;print(secrets.token_hex(16))')"
   HASH=$(printf '%s' "$RAW" | sha256sum | cut -d' ' -f1)
   docker exec -i questions-hub-db psql -U questionshub -d questionshub -c "INSERT INTO \"PersonalAccessTokens\"
     (\"UserId\",\"Name\",\"TokenHash\",\"TokenPrefix\",\"Scope\",\"CreatedAt\",\"ExpiresAt\")
     VALUES ('<dev admin id>','e2e (temporary)','$HASH','${RAW:0:16}',1,now(),now()+interval '1 day') RETURNING \"Id\";"
   ```
   Delete the row afterwards.
3. **Import** each file into the local app: `curl -H "Authorization: Bearer $RAW" -F "file=@p<ID>.qhub" -F gameType=shvager http://localhost:5018/api/v1/manage/imports`.
   The job id is **`jobId`**; **at most 3 unfinished imports** per user (a 4th gets 429) — wait, then
   upload the rest. `GET /api/v1/manage/imports` lists the jobs with their `packageId`.
   In a package made up for a test, give editors and authors names of letters only: the import leaves out a name with a digit.
4. Imports are **drafts** (invisible to anonymous curl): publish them for the check with
   `curl -X POST -H "Authorization: Bearer $RAW" -H "Content-Type: application/json" -d '{"notify":false}' http://localhost:5018/api/v1/manage/packages/<id>/publish`
   (a package with publish warnings also needs `"ignoreWarnings":true`). A plain SQL `UPDATE` of the status leaves the cached editors filter and
   popular tags stale for an hour.
5. Attach results / exercise the feature through the same agent API, then curl the public pages
   (`html.unescape` the HTML before searching — C# expressions are entity-encoded).

**Running app code over real data offline** (no server): a scratch console project with
`<ProjectReference Include="<repo>/QuestionsHub.Blazor/QuestionsHub.Blazor.csproj" />` can call parsers,
mappers and aggregators directly on cached real inputs — e.g. every «Швагер-ліга» tab against every package
(`tools/shvager/sheet_coverage.py` fills the cache). Add a **negative control** (every input against every
*wrong* target must be refused), not just the happy path.

**Looking at a server-rendered fragment** when no browser can reach localhost: curl the page, cut out the
fragment, inline the matching section of `wwwroot/app.css` (and any Bootstrap utility it uses, e.g.
`.text-nowrap`) into a standalone HTML file, and render it at desktop and 390 px widths, light and dark
(wrap in `data-bs-theme="dark"`).

## Realistic query plans on the dev DB

To check that a query or cascade stays index-driven at volume, bulk-insert rows inside a transaction
that is rolled back. The dev DB is left unchanged:

```bash
docker exec -i questions-hub-db psql -U questionshub -d questionshub <<'EOF'
BEGIN;
INSERT INTO "Favorites" ("UserId","PackageId","QuestionId","CreatedAt")
SELECT u."Id", t."PackageId", q."Id", now()
FROM "AspNetUsers" u CROSS JOIN "Questions" q JOIN "Tours" t ON t."Id" = q."TourId";
ANALYZE "Favorites";
EXPLAIN (ANALYZE, COSTS OFF, SUMMARY ON) DELETE FROM "Packages" WHERE "Id" = 48;  -- shows per-FK cascade trigger times
ROLLBACK;
EOF
```

With only a handful of rows Postgres picks sequential scans whatever the indexes, so tiny tables prove
nothing about indexes.

One statement at a time is fine here. Many or parallel heavy queries belong on a throwaway copy (next section): the dev container
has 768 MB, and when that runs out, the system kills a server process and the database restarts under everyone who uses it.

## Query times at production size

The dev database is too small to show a slow query. The daily `.qhub` export of the site (`BACKUPS.md`)
holds everything the public pages count, and rebuilds a full-size database in under a minute:

1. **A throwaway container with production's limits**, on its own port: copy the `command:` flags, `mem_limit` and
   `cpus` of `postgres` from `infra/docker-compose.yml`, mount the two dictionaries as the compose file does, and run
   `01-extensions.sql` and `03-fts-setup.sql` before the migrations. Without the limits a fast PC hides the problem.
2. **A scratch console project** (see above) that calls `MigrateAsync`, reads `package.json` from each archive and adds
   the packages through the `DbContext`. The import pipeline is not needed. Then run `ANALYZE`.
3. **Call the real service** and log `RelationalEventId.CommandExecuted` for the time of each command. Pass
   `Options=-c jit=off` in the connection string to compare a setting without restarting the server.
4. **Before replacing a query**, keep the old method in the scratch project and compare the results in order, for every
   kind of visitor (anonymous, verified, editor, owner, admin), with some packages archived and restricted.

**Read the `JIT:` section at the end of `EXPLAIN ANALYZE`.** PostgreSQL compiles a query when its *estimated* cost passes
100,000 (`jit_above_cost`) and optimises the compiled code fully above 500,000 (`jit_optimize_above_cost`), on every
execution. A page can so become several times slower from one import to the next, with the same plan. The authors list
went from 0.3 s to 2 s this way, 1.8 s of it JIT. The compose files and the integration tests set `jit=off`; a plain
`postgres` container has it on.

## Import job artifacts

Uploaded packages leave replayable artifacts under `uploads/jobs/{jobId}/` at the **repo
root** (`MediaUpload.UploadsPath`): `input/` (original file), `working/extracted.json`
(parser input), `output/package_import.json` (parser output). Replaying the parser against
a real failed import is documented in [IMPORT_DEBUGGING.md](IMPORT_DEBUGGING.md).
