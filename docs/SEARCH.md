# Search Functionality

## Overview

Questions Hub provides full-text search across all published questions of **both game types** (Що?Де?Коли? and Своя гра) using PostgreSQL's built-in search capabilities with Ukrainian language support.

A three-state game-type filter («Усі» / «Що?Де?Коли?» / «Своя гра») is available on `/search` (persisted in `?type=`) and via `type=www|shvager` on the API. Своя гра results show the theme context («Тема N. Назва» + value) and the «Форма» field; theme titles and «Форма» are **displayed** but not FTS-indexed (possible future upgrade — indexing the theme title requires denormalizing it onto questions because the tsvector generated column cannot reference the Tours table).

## Features

| Feature | Description |
|---------|-------------|
| **Prefix Search** | Find words by their beginning (сепул → сепульки, сепулькарії, сепулювання) |
| **Ukrainian Morphology** | Finds words in different forms (відмінки, роди, числа) |
| **Accent Insensitive** | Searches ignore Ukrainian accents (А́мундсен = Амундсен) |
| **Typo Tolerance** | Finds results even with spelling mistakes |
| **Multi-word Search** | Search for multiple words at once |
| **Phrase Search** | Use quotes for exact phrase matching |
| **Boolean Operators** | Support for AND (default), OR, exclusion |
| **Result Highlighting** | Matched words are highlighted in results |
| **Relevance Ranking** | Results sorted by relevance score |

## Search Syntax

| Syntax | Description | Example |
|--------|-------------|---------|
| `word1 word2` | Both words required (AND) | `Амундсен Антарктида` |
| `word1 OR word2` | Either word (OR) | `Амундсен OR Скотт` |
| `"exact phrase"` | Exact phrase match | `"Південний полюс"` |
| `-word` | Exclude word | `Амундсен -Скотт` |

Any text is a valid query:

- **At least one word of two or more characters** is needed. Without one («я», «2 + 2», quotes or operators alone) the
  result is empty and the database is not asked. Next to a longer word, a one-letter word is not required but raises
  the rank; inside a phrase it counts like any other. The length is that of the typed text: «я» with a stress mark
  or an apostrophe has two characters and is searched for.
- **A term with nothing left in it** (only apostrophes, stress marks or backslashes) is skipped as if it were not
  there: `кіт OR ''` is `кіт`, and `кіт OR '' пес` is `кіт OR пес`.
- **Other punctuation** (`& | ! ( ) : * <->`) has no meaning of its own.
- **The first 15 `OR`s and excluded words are used**, counted together (`SearchQueryParser.LimitOperators`). A later alternative is
  left out as a whole, of a later excluded word only the exclusion. An alternative or an excluded word that repeats is left out
  and doesn't count. Required words have no limit. PostgreSQL ranks every match by each alternative, while a required
  word only narrows the search.

## Searchable Fields

The search looks in the following question fields (in order of priority):

1. **Question Text** (highest priority)
2. **Handout Text**
3. **Answer**
4. **Accepted Answers**
5. **Rejected Answers**
6. **Comment** (lowest priority)

## Technical Implementation

### Search Strategy (3-tier hybrid)

The search uses three complementary matching strategies, combined with OR:

1. **Full-word FTS** (`websearch_to_tsquery` + `@@`) — morphological matching via Ukrainian hunspell dictionary. Handles word forms (відмінки, роди, числа) for words in the dictionary.

   `websearch_to_tsquery` accepts any text with one exception: it reads each minus before a word as one more negation and fails with `tsquery stack too small` when more than 32 operators are pending, as in a pasted line of dashes. `SearchQueryParser.ShortenNegations()` reduces a run of more than 30 to `-` or `--`, which means the same.

2. **Prefix FTS** (`to_tsquery('simple', 'term:*')` + `@@`) — matches any word starting with the search term. Handles proper nouns, foreign words, and partial word search. Built by `SearchQueryParser.BuildPrefixTsquery()`.

   The user's text reaches the database only as parameters, but `to_tsquery` still parses its argument and fails on a syntax error, so the parser puts every term in quotes and never emits an empty term, an operator without an operand or a backslash before the closing quote.

3. **Word-level trigram** (`word_similarity` + `<%`) — fuzzy matching for typo tolerance. Uses `word_similarity()` instead of `similarity()` to match at the word level within the document rather than the whole document.

### Ranking

Results are ranked by a weighted combination:

| Strategy | Weight | Purpose |
|----------|--------|---------|
| Full-word FTS (`ts_rank_cd`) | 4x | Exact morphological matches rank highest |
| Prefix FTS (`ts_rank_cd`) | 2x | Prefix matches rank medium |
| Word-level trigram (`word_similarity`) | 1x | Fuzzy matches rank lowest |

### PostgreSQL Extensions

- **`unaccent`** - Removes diacritical marks (accents)
- **`pg_trgm`** - Trigram matching for fuzzy search and `word_similarity`

### Text Search Configuration

Uses a custom `ukrainian` text search configuration with:
- **hunspell_uk dictionary** - Ukrainian morphological analysis
- **Normalization** - Lowercase, accent removal, ґ→г normalization

### Database Columns

The `Questions` table has generated columns:
- `SearchTextNorm` - Normalized concatenated text for trigram matching
- `SearchVector` - tsvector for full-text search with field weights

### Indexes

- GIN index on `SearchTextNorm` for trigram operations (`%`, `<%` operators)
- GIN index on `SearchVector` for full-text search (`@@` operator — used by both full-word and prefix tsqueries)

## Setup Requirements

### Dictionary Files

Ukrainian dictionary files must be present in `db/dictionaries/` folder:
- `uk_UA.dic` - Dictionary words
- `uk_UA.aff` - Affix/morphology rules

Database setup scripts are in `db/scripts/`:
- `01-extensions.sql` - Installs required PostgreSQL extensions
- `02-user-permissions.sql` - Creates user and grants permissions
- `03-fts-setup.sql` - Configures FTS dictionary and search configuration

These are mounted into the PostgreSQL container automatically via Docker Compose.

### Database Setup

The `db-setup` container automatically creates:
1. Required PostgreSQL extensions
2. Ukrainian hunspell dictionary
3. Ukrainian text search configuration

## API

### Search Page

Access the search at: `/search` or `/search/{query}`

### SearchService

```csharp
// Inject the service
@inject SearchService SearchService

// Perform search (typeFilter: null = both game types)
var results = await SearchService.Search("query", accessContext, limit: 50, typeFilter: PackageType.Shvager);
```

### SearchResult

```csharp
public record SearchResult(
    int QuestionId,
    int TourId,
    int PackageId,
    string PackageTitle,
    PackageType PackageType,           // Game type (Www / Shvager)
    string TourNumber,
    string? TourTitle,                 // Theme title (Своя гра)
    string QuestionNumber,             // Number (ЩДК) or value 10..50 (Своя гра)
    string Text,
    string Answer,
    string? HandoutText,
    string? HandoutUrl,
    string? AcceptedAnswers,
    string? RejectedAnswers,
    string? AnswerForm,                // «Форма» (Своя гра), display-only
    string? Comment,
    string? CommentAttachmentUrl,
    string? Source,
    string TextHighlighted,            // Text with <mark> tags around matched terms
    string AnswerHighlighted,
    string? HandoutTextHighlighted,
    string? AcceptedAnswersHighlighted,
    string? RejectedAnswersHighlighted,
    string? CommentHighlighted,
    string? SourceHighlighted,
    double Rank,                       // Relevance score
    string? Authors,                   // Pipe-delimited "id:First Last"
    bool IsAdult                       // Package has the 18+ tag
);
```

The `*Highlighted` fields contain the same text as the original fields but with `<mark>` tags around matched search terms. Use `HighlightSanitizer.Sanitize()` to safely render these in Blazor.

### Highlighting Strategy

The search uses a hybrid approach for highlighting:

1. **Server-side (PostgreSQL ts_headline)**: Highlights words matched by the combined full-word + prefix tsquery. When a prefix like "сепул" matches, the entire matched word ("сепульки") is highlighted.

2. **Client-side fallback (HighlightSanitizer)**: When ts_headline doesn't produce highlights (e.g., for accented words like "Копенга́гена" when searching "Копенгаген"), the sanitizer applies accent-insensitive character-level matching. This also handles prefix highlighting at the substring level.

This ensures:
- Words with accents (stress marks) are properly highlighted
- Original text is preserved with its accents
- Both morphological variants, prefix matches, and exact matches are highlighted
- Proper nouns not in the Ukrainian dictionary are still findable by prefix

## Troubleshooting

### Search returns no results

1. Check if migration `AddFuzzySearch` was applied
2. Verify Ukrainian FTS config exists: 
   ```sql
   SELECT * FROM pg_ts_config WHERE cfgname = 'ukrainian';
   ```
3. Check if search columns are populated:
   ```sql
   SELECT "Id", "SearchVector" IS NOT NULL FROM "Questions" LIMIT 5;
   ```

### Dictionary errors

1. Verify dictionary files are mounted:
   ```bash
   docker exec questions-hub-db ls -la /usr/local/share/postgresql/tsearch_data/uk_ua*
   ```
2. Re-run db-setup:
   ```bash
   docker compose --profile dev run --rm db-setup                      # local
   docker compose --env-file app.env run --rm db-setup                 # production, as qh in /srv/questions-hub/deploy
   ```

