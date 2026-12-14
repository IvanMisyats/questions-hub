using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;

namespace QuestionsHub.Blazor.Infrastructure.Results;

/// <summary>
/// Orchestrates tournament-results sources of a package: attaching links, loading/reloading
/// results from platforms, and keeping the precomputed QuestionStats in sync.
/// A failed (re)load never touches previously loaded data.
/// ЩДК packages take Rating/OpenQuiz links; Своя гра packages take Google Sheets tabs of the «Швагер-ліга»
/// results template (one row per player, grouped by battle); plain «Other» links work for both.
/// </summary>
public class PackageResultsService(
    IDbContextFactory<QuestionsHubDbContext> contextFactory,
    RatingResultsClient ratingClient,
    OpenQuizResultsClient openQuizClient,
    GoogleSheetsResultsClient sheetsClient,
    IOptions<ResultsOptions> options,
    ILogger<PackageResultsService> logger)
{
    /// <summary>What a load writes, whatever the platform: the rows plus the source's new state.</summary>
    private sealed record LoadedResults(
        List<TeamResult> Rows,
        bool StatsMapped,
        List<string> Warnings,
        string RawPayload,
        string? DisplayUrl,
        string? Title,
        TournamentDates? Dates,
        int? BattlesCount);

    /// <summary>Keeps Cyrillic readable in stored jsonb (warnings are Blazor-escaped when displayed).</summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Validates and attaches a results link to a package; the platform is detected from the
    /// link itself. Different URL forms of the same tournament (…/13098, …/13098/statistics,
    /// …/13098/tours) resolve to one external id and are rejected as duplicates.
    /// Throws <see cref="ResultsLoadException"/> with a user-facing message when the link is invalid or duplicated.
    /// </summary>
    public async Task<ResultsSource> AttachSource(int packageId, string url)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        var package = await db.Packages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == packageId)
                      ?? throw new ResultsLoadException("Пакет не знайдено.");

        // The game type decides what a Google Sheets link is: loadable results for Своя гра, a plain link for ЩДК
        var parsed = ResultsUrlParser.Detect(url, package.Type);
        var platform = parsed.Platform;
        // Column limits (Url 2000, ExternalId 100): reject here rather than fail on save
        if (parsed.Url.Length > 2000 || parsed.ExternalId?.Length > 100)
        {
            throw new ResultsLoadException("Посилання задовге.");
        }

        // Detect only yields GoogleSheets for Своя гра, so the one rule left is ЩДК platforms on a Своя гра package
        if (package.Type == PackageType.Shvager && platform is ResultsPlatform.Rating or ResultsPlatform.OpenQuiz)
        {
            throw new ResultsLoadException(
                "Для «Своєї гри» результати завантажуються з Google Таблиці — додайте посилання на вкладку кола. rating.chgk.info та OpenQuiz — лише для «Що?Де?Коли?».");
        }

        var duplicate = await db.ResultsSources.AnyAsync(s => s.PackageId == packageId
            && (s.Url == parsed.Url
                || (parsed.ExternalId != null && s.Platform == platform && s.ExternalId == parsed.ExternalId)));
        if (duplicate)
        {
            throw new ResultsLoadException("Це джерело вже додано до пакету.");
        }

        var source = new ResultsSource
        {
            PackageId = packageId,
            Platform = platform,
            Url = parsed.Url,
            ExternalId = parsed.ExternalId,
            // Public link for external display, when it's already known at attach time.
            // For an OpenQuiz aud link the public res link only becomes known after the first load.
            DisplayUrl = platform switch
            {
                ResultsPlatform.Other => parsed.Url,
                ResultsPlatform.Rating => $"{options.Value.RatingSiteBaseUrl.TrimEnd('/')}/tournament/{parsed.ExternalId}",
                ResultsPlatform.OpenQuiz when parsed.LinkKind == OpenQuizLinkKind.Results => parsed.Url,
                ResultsPlatform.GoogleSheets => GoogleSheetsDisplayUrl(parsed.ExternalId!),
                _ => null
            },
            CreatedAt = DateTime.UtcNow
        };

        db.ResultsSources.Add(source);
        await db.SaveChangesAsync();
        return source;
    }

    /// <summary>
    /// Loads (or reloads) results for a source from its platform. On failure the error is stored
    /// on the source and previously loaded results remain intact. Returns the updated source.
    /// When the package has no play dates, they are filled from the tournament's (Rating; also while
    /// its results are embargoed or not uploaded yet).
    /// </summary>
    public async Task<ResultsSource> LoadSource(int sourceId, CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var source = await db.ResultsSources.FirstOrDefaultAsync(s => s.Id == sourceId, cancellationToken)
                     ?? throw new ResultsLoadException("Джерело результатів не знайдено.");
        if (source.Platform == ResultsPlatform.Other)
        {
            throw new ResultsLoadException("Це посилання не завантажується автоматично.");
        }

        PlatformResults? platformResults = null;
        GoogleSheetsTab? tab = null;
        ShvagerSheet? sheet = null;
        try
        {
            var parsed = ResultsUrlParser.Parse(source.Platform, source.Url);
            switch (source.Platform)
            {
                case ResultsPlatform.Rating:
                    platformResults = await ratingClient.Load(parsed.ExternalId!, cancellationToken);
                    break;
                case ResultsPlatform.OpenQuiz:
                    platformResults = await openQuizClient.Load(parsed.ExternalId!, parsed.Token!, parsed.LinkKind, parsed.Title, cancellationToken);
                    break;
                case ResultsPlatform.GoogleSheets:
                    var (spreadsheetId, gid) = ResultsUrlParser.SplitGoogleSheetsId(parsed.ExternalId!);
                    tab = await sheetsClient.Load(spreadsheetId, gid, cancellationToken);
                    sheet = ShvagerSheetParser.Parse(tab.Csv);
                    break;
                default:
                    throw new ResultsLoadException("Це посилання не завантажується автоматично.");
            }
        }
        catch (ResultsLoadException ex)
        {
            logger.LogWarning(ex, "Loading results source {SourceId} ({Platform}) failed", sourceId, source.Platform);
            source.LastAttemptAt = DateTime.UtcNow;
            source.LoadError = Truncate(ex.Message, 1000);
            source.LoadErrorDetail = Truncate(ex.InnerException?.ToString(), 8000);
            source.ResultsAvailableAfter = ex.EmbargoedUntil;
            if (ex.Dates != null)
            {
                // Results hidden (embargo) or not uploaded yet, but the dates are known. Package writes
                // serialize with agent changesets, whose version covers the dates.
                using var datesLock = await PackageWriteLocks.Acquire(source.PackageId, cancellationToken);
                await FillEmptyPlayedDates(db, source.PackageId, ex.Dates, cancellationToken);
                await SaveLoadFailure(db, cancellationToken);
                return source;
            }

            await SaveLoadFailure(db, cancellationToken);
            return source;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A bug or unexpected payload must land in LoadError, never crash the caller's circuit
            logger.LogError(ex, "Unexpected error loading results source {SourceId} ({Platform})", sourceId, source.Platform);
            source.LastAttemptAt = DateTime.UtcNow;
            source.LoadError = "Несподівана помилка під час завантаження результатів.";
            source.LoadErrorDetail = Truncate(ex.ToString(), 8000);
            source.ResultsAvailableAfter = null;
            await SaveLoadFailure(db, cancellationToken);
            return source;
        }

        // From reading the question layout to writing the stats mapped onto it, no agent changeset may
        // restructure the package (and a changeset holding the lock sees these results once it's done).
        // The slow platform fetch above stays outside the lock.
        using var layoutLock = await PackageWriteLocks.Acquire(source.PackageId, cancellationToken);

        // Deletes take the same lock, so a source deleted during the fetch is gone for good: report it
        // instead of failing on the missing row below.
        if (!await db.ResultsSources.AnyAsync(s => s.Id == sourceId, cancellationToken))
        {
            throw new ResultsLoadException("Джерело результатів не знайдено.");
        }

        var package = await db.Packages
            .AsNoTracking()
            .Include(p => p.Tours)
                .ThenInclude(t => t.Questions)
            .FirstAsync(p => p.Id == source.PackageId, cancellationToken);

        LoadedResults loaded;
        try
        {
            loaded = sheet != null
                ? BuildShvagerResults(package, sheet, tab!)
                : BuildWwwResults(package, platformResults!);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A Своя гра tab that doesn't match the package (or a mapping bug) is a failed load: old data stays
            logger.LogWarning(ex, "Mapping results source {SourceId} ({Platform}) failed", sourceId, source.Platform);
            source.LastAttemptAt = DateTime.UtcNow;
            source.LoadError = ex is ResultsLoadException
                ? Truncate(ex.Message, 1000)
                : "Несподівана помилка під час зіставлення результатів із пакетом.";
            source.LoadErrorDetail = ex is ResultsLoadException ? null : Truncate(ex.ToString(), 8000);
            source.ResultsAvailableAfter = null;
            await SaveLoadFailure(db, cancellationToken);
            return source;
        }

        var warningsJson = loaded.Warnings.Count > 0 ? JsonSerializer.Serialize(loaded.Warnings, JsonOptions) : null;

        // EnableRetryOnFailure forbids a user-initiated transaction outside an execution strategy,
        // so the whole write is wrapped in one (matching PackageDbImporter). The delegate may be
        // retried on a transient fault, so it starts from a clean change tracker each attempt.
        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

                // Delete by id only — old rows carry heavy jsonb that RemoveRange doesn't need loaded
                var oldTeamIds = await db.TeamResults
                    .Where(t => t.ResultsSourceId == sourceId)
                    .Select(t => t.Id)
                    .ToListAsync(cancellationToken);
                db.TeamResults.RemoveRange(oldTeamIds.Select(id => new TeamResult { Id = id, Name = "" }));

                // Fresh entities each attempt: a retried delegate must not re-add rows the cleared tracker forgot
                foreach (var row in loaded.Rows)
                {
                    db.TeamResults.Add(new TeamResult
                    {
                        ResultsSourceId = sourceId,
                        Name = row.Name,
                        Town = row.Town,
                        ExternalTeamId = row.ExternalTeamId,
                        Points = row.Points,
                        Position = row.Position,
                        ResultsByQuestionJson = row.ResultsByQuestionJson,
                        BattleNumber = row.BattleNumber,
                        BattleLabel = row.BattleLabel,
                        Division = row.Division
                    });
                }

                var tracked = await db.ResultsSources.FirstAsync(s => s.Id == sourceId, cancellationToken);
                var now = DateTime.UtcNow;
                tracked.LoadedAt = now;
                tracked.LastAttemptAt = now;
                tracked.LoadError = null;
                tracked.LoadErrorDetail = null;
                tracked.ResultsAvailableAfter = null;
                tracked.TeamsCount = loaded.Rows.Count;
                tracked.BattlesCount = loaded.BattlesCount;
                tracked.StatsMapped = loaded.StatsMapped;
                tracked.WarningsJson = warningsJson;
                tracked.RawPayload = loaded.RawPayload;
                tracked.DisplayUrl = loaded.DisplayUrl ?? tracked.DisplayUrl;
                tracked.Title = Truncate(loaded.Title, 500) ?? tracked.Title;
                await FillEmptyPlayedDates(db, tracked.PackageId, loaded.Dates, cancellationToken);

                await db.SaveChangesAsync(cancellationToken);
                await RecomputeQuestionStats(db, tracked.PackageId, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The transaction rolled back, so previously loaded data is intact. Store the error
            // (with technical detail) on the source so the user sees it instead of a crash.
            logger.LogError(ex, "Saving results for source {SourceId} failed", sourceId);
            db.ChangeTracker.Clear();
            var failed = await db.ResultsSources.FirstAsync(s => s.Id == sourceId, cancellationToken);
            failed.LastAttemptAt = DateTime.UtcNow;
            failed.LoadError = ex is DbUpdateException
                ? "Не вдалося зберегти результати (можливо, одночасне оновлення) — спробуйте ще раз."
                : "Несподівана помилка під час збереження результатів.";
            failed.LoadErrorDetail = Truncate(ex.ToString(), 8000);
            await db.SaveChangesAsync(cancellationToken);
            return failed;
        }

        logger.LogInformation("Loaded results source {SourceId}: {Teams} teams, {Battles} battles, statsMapped={StatsMapped}",
            sourceId, loaded.Rows.Count, loaded.BattlesCount, loaded.StatsMapped);

        // The change tracker was cleared inside the strategy; re-read the committed row for the caller.
        return await db.ResultsSources.AsNoTracking().FirstAsync(s => s.Id == sourceId, cancellationToken);
    }

    /// <summary>Deletes a source with its team results and re-aggregates the package stats.</summary>
    public async Task DeleteSource(int sourceId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        var packageId = await db.ResultsSources
            .Where(s => s.Id == sourceId)
            .Select(s => (int?)s.PackageId)
            .FirstOrDefaultAsync();
        if (packageId == null)
        {
            return;
        }

        // Serialized with the locked part of LoadSource, which writes this source's teams and
        // re-aggregates the same package stats.
        using var layoutLock = await PackageWriteLocks.Acquire(packageId.Value);

        // Wrapped in an execution strategy because EnableRetryOnFailure forbids a bare
        // user-initiated transaction; retry-safe via a clean change tracker per attempt.
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync();

            // Delete the team rows first and commit that, then the source. Doing both in one
            // SaveChanges lets the source's FK cascade race the explicit team deletes (0-rows
            // concurrency error on Postgres); ordering them also means we don't rely on the DB
            // cascade, which the InMemory test provider doesn't emulate for stub deletes.
            var teamIds = await db.TeamResults
                .Where(t => t.ResultsSourceId == sourceId)
                .Select(t => t.Id)
                .ToListAsync();
            db.TeamResults.RemoveRange(teamIds.Select(id => new TeamResult { Id = id, Name = "" }));
            await db.SaveChangesAsync();

            db.ResultsSources.Remove(new ResultsSource { Id = sourceId, Url = "" });
            await RecomputeQuestionStats(db, packageId.Value);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        });
    }

    /// <summary>
    /// Sources of a package for display (manage card, package header, results page), oldest
    /// first. Projects away RawPayload so list queries never carry platform payloads.
    /// </summary>
    public async Task<List<ResultsSourceInfo>> GetSourcesForPackage(int packageId)
    {
        await using var db = await contextFactory.CreateDbContextAsync();
        return await db.ResultsSources
            .Where(s => s.PackageId == packageId)
            .OrderBy(s => s.Id)
            .Select(s => new ResultsSourceInfo(
                s.Id, s.Platform, s.Url, s.Title, s.DisplayUrl,
                s.LoadedAt, s.LoadError, s.LoadErrorDetail, s.ResultsAvailableAfter,
                s.TeamsCount, s.StatsMapped, s.WarningsJson, s.BattlesCount))
            .ToListAsync();
    }

    /// <summary>ЩДК: positional mapping of the platform's answers onto the package (degrades, never throws).</summary>
    private static LoadedResults BuildWwwResults(Package package, PlatformResults platformResults)
    {
        var mapping = QuestionStatsMapper.Map(package, platformResults);
        var rows = mapping.Teams
            .Select(team => new TeamResult
            {
                Name = Truncate(team.Team.Name, 200)!,
                Town = Truncate(team.Team.Town, 200),
                ExternalTeamId = team.Team.ExternalTeamId,
                Points = team.Team.Points,
                Position = team.Team.Position,
                ResultsByQuestionJson = team.ResultsByQuestion is { Count: > 0 }
                    ? JsonSerializer.Serialize(team.ResultsByQuestion)
                    : null
            })
            .ToList();
        return new LoadedResults(rows, mapping.StatsMapped, platformResults.Warnings.Concat(mapping.Warnings).ToList(),
            platformResults.RawPayload, platformResults.DisplayUrl, platformResults.Title, platformResults.Dates, null);
    }

    /// <summary>
    /// Своя гра: one row per player of every played battle — the player's game points (ІО, over every question of the
    /// tab, mapped or not) and their marks on the mapped questions (1 | -1 | 0, a key for each mapped question). Players
    /// of an unplayed battle slot are not stored. Throws <see cref="ResultsLoadException"/> when the tab doesn't match.
    /// </summary>
    private static LoadedResults BuildShvagerResults(Package package, ShvagerSheet sheet, GoogleSheetsTab tab)
    {
        var mapping = ShvagerStatsMapper.Map(package, sheet);
        var questions = sheet.Questions.ToList();
        var rows = new List<TeamResult>();
        foreach (var battle in sheet.Battles.Where(b => b.Played))
        {
            foreach (var player in battle.PlayerIndexes)
            {
                var byQuestion = new Dictionary<int, int>();
                for (var i = 0; i < questions.Count; i++)
                {
                    if (mapping.QuestionIds[i] is { } questionId)
                    {
                        byQuestion[questionId] = (int)questions[i].Marks[player];
                    }
                }

                rows.Add(new TeamResult
                {
                    Name = Truncate(sheet.Players[player].Name, 200)!,
                    Points = questions.Sum(q => (int)q.Marks[player] * q.Value),
                    BattleNumber = battle.Number,
                    BattleLabel = Truncate(battle.Label, 200),
                    Division = Truncate(battle.Division, 50),
                    ResultsByQuestionJson = byQuestion.Count > 0 ? JsonSerializer.Serialize(byQuestion) : null
                });
            }
        }

        // The tab's CSV, kept as a JSON string (the column is jsonb) so a parser fix never needs a refetch
        return new LoadedResults(rows, mapping.MappedCount > 0, sheet.Warnings.Concat(mapping.Warnings).ToList(),
            JsonSerializer.Serialize(tab.Csv, JsonOptions), tab.DisplayUrl, tab.Title, null,
            sheet.Battles.Count(b => b.Played));
    }

    private string GoogleSheetsDisplayUrl(string externalId)
    {
        var (spreadsheetId, gid) = ResultsUrlParser.SplitGoogleSheetsId(externalId);
        return $"{options.Value.GoogleSheetsBaseUrl.TrimEnd('/')}/spreadsheets/d/{spreadsheetId}/edit#gid={gid}";
    }

    /// <summary>
    /// Full re-aggregation of QuestionStats for a package from the stored per-team dictionaries
    /// of all its sources — never incremental, so a reload of one source can't corrupt another's
    /// contribution. Runs inside the caller's transaction; the caller saves changes.
    /// </summary>
    private static async Task RecomputeQuestionStats(QuestionsHubDbContext db, int packageId, CancellationToken cancellationToken = default)
    {
        var questionIds = await db.Questions
            .Where(q => q.Tour.PackageId == packageId)
            .Select(q => q.Id)
            .ToListAsync(cancellationToken);
        var packageQuestionIds = new HashSet<int>(questionIds);

        var oldStats = await db.QuestionStats
            .Where(s => s.Question.Tour.PackageId == packageId)
            .ToListAsync(cancellationToken);
        db.QuestionStats.RemoveRange(oldStats);

        var packageType = await db.Packages.Where(p => p.Id == packageId).Select(p => p.Type).FirstAsync(cancellationToken);
        if (packageType == PackageType.Shvager)
        {
            // Battles, not players: CorrectCount = battles where it was taken, TotalTeams = battles that played it
            var players = await db.TeamResults
                .Where(t => t.ResultsSource.PackageId == packageId && t.ResultsByQuestionJson != null)
                .Select(t => new ShvagerPlayerRow(t.ResultsSourceId, t.BattleNumber, t.ResultsByQuestionJson))
                .ToListAsync(cancellationToken);
            foreach (var (questionId, aggregate) in ShvagerStatsAggregator.Aggregate(players, packageQuestionIds))
            {
                db.QuestionStats.Add(new QuestionStat
                {
                    QuestionId = questionId,
                    CorrectCount = aggregate.Taken,
                    TotalTeams = aggregate.Battles,
                    WrongCount = aggregate.Wrong
                });
            }

            return;
        }

        var teamJsons = await db.TeamResults
            .Where(t => t.ResultsSource.PackageId == packageId && t.ResultsByQuestionJson != null)
            .Select(t => t.ResultsByQuestionJson!)
            .ToListAsync(cancellationToken);

        var aggregates = QuestionStatsAggregator.Aggregate(teamJsons, packageQuestionIds);

        foreach (var (questionId, aggregate) in aggregates)
        {
            db.QuestionStats.Add(new QuestionStat
            {
                QuestionId = questionId,
                CorrectCount = aggregate.Correct,
                TotalTeams = aggregate.Total
            });
        }
    }

    /// <summary>
    /// Copies the tournament's dates onto the package when both of its dates are empty — dates already
    /// set (by hand or by an earlier source) are never changed. The caller saves changes.
    /// </summary>
    private async Task FillEmptyPlayedDates(QuestionsHubDbContext db, int packageId, TournamentDates? dates, CancellationToken cancellationToken)
    {
        if (dates == null)
        {
            return;
        }

        var package = await db.Packages.FirstOrDefaultAsync(
            p => p.Id == packageId && p.PlayedFrom == null && p.PlayedTo == null, cancellationToken);
        if (package == null)
        {
            return;
        }

        package.PlayedFrom = dates.From;
        package.PlayedTo = dates.To;
        logger.LogInformation("Filled empty play dates of package {PackageId} from its results: {From}..{To}",
            packageId, dates.From, dates.To);
    }

    /// <summary>
    /// Saves a failed load's error on the source. The fetch ran outside the package lock, so the source may
    /// have been deleted meanwhile: report that instead of letting the 0-row update escape.
    /// </summary>
    private static async Task SaveLoadFailure(QuestionsHubDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ResultsLoadException("Джерело результатів не знайдено.");
        }
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
