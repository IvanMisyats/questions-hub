using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

[Collection(IntegrationCollection.Name)]
public sealed class TagServicePostgresTests : IDisposable
{
    private readonly PostgresContexts _dbFactory;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly TagService _service;

    public TagServicePostgresTests(PostgresFixture database)
    {
        _dbFactory = database.EmptyDatabase();
        _service = new TagService(_dbFactory, _cache);
    }

    public void Dispose() => _cache.Dispose();

    #region Helper Methods

    private async Task<Tag> CreateTag(string name)
    {
        using var context = _dbFactory.CreateDbContext();
        var tag = new Tag { Name = name };
        context.Tags.Add(tag);
        await context.SaveChangesAsync();
        return tag;
    }

    private async Task<Package> CreatePackageWithTags(string title, params string[] tagNames)
    {
        return await CreatePackageWithTags(title, PackageStatus.Published, tagNames);
    }

    private async Task<Package> CreatePackageWithTags(
        string title, PackageStatus status, params string[] tagNames)
    {
        using var context = _dbFactory.CreateDbContext();

        var tags = new List<Tag>();
        foreach (var name in tagNames)
        {
            var existing = await context.Tags.FirstOrDefaultAsync(t => t.Name == name);
            if (existing != null)
            {
                tags.Add(existing);
            }
            else
            {
                var tag = new Tag { Name = name };
                context.Tags.Add(tag);
                await context.SaveChangesAsync();
                tags.Add(tag);
            }
        }

        var package = new Package
        {
            Title = title,
            Status = status,
            Tags = tags,
            Tours =
            [
                new Tour
                {
                    Number = "1",
                    OrderIndex = 0,
                    Questions =
                    [
                        new Question { Number = "1", Text = "Q1", Answer = "A1", OrderIndex = 0 }
                    ]
                }
            ]
        };
        context.Packages.Add(package);
        await context.SaveChangesAsync();
        return package;
    }

    #endregion

    #region Search Tests

    [SkippableFact]
    public async Task Search_FindsAnyPartOfTheName_IgnoringCase_InTheOrderOfNames()
    {
        foreach (var name in new[] { "Кубок області", "ЛУК", "Літній кубок", "Аматорський КУБОК" })
            await CreateTag(name);

        (await _service.Search(" кубок ")).Select(t => t.Name).Should().Equal("Аматорський КУБОК", "Кубок області", "Літній кубок");
        (await _service.Search("кубок", limit: 2)).Select(t => t.Name).Should().Equal("Аматорський КУБОК", "Кубок області");
        (await _service.Search("  ")).Should().BeEmpty();
    }

    [SkippableTheory]
    [InlineData("%", "100%")]
    [InlineData("_", "a_b")]
    [InlineData("\\", "c\\d")]
    public async Task Search_TakesWildcardsLiterally(string query, string found)
    {
        foreach (var name in new[] { "100%", "a_b", "c\\d", "звичайний" })
            await CreateTag(name);

        (await _service.Search(query)).Select(t => t.Name).Should().Equal(found);
    }

    #endregion

    #region GetOrCreate Tests

    [SkippableFact]
    public async Task GetOrCreate_CreatesNewTag_WhenNotExists()
    {
        var tag = await _service.GetOrCreate("Новий тег");

        tag.Should().NotBeNull();
        tag.Name.Should().Be("Новий тег");
        tag.Id.Should().BeGreaterThan(0);

        // Verify it's persisted
        using var context = _dbFactory.CreateDbContext();
        var dbTag = await context.Tags.FindAsync(tag.Id);
        dbTag.Should().NotBeNull();
        dbTag!.Name.Should().Be("Новий тег");
    }

    [SkippableFact]
    public async Task GetOrCreate_TrimsWhitespace()
    {
        var tag = await _service.GetOrCreate("  тег  ");

        tag.Name.Should().Be("тег");
    }

    [SkippableFact]
    public async Task GetOrCreate_ThrowsForEmptyName()
    {
        var act = async () => await _service.GetOrCreate("");

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*порожньою*");
    }

    /// <summary>A name is not a pattern, and case doesn't make a new tag: imports use it.</summary>
    [SkippableFact]
    public async Task GetOrCreate_MatchesLiterally_NotAsAPattern()
    {
        using var context = _dbFactory.CreateDbContext();
        var years = await _service.GetOrCreate(context, "100 років");
        var underscore = await _service.GetOrCreate(context, "a_b");

        (await _service.GetOrCreate(context, "100%")).Id.Should().NotBe(years.Id);
        (await _service.GetOrCreate(context, "a%b")).Id.Should().NotBe(underscore.Id);
        (await _service.GetOrCreate(context, "aXb")).Id.Should().NotBe(underscore.Id);
        (await _service.GetOrCreate(context, "100 РОКІВ")).Id.Should().Be(years.Id, "the match is case-insensitive, Cyrillic included");
    }

    [SkippableFact]
    public async Task GetOrCreate_ThrowsForWhitespaceName()
    {
        var act = async () => await _service.GetOrCreate("   ");

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*порожньою*");
    }

    /// <summary>In the transaction of an import, which goes on after it.</summary>
    [SkippableFact]
    public async Task GetOrCreate_TagCreatedByAnotherSinceTheLookup_ReturnsIt_AndTheTransactionGoesOn()
    {
        var before = new BeforeFirstSave(() => CreateTag("Лук"));
        await using var context = _dbFactory.With(before).CreateDbContext();

        await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            var tag = await _service.GetOrCreate(context, "ЛУК");
            context.Packages.Add(new Package { Title = "Пакет", Tags = [tag] });
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
        });

        await using var check = _dbFactory.CreateDbContext();
        (await check.Packages.Include(p => p.Tags).SingleAsync()).Tags.Should().ContainSingle().Which.Id.Should().Be(before.Tag!.Id);
        (await check.Tags.Select(t => t.Name).ToListAsync()).Should().Equal("Лук");
    }

    private sealed class BeforeFirstSave(Func<Task<Tag>> create) : SaveChangesInterceptor
    {
        public Tag? Tag { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Tag ??= await create();
            return result;
        }
    }

    #endregion

    #region TryDeleteIfOrphaned Tests

    [SkippableFact]
    public async Task TryDeleteIfOrphaned_DeletesTag_WhenNoPackagesReference()
    {
        var tag = await CreateTag("Orphan");

        var deleted = await _service.TryDeleteIfOrphaned(tag.Id);

        deleted.Should().BeTrue();

        using var context = _dbFactory.CreateDbContext();
        var dbTag = await context.Tags.FindAsync(tag.Id);
        dbTag.Should().BeNull();
    }

    [SkippableFact]
    public async Task TryDeleteIfOrphaned_KeepsTag_WhenPackagesReference()
    {
        await CreatePackageWithTags("Package 1", "Кубок");

        using var context = _dbFactory.CreateDbContext();
        var tag = await context.Tags.FirstAsync(t => t.Name == "Кубок");

        var deleted = await _service.TryDeleteIfOrphaned(tag.Id);

        deleted.Should().BeFalse();

        // Tag still exists
        using var checkContext = _dbFactory.CreateDbContext();
        var stillExists = await checkContext.Tags.FindAsync(tag.Id);
        stillExists.Should().NotBeNull();
    }

    [SkippableFact]
    public async Task TryDeleteIfOrphaned_ReturnsFalse_WhenTagNotFound()
    {
        var deleted = await _service.TryDeleteIfOrphaned(999);

        deleted.Should().BeFalse();
    }

    [SkippableFact]
    public async Task TryDeleteIfOrphaned_DeletesTag_AfterLastPackageRemovesIt()
    {
        // Create a package with the tag
        var package = await CreatePackageWithTags("Only Package", "унікальний");

        // Remove the tag from the package
        using (var context = _dbFactory.CreateDbContext())
        {
            var dbPackage = await context.Packages
                .Include(p => p.Tags)
                .FirstAsync(p => p.Id == package.Id);
            dbPackage.Tags.Clear();
            await context.SaveChangesAsync();
        }

        // Now the tag is orphaned
        using (var context = _dbFactory.CreateDbContext())
        {
            var tag = await context.Tags.FirstAsync(t => t.Name == "унікальний");
            var deleted = await _service.TryDeleteIfOrphaned(tag.Id);
            deleted.Should().BeTrue();
        }

        // Tag no longer exists
        using (var checkContext = _dbFactory.CreateDbContext())
        {
            var tags = await checkContext.Tags.ToListAsync();
            tags.Should().BeEmpty();
        }
    }

    #endregion

    #region GetPopular Tests

    [SkippableFact]
    public async Task GetPopular_ReturnsTagsOrderedByPackageCount()
    {
        // "popular" used in 2 packages, "medium" in 1, "orphan" in 0
        await CreatePackageWithTags("Pkg1", "popular", "medium");
        await CreatePackageWithTags("Pkg2", "popular");
        await CreateTag("orphan");

        var result = await _service.GetPopular(10);

        result.Should().HaveCount(2);
        result[0].Name.Should().Be("popular");
        result[1].Name.Should().Be("medium");
    }

    [SkippableFact]
    public async Task GetPopular_ExcludesOrphanedTags()
    {
        await CreateTag("orphan");
        await CreatePackageWithTags("Pkg1", "used");

        var result = await _service.GetPopular(10);

        result.Should().ContainSingle().Which.Name.Should().Be("used");
    }

    [SkippableFact]
    public async Task GetPopular_RespectsLimit()
    {
        await CreatePackageWithTags("Pkg1", "a", "b", "c");

        var result = await _service.GetPopular(2);

        result.Should().HaveCount(2);
    }

    [SkippableFact]
    public async Task GetPopular_ReturnsEmpty_WhenNoTagsExist()
    {
        var result = await _service.GetPopular(10);

        result.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task GetPopular_OrdersByNameForSameCount()
    {
        // All tags have 1 package each – should be ordered alphabetically
        await CreatePackageWithTags("Pkg1", "banana");
        await CreatePackageWithTags("Pkg2", "apple");
        await CreatePackageWithTags("Pkg3", "cherry");

        var result = await _service.GetPopular(10);

        result.Select(t => t.Name).Should().BeInAscendingOrder();
    }

    #endregion

    #region Context Overload Tests

    [SkippableFact]
    public async Task GetOrCreate_WithContext_CreatesTag()
    {
        using var context = _dbFactory.CreateDbContext();

        var tag = await _service.GetOrCreate(context, "Контекстний тег");

        tag.Should().NotBeNull();
        tag.Name.Should().Be("Контекстний тег");
    }

    [SkippableFact]
    public async Task TryDeleteIfOrphaned_WithContext_DeletesOrphanedTag()
    {
        var tag = await CreateTag("Контекстний orphan");

        using var context = _dbFactory.CreateDbContext();
        var deleted = await _service.TryDeleteIfOrphaned(context, tag.Id);

        deleted.Should().BeTrue();
    }

    #endregion

    #region GetPopularPublished Tests

    [SkippableFact]
    public async Task GetPopularPublished_ReturnsTagsOrderedByUsageCount()
    {
        await CreatePackageWithTags("Pkg1", "рідкісний");
        await CreatePackageWithTags("Pkg2", "популярний");
        await CreatePackageWithTags("Pkg3", "популярний");
        await CreatePackageWithTags("Pkg4", "популярний");
        await CreatePackageWithTags("Pkg5", "середній");
        await CreatePackageWithTags("Pkg6", "середній");

        var result = await _service.GetPopularPublished(PackageAccessContext.Anonymous, 10);

        result.Should().HaveCount(3);
        result[0].Name.Should().Be("популярний");
        result[1].Name.Should().Be("середній");
        result[2].Name.Should().Be("рідкісний");
    }

    [SkippableFact]
    public async Task GetPopularPublished_OnlyCountsPublishedPackages()
    {
        var tag = await CreateTag("тестовий");

        await CreatePackageWithTags("Published", PackageStatus.Published, "тестовий");
        await CreatePackageWithTags("Draft", PackageStatus.Draft, "тестовий");

        var result = await _service.GetPopularPublished(PackageAccessContext.Anonymous, 10);

        result.Should().ContainSingle();
        result[0].Name.Should().Be("тестовий");
    }

    [SkippableFact]
    public async Task GetPopularPublished_ExcludesTagsWithOnlyDraftPackages()
    {
        await CreatePackageWithTags("Draft Only", PackageStatus.Draft, "чернетковий");

        var result = await _service.GetPopularPublished(PackageAccessContext.Anonymous, 10);

        result.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task GetPopularPublished_RespectsCountLimit()
    {
        for (int i = 0; i < 15; i++)
        {
            await CreatePackageWithTags($"Pkg{i}", $"tag{i:D2}");
        }

        var result = await _service.GetPopularPublished(PackageAccessContext.Anonymous, 10);

        result.Should().HaveCount(10);
    }

    /// <summary>The home page and the public API have different limits and share the list in memory.</summary>
    [SkippableTheory]
    [InlineData(1, 3)]
    [InlineData(3, 1)]
    public async Task GetPopularPublished_TheFirstLimitIsNotTheNextOnes(int first, int second)
    {
        await CreatePackageWithTags("Pkg", "а", "б", "в");

        (await _service.GetPopularPublished(PackageAccessContext.Anonymous, first)).Should().HaveCount(first);
        (await _service.GetPopularPublished(PackageAccessContext.Anonymous, second)).Should().HaveCount(second);
    }

    [SkippableFact]
    public async Task GetPopularPublished_IsCached()
    {
        await CreatePackageWithTags("Cached Package", "cached");

        // First call populates cache
        var result1 = await _service.GetPopularPublished(PackageAccessContext.Anonymous, 10);
        result1.Should().ContainSingle();

        // Add more data - should not appear due to caching
        await CreatePackageWithTags("New Package", "new");

        var result2 = await _service.GetPopularPublished(PackageAccessContext.Anonymous, 10);
        result2.Should().HaveCount(1); // Still cached
    }

    #endregion

}
