using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The cache behind the public filters: which visitors share a list, whose packages are in it, and what an invalidation drops.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PackageFilterListsPostgresTests(PostgresFixture database) : IDisposable
{
    private static readonly PackageAccessContext Admin = new(IsAdmin: true, IsEditor: false, HasVerifiedEmail: false, UserId: "admin");
    private static readonly PackageAccessContext Editor = new(IsAdmin: false, IsEditor: true, HasVerifiedEmail: true, UserId: "editor");
    private static readonly PackageAccessContext UnverifiedEditor = Editor with { HasVerifiedEmail = false };
    private static readonly PackageAccessContext Verified = new(IsAdmin: false, IsEditor: false, HasVerifiedEmail: true, UserId: "user");
    private static readonly PackageAccessContext Unverified = Verified with { HasVerifiedEmail = false };

    private readonly PostgresContexts _db = database.EmptyDatabase("user");
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private int _loads;

    public void Dispose() => _cache.Dispose();

    private PackageFilterLists Lists() => new(_db, _cache);

    private Task<List<string>> Titles(PackageAccessContext visitor, PackageType? type = null) =>
        Lists().Get("titles", visitor, type, (_, packages) =>
        {
            _loads++;
            return packages.Select(p => p.Title).ToListAsync();
        });

    private async Task Add(string title, PackageAccessLevel level, string? ownerId = null)
    {
        await using var context = _db.CreateDbContext();
        context.Packages.Add(new Package { Title = title, Status = PackageStatus.Published, AccessLevel = level, OwnerId = ownerId, Tours = [] });
        await context.SaveChangesAsync();
    }

    [SkippableFact]
    public async Task VisitorsWithTheSameOpenLevels_ShareOneList()
    {
        await Add("усім", PackageAccessLevel.All);

        foreach (var visitor in new[] { PackageAccessContext.Anonymous, Unverified, Verified, UnverifiedEditor, Editor, Admin })
        {
            await Titles(visitor);
            await Titles(visitor with { UserId = "somebody else" });
        }

        _loads.Should().Be(4, "there are four sets of open levels, whoever has them");
    }

    [SkippableFact]
    public async Task OwnPackages_CountOnlyWhenTheirLevelIsOpen_SinceOthersGetTheSameList()
    {
        await Add("усім", PackageAccessLevel.All);
        await Add("редакторам", PackageAccessLevel.EditorsOnly, ownerId: Verified.UserId);

        (await Titles(Verified)).Should().Equal("усім");
        (await Titles(Verified with { UserId = "somebody else" })).Should().Equal("усім");
        (await Titles(Editor)).Should().BeEquivalentTo("усім", "редакторам");
    }

    [SkippableFact]
    public async Task Invalidate_DropsTheListsOfAllVisitorsAndTypes()
    {
        PackageAccessContext[] visitors = [PackageAccessContext.Anonymous, Verified, UnverifiedEditor, Editor];
        PackageType?[] types = [null, PackageType.Www];
        foreach (var visitor in visitors)
        foreach (var type in types)
            (await Titles(visitor, type)).Should().BeEmpty();
        await Add("новий", PackageAccessLevel.All);
        (await Titles(visitors[0])).Should().BeEmpty("it is in memory");

        Lists().Invalidate();

        foreach (var visitor in visitors)
        foreach (var type in types)
            (await Titles(visitor, type)).Should().Equal("новий");
        (await Titles(visitors[0], PackageType.Shvager)).Should().BeEmpty();
    }

    /// <summary>The list was read before the change, and is put into memory after the invalidation.</summary>
    [SkippableFact]
    public async Task AListThatWasBeingReadDuringTheInvalidation_IsNotKept()
    {
        await Titles(PackageAccessContext.Anonymous);
        Lists().Invalidate();

        var slow = await Lists().Get("titles", PackageAccessContext.Anonymous, null, async (_, packages) =>
        {
            var before = await packages.Select(p => p.Title).ToListAsync();
            await Add("новий", PackageAccessLevel.All);
            Lists().Invalidate();
            return before;
        });

        slow.Should().BeEmpty();
        (await Titles(PackageAccessContext.Anonymous)).Should().Equal("новий");
    }
}
