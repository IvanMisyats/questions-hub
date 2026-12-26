using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure.Import;

/// <summary>
/// Imports parsed package data into the database.
/// </summary>
public partial class PackageDbImporter
{
    private readonly QuestionsHubDbContext _db;
    private readonly MediaUploadOptions _mediaOptions;
    private readonly AuthorService _authorService;
    private readonly TagService _tagService;
    private readonly ILogger<PackageDbImporter> _logger;
    private readonly IDbContextFactory<QuestionsHubDbContext> _verifyContextFactory;

    /// <summary>Assets copied to the handouts folder by the current import attempt: source name → URL.</summary>
    private readonly Dictionary<string, string> _storedAssets = new(StringComparer.Ordinal);

    public PackageDbImporter(
        QuestionsHubDbContext db,
        IOptions<MediaUploadOptions> mediaOptions,
        AuthorService authorService,
        TagService tagService,
        ILogger<PackageDbImporter> logger,
        IDbContextFactory<QuestionsHubDbContext> verifyContextFactory)
    {
        _db = db;
        _mediaOptions = mediaOptions.Value;
        _authorService = authorService;
        _tagService = tagService;
        _logger = logger;
        _verifyContextFactory = verifyContextFactory;
    }

    /// <summary>
    /// Imports a parsed package structure into the database.
    /// </summary>
    /// <param name="parseResult">Parsed package data.</param>
    /// <param name="ownerId">ID of the user who owns the package.</param>
    /// <param name="jobId">Import job ID.</param>
    /// <param name="jobAssetsPath">Path to extracted assets.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Created package entity.</returns>
    public async Task<Package> Import(
        ParseResult parseResult,
        string ownerId,
        Guid jobId,
        string jobAssetsPath,
        CancellationToken ct)
    {
        var strategy = _db.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync<Package>(async cancellation =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellation);
            _storedAssets.Clear();
            var committed = false;
            var commitAttempted = false;
            var keepStoredAssets = false;
            Package? created = null;
            PackageImportJob? importJob = null;

            try
            {
                _logger.LogInformation("Importing package: {Title}", parseResult.Title);

                // Create package
                var package = new Package
                {
                    Type = parseResult.Type,
                    Title = TruncateWithWarning(parseResult.Title, 500, "Назва пакету", parseResult.Warnings)
                            ?? "Імпортований пакет",
                    Description = TruncateWithWarning(parseResult.Description, 2000, "Опис пакету", parseResult.Warnings),
                    Preamble = parseResult.Preamble,
                    SourceUrl = TruncateWithWarning(parseResult.SourceUrl, 2000, "URL джерела пакету", parseResult.Warnings),
                    Status = PackageStatus.Draft,
                    OwnerId = ownerId,
                    TotalQuestions = parseResult.TotalQuestions,
                    NumberingMode = parseResult.NumberingMode,
                    PlayedFrom = parseResult.PlayedFrom,
                    PlayedTo = parseResult.PlayedTo,
                    SharedEditors = parseResult.SharedEditors
                };

                _db.Packages.Add(package);
                await _db.SaveChangesAsync(cancellation);

                // Create package-level editors (when SharedEditors is true)
                if (parseResult.SharedEditors && parseResult.PackageEditors.Count > 0)
                {
                    package.PackageEditors = await ResolveAuthors(parseResult.PackageEditors, parseResult.Warnings, cancellation);
                    await _db.SaveChangesAsync(cancellation);
                }

                // Create tags
                if (parseResult.Tags.Count > 0)
                {
                    foreach (var tagName in parseResult.Tags.Distinct())
                    {
                        if (string.IsNullOrWhiteSpace(tagName)) continue;
                        try
                        {
                            var tag = await _tagService.GetOrCreate(_db, tagName);
                            package.Tags.Add(tag);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to create tag: {TagName}", tagName);
                            parseResult.Warnings.Add($"Не вдалося додати тег «{ImportDiagnostics.Label(tagName)}» — пропущено");
                        }
                    }
                    await _db.SaveChangesAsync(cancellation);
                }

                // Create the tours in the order of the document: new authors get their ids in it, and pages list them by id
                var positions = TourPositions(parseResult);
                foreach (var tourDto in parseResult.Tours)
                {
                    var tour = new Tour
                    {
                        Number = TruncateWithWarning(tourDto.Number, 50, $"Номер туру {ImportDiagnostics.Label(tourDto.Number)}", parseResult.Warnings) ?? tourDto.Number,
                        Title = TruncateWithWarning(NullIfEmpty(tourDto.Title), 200, $"Назва теми {ImportDiagnostics.Label(tourDto.Number)}", parseResult.Warnings),
                        Stage = TruncateWithWarning(NullIfEmpty(tourDto.Stage), ShvagerStages.MaxLength, $"Етап теми {ImportDiagnostics.Label(tourDto.Number)}", parseResult.Warnings),
                        OrderIndex = positions[tourDto],
                        Type = tourDto.Type,
                        Preamble = tourDto.Preamble,
                        Comment = TruncateWithWarning(NullIfEmpty(tourDto.Comment), 2000, $"Коментар туру {ImportDiagnostics.Label(tourDto.Number)}", parseResult.Warnings),
                        PackageId = package.Id,
                        Editors = await ResolveAuthors(tourDto.Editors, parseResult.Warnings, cancellation)
                    };

                    _db.Tours.Add(tour);
                    await _db.SaveChangesAsync(cancellation);

                    // If tour has blocks, import blocks with their questions
                    if (tourDto.Blocks.Count > 0)
                    {
                        // Use a single counter across all blocks so OrderIndex is globally sequential within the tour
                        var tourQuestionOrderIndex = 0;

                        foreach (var blockDto in tourDto.Blocks)
                        {
                            var block = new Block
                            {
                                Name = TruncateWithWarning(blockDto.Name, 200, $"Назва блоку {ImportDiagnostics.Label(blockDto.Name)}", parseResult.Warnings),
                                OrderIndex = blockDto.OrderIndex,
                                Preamble = blockDto.Preamble,
                                TourId = tour.Id,
                                Editors = await ResolveAuthors(blockDto.Editors, parseResult.Warnings, cancellation)
                            };

                            _db.Blocks.Add(block);
                            await _db.SaveChangesAsync(cancellation);

                            // Create questions for this block
                            foreach (var questionDto in blockDto.Questions)
                            {
                                var question = await CreateQuestion(
                                    questionDto, tourQuestionOrderIndex++, tour.Id, block.Id, jobAssetsPath, parseResult.Warnings, cancellation);
                                _db.Questions.Add(question);
                            }

                            await _db.SaveChangesAsync(cancellation);
                        }
                    }
                    else
                    {
                        // No blocks - import questions directly to tour
                        var orderIndex = 0;
                        foreach (var questionDto in tourDto.Questions)
                        {
                            var question = await CreateQuestion(
                                questionDto, orderIndex++, tour.Id, null, jobAssetsPath, parseResult.Warnings, cancellation);
                            _db.Questions.Add(question);
                        }

                        await _db.SaveChangesAsync(cancellation);
                    }
                }

                cancellation.ThrowIfCancellationRequested();
                // Link the job in the same transaction: even a process exit immediately after commit
                // leaves a succeeded, linked job. Once this boundary is crossed, do not cancel it.
                importJob = await _db.PackageImportJobs.FindAsync([jobId], CancellationToken.None);
                if (importJob != null)
                {
                    importJob.PackageId = package.Id;
                    importJob.WarningsJson = parseResult.Warnings.Count > 0
                        ? JsonSerializer.Serialize(parseResult.Warnings) : null;
                    ImportJobLifecycle.Succeed(importJob);
                    await _db.SaveChangesAsync(CancellationToken.None);
                }
                created = package;
                commitAttempted = true;
                await transaction.CommitAsync(CancellationToken.None);
                committed = true;

                _logger.LogInformation(
                    "Package imported: ID={PackageId}, Tours={TourCount}, Questions={QuestionCount}",
                    package.Id, parseResult.Tours.Count, parseResult.TotalQuestions);

                return package;
            }
            catch (Exception ex) when (!committed)
            {
                // The commit itself failed: the server may have committed before the connection dropped.
                // Look with a fresh connection before treating the package as gone; when that cannot be
                // told, keep the copied media (orphaned files are better than a package without its media).
                if (commitAttempted)
                {
                    var outcome = await VerifyCommitted(created!.Id);
                    if (outcome == true)
                    {
                        committed = true;
                        _logger.LogWarning(ex, "The commit of package {PackageId} reported an error but did commit", created.Id);
                        return created;
                    }
                    keepStoredAssets = outcome == null;
                }

                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await transaction.RollbackAsync(cleanup.Token);
                }
                catch (Exception rollbackError)
                {
                    _logger.LogWarning(rollbackError, "Failed to roll back package import");
                }
                if (importJob != null)
                {
                    importJob.PackageId = null;
                    importJob.Package = null;
                    importJob.Status = ImportJobStatus.Running;
                    importJob.FinishedAt = null;
                }
                _logger.LogError(ex, "Failed to import package");
                if (ex is OperationCanceledException) throw;
                throw new DatabaseImportException("Не вдалося зберегти пакет в базу даних", ex);
            }
            finally
            {
                // Rollback may itself fail or time out. File compensation must still run.
                if (!committed && !keepStoredAssets) DeleteStoredAssets();
            }
        }, ct);
    }

    /// <summary>
    /// The positions of the tours. Своя гра: the order of the document. ЩДК: the order of the numbers, which the document may
    /// not follow — the warmup, the regular tours by number (one that isn't a whole number after those that are), the shootout.
    /// Tours with the same number stay in the order of the document.
    /// </summary>
    private static Dictionary<TourDto, int> TourPositions(ParseResult parseResult)
    {
        IEnumerable<TourDto> tours = parseResult.Tours;
        if (parseResult.Type == PackageType.Www)
        {
            tours = tours
                .OrderBy(t => TourOrdering.TypeRank(t.Type))
                .ThenBy(t => int.TryParse(t.Number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : int.MaxValue)
                .ThenBy(t => t.Number, StringComparer.Ordinal);
        }

        return tours
            .Select((tour, position) => (tour, position))
            .ToDictionary(t => t.tour, t => t.position);
    }

    /// <summary>Whether package <paramref name="packageId"/> exists, seen through a fresh connection; null when that cannot be told.</summary>
    private async Task<bool?> VerifyCommitted(int packageId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var verify = await _verifyContextFactory.CreateDbContextAsync(timeout.Token);
            return await verify.Packages.AnyAsync(p => p.Id == packageId, timeout.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not verify whether package {PackageId} was committed", packageId);
            return null;
        }
    }

    private async Task<Question> CreateQuestion(
        QuestionDto questionDto,
        int orderIndex,
        int tourId,
        int? blockId,
        string jobAssetsPath,
        ImportWarnings warnings,
        CancellationToken ct)
    {
        // Resolve handout: prefer local file, fall back to external URL stored on DTO
        var handoutUrl = await ResolveAssetUrl(questionDto.HandoutAssetFileName, jobAssetsPath, ct)
                         ?? NullIfEmpty(questionDto.HandoutAssetUrl);

        // Resolve comment attachment: prefer local file, fall back to external URL stored on DTO
        var commentUrl = await ResolveAssetUrl(questionDto.CommentAssetFileName, jobAssetsPath, ct)
                         ?? NullIfEmpty(questionDto.CommentAssetUrl);

        return new Question
        {
            OrderIndex = orderIndex,
            Number = TruncateWithWarning(questionDto.Number, 20, $"Номер запитання {ImportDiagnostics.Label(questionDto.Number)}", warnings) ?? questionDto.Number,
            HostInstructions = TruncateWithWarning(questionDto.HostInstructions, 1000, $"Вказівка ведучому (запитання {ImportDiagnostics.Label(questionDto.Number)})", warnings),
            Text = questionDto.Text,
            HandoutText = questionDto.HandoutText,
            HandoutUrl = TruncateWithWarning(handoutUrl, 500, $"URL роздатки (запитання {ImportDiagnostics.Label(questionDto.Number)})", warnings),
            Answer = TruncateWithWarning(questionDto.Answer, 1000, $"Відповідь (запитання {ImportDiagnostics.Label(questionDto.Number)})", warnings) ?? "",
            AcceptedAnswers = TruncateWithWarning(questionDto.AcceptedAnswers, 1000, $"Залік (запитання {ImportDiagnostics.Label(questionDto.Number)})", warnings),
            RejectedAnswers = TruncateWithWarning(questionDto.RejectedAnswers, 1000, $"Незалік (запитання {ImportDiagnostics.Label(questionDto.Number)})", warnings),
            AnswerForm = TruncateWithWarning(questionDto.Form, 1000, $"Форма (запитання {ImportDiagnostics.Label(questionDto.Number)})", warnings),
            Comment = questionDto.Comment,
            CommentAttachmentUrl = TruncateWithWarning(commentUrl, 500, $"URL коментаря (запитання {ImportDiagnostics.Label(questionDto.Number)})", warnings),
            Source = questionDto.Source,
            TourId = tourId,
            BlockId = blockId,
            Authors = await ResolveAuthors(questionDto.Authors, warnings, ct)
        };
    }

    private async Task<List<Author>> ResolveAuthors(List<string> authorNames, ImportWarnings warnings, CancellationToken ct)
    {
        var authors = new List<Author>();

        foreach (var name in authorNames.Distinct())
        {
            if (string.IsNullOrWhiteSpace(name)) continue;

            var (firstName, lastName) = ParseAuthorName(name);
            if (firstName == null || lastName == null)
            {
                _logger.LogWarning("Invalid author name format, skipping: {Name}", name);
                warnings.Add($"Не вдалося розпізнати ім'я та прізвище «{ImportDiagnostics.Label(name)}» — пропущено");
                continue;
            }

            var author = await _authorService.GetOrCreateAuthor(_db, firstName, lastName);
            authors.Add(author);
            _logger.LogDebug("Resolved author: {FirstName} {LastName}", firstName, lastName);
        }

        return authors;
    }

    [GeneratedRegex(@"\s*\([^)]+\)\s*$")]
    private static partial Regex CityInParenthesesRegex();

    /// <summary>
    /// Parses and validates author name.
    /// Author name must consist of exactly two words (first name and surname).
    /// City in parentheses and trailing dot are optional.
    /// </summary>
    /// <returns>Tuple of (FirstName, LastName) or (null, null) if invalid.</returns>
    internal static (string? FirstName, string? LastName) ParseAuthorName(string fullName)
    {
        // An exact pair from a .qhub person object (see QhubPeople): taken as is.
        if (QhubPeople.Decode(fullName) is { } exact)
        {
            return string.IsNullOrWhiteSpace(exact.FirstName) || string.IsNullOrWhiteSpace(exact.LastName)
                ? (null, null)
                : (exact.FirstName, exact.LastName);
        }

        // Remove city in parentheses: "Ім'я Прізвище (Київ)" -> "Ім'я Прізвище"
        fullName = CityInParenthesesRegex().Replace(fullName, "").Trim();

        // Remove trailing punctuation
        fullName = fullName.TrimEnd('.', ',', ';');

        var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Author name must be exactly two words
        if (parts.Length != 2)
            return (null, null);

        var firstName = parts[0];
        var lastName = parts[1];

        // Validate each part: must be a single word without spaces
        // (already guaranteed by split, but checking for edge cases with special characters)
        if (!IsValidNamePart(firstName) || !IsValidNamePart(lastName))
            return (null, null);

        return (firstName, lastName);
    }

    /// <summary>
    /// Validates a name part (first name or last name).
    /// Must be a non-empty word without digits and common sentence characters.
    /// </summary>
    private static bool IsValidNamePart(string namePart)
    {
        if (string.IsNullOrWhiteSpace(namePart))
            return false;

        // Name should not contain digits
        if (namePart.Any(char.IsDigit))
            return false;

        // Name should not contain typical sentence punctuation (except apostrophe for Ukrainian names like О'Ніл)
        if (namePart.Any(c => c is ':' or '?' or '!' or '"' or '«' or '»'))
            return false;

        // Name should start with a letter (uppercase preferred but not enforced)
        if (!char.IsLetter(namePart[0]))
            return false;

        return true;
    }

    private async Task<string?> ResolveAssetUrl(
        string? assetFileName,
        string jobAssetsPath,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(assetFileName)) return null;

        // Asset names can come from an uploaded archive: accept only a bare media file name
        if (!MediaSecurityOptions.IsAllowedMediaFileName(assetFileName))
        {
            _logger.LogWarning("Rejected asset name: {FileName}", assetFileName);
            return null;
        }

        // One stored copy per source file, however many questions reference it
        if (_storedAssets.TryGetValue(assetFileName, out var storedUrl))
            return storedUrl;

        var sourcePath = Path.Combine(jobAssetsPath, assetFileName);
        if (!File.Exists(sourcePath))
        {
            _logger.LogWarning("Asset file not found: {Path}", sourcePath);
            return null;
        }

        // Copy to the handouts folder under a fresh random name, so an import never overwrites
        // existing media (handouts are shared by all packages)
        var handoutsPath = Path.Combine(_mediaOptions.UploadsPath, _mediaOptions.HandoutsFolder);
        Directory.CreateDirectory(handoutsPath);

        var storedName = MediaSecurityOptions.GenerateRandomFileName(Path.GetExtension(assetFileName).ToLowerInvariant());
        var destPath = Path.Combine(handoutsPath, storedName);

        var created = false;
        try
        {
            // Copy instead of move to allow retries
            await using (var source = File.OpenRead(sourcePath))
            await using (var dest = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write))
            {
                created = true;
                await source.CopyToAsync(dest, ct);
            }

            return _storedAssets[assetFileName] = $"/media/{storedName}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to copy asset: {FileName}", assetFileName);
            if (created)
                File.Delete(destPath);
            if (ex is OperationCanceledException) throw;
            return null;
        }
    }

    /// <summary>Removes the files a failed import attempt copied to the handouts folder.</summary>
    private void DeleteStoredAssets()
    {
        var handoutsPath = Path.Combine(_mediaOptions.UploadsPath, _mediaOptions.HandoutsFolder);
        foreach (var url in _storedAssets.Values)
        {
            try
            {
                File.Delete(Path.Combine(handoutsPath, url["/media/".Length..]));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete asset of a failed import: {Url}", url);
            }
        }

        _storedAssets.Clear();
    }

    /// <summary>
    /// Truncates a value to the given maximum length and adds a warning if truncated.
    /// </summary>
    private static string? TruncateWithWarning(string? text, int maxLength, string fieldName, ImportWarnings warnings)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (text.Length <= maxLength) return text;

        warnings.Add($"{fieldName}: значення обрізано з {text.Length} до {maxLength} символів");
        return text[..maxLength];
    }

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;
}

