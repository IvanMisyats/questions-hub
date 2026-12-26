using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// Service for querying and filtering packages on the home page.
/// The editors that the filter offers are cached, see <see cref="PackageFilterLists"/>.
/// </summary>
public class PackageListService
{
    private readonly IDbContextFactory<QuestionsHubDbContext> _dbContextFactory;
    private readonly PackageFilterLists _filterLists;

    public PackageListService(
        IDbContextFactory<QuestionsHubDbContext> dbContextFactory,
        IMemoryCache cache)
    {
        _dbContextFactory = dbContextFactory;
        _filterLists = new PackageFilterLists(dbContextFactory, cache);
    }

    /// <summary>
    /// Searches packages with optional filters and sorting.
    /// </summary>
    public async Task<PackageListResult> SearchPackages(
        PackageListFilter filter,
        PackageAccessContext accessContext)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        // Base query with access control
        var query = context.Packages
            .AsNoTracking()
            .Where(accessContext.GetListFilter());

        // Apply title filter (case-insensitive, partial match)
        if (!string.IsNullOrWhiteSpace(filter.TitleSearch))
        {
            query = ApplyTitleFilter(query, filter.TitleSearch);
        }

        // Apply editor filter
        if (filter.EditorId.HasValue)
        {
            var editorId = filter.EditorId.Value;
            query = query.Where(p =>
                p.PackageEditors.Any(a => a.Id == editorId) ||
                p.Tours.Any(t =>
                    t.Editors.Any(a => a.Id == editorId) ||
                    t.Blocks.Any(b => b.Editors.Any(a => a.Id == editorId))));
        }

        // Apply tag filter
        if (filter.TagId.HasValue)
        {
            var tagId = filter.TagId.Value;
            query = query.Where(p => p.Tags.Any(t => t.Id == tagId));
        }

        // Apply game-type filter
        if (filter.Type.HasValue)
        {
            var type = filter.Type.Value;
            query = query.Where(p => p.Type == type);
        }

        // Get total count before pagination
        var totalCount = await query.CountAsync();
        var totalPages = (int)Math.Ceiling((double)totalCount / filter.PageSize);

        // Apply sorting
        query = ApplySorting(query, filter.SortField, filter.SortDir);

        // Apply pagination
        var page = Math.Max(1, filter.Page);
        var packages = await query
            .Skip((page - 1) * filter.PageSize)
            .Take(filter.PageSize)
            .Select(p => new
            {
                p.Id,
                p.Title,
                p.Type,
                p.Description,
                p.PublicationDate,
                p.PlayedFrom,
                p.PlayedTo,
                ToursCount = p.Tours.Count,
                QuestionsCount = p.Tours.SelectMany(t => t.Questions).Count(),
                // Package has results if at least one attached source is loaded (mirrors the
                // "loaded sources" gate on the package detail page's «Результати» button).
                HasResults = p.ResultsSources.Any(s => s.LoadedAt != null && s.TeamsCount > 0)
            })
            .ToListAsync();

        var packageIds = packages.Select(p => p.Id).ToList();

        // Load editors and tags separately for efficiency
        var packagesWithEditors = await context.Packages
            .AsNoTracking()
            .Where(p => packageIds.Contains(p.Id))
            .Include(p => p.PackageEditors)
            .Include(p => p.Tags)
            .Include(p => p.Tours)
                .ThenInclude(t => t.Editors)
            .Include(p => p.Tours)
                .ThenInclude(t => t.Blocks)
                    .ThenInclude(b => b.Editors)
            .ToDictionaryAsync(p => p.Id);

        // Map to DTOs
        var packageDtos = packages
            .Select(p =>
            {
                var pkg = packagesWithEditors.GetValueOrDefault(p.Id);
                var allEditors = new List<Author>();

                if (pkg != null)
                {
                    allEditors.AddRange(pkg.PackageEditors);
                    foreach (var tour in pkg.Tours)
                    {
                        allEditors.AddRange(tour.Editors);
                        foreach (var block in tour.Blocks)
                        {
                            allEditors.AddRange(block.Editors);
                        }
                    }
                }

                var editors = allEditors
                    .DistinctBy(e => e.Id)
                    .Select(e => new EditorBriefDto(e.Id, e.FirstName, e.LastName))
                    .ToList();

                var tags = pkg?.Tags
                    .Select(t => new TagBriefDto(t.Id, t.Name))
                    .OrderBy(t => t.Name)
                    .ToList() ?? [];

                return new PackageCardDto(
                    p.Id,
                    p.Title,
                    p.Type,
                    p.Description,
                    p.PublicationDate,
                    p.PlayedFrom,
                    p.PlayedTo,
                    p.ToursCount,
                    p.QuestionsCount,
                    editors,
                    tags,
                    p.HasResults);
            })
            .ToList();

        return new PackageListResult(packageDtos, totalCount, totalPages, page);
    }

    /// <summary>
    /// The editors that the visitor's filter offers: of a published package open to them, or of a tour or a block in one
    /// (see <see cref="PackageFilterLists"/>, which keeps them for an hour).
    /// </summary>
    /// <param name="accessContext">The visitor; <see cref="PackageAccessContext.Anonymous"/> for the public API.</param>
    /// <param name="searchTerm">Only the names with this text.</param>
    /// <param name="type">Only the editors of this game type.</param>
    public async Task<List<EditorFilterDto>> GetEditorsForFilter(
        PackageAccessContext accessContext, string? searchTerm = null, PackageType? type = null)
    {
        var allEditors = await _filterLists.Get("editors", accessContext, type, async (context, packages) =>
        {
            var packageEditorIds = await packages
                .SelectMany(p => p.PackageEditors)
                .Select(a => a.Id)
                .ToListAsync();

            var tourEditorIds = await packages
                .SelectMany(p => p.Tours)
                .SelectMany(t => t.Editors)
                .Select(a => a.Id)
                .ToListAsync();

            var blockEditorIds = await packages
                .SelectMany(p => p.Tours)
                .SelectMany(t => t.Blocks)
                .SelectMany(b => b.Editors)
                .Select(a => a.Id)
                .ToListAsync();

            var allEditorIds = packageEditorIds
                .Concat(tourEditorIds)
                .Concat(blockEditorIds)
                .Distinct()
                .ToList();

            return await context.Authors
                .Where(a => allEditorIds.Contains(a.Id))
                .OrderBy(a => a.LastName)
                .ThenBy(a => a.FirstName)
                .Select(a => new EditorFilterDto(a.Id, a.FirstName + " " + a.LastName))
                .ToListAsync();
        });

        // Filter in memory if search term provided
        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            return allEditors
                .Where(e => e.FullName.Contains(searchTerm, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        return allEditors;
    }

    /// <summary>
    /// The editor from the visitor's filter; null for an unknown one and for one whom the filter doesn't offer.
    /// </summary>
    public async Task<EditorFilterDto?> GetEditorById(int editorId, PackageAccessContext accessContext)
    {
        var editors = await GetEditorsForFilter(accessContext);
        return editors.FirstOrDefault(e => e.Id == editorId);
    }

    /// <summary>
    /// Drops the cached lists of the filters, the editors and the tags, for every visitor. To be called after the commit of
    /// whatever changes the status, the access level, the editors or the tags of a package, or deletes one.
    /// </summary>
    public void InvalidateCache() => _filterLists.Invalidate();

    /// <summary>
    /// Escapes special characters in a LIKE pattern to prevent SQL injection.
    /// </summary>
    public static string EscapeLikePattern(string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
            return pattern;

        // Escape backslash first (since it's the escape character)
        // Then escape the wildcards
        return pattern
            .Replace("\\", "\\\\")
            .Replace("%", "\\%")
            .Replace("_", "\\_");
    }

    /// <summary>Packages whose title contains the text, whatever the case; <c>%</c>, <c>_</c> and <c>\</c> mean themselves.</summary>
    internal static IQueryable<Package> ApplyTitleFilter(IQueryable<Package> query, string titleSearch)
    {
        // The escape character must be named: without it Npgsql emits ESCAPE '' and the escaped wildcards would match anything
        var pattern = $"%{EscapeLikePattern(titleSearch)}%";
        return query.Where(p => EF.Functions.ILike(p.Title, pattern, @"\"));
    }

    private static IQueryable<Package> ApplySorting(
        IQueryable<Package> query,
        PackageSortField sortField,
        SortDirection sortDir)
    {
        return (sortField, sortDir) switch
        {
            (PackageSortField.PublicationDate, SortDirection.Desc) =>
                query.OrderByDescending(p => p.PublicationDate ?? DateTime.MinValue)
                    .ThenByDescending(p => p.Id),

            (PackageSortField.PublicationDate, SortDirection.Asc) =>
                query.OrderBy(p => p.PublicationDate ?? DateTime.MaxValue)
                    .ThenBy(p => p.Id),

            (PackageSortField.PlayedFrom, SortDirection.Desc) =>
                query.OrderByDescending(p => p.PlayedFrom ?? DateOnly.MinValue)
                    .ThenByDescending(p => p.Id),

            (PackageSortField.PlayedFrom, SortDirection.Asc) =>
                query.OrderBy(p => p.PlayedFrom ?? DateOnly.MaxValue)
                    .ThenBy(p => p.Id),

            _ => query.OrderByDescending(p => p.PublicationDate ?? DateTime.MinValue)
                    .ThenByDescending(p => p.Id)
        };
    }
}
