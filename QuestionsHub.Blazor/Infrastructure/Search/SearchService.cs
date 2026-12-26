using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure.Search;

/// <summary>
/// Result of a search query containing full question data and metadata.
/// Highlighted versions of text fields contain &lt;mark&gt; tags around matched terms.
/// </summary>
public record SearchResult(
    int QuestionId,
    int TourId,
    int PackageId,
    string PackageTitle,
    PackageType PackageType,
    string TourNumber,
    string? TourTitle,
    string QuestionNumber,
    string Text,
    string Answer,
    string? HandoutText,
    string? HandoutUrl,
    string? AcceptedAnswers,
    string? RejectedAnswers,
    string? AnswerForm,
    string? Comment,
    string? CommentAttachmentUrl,
    string? Source,
    string TextHighlighted,
    string AnswerHighlighted,
    string? HandoutTextHighlighted,
    string? AcceptedAnswersHighlighted,
    string? RejectedAnswersHighlighted,
    string? CommentHighlighted,
    string? SourceHighlighted,
    double Rank,
    string? Authors,
    bool IsAdult
);

/// <summary>
/// Service for searching questions using PostgreSQL full-text search with trigram fuzzy matching.
/// </summary>
public class SearchService
{
    private readonly IDbContextFactory<QuestionsHubDbContext> _contextFactory;
    private readonly ILogger<SearchService> _logger;

    public SearchService(
        IDbContextFactory<QuestionsHubDbContext> contextFactory,
        ILogger<SearchService> logger)
    {
        _contextFactory = contextFactory;
        _logger = logger;
    }

    /// <summary>
    /// Searches questions using hybrid FTS + prefix + trigram matching.
    /// Supports web-style query syntax: AND (default), OR, "phrase", -exclude.
    /// Prefix matching allows finding words by their beginning (e.g., "сепул" finds "сепульки").
    /// </summary>
    /// <param name="query">Search query string</param>
    /// <param name="accessContext">User access context for filtering by access level</param>
    /// <param name="limit">Maximum number of results (default 50, max 100)</param>
    /// <param name="typeFilter">Optional game-type filter (null = both types)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of search results ordered by relevance</returns>
    public async Task<List<SearchResult>> Search(
        string query,
        PackageAccessContext accessContext,
        int limit = 50,
        PackageType? typeFilter = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        // PostgreSQL text cannot hold a NUL character; the rest matches the apostrophes of the stored data
        query = TextNormalizer.NormalizeApostrophes(query.Replace("\0", ""))!;
        query = SearchQueryParser.LimitOperators(query);

        // Build prefix tsquery — terms are FTS-normalized in C# (no SQL-side qh_normalize needed)
        var prefixTsquery = SearchQueryParser.BuildPrefixTsquery(query);
        if (prefixTsquery == null)
        {
            // Nothing to search for: no word of two or more characters
            return [];
        }

        // FTS-normalize the raw query for websearch_to_tsquery and trigram paths
        // Mirrors PostgreSQL's qh_normalize: unaccent + lower + ґ→г + apostrophe→ASCII
        var normalizedQuery = SearchQueryParser.ShortenNegations(TextNormalizer.NormalizeForFts(query));

        // Disable trigram fallback for phrase queries — it has no concept of word adjacency
        // and would return results matching individual words instead of the exact phrase
        var hasPhrase = query.Contains('"');

        // Clamp limit to reasonable bounds
        limit = Math.Clamp(limit, 1, 100);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // PackageAccessContext.GetListFilter in SQL; PackageVisibilityTests holds the two together
        var published = (int)PackageStatus.Published;
        var openLevels = accessContext.OpenLevels.Select(level => (int)level).ToArray();
        var userId = accessContext.UserId ?? "";
        var typeValue = (int?)typeFilter;

        var results = await context.Database
            .SqlQuery<SearchResult>($@"
                WITH q AS (
                    SELECT
                        websearch_to_tsquery('ukrainian', {normalizedQuery}) AS tsq,
                        CASE WHEN {prefixTsquery} IS NOT NULL
                             THEN to_tsquery('simple', {prefixTsquery})
                        END AS tsq_prefix,
                        {normalizedQuery} AS qnorm
                )
                SELECT
                    qu.""Id"" AS ""QuestionId"",
                    qu.""TourId"",
                    t.""PackageId"",
                    p.""Title"" AS ""PackageTitle"",
                    p.""Type"" AS ""PackageType"",
                    t.""Number"" AS ""TourNumber"",
                    t.""Title"" AS ""TourTitle"",
                    qu.""Number"" AS ""QuestionNumber"",
                    qu.""Text"",
                    qu.""Answer"",
                    qu.""HandoutText"",
                    qu.""HandoutUrl"",
                    qu.""AcceptedAnswers"",
                    qu.""RejectedAnswers"",
                    qu.""AnswerForm"",
                    qu.""Comment"",
                    qu.""CommentAttachmentUrl"",
                    qu.""Source"",
                    ts_headline('ukrainian', replace(COALESCE(qu.""Text"", ''), E'\u02BC', ''''),
                        COALESCE(q.tsq || q.tsq_prefix, q.tsq, q.tsq_prefix),
                        'StartSel=<mark>, StopSel=</mark>, HighlightAll=true') AS ""TextHighlighted"",
                    ts_headline('ukrainian', replace(COALESCE(qu.""Answer"", ''), E'\u02BC', ''''),
                        COALESCE(q.tsq || q.tsq_prefix, q.tsq, q.tsq_prefix),
                        'StartSel=<mark>, StopSel=</mark>, HighlightAll=true') AS ""AnswerHighlighted"",
                    ts_headline('ukrainian', replace(COALESCE(qu.""HandoutText"", ''), E'\u02BC', ''''),
                        COALESCE(q.tsq || q.tsq_prefix, q.tsq, q.tsq_prefix),
                        'StartSel=<mark>, StopSel=</mark>, HighlightAll=true') AS ""HandoutTextHighlighted"",
                    ts_headline('ukrainian', replace(COALESCE(qu.""AcceptedAnswers"", ''), E'\u02BC', ''''),
                        COALESCE(q.tsq || q.tsq_prefix, q.tsq, q.tsq_prefix),
                        'StartSel=<mark>, StopSel=</mark>, HighlightAll=true') AS ""AcceptedAnswersHighlighted"",
                    ts_headline('ukrainian', replace(COALESCE(qu.""RejectedAnswers"", ''), E'\u02BC', ''''),
                        COALESCE(q.tsq || q.tsq_prefix, q.tsq, q.tsq_prefix),
                        'StartSel=<mark>, StopSel=</mark>, HighlightAll=true') AS ""RejectedAnswersHighlighted"",
                    ts_headline('ukrainian', replace(COALESCE(qu.""Comment"", ''), E'\u02BC', ''''),
                        COALESCE(q.tsq || q.tsq_prefix, q.tsq, q.tsq_prefix),
                        'StartSel=<mark>, StopSel=</mark>, HighlightAll=true') AS ""CommentHighlighted"",
                    ts_headline('ukrainian', replace(COALESCE(qu.""Source"", ''), E'\u02BC', ''''),
                        COALESCE(q.tsq || q.tsq_prefix, q.tsq, q.tsq_prefix),
                        'StartSel=<mark>, StopSel=</mark>, HighlightAll=true') AS ""SourceHighlighted"",
                    (COALESCE(ts_rank_cd(qu.""SearchVector"", q.tsq), 0) * 4.0 +
                     COALESCE(ts_rank_cd(qu.""SearchVector"", q.tsq_prefix), 0) * 2.0 +
                     CASE WHEN {hasPhrase} THEN 0.0
                          ELSE COALESCE(word_similarity(q.qnorm, qu.""SearchTextNorm""), 0)
                     END)::float8 AS ""Rank"",
                    (SELECT string_agg(a.""Id""::text || ':' || a.""FirstName"" || ' ' || a.""LastName"", '|' ORDER BY a.""LastName"", a.""FirstName"")
                     FROM ""QuestionAuthors"" qa
                     JOIN ""Authors"" a ON qa.""AuthorsId"" = a.""Id""
                     WHERE qa.""QuestionsId"" = qu.""Id"") AS ""Authors"",
                    EXISTS (
                        SELECT 1 FROM ""PackageTags"" pt
                        JOIN ""Tags"" tg ON pt.""TagsId"" = tg.""Id""
                        WHERE pt.""PackagesId"" = p.""Id""
                          AND tg.""Name"" = '18+'
                    ) AS ""IsAdult""
                FROM ""Questions"" qu
                JOIN ""Tours"" t ON qu.""TourId"" = t.""Id""
                JOIN ""Packages"" p ON t.""PackageId"" = p.""Id""
                CROSS JOIN q
                WHERE p.""Status"" = {published}
                  AND ({typeValue}::int IS NULL OR p.""Type"" = {typeValue})
                  AND (
                       qu.""SearchVector"" @@ q.tsq
                       OR (q.tsq_prefix IS NOT NULL AND qu.""SearchVector"" @@ q.tsq_prefix)
                       OR ({hasPhrase} = false AND q.qnorm <% qu.""SearchTextNorm"")
                  )
                  AND (p.""OwnerId"" = {userId} OR p.""AccessLevel"" = ANY({openLevels}))
                ORDER BY ""Rank"" DESC
                LIMIT {limit}
            ")
            .ToListAsync(cancellationToken);

        _logger.LogDebug("Search for '{Query}' returned {Count} results", query, results.Count);

        return results;
    }
}

