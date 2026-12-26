# Package Import

This document describes the automatic import feature for question packages from DOCX files.

## Overview

Editors can upload tournament packages in DOCX format. The system automatically parses the document structure, extracts questions, answers, comments, and images, then creates a new package in Draft status for review and editing.

Both game types are supported via **two separate upload zones** on `/manage/packages`:

- **Імпорт Що?Де?Коли?** — tour-based packages, parsed by `PackageParser`
- **Імпорт Своя гра** — theme-based packages, parsed by `ShvagerParser`

Agents upload through the Agent API instead (`POST /api/v1/manage/imports`, see [API.md](API.md) "Import"): the same job, pipeline and limits.

The chosen zone is stored on the job (`PackageImportJob.Type`) and selects the parser — there is no content sniffing for DOCX. `.qhub` files are accepted in either zone; the file's own `gameType` decides (absent = Що?Де?Коли?), and a file whose type differs from the zone's produces a warning.

## Своя гра (Shvager) format recognition

`ShvagerParser` (`Infrastructure/Import/ShvagerParser.cs`) recognizes two source-format generations (samples in `_shvager/`, mirrored in `QuestionsHub.UnitTests/TestData/Shvager/`):

- **Named-theme format** (2026-style): «Тема: {Назва} ({Автори})» headers (also «Тема.»), «Форма:» label
- **Bare-title format** (2021-style): theme headers are plain title lines; per-question «Автор: Ім'я Прізвище (Місто)» (city stripped); inline «[Малюнок N {url}]» references are moved to handout text with a warning

Key rules:

- **Package header**: first line → title (unless it is itself an editor line, in which case the package keeps no title rather than being named after its editor); a short second line → subtitle appended to the title; an editor line — «Редактор …», «Автор тем - …», «Редактор та автор тем — …», «Редактор та автор усіх запитань: …» (with optional prefix like «Коло 1.») → package editors (`SharedEditors`); everything else → preamble. The scope qualifier after the role («тем», «запитань», «усіх запитань») is enumerated, so an acknowledgment line like «Редактор вдячний за тестування: …» is not mistaken for editors
- **Theme headers**: «Тема: Назва (Автори)», «Тема. Назва», numbered «Тема 1. Назва» (the document's own number is ignored — themes are numbered by position), or a bare title line standing right before a «10.» question. A trailing single period is stripped; ellipses in titles («…С…Я…Н…») and the period closing an initials title («П.Л.», «К. К.») are preserved. Lines after the header and before «10.» (e.g. «Пояснення: …») become the theme preamble
- **Long descriptive headers**: a header may append a long explanatory parenthetical the «Теми:» entry lacks («В. В. (це звичайна ініціальна тема: …)»). Detection strips one trailing «(…)» group so the anchor still matches on the core title (and the bare-title length limit is measured on that core), while the full header — parenthetical included — is kept as the theme title. Without this, a 100+ char header was rejected and its 5 questions were merged into the previous theme
- **«Теми:» list**: entries (optionally numbered «1.») become *anchors* — they anchor detection of bare-title theme headers later in the document and stay in the preamble. The real content is detected by a duplicate title or a title line standing right before the first «10.» question. Titles are matched with surrounding quotes and terminal punctuation stripped, so a header written «"БАНДУРИСТ".» still meets its list entry «Бандурист»
- **Theme list without a «Теми:» header**: many packages simply print the list. An unbroken «1., 2., 3., …» run of short title-like entries in the package header is read as the list, giving the same anchors. Entries must be ≤70 chars, which is what keeps numbered *host instructions* («1. Ознайомитися з темами…») from being taken for themes. Contiguity separates the list from the real headers, which carry the same numbers but are broken up by their questions
- **Position-numbered headers**: a header stating its own position («5. Я І МОЇ КОЗИ» opening the fifth theme) is accepted on the number alone, so it works with no theme list and with a preamble standing between the title and «10.». Narrowly guarded — the previous theme must be complete, the line must not continue a numbered run, and the next question in the document must be a «10.» — because a numbered line is just as often an enumeration inside a comment
- **Headers vs. preambles**: the paragraph after a theme header is that theme's preamble, never a second header. An explicit «Тема …» line is therefore ignored while the current theme is still empty, so preamble prose like «Тема - набірна матриця. Всі відповіді…» does not replace the title
- **Questions**: start at «10.»/«20.»/… lines; values must be multiples of 10 (10–100); reserve themes may use ranges («30-50.»). The separator may be followed immediately by the text with no space («30.В дитинстві…») — only a *digit* after the separator disqualifies the line (so dates «20.05.1986», times «10:00» and DOIs «10.1038/…» are still ignored). Non-canonical value order and themes with ≠5 questions produce warnings, not failures
- **Value-reset theme boundary** (backstop for a missed header): within a theme values strictly increase (10 → 20 → 30 → 40 → 50), so a value that does not exceed the previous question's (e.g. a «10.» right after a «50.») starts a new — untitled — theme. This keeps questions grouped in fives even when the header line is unrecognizable or separated from its first question by a preamble. Only a reset to 10 (or one after a full five-question theme) counts: a repeat mid-theme («10, 20, 40, 40, 50») is a value typo, kept in the theme with an out-of-order warning
- **Labels**: Відповідь, Залік, Незалік, **Форма**, Коментар, Джерело, Автор — same tolerance as the ЩДК parser (Latin-і, dot separators)
- **Author cascade**: a question without an explicit «Автор:» inherits the theme authors (from the header parens), or the package-level editor when the theme has none — most packages have one global author. An explicit «Автор:» always wins. The same cascade is available after import: entering the theme author, or the package editor on a `SharedEditors` Своя гра package, fills every question that still has none (a question under a theme/block that has its own editors is left alone)
- Themes are imported as `Tour` rows with `Title`; values land in `Question.Number`; «Форма» lands in `Question.AnswerForm`
- **Handouts**: a question can have both a text handout (`HandoutText`, from a «Роздатка:» label or an inline «[Малюнок N url]» reference) and an image handout (`HandoutUrl`, from an embedded image) at the same time. When a bare «Роздатковий матеріал:» label (no inline text) is followed by an embedded image, the image *is* the handout and the text after it reverts to being the question — it is not swallowed into `HandoutText`

## Supported Formats

| Format | Support |
|--------|---------|
| DOCX | Native parsing via OpenXML |
| DOC | Not supported (convert to DOCX manually) |
| PDF | Not supported |

> **Note:** DOC support via automatic conversion is a potential future feature if needed.

**File size limit:** 50 MB

### Limits

All limits are configurable under `PackageImport` (`PackageImportOptions`). The defaults were calibrated on 280 real
DOCX packages (2026-10): largest `document.xml` 1.2 MB / 37k elements, XML depth 20, 72 entries, 47 MB expanded,
largest image 8 MB, highest legitimate XML compression ratio 82× (hence 500× for XML, not 100×); `MaxAssetBytes` is
50 MiB because the site itself accepts 50 MB videos and an export must re-import. Defaults:

| Setting | Default | Enforcement |
|---------|---------|-------------|
| `MaxFileSizeBytes` | 50 MiB | Existing upload cap |
| `MaxArchiveEntries` / `MaxExpandedBytes` | 1,024 / 100 MiB | Both archives, including ignored entries |
| `MaxPackageJsonBytes` | 4 MiB | `.qhub` manifest reads |
| `MaxDocxMainXmlBytes` / `MaxDocxOtherXmlBytes` / `MaxDocxTotalXmlBytes` | 4 / 1 / 8 MiB | Main part / each other XML or `.rels` part (including `[Content_Types].xml`) / all XML |
| `MaxXmlDepth` / `MaxXmlElementsPerPart` | 64 / 200,000 | Streaming `XmlReader` scan of every XML part before OpenXML opens the document; DTD prohibited |
| `MaxAssetBytes` / `MaxTotalAssetBytes` | 50 / 100 MiB | One binary asset (the site accepts 50 MB videos, so exports must re-import) / all extracted and downloaded assets together. An external `.qhub` asset over the per-file limit, or slower than 30 s, is skipped with a warning |
| `MaxQhubCompressionRatio` / `MaxDocxXmlCompressionRatio` | 100× / 500× | All `.qhub` entries / DOCX XML parts |
| `MaxStyleInheritanceDepth` | 64 | Style lookup stops at this depth or a cycle |
| `MaxConcurrentJobs` | 1 | Background worker concurrency |

Before an archive is opened, its end-of-central-directory record (ZIP64 included) bounds the entry
count and the central directory size, so no huge entry list is ever allocated. Declared lengths are
checked next, then counting streams enforce actual bytes with overflow-safe
budgets. DOCX also sets OpenXML's `MaxCharactersInPart` to the main-part limit. A limit violation
fails extraction with a Ukrainian error; cancellation propagates and partial output files are removed.
Repeated URLs are downloaded once per import, and repeated DOCX images share one extracted file
while retaining separate occurrences for question association. List numbering uses running counters.

## Import Process

### User Flow

1. Editor navigates to **Мої пакети** (`/manage/packages`)
2. Uploads a DOC/DOCX file using the import form
3. System creates an import job and shows it in the jobs list
4. Job processes in the background (typically 5-30 seconds)
5. On success, editor clicks to open the new draft package
6. Editor reviews and edits the package as needed
7. Editor publishes the package when ready

### Processing Pipeline

```
┌─────────────┐    ┌─────────────┐    ┌─────────────┐    ┌─────────────┐
│  Validating │───▶│  Extracting │───▶│   Parsing   │───▶│  Importing  │
└─────────────┘    └─────────────┘    └─────────────┘    └─────────────┘
                                                                │
                                                                ▼
                                                        ┌─────────────┐
                                                        │  Succeeded  │
                                                        └─────────────┘
```

### Processing Steps

| Step | Description | Duration |
|------|-------------|----------|
| **Validating** | Check file format, size, and create job folder | < 1 sec |
| **Extracting** | Parse DOCX with OpenXML, extract text blocks and images | 2-10 sec |
| **Parsing** | Apply rules to detect package structure (tours, questions, fields) | < 1 sec |
| **Importing** | Create Package, Tours, Questions in database | < 1 sec |
| **Finalizing** | Move images to media folder, save original file | < 1 sec |

**Total time:** 5-15 seconds depending on file size and complexity

## Job Statuses

| Status | Description | User Action |
|--------|-------------|-------------|
| **Queued** | Job is waiting to be processed | Wait |
| **Running** | Job is being processed (see current step) | Wait |
| **Succeeded** | Package created successfully | Open draft package |
| **Failed** | Processing failed (see error message) | Fix file and retry |
| **Cancelled** | Job was cancelled | Upload new file |

## Error Handling

### Common Errors

| Error | Cause | Solution |
|-------|-------|----------|
| Непідтримуваний формат файлу | File is not DOCX | Upload DOCX file (convert DOC to DOCX manually) |
| Файл занадто великий | File exceeds 50 MB | Reduce file size |
| Файл захищений паролем | Document is password-protected | Remove password protection |
| Файл пошкоджений | Document is corrupted | Recreate or repair the file |
| Не вдалося визначити структуру | Parser couldn't detect tours/questions | Check document format |

### Retry Behavior

Some errors trigger automatic retry:

- **Retriable:** Network errors, temporary failures
- **Not retriable:** Invalid format, corrupted file, password-protected

Retry schedule: immediate → 30 seconds → 2 minutes (max 3 attempts)

## Document Structure Recognition

The parser recognizes common Ukrainian question package formats.

### Expected Structure

```
Package Title
Editors: Name1, Name2
Preamble/Description

Тур 1

Блок 1
Редактор - Block Editor Name

1. Question text
   Відповідь: Answer
   Залік: Accepted alternatives
   Незалік: Rejected answers
   Коментар: Commentary
   Джерело: Sources
   Автор: Author name

Блок 2
Редакторка - Another Editor

2. Next question...

Тур 2
Editors of tour (optional)
Tour preamble (optional)

1. Question text
   Відповідь: Answer
   ...
```

### Recognized Labels

| Ukrainian | Field |
|-----------|-------|
| Відповідь | Answer |
| Залік | Accepted Answers |
| Незалік, Не залік, Не приймається | Rejected Answers |
| Коментар | Comment |
| Джерело, Джерела | Source |
| Автор, Автори | Authors |
| Редактор, Редактори | Editors |
| Роздатка, Роздатковий матеріал | Handout |
| [Ведучому: ...] | Host Instructions |

### Tour Detection

Tours are detected by patterns like:
- `Тур 1`
- `Тур: 1`
- `- Тур 1 -`
- `ТУР 1`
- `Тур 1. Назва туру` (with inline preamble/name)
- `Тур 2: Лірики` (with inline preamble/name)

When a tour header includes text after the number (e.g., `Тур 1. Фізики`), this text becomes the tour's preamble.

**Tour numbers in words:** a heading of one ordinal and the word «тур», in either order (`Десятий тур`, `Тур десятий`), gives the numbers 1–20. Nothing else may stand on the line, except a closing period or colon, as after a number in digits (`Десятий тур.`, `Тур десятий:`). Every ending of an ordinal, any apostrophe or none, and the Russian spellings are accepted.

**A line with a closing period or colon** can also be a sentence («Третій тур.» at the end of a comment), so inside a question it starts a tour only when the question has its answer and the line stands after the source or the author, or after a blank line, a page break or a picture in a paragraph of its own. Otherwise it stays in the question, and a warning names it. A word that is not an ordinal must be an adjective here (`Додатковий тур.`): «Тур підготували:» is a line of credits. Known limitation: a paragraph «Третій тур.» set apart by blank lines inside a comment does start a tour. Its number is no evidence against that, because the tours of real packages also start again (1, 2, 1, 2). A list of tours in the package header, with a line like `Тур 1:` or `Перший тур:` above each name, starts tours too; they get the warning about a tour without questions.

**One heading in two lines:** a heading with the same number right under the heading of a tour (`Тур 2` and «Другий тур», in either order) starts no second tour. Its text goes to that tour: the editors (`Тур 2. Редактор: …`) or the preamble.

**A heading without a number:** `Додатковий тур` starts a regular tour. Its number is the greatest tour number so far plus one, because the import places tours in the order of their numbers ([below](#order-of-the-tours)); the heading goes to the tour's preamble; a warning asks the editor to check the place and the type of the tour (it may be a shootout). A later heading that states the same number keeps it, so two tours show one number until the first change of the package's structure, which numbers the tours by position. Right under the line, a heading with that number belongs to the same tour, and there is no warning. The same line is not a heading, and stays content:
- in the package header, above the first tour, when another heading (a number in any form, a warmup or a shootout) comes before any question: `Фінальний тур` is then the name of the round, and the lines below it belong to the header too. When a question comes first, or no other heading at all, the line starts a tour. A question is what the parser would read as one in a tour, so a list in the header that begins with `1. ` counts. An answer counts as well: a tour whose question numbers the parser doesn't know (`16.Text`) stays a tour, with the warning about a tour without questions;
- right under the heading of a numbered tour or its block, where it is the name of that tour or block;
- between a question and its answer, where it is a line of the text. A warning names the line, because the question may only lack its answer.

Only words that begin with a letter of the ordinals (П, Д, Т, Ч, Ш, С, В) are read this way, and two more by name: `Фінальний тур` (also `Финальный тур`) and `Останній тур`. Other words («Основний тур») start no tour: more letters would turn more ordinary lines into tours.

**A tour without questions** gets a warning. Usually its questions are numbered in a form that the parser doesn't know (`16`, `16.Text` without a space), so there is no question to hold the text: it is kept, with its labels, in the preamble of the tour. Its pictures are left out, because otherwise the first question of the next tour would get them; the warning gives their number.

**Warmup Tour Detection:**
The parser also detects warmup tours using patterns like:
- `Розминка`
- `Warmup`
- `Тур 0`
- `Розминковий тур`

When a warmup tour is detected, it is automatically placed first in the tour order (OrderIndex = 0) and marked with `IsWarmup = true`.

#### Order of the tours

The site shows tours by position, and `PackageDbImporter` gives the positions, for DOCX and `.qhub` alike:
- **ЩДК:** the warmup, then the regular tours by number, then the shootout, whatever their order in the document. A tour whose number isn't a whole number («Ф») comes after those whose number is. Tours with the same number stay in the order of the document, so a document that starts again from «Тур 1» gets its tours interleaved (1, 1, 2, 2): number them on before the import, or drag them in the editor.
- **Своя гра:** the themes stay in the order of the document.

The numbers are saved as the document has them until the first change of the package's structure. The positions of the questions run through the whole tour, also when it has blocks.

### Block Detection

Tours can optionally contain blocks - subdivisions within a tour with their own editors. Blocks are detected by patterns like:
- `Блок 1`
- `Блок 2.`
- `Блок`

Block editors are recognized by patterns like:
- `Редактор - Name`
- `Редакторка - Name`
- `Редактор блоку: Name`
- `Редакторка блоку: Name`

When blocks are present, questions are associated with the block rather than directly with the tour.

### Question Detection

Questions are detected by patterns like:
- `1. Question text`
- `Питання 1.`
- `Запитання 1.`
- `Запитання №1` (with № symbol)
- `Питання №1.` (with № symbol)

### Text Normalization

During parsing, certain text normalization is applied:

| Character | Replacement | Applies To |
|-----------|-------------|------------|
| Non-breaking space (U+00A0) | Regular space | All text |
| En dash (–), Em dash (—) | Hyphen (-) | All text |
| Combining stress marks (acute U+0301, grave U+0300, tone variants) | Removed | **Author and Editor names only** |

**Important:** Stress marks are **preserved** in question text, answers, comments, and all other fields. They are only stripped from author and editor names to ensure consistent matching in the database. All combining (non-spacing) marks are removed regardless of which stress character the source document used; precomposed Cyrillic letters such as `й`/`ї` are letters, not marks, and are kept intact.

### Numbering Mode Detection

The parser automatically detects the question numbering mode based on the question numbers in the document:

| Mode | Detection Criteria | Result |
|------|-------------------|--------|
| **Global** | Question numbers are sequential across all tours (1, 2, 3, ... 36) | Questions renumbered globally |
| **PerTour** | Question numbers restart at 1 in each tour | Questions numbered 1..N per tour |
| **Manual** | Any non-numeric question numbers (e.g., "A", "F", "0") | Numbers preserved as-is |

The detected mode is saved to `Package.NumberingMode` and affects how questions are renumbered during editing.

## Image Handling

Images embedded in the document are:

1. Extracted during the Extracting step
2. Saved to the job's assets folder
3. Associated with the nearest question (as handout or comment image)
4. Moved to `/uploads/handouts/` on success
5. Accessible via `/media/{filename}` URL

### Image Association Rules

- Image near "Роздатка" → `HandoutUrl`
- Image near "Коментар" → `CommentAttachmentUrl`
- Unclassified image → `HandoutUrl` (with warning)

## File Storage

### During Processing

```
/uploads/jobs/{jobId}/
├── input/           # Original uploaded file
├── working/         # Intermediate files (extracted.json)
├── assets/          # Extracted images
└── output/          # Final parsed structure
```

### After Success

- Original file: `/uploads/packages/{packageId}/original.docx`
- Images: `/uploads/handouts/`, under random names

### Cleanup

Job folders are kept for debugging. Cleanup is handled separately (not in MVP).

## Concurrency

- Maximum 1 job processed at a time by default
- Jobs are processed in order of creation (FIFO)
- Multiple users can upload files concurrently

## Architecture

```
┌─────────────────────────────────────────────────────────────┐
│                    Docker Compose                            │
├─────────────────────────────────────────────────────────────┤
│  ┌───────────────┐                         ┌─────────────┐ │
│  │  web (Blazor) │────────────────────────▶│  postgres   │ │
│  │ BackgroundSvc │                         │   (jobs)    │ │
│  └───────────────┘                         └─────────────┘ │
└─────────────────────────────────────────────────────────────┘
```

### Components

| Component | Responsibility |
|-----------|----------------|
| **Upload Handler** | Validate file, create job, save to disk |
| **Background Service** | Poll for jobs, manage concurrency |
| **DOCX Extractor** | Parse document, extract images |
| **Package Parser** | Apply rules to detect structure |
| **DB Importer** | Create entities in database |

## Configuration

### appsettings.json

```json
{
  "PackageImport": {
    "MaxFileSizeBytes": 52428800,
    "AllowedExtensions": [".docx"],
    "JobTimeoutMinutes": 10,
    "MaxConcurrentJobs": 1
  }
}
```

## Troubleshooting

> For diagnosing parser problems (inspecting job artifacts, replaying the parser offline,
> the numbering-cascade failure mode), see [`IMPORT_DEBUGGING.md`](IMPORT_DEBUGGING.md).

### Job stuck in "Running"

If the application restarts during processing, jobs are automatically marked as failed on next startup.

### Parser doesn't detect structure

1. Ensure document follows standard format
2. Check that tour/question labels are on separate lines
3. Try adding explicit "Тур 1", "Відповідь:" labels

### Images not extracted

1. Images must be embedded in the document (not linked)
2. Check that images are in supported formats (PNG, JPEG, GIF, WebP)

## Future Improvements

- DOC support via automatic conversion (Gotenberg/LibreOffice)
- PDF support with OCR
- Auto-retry failed jobs from UI
- Job folder cleanup scheduler
