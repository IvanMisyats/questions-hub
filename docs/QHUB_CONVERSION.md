# Converting external packages to `.qhub` offline

Use this when you get a batch of third-party packages (DOCX, TXT, SIGame-style JSON, old DOC or PDF) and need
ready-to-upload `.qhub` files instead of uploading each DOCX through the site. Reasons to go
offline: merging several files into one package, fixing a layout the parser can't read, or
adding metadata the source lacks (author, round structure).

Schema: [`PACKAGE_FORMAT.md`](PACKAGE_FORMAT.md). Parser rules: [`PACKAGE_IMPORT.md`](PACKAGE_IMPORT.md).

## The harness

Use a small console app that references the Blazor project, so the conversion runs the
**site's own** extractor, parser and importer rather than a re-implementation:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <PackageReference Include="Microsoft.EntityFrameworkCore.InMemory" Version="<EF Core version in Directory.Packages.props>" />
    <ProjectReference Include="<repo>\QuestionsHub.Blazor\QuestionsHub.Blazor.csproj" />
  </ItemGroup>
</Project>
```

Keep the working copy outside the repo, next to the converted files and their `README.md`. Its modes:

| Mode | Does |
|---|---|
| `parse-docx <in.docx> <out.json>` | `DocxExtractor` → `Normalize` pre-pass → `ShvagerParser`, and dumps the `ParseResult` |
| `parse-txt <in.txt> <out.json>` | One `DocBlock` per line → `ShvagerParser` |
| `merge <spec.json> <out.qhub>` | Parses several DOCX files in order, renumbers themes 1..N and writes one `.qhub`. The spec is `{title, preamble, editors[], docx[]}` |
| `verify <report.json> <f.qhub>…` | `QhubExtractor.Extract` on each file and reports warnings |
| `dbimport <f.qhub>…` | Extractor → `PackageDbImporter` into an in-memory DB, which catches failures that `verify` can't, but no broken constraints: a name longer than its column fails only on the site |

Mechanics that aren't obvious:

- **Build with `-c Release`** when the dev app is running. It locks `bin/Debug` of the referenced project.
- **Set `Console.OutputEncoding = UTF8`** in the harness, or Cyrillic output is mangled.
- **Serialize through the `Qhub*` classes** (`Infrastructure/Import/QhubModels.cs`), never
  through hand-rolled JSON. `QhubExtractor` reads with `PropertyNameCaseInsensitive = false`, so
  the `[JsonPropertyName]` attributes matter. Use `DefaultIgnoreCondition = WhenWritingNull` and
  `UnsafeRelaxedJsonEscaping`, and follow `QhubExporter.MapToQhubPackage`: `formatVersion` "1.1",
  `gameType` "shvager" (null for Що?Де?Коли?), `numberingMode` null when Global, and empty strings collapsed to null.
- **Pack only the assets that `package.json` references.** The parser drops images it can't
  attach, and those would otherwise be packed as dead weight. Extracted asset file names are
  random and differ on every run: to compare two builds of a package, compare the content of the
  files, not their names. `QhubExtractor` rejects a per-entry compression ratio above 100 and more
  than 500 MB decompressed in total. Upload cap: 50 MB.
- **In-memory `dbimport`**: subclass `QuestionsHubDbContext` and `Ignore` `Question.SearchVector`
  and `Question.SearchTextNorm`, because those are Postgres FTS columns.
  `.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))`, and give each
  run a fresh `InMemoryDatabaseRoot`. The importer's second context (`IDbContextFactory`) must use the same root. No test
  covers this use: the app isn't written for that provider, so the import may one day use a query that it can't run.

## Layouts the parser does not read: normalize first

**`ShvagerParser` silently returns 0 themes and 0 warnings** on this "bot" layout, seen in the
Борисфен Лайт 2026 «ДЛЯ БОТА» DOCX files. The SIGame TXT twins had the same bare value lines.

```
1 тема
Прапор
                        ← optional «Коментар: …» or a prose line = theme preamble
10

14-го березня 1990-го року ЦЕ МІСТО …
```

Uploading such a DOCX to the site would produce an empty package. That's a candidate parser
improvement. Until then, the harness's `Normalize` rewrites the `DocBlock` list before parsing:

- `N тема` + the title on the next non-empty line → `Тема: <title>`, and the title line is blanked.
- A `Коментар:` or prose line between the title and the first question → `Преамбула: …`.
- A bare `10` / `20` … line + the next non-empty line → `10. <text>`.
- An identical `Форма:` line repeated straight after itself → dropped.

Blank the consumed lines (`block with { Text = "" }`) instead of removing them, so block
indexes stay stable.

## Verify: three checks, all required

1. **Line coverage**: every non-empty source line (labels stripped) occurs somewhere in the
   parsed fields. **Fold before comparing**: the parser normalizes apostrophes (`'` `’` → `ʼ`) and
   en/em dashes (→ `-`), and the source contains HTML entities (`&quot;`). Without folding, this
   check reports dozens of false "missing" lines.
2. **Round-trip**: run `QhubExtractor` on the output and diff it against the DOCX-derived
   `ParseResult`, treating `""` and `null` as equal (the parser emits `""` for absent fields, the
   exporter convention emits `null`). Every other difference is a real defect.
3. **`dbimport`** passes, and the author list it prints has no junk. In the TXT twins, `Ім'я
   Прізвище (Кривий Ріг)` once became an author called «Кривий Ріг».

## Conventions agreed with Ivan

- **Своя гра tournaments of several rounds → one package with stages** when it is one tournament played without a break, by
  the same author or editors: title «<Турнір> - <рік>», themes numbered through the package, `stage` on the first theme of
  every round («Етап 1», «Півфінал»), play dates from the first round's start to the last one's end, every round's results
  attached to the same package. The rounds of a league season stay separate packages: «<Ліга>. Коло N».
- **Tie-break themes**: title prefix `Перестрілка: <назва>`. A regular theme that is merely
  *named* «Перестрілка» stays as it is.
- **Secret themes** («Поки секрет»): keep that title, and put the reveal line («Ваша тема: …»)
  at the end of the 10-point question's comment.
- **Single-author tournaments**: put the author in package `editors` with `sharedEditors: true`,
  and cascade to every theme's `editors` and every question's `authors`. **Never guess an author
  the source doesn't name.** Ask, even when earlier years of the same tournament had one.
- **File names**: full name + year with no spaces, e.g. `БорисфенЛайт2026.qhub` or
  `ШвагерЛігаВесна2026.qhub`, not abbreviations like `БорЛайт2026`.
- **Host-only reading conventions are not kept** in package or tour preambles: the «ВСТУПНА ЧАСТИНА» list
  («у квадратних дужках … дані вказівки ведучому; слова, написані ЗАГОЛОВНИМИ …; наголоси …; транскрипція …»),
  «[Ведучому: прочитати преамбулу …]» notes, and a «ПРЕАМБУЛА» heading left on its own. Keep notes addressed to
  players and anything that explains how the package works (paired questions, a bonus question). Match the
  convention phrases themselves, not single words: «великими літерами» alone also occurs in notes for players.
- **No moratorium**: drop the sentence «Діє мораторій на обговорення запитань … до <дата>» (or «Мораторій … діє до
  публікації …») from preambles. A package published on the site is public, so it no longer applies.
- **One handout, not two copies**: when a question has a picture handout and a text handout with the same content
  (the text read from the PDF, the picture from a separate handout file), keep the picture and drop the text.
  Also drop leftover labels such as «1. 2.» from pictures merged into one.
- **Where outputs go**: a folder outside the repo, next to the sources, with a `README.md` per batch (what was
  changed in the sources and why).

## Source-specific notes

- **SIGame-style JSON** has no sources and no per-question authors. Where a TXT twin exists, take
  those fields from it, matching questions by normalized text. Answers carry inline
  `Залік:` / `Незалік:` / `(Форма: …)` / `[Ведучому: …]` that must be split into fields. Watch
  for literal `\n` (backslash-n) in strings, and for «Вопрос недоступен» placeholder questions.
- **Embedded media links**: download them and pack them as assets, so the packages don't depend
  on image hosts.
  - **Dead hosts**: funkyimg.com now redirects to Notion, and its og:image is the Notion banner,
    so reject it. i.piccy.info no longer resolves, and prntscr.com is gone.
  - **Wikimedia** serves only standard thumbnail widths (use 1280px) and returns 429 to
    browser-like User-Agents.
  - **ibb.co** returns 503 under parallel fetches, so use about 2 workers and retry with backoff.
  - **Private Google Drive files** return a sign-in page. Keep any unrecoverable handout visible
    as `[Роздатковий матеріал: URL]`.

### Old ЩДК packages (DOC, PDF, unusual numbering)

For ЩДК the harness calls `PackageParser.Parse(blocks, assets)` instead of `ShvagerParser`; the rest is the same.

- **Legacy `.doc`**: convert in Word through COM: `Documents.Open`, then `doc.Convert()`, then `SaveAs2(path, 16)`.
  Without `Convert()` the pictures stay VML (`v:imagedata`), and `DocxExtractor` skips them **without a warning**.
  Never open a PDF through Word COM: a headless Word waits forever on its "convert PDF" dialog.
- **PDF-only packages**: PyMuPDF, with paragraphs rebuilt from the text lines. For pictures, **render the
  image's box on the page** at the image's native dpi. Don't save the raw embedded bitmap: shapes drawn over a
  picture (a cover hiding letters of the answer) are not part of it, so the raw image can give the answer away.
- **Picture formats**: `QhubExtractor` accepts only `MediaSecurityOptions.AllowedMediaExtensions` (JPG, PNG, GIF,
  WebP), so convert TIFF, BMP and the like to PNG.
- **Several handout images in one question**: the parser keeps one («extra handout asset ignored»), so composite
  them into one PNG.
- **Non-decimal numbers** (hex `0x1F`, a bonus question «++»): the parser starts questions only on decimal numbers,
  and a missed start silently absorbs the following questions (numbering cascade,
  [IMPORT_DEBUGGING.md](IMPORT_DEBUGGING.md)). Rewrite the labels to positional decimals before parsing, put the
  original labels back afterwards, and write `numberingMode: "Manual"`: it keeps `number` verbatim (≤ 20 chars).
- **Team authors** («Автор: команда «…»») are dropped by the importer, at most with an import-job warning that is
  easy to miss. Ivan's convention: store the team as one author, its name split into first and last name
  («Дракони Ймовірності» → «Дракони» + «Ймовірності»). A one-word name gets the prefix «Команда». A plain-string name
  with quotes, digits or `:?!` in a part («Команда «Его»») fails the importer's name check and is skipped. Only the
  site's import job warns; an offline `dbimport` prints nothing. Write such a name as a person object (`{"firstName": "Команда", "lastName": "«Его»"}`, format 1.2), or
  set it after the import with a `setQuestionAuthors` changeset, which accepts it.
- **Tables and hidden text**: `DocxExtractor` flattens a table into the question text (cells joined by «|»), and
  text hidden on paper with a black highlight or shading comes out in clear, which can print the answer. Scan the
  DOCX for `w:tbl`, `w:highlight w:val="black"`, `w:shd w:fill="000000"` and `w:vanish`. Render such a table as a
  handout image (Word → PDF → crop with PyMuPDF) and drop its block from the text.
- **Count check**: compare the per-tour question counts and the number of «Відповідь:» lines between the source
  and the result. It catches the silent losses above that the parser doesn't report. Also list question texts
  with several lines that have no Cyrillic letters: tables, lists and code that belong in the handout.
