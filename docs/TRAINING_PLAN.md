# Training mode (Режим тренування) — plan

Status: **plan approved 2026-12-15; building on `feature/training-mode`, phase by phase (§12).** All phases done 2026-12-16; awaiting Ivan's manual test and the
merge.
Part 1 is Що?Де?Коли?, part 2 is Своя гра.

Reference: gotquestions.online's «Режим тренировки» (Ivan's screenshots, 2026-12-15). It shows one question at a
time, a timer widget with three presets (single, duplet, blitz), sound, restart and play/pause, and self-grading
(«Засчитать взятие» / «Убрать зачёт»). After a run it inserts a «Мои результаты · режим тренировки» row into the
tournament standings.

## 1. Goal

A registered user plays a package alone, under game conditions. A timer runs, the user types an answer that locks when
time runs out, then sees the correct answer and the verdict. At any moment they can compare their result with how the
teams (ЩДК) or players (Своя гра) did at the tournaments the package was played at.

**Non-goals:** team or multiplayer training, leaderboards of trainees, feeding training results into the package
statistics (`QuestionStat`) or any other aggregate, anti-cheat, saved progress for anonymous visitors, the public/agent
API and MCP, a host timer on the ordinary package page, global keyboard shortcuts.

## 2. Entry, access, privacy

- A **«Режим тренування»** button on the package page, next to «Результати» («Продовжити тренування» once started).
  Everyone sees it. An anonymous visitor who clicks it goes to the login page and comes back afterwards.
- Requires a **verified e-mail**, the same rule as Обране.
- Any package the user can already view (status and access level unchanged). Drafts work for their editors.
- **Privacy: a user's training answers and results are shown only to that user, never to anyone else** (no admin
  view, no aggregates, no API, not in exports). Pages that show them are personalised and must not be cached.
- The training page is `/package/{id}/training`. It shows one question at a time. A side panel (on top on a phone)
  holds the timer, the score, the question list with a marker per question (not played / taken / missed),
  «Порівняти з турніром» when the package has results, and «Вийти з тренування».
- The 18+ blur, handouts (text and image) and host instructions are shown as on the package page. The answer,
  comment, comment image, source, authors and the tournament stat appear only after the answer is locked.

## 3. One question, ЩДК

| State | What the user sees and can do |
|---|---|
| **Ready** | Question text (visible before the timer starts), the answer field (active), the timer preset, «Старт», «Здати відповідь» |
| **Running** | 60 s discussion, then a signal, then 10 s writing, then a signal and the lock. The answer stays editable the whole time. Pause is allowed. «Здати відповідь» (or Enter in the answer field) locks early. |
| **Locked** | The answer is read-only. The card reveals Відповідь, Залік, Незалік, Коментар, Джерело, Автори and the tournament stat «Взяли 92/186 (49%)». The verdict (§4) shows «Зараховано» / «Не зараховано» with a switch to change it. The verdict can be changed later; the answer can't. |

«Далі» moves to the next question in package order. Any question can be opened from the list, so you can skip one
and come back to it. **A package is played once:** a locked question stays locked forever, and there is no
«Почати заново» (the user already knows the answers).

**Duplets and blitzes.** The data model has no marker for them (they live only in the question text: «Дуплет. Два
запитання по 30 секунд.»). So the timer has three presets, and the +10 for writing comes once, at the end:

- Звичайне: 60, then 10 for writing
- Дуплет: 30, signal, 30, then 10 for writing
- Бліц: 20, signal, 20, signal, 20, then 10 for writing

The display counts the whole minute down: a duplet shows 60 → 30, **stops at 30** (a signal; «Прочитайте
запитання 2 і натисніть «Старт»»), and after «Старт» goes 30 → 0; a blitz stops at 40 and at 20. Then 10 for
writing. At a game the host reads the next mini-question there (Ivan, 2026-12-16; the codex: «(mini-question read
→ discussion) × N»). A boundary crossed while the page was away (a sleeping phone) stops the clock at the
boundary itself, not later.

The preset is pre-selected from the text («Дуплет», «Бліц» near the start) and can be switched before «Старт».
Duplets and blitzes get one answer field per part and one verdict for the whole question, because in a tournament a
duplet or blitz scores only when every part is right.

**Warm-up and shoot-out** questions are played like the others but **not scored** and not part of the comparison.

**Sound signals** at the start, when the 10 s of writing begin, and at the lock. A mute switch, remembered per
browser.

**Keyboard:** only Enter in the answer field, which hands the answer in (the browser's own form submit, no library).
Global shortcuts (Space, arrows, `+`/`−`) are dropped: they collide with typing, page scrolling and focused buttons,
and Ivan's earlier attempt had issues.

**Reload mid-question.** The timer resumes from where it was, and the draft answer is kept in the browser. If time
ran out while the page was closed, the answer locks with whatever was typed.

## 4. Who judges the answer

The system judges first, the user has the last word.

- When the answer equals the answer or one of the Залік variants after normalisation (case, stress marks, ґ/г, ё/е,
  apostrophes, quotes, punctuation, optional parts in [square brackets]) and is not a Незалік variant, the system
  marks it **«Зараховано»**.
- Otherwise (including an empty answer) it is **«Не зараховано»**.
- The user can override the verdict either way, at any time. The card notes when the verdict was the system's.

`Answer` and `AcceptedAnswers` are free text («Залік: за згадкою…»), so the automatic match only ever approves
obvious cases. For a duplet or blitz it approves only when every part matches.

## 5. Progress

- The server stores, per user and question: the typed answer, the verdict and who set it (system or user), the timer
  preset, and when it was played. Progress survives reloads and devices; reopening resumes at the first unplayed
  question.
- One attempt per package, no reset.
- Package edits: a deleted question takes its training answer with it; an edited question keeps it. New questions
  appear as unplayed.

## 6. Comparison with the tournament, ЩДК

1. **After every question**, the tournament stat on the locked card: «Взяли 92/186 (49%)».
2. **The results page** `/package/{id}/results`, for the signed-in user with a training on that package:
   - a box: «Ваш результат тренування: K з N · місце P з T», with «Продовжити тренування»;
   - a highlighted **«Мої результати (тренування)»** row in the standings at the place it would have taken, with the
     per-tour counts;
   - ✓/✗ marks under the bars of the difficulty chart, for the questions you played.
3. **A partial run is compared fairly:** while it is unfinished, every team is re-scored over the same N questions
   you have played, and the table says «за N зіграними питаннями». A finished run gives the ordinary table.
4. The source selector on the results page applies to the comparison too.
5. A source with standings only (no per-question data) can't be re-scored. Its teams join the comparison only when
   the run is finished, by their totals.
6. No results: no comparison, only your own score; «Порівняти з турніром» is hidden.

## 7. Своя гра (part 2)

- Themes in order, questions 10→50. The value is shown before the question, and the theme preamble before its first
  question. Reserve themes (values like «10-30») and unfinished themes (a placeholder value «0» or blank) are
  skipped; a theme short of five questions is still played (`TrainingOrder.IsPlayableTheme`).
- **Timer:** you read the question and press «Старт» (in a real game the host reads it aloud). You then have **7 s
  to press «Відповідаю»**, then **10 s to type** the answer. No press within 7 s, or «Пас», is a pass.
- Score as in the game: right +value, wrong −value, pass 0. Judged as in §4 (no match → wrong, so −value until the
  user overrides). A running score shows **pluses and minuses summed**: «+340 (12) · −90 (3) · разом 250».
- **Comparison with statistics only** (no rank among players): the results board 10…50 with your outcome in each
  cell (+30 / −30 / ·) over the take-rate shading, your points per theme next to the theme's battle balance, and your
  total next to the mean player score.

## 8. Improvements (decided)

| Idea | Decision |
|---|---|
| Sound signals with a mute switch | **v1** |
| Keyboard shortcuts | **Enter only** (see §3) |
| Automatic verdict | **v1**, as §4 |
| Fair comparison of a partial run | **v1**, as §6.3 |
| «Мої тренування»: your packages with progress, score and place | **v1** |
| Host timer on the ordinary package page | dropped |
| Training stats from all users | dropped (also excluded by §2 privacy) |

## 9. Technical constraint

Public pages are static SSR without `blazor.web.js` (it needs Safari 16.4+). The training page will be the same: a
server-rendered page plus `wwwroot/training.js` for the timer, signals and states. It works on old iPhones and gives
the timer no server round-trips. The comparison lives on the existing static results page, rendered on the server
from the user's stored answers.

## 10. Stage 2: chosen solution

**A. One question per URL, plain POST forms** (Ivan, 2026-12-15). Rejected: B, one page with JSON endpoints (the
reveal would be rebuilt in JS, a second template to keep in sync), and C, interactive Blazor (Safari 16.4+, a circuit
per user, the timer over SignalR).

Also decided: duplet/blitz auto-approval only when the stored answer splits cleanly into «1. … 2. …» parts that all
match; Enter in an earlier part moves to the next field, only the last part's Enter hands in. «Мої тренування»
shows the ЩДК place (approved with the list); Своя гра rows show «+X · −Y · разом Z» (statistics-only comparison).

## 11. Architecture

### Rules the server enforces

- **First write wins.** A unique index on (QuestionId, UserId) and insert only. A double submit or a second tab
  finds the row already there and is redirected to the locked page; the stored answer never changes.
- **The lock handler checks what the page checks:** cookie-only auth with a verified e-mail (the Обране policy) and
  `CanViewPackage` on the question's package. The lock reveals the answer, so without the check a question id would
  read a restricted package. Unknown and invisible questions both answer 404.
- **Nothing is stored before the lock.** The running timer and the draft live in the browser only, so another device
  sees the question as unplayed.
- **The answer never reaches the browser before the lock.** An unplayed question renders without the answer section
  (`QuestionContent` gets an `IncludeAnswer` switch; today it always renders the section, hidden by CSS).
- **Privacy.** Training rows are only ever read with the signed-in user's id. Every page that shows them sends
  `Cache-Control: no-store, private` (Cloudflare caches no HTML today, but the header keeps it that way).

### Data: `TrainingAnswer` (one table, no session row)

| Column | Notes |
|---|---|
| `Id` | |
| `UserId` | FK → user, cascade (account deletion removes the training) |
| `PackageId` | FK → package, cascade; denormalised like `Favorite.PackageId` (questions never move between packages) |
| `QuestionId` | FK → question, cascade |
| `Answer` | the typed text; duplet/blitz parts joined with a newline; empty for a pass; capped at 500 chars per part |
| `Outcome` | `1` taken, `0` not taken (ЩДК) or pass (Своя гра), `-1` wrong (Своя гра) — the `ResultsByQuestionJson` encoding |
| `SystemOutcome` | what the system judged at the lock; `Outcome != SystemOutcome` means the user overrode it |
| `Timer` | `TrainingTimer`: `Regular`, `Duplet`, `Blitz`, `Shvager` |
| `AnsweredAt` | UTC |

Indexes: unique (QuestionId, UserId) (the lock rule, the question cascade); (UserId, PackageId) (progress, «Мої
тренування», the user cascade); (PackageId) (the package cascade). One migration, BOM stripped.

### Domain logic (pure, unit-tested)

- `TrainingTimers.Detect(type, text)`: «Дуплет»/«Бліц» (also Russian «Блиц») as a word near the start → preset,
  otherwise `Regular`; `PartCount`, `For(type)` (offered presets), `Sanitize`.
- `AnswerMatcher`: normalises (case, stress marks U+0301/U+0300, ґ→г, ё→е, apostrophes, quotes, dashes,
  punctuation, spaces; keeps `+#%№$€£°&` and a minus before a number, so «C++» ≠ «C» and «−40» ≠ «40») and matches
  against the answer and the Залік variants, never a Незалік variant. Залік/Незалік split on `;` and newlines only,
  never commas: «дорога, вимощена жовтою цеглою» is one variant, and a comma split would approve «дорога». Only
  [square brackets] are optional; round brackets usually clarify («Шапка (Мономаха)»). An empty answer never
  matches. Duplet/blitz: the answer must split into exactly N numbered parts and every part must match (a numbered
  Залік/Незалік applies to its part, an unnumbered Незалік to every part); otherwise no auto-approval.
- `TrainingScore`: ЩДК counts taken questions of `Regular` tours only (warm-up and shoot-out are played, not scored).
  Своя гра sums +value and −value by the question's numeric value.
- `TrainingOrder` (the order of play): ЩДК tours by `TourOrdering.ForDisplay` (warm-up first, shoot-out last),
  questions by `OrderIndex`; Своя гра themes by `OrderIndex`, only `IsPlayableTheme` ones.

### `TrainingService`

- `GetSession(access, packageId)` → the package's questions in order of play, with the user's answers. Used by the
  training page, the results page and «Мої тренування».
- `Lock(access, questionId, parts, timer, pressed)`: access check, judges with `AnswerMatcher`, inserts; a unique
  violation means "already locked" and is not an error.
- `SetVerdict(access, questionId, outcome)`: only on the user's own locked answer; ЩДК 1/0, Своя гра 1/−1; a Своя гра
  pass stays a pass.

### Pages and endpoints

- **`/package/{id}/training`** redirects to the first unplayed question, or shows the summary when all are played.
- **`/package/{id}/training/{questionId}`**: static SSR, `[Authorize]` (anonymous → login and back), an "after
  e-mail confirmation" message for unverified users, 404 for invisible packages.
  - The side panel holds the timer, sound switch, score, question list with markers (links), «Порівняти з турніром»
    (when results are loaded), «Вийти з тренування».
  - The main card shows the tour or theme name, block name, preamble (collapsed for ЩДК tours, shown for Своя гра
    themes), handouts and text.
  - Unplayed: the answer form (1–3 fields, preset switch, «Старт» / «Пауза» / «Здати відповідь»).
  - Played: your answer (read-only), the verdict with a switch form, the full `QuestionContent` with the stat, and
    «Далі».
- **`TrainingController`**: `POST /package/{id}/training/{questionId}/answer` and `…/verdict`. Both use the Обране
  policy, `[ValidateAntiForgeryToken]` (the form's `<AntiforgeryToken />`), a new `user.training` rate budget, and a
  redirect back to the question page.
- **Package page**: «Режим тренування», becoming «Продовжити тренування» once started.
- **Results page** (part 1 ЩДК, part 2 Своя гра): the comparison from §6/§7 when the signed-in user has a training on
  the package. `StandingsBuilder` gets an optional trainee row (marked, highlighted). The difficulty chart gets ✓/✗
  under played bars. Своя гра: the board cells get your +/− overlay, per-theme points, and your total next to the
  mean score.
- **ЩДК comparison rules** (`TrainingComparison`):
  - **Finished** = every question of the `Regular` tours played. Warm-up and shoot-out never count, so skipping the
    shoot-out doesn't keep the run "partial" forever.
  - **Your set:** the regular questions you played that the selected teams have data for. A question removed or
    pending everywhere (Rating `X`/`?`, absent from every team row) counts for nobody, even if you took it.
  - **Unfinished:** every team with per-question data is re-scored over your set, each over the questions its own
    row holds (a question removed at its tournament can't be charged to it); a team holding none of them is left out
    for now, and so are standings-only teams.
  - **Finished:** the ordinary standings (the teams' own totals, places, «П» column) with your row placed by points.
    Not re-scored, so the table reads like the public one; a total can differ from the per-question sum for good
    reasons (OpenQuiz partial credit, appeals). Settled in phase 3 against a reviewer's suggestion to re-score —
    §6.3 of the approved spec says a finished run gives the ordinary table.
- **`/training`** («Мої тренування», a NavMenu link next to Обране): the user's packages by last play, 20 per page.
  Each row shows progress, score and the ЩДК place (§6, over the played questions). Packages the user can no longer
  view are hidden.

### `wwwroot/training.js` (loaded only on the training page)

- Written in the style of `favorites.js`: no library, `var`/functions, works on iOS 16.1.
- **Timer:** phases per preset (60/10; 30/30/10; 20/20/20/10; Своя гра 7 then 10 after «Відповідаю»). The countdown
  runs from a wall-clock deadline, so throttled background tabs stay correct. A ring and seconds in the side panel.
  Pause moves the deadline.
- **Signals:** Web Audio beeps (no audio files) at the start, when the writing time begins, and at the lock. The
  audio context is created inside the «Старт» tap (iOS). The mute switch is kept in `localStorage`.
- **Lock:** on the last deadline the form is submitted (once, guarded). Своя гра: no press within 7 s submits a
  pass. «Здати» / Enter in the last field submits early; Enter in an earlier field focuses the next one. **Enter does
  nothing while every field is empty** (no reset exists, so a stray Enter must not lock a blank answer); a blank is
  handed in only with the «Здати відповідь» button or by the timer.
- The form is a plain `<form method="post" action="…/answer">` with `<AntiforgeryToken />`, posting to an MVC
  action with `[ValidateAntiForgeryToken]`: the pattern the login form already uses (`/api/Auth/login`).
- **Resume:** the per-question state (preset, deadline, pause, draft parts, pressed) lives in `localStorage` under
  `qh-training:{questionId}`, in try/catch. A reload resumes; an elapsed deadline submits the draft at once. The key
  is cleared when the page shows the question locked.
- New sprite icons: stopwatch, play, pause, volume-up, volume-mute.

## 12. Phases

Each phase is one commit on `feature/training-mode`, with green build and tests. Review depth: **deep** (repeated
adversarial rounds) for 1–3 (data lifecycle, the lock and access path, privacy); **one pass** for 4–7.

**Part 1, Що?Де?Коли?**

1. [x] **Storage and rules.** `TrainingAnswer` + migration, `TrainingTimer`, `TrainingTimers`,
   `AnswerMatcher`, `TrainingScore`, `TrainingOrder`, `TrainingService` (get, lock, verdict). Unit tests (matcher
   cases from real answers, scoring, order of play, first write wins, access). A Postgres test for the unique index
   race and the three cascades (plus the user cascade).
   *Done 2026-12-15, two review rounds.* Deviations from the first draft: the matcher also refuses Незалік variants,
   keeps meaningful symbols and a minus sign, and treats only [square] brackets as optional; Своя гра plays a theme
   short of five questions but skips one with a placeholder value; the order within a tour follows the package page's
   blocks; `TrainingSession.ResumeAt` continues after the last played question and is null once the run is finished
   (a skipped warm-up or shoot-out never sends the user back); `TrainingSession.Tours` holds only tours with offered
   questions.
2. [x] **Training page (ЩДК).** The page, `TrainingController`, the `QuestionContent` switch, `training.js` + CSS,
   icons, the rate budget, the package-page button, no-store headers. Integration tests: anonymous → login,
   unverified → message/403, restricted or draft package → 404, the unplayed page holds no answer text, lock →
   redirect → revealed, a second lock changes nothing, verdict switch, a foreign or invisible question id → 404.
   *Done 2026-12-15, two review rounds, 24 Playwright checks (Chromium + iPhone 13 layout, fake clock).* Notes:
   - The component is `TrainingPage.razor` (a component can't be named after its `Training` service property).
   - The unverified case is not an integration test: such a user can't sign in at all (`AuthController`).
   - Своя гра packages show «з'явиться незабаром» and get no button until phase 5.
   - Host instructions, like the answer, appear only after the lock.
   - The `localStorage` key holds a hash of the user (a shared browser never resumes another user's draft).
   - Leaving a running question through a link asks first: its clock keeps running and the draft locks when time is
     up, as at a real game.
   - The last question links to the first other unplayed scored question («До незіграних»), not to `/training`,
     which could resume at the same question.
   - A GET on a form URL (the login return URL after a session expired mid-question) redirects back to the question.
   - On the package page a finished run reads «Моє тренування».
   - 18+: the reveal is remembered per package for the browser session (`sessionStorage`), and the form sits outside
     the blur.
   - Open: an over-limit form post (60/min) gets the rate limiter's JSON 429, accepted as unreachable by hand.
3. [x] **Comparison on the results page (ЩДК).** `TrainingComparison` (partial re-scoring, place, trainee row), the
   standings row, summary box, chart marks, no-store. Unit tests for ranking with ties, partial runs, a finished run
   with a skipped shoot-out, a question the teams have no data for (removed `X`), standings-only teams. **Privacy
   integration test:** another user and an anonymous visitor never see the row, the box or the marks (modelled on
   `PublicPages_ShowBattleStats_AndNeverAPlayerName`).
   *Done 2026-12-15, two review rounds.* Notes: «Таблиця без мене» (`?mine=0`, a string so a typo can't crash the
   page) shows the ordinary table; the summary box says the row and marks are visible only to the user. The package
   page reads the user's verdicts with one query (`GetOutcomes`) and builds the order from the structure it already
   has. A hand-in that never reached the server is no longer re-posted on every visit: the answer stays read-only
   with «Відповідь не надіслано — натисніть «Здати відповідь»».
4. [x] **«Мої тренування».** Page, paging, place, nav link. Integration test: lists only your own trainings and only
   visible packages.
   *Done 2026-12-15, one review pass.* `TrainingOverviewService` (`/training`, 20 per page, most recently played
   first): progress, taken, the ЩДК place (all loaded sources, as the results page's default view, linking to
   `#my-training`), Своя гра «+X · −Y · разом Z». Review fixes: a package deleted mid-request drops out instead of
   failing the page; per-package lookups; a hand-typed page past the end shows the last page; preset detection
   matches the whole text and checks where the word starts (a word cut by the 60-character window); the
   leave-warning says the lock happens on return after the time is up.

**Part 2, Своя гра**

5. [x] **Своя гра training.** Order of play without reserve themes, the 7 + 10 flow with «Відповідаю» / «Пас», ±value
   scoring, verdict rules for a pass, the running «+X · −Y · разом Z». Integration tests: the button on a Своя гра
   package page, the game buttons and the theme preamble, a reserve theme neither listed nor lockable, a pass (the
   typed text is dropped), a right, a wrong and a pressed blank answer, the override, a verdict on a pass changes
   nothing, the summary.
   *Done 2026-12-16, one review pass, 44 Playwright checks on dev package 350 (fake clock; Chromium + iPhone 13).*
   Notes:
   - The hidden `pressed` input defaults to `true`: without the script a hand-in is an answer, not a pass.
   - The answer field and «Здати відповідь» appear only after the press; the 10 s run from the press, not from 7 s.
   - A locked pass reads «Ваша відповідь: пас» with «Пас · 0» and has no override.
   - Totals print a real minus («разом −50»), like the «−70» beside them (`TrainingTimerLabels.Points`).
   - Review fixes, both game types: the same question open in a second tab follows the first one's clock, press,
     pause and draft through the `storage` event (a stale Своя гра tab would have posted a pass 7 s in and burned a
     pressed question); «Пауза» in the moment after the deadline is ignored, so the next tick locks the answer; the
     leave-warning says a Своя гра question not yet pressed becomes a pass.
   - Pause after the press stops the typing clock too (pause is allowed everywhere, as agreed in §3).
6. [x] **Своя гра comparison.** Board overlay, per-theme points, your total next to the mean score, «Мої тренування»
   rows. Tests, including privacy.
   *Done 2026-12-16; 11 Playwright checks on dev package 350 (light, dark, phone).* Notes:
   - Summary box «Ваш результат тренування»: «+X (n) · −Y (m) · разом Z · середній результат гравця: M», with
     «Продовжити тренування» while unfinished and «Табло без мене» (`?mine=0`, as for ЩДК).
   - **Unfinished run:** M is the players re-scored on the questions you played (`ShvagerTrainingComparison`;
     players whose battle had none of them are left out), and the note says so. **Finished:** the same calculation,
     which is the ordinary mean every visitor sees when the sheet is the package itself.
   - With several sources, a source that played only a part of your questions, or a finished run whose mean differs from
     the ordinary one (other values), the box has a line per source instead: «за 39 спільними запитаннями: ви 210,
     гравець у середньому 120».
   - Board: a solid chip per played cell («+30» green, «−30» red, «пас» outlined) so it never reads as the battles'
     red «✗N»; a legend entry; the cell tooltip adds «ваше тренування: …». A played question without stats shows its
     chip in the empty cell.
   - «Окремо по темах» gets «Ваші очки»; a partly played theme adds «за 3 з 5 · бій: 29», the battle balance over
     the same questions (`ShvagerBoardRow.MineBalance`).
   - The marks travel in `ShvagerBoardRow.Mine`, filled only from the signed-in user's own answers on their own page;
     nobody else's render ever has them. Integration tests check the trainee's page and that another user and an
     anonymous visitor get none of it.
   - «Мої тренування»: a Своя гра row links «порівняти з турніром» when the package has loaded results.

**Finish**

7. [x] **Docs and verification.** SITE_SPECIFICATION, RESULTS.md, the CLAUDE.md doc table, the full test suite, then
   end-to-end checks. Real-browser checks: the countdown in a background tab, sound after «Старт» on iPhone, Enter
   across duplet fields, a reload mid-question.
   *Done 2026-12-16.* Full suite green (1835 unit, 164 integration). End to end in Chromium with a fake clock on the
   dev DB: ЩДК 28 checks (package 22), Своя гра 44 (package 350), the Своя гра results page 11 (light, dark, iPhone 13
   layout); Enter across duplet fields and a reload mid-question are among them. **Left to a real device:** the
   countdown in a real background tab and sound after «Старт» on an iPhone (a fake clock in headless Chromium shows
   neither).

**After Ivan's manual test (2026-12-16):** the training question got the question card's «Скопіювати посилання»
(to `/question/{id}`) and heart (Обране) buttons, next to its number.

## 13. Pre-mortem

- **A spoiler through the HTML.** Covered by the `IncludeAnswer` switch and an integration test that the unplayed
  page holds neither the answer nor the stat.
- **A restricted package read through the lock endpoint.** The access check sits in `TrainingService.Lock`, not only in
  the page; there is an integration test with a foreign question id.
- **Auto-approval of a wrong answer** is the costly matcher error (a miss costs one click). Hence no comma split, no
  fuzzy matching, empty never matches, and duplets approve only on a clean split.
- **Timer drift or a lost lock** when the phone sleeps: the wall-clock deadline plus resume-on-load submits the draft
  when the page wakes. If the page never wakes, the question stays unplayed and nothing leaks.
- **Results-page cost.** One extra small query (the user's answers for the package); re-scoring reuses the team rows
  the page already loads.
- **Package edits mid-training.** New questions appear unplayed; deleted ones disappear with their answers. A
  structure change can't corrupt the comparison, because it re-reads the current structure.
