using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// Service for managing Tag entities - creating, searching, cleaning up orphaned tags,
/// and retrieving popular tags for the home page.
/// </summary>
public class TagService
{
    private readonly IDbContextFactory<QuestionsHubDbContext> _dbContextFactory;
    private readonly PackageFilterLists _filterLists;

    /// <summary>
    /// The canonical name of the adult content tag.
    /// </summary>
    public const string AdultTagName = "18+";

    public TagService(IDbContextFactory<QuestionsHubDbContext> dbContextFactory, IMemoryCache cache)
    {
        _dbContextFactory = dbContextFactory;
        _filterLists = new PackageFilterLists(dbContextFactory, cache);
    }

    /// <summary>
    /// Checks whether a list of tags contains the adult content tag.
    /// Uses name comparison (case-insensitive) for in-memory checks.
    /// </summary>
    public static bool IsAdultContent(IEnumerable<Tag> tags)
    {
        return tags.Any(t => t.Name.Equals(AdultTagName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Checks whether a list of tag DTOs contains the adult content tag.
    /// Uses name comparison (case-insensitive) for in-memory checks.
    /// </summary>
    public static bool IsAdultContent(IEnumerable<TagBriefDto> tags)
    {
        return tags.Any(t => t.Name.Equals(AdultTagName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns the most popular tags (by number of packages that use them), ordered by usage descending.
    /// </summary>
    /// <param name="limit">Maximum number of results to return.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>List of popular tags.</returns>
    public async Task<List<Tag>> GetPopular(int limit = 10, CancellationToken ct = default)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(ct);

        return await context.Tags
            .Where(t => t.Packages.Any())
            .OrderByDescending(t => t.Packages.Count)
            .ThenBy(t => t.Name)
            .Take(limit)
            .ToListAsync(ct);
    }

    /// <summary>
    /// The tags that the visitor's filter offers: of the published packages open to them, those of the most packages first
    /// (see <see cref="PackageFilterLists"/>, which keeps them until <see cref="PackageListService.InvalidateCache"/>, an hour at most).
    /// </summary>
    /// <param name="accessContext">The visitor; <see cref="PackageAccessContext.Anonymous"/> for the public API.</param>
    /// <param name="limit">Maximum number of results to return.</param>
    /// <param name="type">Optional game-type filter (null = both types).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<List<TagBriefDto>> GetPopularPublished(
        PackageAccessContext accessContext, int limit = 100, PackageType? type = null, CancellationToken ct = default)
    {
        // All of them are cached: the callers have different limits
        var tags = await _filterLists.Get("tags", accessContext, type, (_, packages) => packages
            .SelectMany(p => p.Tags)
            .GroupBy(t => new { t.Id, t.Name })
            .Select(g => new { g.Key.Id, g.Key.Name, Count = g.Count() })
            .OrderByDescending(t => t.Count)
            .ThenBy(t => t.Name)
            .Select(t => new TagBriefDto(t.Id, t.Name))
            .ToListAsync(ct), ct);

        return tags.Take(limit).ToList();
    }

    /// <summary>
    /// Searches for tags whose name contains the query (case-insensitive).
    /// </summary>
    /// <param name="query">Search query.</param>
    /// <param name="limit">Maximum number of results to return.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>List of matching tags ordered by name.</returns>
    public async Task<List<Tag>> Search(string query, int limit = 10, CancellationToken ct = default)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(ct);

        var trimmedQuery = query.Trim();
        if (string.IsNullOrWhiteSpace(trimmedQuery))
        {
            return [];
        }

        var pattern = $"%{PackageListService.EscapeLikePattern(trimmedQuery)}%";
        return await context.Tags
            .Where(t => EF.Functions.ILike(t.Name, pattern, @"\"))
            .OrderBy(t => t.Name)
            .Take(limit)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Gets or creates a tag with the specified name.
    /// Lookup is case-insensitive. If a tag with the same name (case-insensitive) exists, returns the existing one.
    /// </summary>
    /// <param name="name">Tag name.</param>
    /// <returns>The existing or newly created tag.</returns>
    /// <exception cref="ArgumentException">Thrown when name is null, empty, or whitespace.</exception>
    public async Task<Tag> GetOrCreate(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Назва тегу не може бути порожньою.", nameof(name));
        }

        await using var context = await _dbContextFactory.CreateDbContextAsync();
        return await GetOrCreateInternal(context, name.Trim());
    }

    /// <summary>
    /// Gets or creates a tag with the specified name using the provided context.
    /// </summary>
    public async Task<Tag> GetOrCreate(QuestionsHubDbContext context, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Назва тегу не може бути порожньою.", nameof(name));
        }

        return await GetOrCreateInternal(context, name.Trim());
    }

    private static async Task<Tag?> Find(QuestionsHubDbContext context, string name)
    {
        // Case-insensitive, literal lookup (ILike would read '%' and '_' in a tag name as wildcards and
        // reuse a different tag). ToLower() is translated to SQL lower(); it never runs in .NET, so the
        // culture warnings do not apply; a StringComparison has no SQL translation. Same rule as the changeset
        // engine's tag resolution.
        var key = name.ToLowerInvariant();
#pragma warning disable CA1304, CA1311, CA1862
        return await context.Tags
            .FirstOrDefaultAsync(t => t.Name.ToLower() == key);
#pragma warning restore CA1304, CA1311, CA1862
    }

    private static async Task<Tag> GetOrCreateInternal(QuestionsHubDbContext context, string name)
    {
        if (await Find(context, name) is { } existing)
        {
            return existing;
        }

        var tag = new Tag { Name = name };
        context.Tags.Add(tag);
        try
        {
            await context.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // The context belongs to the caller, who may go on without the tag: the next save must not try it again
            context.Entry(tag).State = EntityState.Detached;

            // Created by somebody else since the lookup
            if (ex is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } }
                && await Find(context, name) is { } created)
            {
                return created;
            }

            throw;
        }

        return tag;
    }

    /// <summary>
    /// Attempts to delete a tag if it is orphaned (no packages reference it).
    /// </summary>
    /// <param name="tagId">The tag ID to check and potentially delete.</param>
    /// <returns>True if the tag was deleted, false if it still has packages.</returns>
    public async Task<bool> TryDeleteIfOrphaned(int tagId)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();
        return await TryDeleteIfOrphaned(context, tagId);
    }

    /// <summary>
    /// Attempts to delete a tag if it is orphaned (no packages reference it).
    /// Uses the provided context.
    /// </summary>
    public async Task<bool> TryDeleteIfOrphaned(QuestionsHubDbContext context, int tagId)
    {
        var tag = await context.Tags
            .Include(t => t.Packages)
            .FirstOrDefaultAsync(t => t.Id == tagId);

        if (tag == null)
        {
            return false;
        }

        if (tag.Packages.Count > 0)
        {
            return false;
        }

        context.Tags.Remove(tag);
        await context.SaveChangesAsync();

        return true;
    }
}
