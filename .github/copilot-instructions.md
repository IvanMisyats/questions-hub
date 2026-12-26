# Copilot Instructions: development guidelines, domain model, common tasks

**Questions Hub** (База українських запитань "Що?Де?Коли?") is an online database of Ukrainian questions for intellectual
games: a structured, searchable repository for players, editors and game organizers in Ukraine.

Read these first; their rules apply here and are not repeated:

| Document | Purpose |
|----------|---------|
| `CLAUDE.md` | Rules for every change: build and test commands, stack, code conventions, git workflow, and the table of all docs |
| `docs/PROJECT_CONTEXT.md` | Implementation rules and their reasons: packages, project structure, Blazor, EF Core and migrations, access control, security, tests, CI/CD |
| `docs/SITE_SPECIFICATION.md` | **Complete feature specification**: domain model, implemented features, UI/UX details |
| `docs/API.md` | The public API and the agent API |
| `docs/AUTHENTICATION.md` | Roles and what each of them may do |
| `AboutGame.md` | Game rules and terminology in Ukrainian |
| `docs/LOCAL_DEVELOPMENT.md` | Local development setup |

---

## Domain Model (Essential Context)

### Entity Hierarchy

```
Package (Пакет)
├── Tours (Тури) - rounds within a package
│   ├── Blocks (Блоки) - optional groupings within tours (rare)
│   │   └── Questions (Запитання)
│   └── Questions (Запитання) - can exist directly under tour or in blocks
└── PackageEditors - when SharedEditors=true
```

### Core Entities

| Entity | Ukrainian | Description |
|--------|-----------|-------------|
| `Package` | Пакет | Collection of questions for a tournament |
| `Tour` | Тур | Round within a package (typically 12 questions); in Своя гра a theme of 5 questions |
| `Block` | Блок | Optional grouping within a tour (has own editors) |
| `Question` | Запитання | Single question with answer and metadata |
| `Author` | Автор/Редактор | Person who creates questions or edits tours |
| `ApplicationUser` | Користувач | Registered user account |

### Key Domain Concepts

- **OrderIndex**: 0-based position, the source of truth for the order (questions: through the whole tour, block after block)
- **Number**: Display number (string, can be "1", "0", "F" for hex, etc.)
- **NumberingMode**: Global (across package), PerTour (restart each tour), Manual
- **SharedEditors**: When true, editors defined at package level; when false, computed from tour/block editors
- **IsWarmup**: Tour flag - warmup tour is numbered "0" and appears first
- **AccessLevel**: All, RegisteredOnly, EditorsOnly - controls package visibility
- **PackageStatus**: Draft, Published, Archived

### Question Structure

A question contains:
- `HostInstructions` (Вказівка ведучому) - not read to players
- `HandoutText`/`HandoutUrl` (Роздатка) - distributed to teams
- `Text` (Текст запитання) - the main question
- `Answer` (Відповідь) - correct answer
- `AcceptedAnswers` (Залік) - alternative accepted answers
- `RejectedAnswers` (Незалік) - explicitly rejected answers
- `AnswerForm` (Форма) - the form the answer must have (Своя гра)
- `Comment`/`CommentAttachmentUrl` (Коментар) - explanation and its illustration
- `Source` (Джерело) - references
- `Authors` - question creators

### Key Services

| Service | Purpose |
|---------|---------|
| `PackageService` | Package CRUD operations |
| `PackageManagementService` | The package editor's saves of fields, editors, tags and files |
| `PackageStructureService` | The package editor's structural changes: add, delete, move, tour type, split, numbering mode |
| `PackageStructure` | Those operations on a graph in memory, shared with the agent API's changesets |
| `PackageRenumberingService` | Positions and numbers of tours and questions |
| `SearchService` | Full-text search with Ukrainian morphology |
| `AuthorService` | Author management |
| `AccessControlService` | Package access authorization |
| `MediaService` | Image/video/audio upload |

---

## Blazor Components

Where a component may be interactive, and what static public pages must do without: `docs/PROJECT_CONTEXT.md` → "Blazor".

- Razor compiler traps:
  - A component can't share a name with one of its own members: `Training.razor` with `@inject TrainingService Training` fails with CS0542 (hence `TrainingPage.razor`).
  - Markup written in a `@code` method (`void RenderX(RenderTreeBuilder __builder) { <div>…</div> }`) must be exposed as `private RenderFragment X => RenderX;` and used as `@X`. Calling `@{ RenderX(__builder); }` inside a child component's `ChildContent` passes the **outer** builder and overflows the stack at runtime.
  - Inside an `@if` / `@foreach` block in markup you are already in C#: `@{ var x = …; }` there is RZ1010, write `var x = …;`.
  - A pattern match with braces inside an attribute value (`title="@(x is { } o ? … : "")"`) doesn't compile (CS1003, "AddAttribute takes 4 arguments"): build the string in a helper method.
- A page with a form gets `Cache-Control: no-cache, no-store` from antiforgery, which replaces the page's own `no-store, private`. Both keep it out of caches; tests can assert only `CacheControl.NoStore`.

---

## Common Tasks Reference

### Adding a New Field to Question

1. Add property to `Domain/Question.cs`
2. Create a migration (command in `CLAUDE.md`)
3. Update `QuestionContent.razor` for display
4. Add it to the question dialog of the editor, `PackageEditor/QuestionDialog.razor`
5. Add it to `Infrastructure/QuestionForm.cs` (`Of` and `CopyEdits`): the dialog saves only the fields listed there

### Adding a New Page

1. Create `Components/Pages/NewPage.razor`
2. Add `@page "/route"` directive
3. Add navigation link in `NavMenu.razor` if needed
4. Add authorization with `@attribute [Authorize(Roles = "...")]`

### Working with Package Hierarchy

- Tours ordered by `OrderIndex` (`TourOrdering.InOrder`), display `Number`; never sort by `Number`
- Questions ordered by block, then `OrderIndex` (`TourOrdering.QuestionsInOrder`)
- Blocks optional; when present, questions have `BlockId`
- Change the structure only through `PackageStructure`, then renumber and save as `docs/PROJECT_CONTEXT.md` → "EF Core and PostgreSQL", "Order" says
