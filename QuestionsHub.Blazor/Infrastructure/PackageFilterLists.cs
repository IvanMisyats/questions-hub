using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// What the public filters offer, the editors and the tags of the packages in the visitor's list, in memory for an hour.
/// There is one list per game type and set of open access levels, a handful in all and none per user. So the user's own
/// packages count only when their level is open to the user: a filter may offer less than the list shows, never more.
/// </summary>
internal sealed class PackageFilterLists(IDbContextFactory<QuestionsHubDbContext> dbContextFactory, IMemoryCache cache)
{
    private const string VersionKey = "package_filters_version";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(1);

    /// <param name="name">Which list: "editors", "tags".</param>
    /// <param name="type">A defined game type, or null for both.</param>
    /// <param name="load">Reads the list of the packages it is given.</param>
    public async Task<List<T>> Get<T>(
        string name,
        PackageAccessContext accessContext,
        PackageType? type,
        Func<QuestionsHubDbContext, IQueryable<Package>, Task<List<T>>> load,
        CancellationToken ct = default)
    {
        var anyone = accessContext with { UserId = null };
        var key = $"package_filters_{name}_{type}_{string.Join('-', anyone.OpenLevels)}";

        // Read before the database: a list loaded while a package changes has the old version and is never served again
        var version = cache.Get(VersionKey) ?? Invalidate();
        if (cache.TryGetValue(key, out Entry<T>? cached) && cached != null && cached.Version == version)
            return cached.Items;

        await using var context = await dbContextFactory.CreateDbContextAsync(ct);
        var packages = context.Packages.Where(anyone.GetListFilter());
        if (type != null)
            packages = packages.Where(p => p.Type == type);

        var items = await load(context, packages);
        cache.Set(key, new Entry<T>(version, items), CacheDuration);
        return items;
    }

    /// <summary>
    /// Makes every list be read anew, whatever its name, type and levels. For after the commit of a change to the status, the
    /// access level, the editors or the tags of a package.
    /// </summary>
    /// <returns>The new version.</returns>
    public object Invalidate() =>
        cache.Set(VersionKey, new object(), new MemoryCacheEntryOptions { Priority = CacheItemPriority.NeverRemove });

    private sealed record Entry<T>(object Version, List<T> Items);
}
