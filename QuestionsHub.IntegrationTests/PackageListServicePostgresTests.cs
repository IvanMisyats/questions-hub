using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

[Collection(IntegrationCollection.Name)]
public sealed class PackageListServicePostgresTests : IDisposable
{
    private readonly PostgresContexts _dbFactory;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly PackageListService _service;

    public PackageListServicePostgresTests(PostgresFixture database)
    {
        _dbFactory = database.EmptyDatabase("owner-user-id", "other-user-id");
        _service = new PackageListService(_dbFactory, _cache);
    }

    public void Dispose() => _cache.Dispose();

    #region Helper Methods

    private static PackageAccessContext CreateAnonymousAccessContext()
    {
        return new PackageAccessContext(
            IsAdmin: false,
            IsEditor: false,
            HasVerifiedEmail: false,
            UserId: null
        );
    }

    private static PackageAccessContext CreateUserAccessContext(string userId, bool hasVerifiedEmail = true)
    {
        return new PackageAccessContext(
            IsAdmin: false,
            IsEditor: false,
            HasVerifiedEmail: hasVerifiedEmail,
            UserId: userId
        );
    }

    private static PackageAccessContext CreateEditorAccessContext(string userId)
    {
        return new PackageAccessContext(
            IsAdmin: false,
            IsEditor: true,
            HasVerifiedEmail: true,
            UserId: userId
        );
    }

    private static PackageAccessContext CreateAdminAccessContext()
    {
        return new PackageAccessContext(
            IsAdmin: true,
            IsEditor: true,
            HasVerifiedEmail: true,
            UserId: "admin-user-id"
        );
    }

    private async Task<Package> CreatePackage(
        string title,
        PackageStatus status = PackageStatus.Published,
        PackageAccessLevel accessLevel = PackageAccessLevel.All,
        DateTime? publicationDate = null,
        DateOnly? playedFrom = null,
        string? ownerId = null,
        PackageType type = PackageType.Www)
    {
        using var context = _dbFactory.CreateDbContext();

        var package = new Package
        {
            Title = title,
            Type = type,
            Status = status,
            AccessLevel = accessLevel,
            PublicationDate = publicationDate ?? DateTime.UtcNow,
            PlayedFrom = playedFrom,
            OwnerId = ownerId,
            Tours = []
        };

        context.Packages.Add(package);
        await context.SaveChangesAsync();

        return package;
    }

    private async Task<Author> CreateAuthor(string firstName, string lastName)
    {
        using var context = _dbFactory.CreateDbContext();

        var author = new Author
        {
            FirstName = firstName,
            LastName = lastName
        };

        context.Authors.Add(author);
        await context.SaveChangesAsync();

        return author;
    }

    private async Task AddPackageEditor(int packageId, int authorId)
    {
        using var context = _dbFactory.CreateDbContext();

        var package = await context.Packages
            .Include(p => p.PackageEditors)
            .FirstAsync(p => p.Id == packageId);

        var author = await context.Authors.FindAsync(authorId);
        package.PackageEditors.Add(author!);

        await context.SaveChangesAsync();
    }

    private async Task<Tour> AddTourWithEditor(int packageId, int? editorId = null)
    {
        using var context = _dbFactory.CreateDbContext();

        var package = await context.Packages
            .Include(p => p.Tours)
            .FirstAsync(p => p.Id == packageId);

        var tour = new Tour
        {
            Number = (package.Tours.Count + 1).ToString(CultureInfo.InvariantCulture),
            OrderIndex = package.Tours.Count,
            Questions = [],
            Editors = [],
            Blocks = []
        };

        if (editorId.HasValue)
        {
            var author = await context.Authors.FindAsync(editorId.Value);
            tour.Editors.Add(author!);
        }

        package.Tours.Add(tour);
        await context.SaveChangesAsync();

        return tour;
    }

    private async Task<Block> AddBlockWithEditor(int tourId, int? editorId = null)
    {
        using var context = _dbFactory.CreateDbContext();

        var tour = await context.Tours
            .Include(t => t.Blocks)
            .FirstAsync(t => t.Id == tourId);

        var block = new Block
        {
            Name = "Test Block",
            OrderIndex = tour.Blocks.Count,
            Editors = []
        };

        if (editorId.HasValue)
        {
            var author = await context.Authors.FindAsync(editorId.Value);
            block.Editors.Add(author!);
        }

        tour.Blocks.Add(block);
        await context.SaveChangesAsync();

        return block;
    }

    #endregion

    #region Title Search Tests

    [SkippableFact]
    public async Task SearchPackages_TitleSearch_FindsMatchingPackages()
    {
        // Arrange
        await CreatePackage("Кубок України 2024");
        await CreatePackage("Чемпіонат Києва");
        await CreatePackage("Кубок Львова");

        var filter = new PackageListFilter(TitleSearch: "Кубок");
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(2);
        result.Packages.Should().OnlyContain(p => p.Title.Contains("Кубок"));
    }

    [SkippableFact]
    public async Task SearchPackages_TitleSearch_IsCaseInsensitive()
    {
        // Arrange
        await CreatePackage("Кубок України");

        var filter = new PackageListFilter(TitleSearch: "кубок");
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
    }

    [SkippableFact]
    public async Task SearchPackages_TitleSearch_PartialMatch()
    {
        // Arrange
        await CreatePackage("Кубок України 2024");

        var filter = new PackageListFilter(TitleSearch: "раїн");
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
    }

    [SkippableFact]
    public async Task SearchPackages_EmptyTitleSearch_ReturnsAllPackages()
    {
        // Arrange
        await CreatePackage("Package 1");
        await CreatePackage("Package 2");

        var filter = new PackageListFilter(TitleSearch: "");
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(2);
    }

    #endregion

    #region SQL Injection Prevention Tests

    [SkippableTheory]
    [InlineData("'; DROP TABLE Packages; --")]
    [InlineData("' OR '1'='1")]
    [InlineData("test' AND 1=1--")]
    [InlineData("'); DELETE FROM Packages;--")]
    public async Task SearchPackages_TitleSearch_SqlInjectionAttempt_NoError(string maliciousInput)
    {
        // Arrange
        await CreatePackage("Safe Package");

        var filter = new PackageListFilter(TitleSearch: maliciousInput);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var act = () => _service.SearchPackages(filter, accessContext);

        // Assert - Should not throw and should return empty results
        var result = await act.Should().NotThrowAsync();
        result.Subject.Packages.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task SearchPackages_TitleSearch_PercentWildcard_EscapedCorrectly()
    {
        // Arrange
        await CreatePackage("100% Success");
        await CreatePackage("Normal Package");

        var filter = new PackageListFilter(TitleSearch: "%");
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert - Should find only the package with literal %
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("100% Success");
    }

    [SkippableFact]
    public async Task SearchPackages_TitleSearch_UnderscoreWildcard_EscapedCorrectly()
    {
        // Arrange
        await CreatePackage("Test_Package");
        await CreatePackage("TestXPackage");

        var filter = new PackageListFilter(TitleSearch: "_");
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert - Should find only the package with literal _
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("Test_Package");
    }

    [SkippableFact]
    public async Task SearchPackages_TitleSearch_BackslashCharacter_EscapedCorrectly()
    {
        // Arrange
        await CreatePackage("Path\\Test");
        await CreatePackage("Normal Package");

        var filter = new PackageListFilter(TitleSearch: "\\");
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("Path\\Test");
    }

    [SkippableFact]
    public async Task SearchPackages_TitleSearch_SingleQuote_EscapedCorrectly()
    {
        // Arrange
        await CreatePackage("It's a test");
        await CreatePackage("Normal Package");

        var filter = new PackageListFilter(TitleSearch: "'");
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("It's a test");
    }

    [SkippableTheory]
    [InlineData("'; DROP TABLE Authors; --")]
    [InlineData("' OR '1'='1")]
    [InlineData("test%")]
    [InlineData("test_")]
    public async Task GetEditorsForFilter_SqlInjectionAttempt_NoError(string maliciousInput)
    {
        // Arrange
        var author = await CreateAuthor("Test", "Author");
        var package = await CreatePackage("Test Package");
        await AddPackageEditor(package.Id, author.Id);

        // Act
        var act = () => _service.GetEditorsForFilter(PackageAccessContext.Anonymous, maliciousInput);

        // Assert
        await act.Should().NotThrowAsync();
    }

    #endregion

    #region Editor Filter Tests

    [SkippableFact]
    public async Task SearchPackages_EditorFilter_FindsPackageWithPackageEditor()
    {
        // Arrange
        var editor = await CreateAuthor("Олександр", "Коваленко");
        var package1 = await CreatePackage("Package 1");
        var package2 = await CreatePackage("Package 2");
        await AddPackageEditor(package1.Id, editor.Id);

        var filter = new PackageListFilter(EditorId: editor.Id);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("Package 1");
    }

    [SkippableFact]
    public async Task SearchPackages_EditorFilter_FindsPackageWithTourEditor()
    {
        // Arrange
        var editor = await CreateAuthor("Марія", "Шевченко");
        var package = await CreatePackage("Package with Tour Editor");
        await AddTourWithEditor(package.Id, editor.Id);

        var filter = new PackageListFilter(EditorId: editor.Id);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("Package with Tour Editor");
    }

    [SkippableFact]
    public async Task SearchPackages_EditorFilter_FindsPackageWithBlockEditor()
    {
        // Arrange
        var editor = await CreateAuthor("Андрій", "Мельник");
        var package = await CreatePackage("Package with Block Editor");
        var tour = await AddTourWithEditor(package.Id);
        await AddBlockWithEditor(tour.Id, editor.Id);

        var filter = new PackageListFilter(EditorId: editor.Id);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("Package with Block Editor");
    }

    [SkippableFact]
    public async Task SearchPackages_EditorFilter_NoMatchReturnsEmpty()
    {
        // Arrange
        var editor = await CreateAuthor("Nonexistent", "Editor");
        await CreatePackage("Package without this editor");

        var filter = new PackageListFilter(EditorId: editor.Id);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(0);
    }

    #endregion

    #region Combined Filters Tests

    [SkippableFact]
    public async Task SearchPackages_CombinedFilters_TitleAndEditor()
    {
        // Arrange
        var editor = await CreateAuthor("Тест", "Редактор");
        var package1 = await CreatePackage("Кубок України");
        var package2 = await CreatePackage("Кубок Києва");
        var package3 = await CreatePackage("Чемпіонат");
        await AddPackageEditor(package1.Id, editor.Id);
        await AddPackageEditor(package3.Id, editor.Id);

        var filter = new PackageListFilter(TitleSearch: "Кубок", EditorId: editor.Id);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("Кубок України");
    }

    #endregion

    #region Sorting Tests

    [SkippableFact]
    public async Task SearchPackages_SortByPublicationDate_Descending()
    {
        // Arrange
        await CreatePackage("Older", publicationDate: new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await CreatePackage("Newer", publicationDate: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await CreatePackage("Middle", publicationDate: new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc));

        var filter = new PackageListFilter(
            SortField: PackageSortField.PublicationDate,
            SortDir: SortDirection.Desc);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.Packages.Should().HaveCount(3);
        result.Packages[0].Title.Should().Be("Newer");
        result.Packages[1].Title.Should().Be("Middle");
        result.Packages[2].Title.Should().Be("Older");
    }

    [SkippableFact]
    public async Task SearchPackages_SortByPublicationDate_Ascending()
    {
        // Arrange
        await CreatePackage("Older", publicationDate: new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await CreatePackage("Newer", publicationDate: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var filter = new PackageListFilter(
            SortField: PackageSortField.PublicationDate,
            SortDir: SortDirection.Asc);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.Packages[0].Title.Should().Be("Older");
        result.Packages[1].Title.Should().Be("Newer");
    }

    [SkippableFact]
    public async Task SearchPackages_SortByPlayedFrom_Descending()
    {
        // Arrange
        await CreatePackage("Older", playedFrom: new DateOnly(2024, 1, 1));
        await CreatePackage("Newer", playedFrom: new DateOnly(2025, 1, 1));

        var filter = new PackageListFilter(
            SortField: PackageSortField.PlayedFrom,
            SortDir: SortDirection.Desc);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.Packages[0].Title.Should().Be("Newer");
        result.Packages[1].Title.Should().Be("Older");
    }

    [SkippableFact]
    public async Task SearchPackages_SortByPlayedFrom_Ascending()
    {
        // Arrange
        await CreatePackage("Older", playedFrom: new DateOnly(2024, 1, 1));
        await CreatePackage("Newer", playedFrom: new DateOnly(2025, 1, 1));

        var filter = new PackageListFilter(
            SortField: PackageSortField.PlayedFrom,
            SortDir: SortDirection.Asc);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.Packages[0].Title.Should().Be("Older");
        result.Packages[1].Title.Should().Be("Newer");
    }

    [SkippableFact]
    public async Task SearchPackages_SortByPlayedFrom_NullDatesLast_Descending()
    {
        // Arrange
        await CreatePackage("With Date", playedFrom: new DateOnly(2024, 1, 1));
        await CreatePackage("No Date", playedFrom: null);

        var filter = new PackageListFilter(
            SortField: PackageSortField.PlayedFrom,
            SortDir: SortDirection.Desc);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.Packages[0].Title.Should().Be("With Date");
        result.Packages[1].Title.Should().Be("No Date");
    }

    #endregion

    #region Access Control Tests

    [SkippableFact]
    public async Task SearchPackages_AnonymousUser_SeesOnlyAllAccessLevel()
    {
        // Arrange
        await CreatePackage("Public", accessLevel: PackageAccessLevel.All);
        await CreatePackage("Registered Only", accessLevel: PackageAccessLevel.RegisteredOnly);
        await CreatePackage("Editors Only", accessLevel: PackageAccessLevel.EditorsOnly);

        var filter = new PackageListFilter();
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("Public");
    }

    [SkippableFact]
    public async Task SearchPackages_VerifiedUser_SeesAllAndRegisteredOnly()
    {
        // Arrange
        await CreatePackage("Public", accessLevel: PackageAccessLevel.All);
        await CreatePackage("Registered Only", accessLevel: PackageAccessLevel.RegisteredOnly);
        await CreatePackage("Editors Only", accessLevel: PackageAccessLevel.EditorsOnly);

        var filter = new PackageListFilter();
        var accessContext = CreateUserAccessContext("user-1", hasVerifiedEmail: true);

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(2);
        result.Packages.Should().Contain(p => p.Title == "Public");
        result.Packages.Should().Contain(p => p.Title == "Registered Only");
    }

    [SkippableFact]
    public async Task SearchPackages_Editor_SeesAllAccessLevels()
    {
        // Arrange
        await CreatePackage("Public", accessLevel: PackageAccessLevel.All);
        await CreatePackage("Registered Only", accessLevel: PackageAccessLevel.RegisteredOnly);
        await CreatePackage("Editors Only", accessLevel: PackageAccessLevel.EditorsOnly);

        var filter = new PackageListFilter();
        var accessContext = CreateEditorAccessContext("editor-1");

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(3);
    }

    [SkippableFact]
    public async Task SearchPackages_Owner_SeesOwnPackageRegardlessOfAccessLevel()
    {
        // Arrange
        var ownerId = "owner-user-id";
        await CreatePackage("Owner's Private", accessLevel: PackageAccessLevel.EditorsOnly, ownerId: ownerId);
        await CreatePackage("Other's Private", accessLevel: PackageAccessLevel.EditorsOnly, ownerId: "other-user-id");

        var filter = new PackageListFilter();
        var accessContext = CreateUserAccessContext(ownerId, hasVerifiedEmail: true);

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("Owner's Private");
    }

    [SkippableFact]
    public async Task SearchPackages_DraftPackages_NotVisibleToAnonymous()
    {
        // Arrange
        await CreatePackage("Published", status: PackageStatus.Published);
        await CreatePackage("Draft", status: PackageStatus.Draft);

        var filter = new PackageListFilter();
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("Published");
    }

    [SkippableFact]
    public async Task SearchPackages_Admin_SeesAllPackages()
    {
        // Arrange
        await CreatePackage("Public", accessLevel: PackageAccessLevel.All);
        await CreatePackage("Editors Only", accessLevel: PackageAccessLevel.EditorsOnly);

        var filter = new PackageListFilter();
        var accessContext = CreateAdminAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(2);
    }

    [SkippableFact]
    public async Task SearchPackages_AccessControlWithFilters_Combined()
    {
        // Arrange
        var editor = await CreateAuthor("Test", "Editor");
        await CreatePackage("Public Matching", accessLevel: PackageAccessLevel.All);
        var privatePkg = await CreatePackage("Private Matching", accessLevel: PackageAccessLevel.EditorsOnly);
        await AddPackageEditor(privatePkg.Id, editor.Id);

        var filter = new PackageListFilter(TitleSearch: "Matching");
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(1);
        result.Packages.First().Title.Should().Be("Public Matching");
    }

    #endregion

    #region Pagination Tests

    [SkippableFact]
    public async Task SearchPackages_Pagination_ReturnsCorrectPage()
    {
        // Arrange
        for (int i = 1; i <= 30; i++)
        {
            await CreatePackage($"Package {i:D2}", publicationDate: DateTime.UtcNow.AddDays(-i));
        }

        var filter = new PackageListFilter(Page: 2, PageSize: 10);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(30);
        result.TotalPages.Should().Be(3);
        result.CurrentPage.Should().Be(2);
        result.Packages.Should().HaveCount(10);
    }

    [SkippableFact]
    public async Task SearchPackages_PaginationWithFilters_CorrectCounts()
    {
        // Arrange
        for (int i = 1; i <= 15; i++)
        {
            await CreatePackage($"Кубок {i}", publicationDate: DateTime.UtcNow.AddDays(-i));
        }
        for (int i = 1; i <= 5; i++)
        {
            await CreatePackage($"Чемпіонат {i}");
        }

        var filter = new PackageListFilter(TitleSearch: "Кубок", Page: 1, PageSize: 10);
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.SearchPackages(filter, accessContext);

        // Assert
        result.TotalCount.Should().Be(15);
        result.TotalPages.Should().Be(2);
        result.Packages.Should().HaveCount(10);
    }

    #endregion

    #region GetEditorsForFilter Tests

    [SkippableFact]
    public async Task GetEditorsForFilter_ReturnsOnlyEditorsOfPublishedPackages()
    {
        // Arrange
        var publishedEditor = await CreateAuthor("Published", "Editor");
        var draftEditor = await CreateAuthor("Draft", "Editor");

        var publishedPkg = await CreatePackage("Published Package", status: PackageStatus.Published);
        await AddPackageEditor(publishedPkg.Id, publishedEditor.Id);

        var draftPkg = await CreatePackage("Draft Package", status: PackageStatus.Draft);
        await AddPackageEditor(draftPkg.Id, draftEditor.Id);

        // Act
        var editors = await _service.GetEditorsForFilter(PackageAccessContext.Anonymous);

        // Assert
        editors.Should().HaveCount(1);
        editors.First().FullName.Should().Be("Published Editor");
    }

    [SkippableFact]
    public async Task GetEditorsForFilter_SearchByName_FiltersResults()
    {
        // Arrange
        var editor1 = await CreateAuthor("Олександр", "Коваленко");
        var editor2 = await CreateAuthor("Марія", "Шевченко");

        var package = await CreatePackage("Test Package");
        await AddPackageEditor(package.Id, editor1.Id);
        await AddPackageEditor(package.Id, editor2.Id);

        // Act
        var editors = await _service.GetEditorsForFilter(PackageAccessContext.Anonymous, "Олекс");

        // Assert
        editors.Should().HaveCount(1);
        editors.First().FullName.Should().Contain("Олександр");
    }

    [SkippableFact]
    public async Task GetEditorsForFilter_IncludesTourEditors()
    {
        // Arrange
        var tourEditor = await CreateAuthor("Tour", "Editor");
        var package = await CreatePackage("Test Package");
        await AddTourWithEditor(package.Id, tourEditor.Id);

        // Act
        var editors = await _service.GetEditorsForFilter(PackageAccessContext.Anonymous);

        // Assert
        editors.Should().HaveCount(1);
        editors.First().FullName.Should().Be("Tour Editor");
    }

    [SkippableFact]
    public async Task GetEditorsForFilter_IncludesBlockEditors()
    {
        // Arrange
        var blockEditor = await CreateAuthor("Block", "Editor");
        var package = await CreatePackage("Test Package");
        var tour = await AddTourWithEditor(package.Id);
        await AddBlockWithEditor(tour.Id, blockEditor.Id);

        // Act
        var editors = await _service.GetEditorsForFilter(PackageAccessContext.Anonymous);

        // Assert
        editors.Should().HaveCount(1);
        editors.First().FullName.Should().Be("Block Editor");
    }

    #endregion

    #region Cache Tests

    /// <summary>One change can concern both filters, so whoever makes it has one method to call.</summary>
    [SkippableFact]
    public async Task InvalidateCache_DropsTheEditorsAndTheTags()
    {
        var tags = new TagService(_dbFactory, _cache);
        (await _service.GetEditorsForFilter(PackageAccessContext.Anonymous)).Should().BeEmpty();
        (await tags.GetPopularPublished(PackageAccessContext.Anonymous)).Should().BeEmpty();

        var editor = await CreateAuthor("Test", "Editor");
        var tag = await CreateTag("тег");
        var package = await CreatePackage("Test Package");
        await AddPackageEditor(package.Id, editor.Id);
        await AddPackageTag(package.Id, tag.Id);
        (await _service.GetEditorsForFilter(PackageAccessContext.Anonymous)).Should().BeEmpty("now cached for an hour");
        (await tags.GetPopularPublished(PackageAccessContext.Anonymous)).Should().BeEmpty("now cached for an hour");

        _service.InvalidateCache();

        (await _service.GetEditorsForFilter(PackageAccessContext.Anonymous)).Should().ContainSingle();
        (await tags.GetPopularPublished(PackageAccessContext.Anonymous)).Should().ContainSingle();
    }

    #endregion

    #region Tag Filter Tests

    private async Task<Tag> CreateTag(string name)
    {
        using var context = _dbFactory.CreateDbContext();
        var tag = new Tag { Name = name };
        context.Tags.Add(tag);
        await context.SaveChangesAsync();
        return tag;
    }

    private async Task AddPackageTag(int packageId, int tagId)
    {
        using var context = _dbFactory.CreateDbContext();
        var package = await context.Packages
            .Include(p => p.Tags)
            .FirstAsync(p => p.Id == packageId);
        var tag = await context.Tags.FindAsync(tagId);
        package.Tags.Add(tag!);
        await context.SaveChangesAsync();
    }

    [SkippableFact]
    public async Task SearchPackages_TagFilter_ReturnsOnlyMatchingPackages()
    {
        var tag = await CreateTag("кубок");
        var pkg1 = await CreatePackage("Кубок України");
        var pkg2 = await CreatePackage("Ліга");
        await AddPackageTag(pkg1.Id, tag.Id);

        var filter = new PackageListFilter(TagId: tag.Id);
        var result = await _service.SearchPackages(filter, CreateAnonymousAccessContext());

        result.TotalCount.Should().Be(1);
        result.Packages.Should().ContainSingle(p => p.Title == "Кубок України");
    }

    [SkippableFact]
    public async Task SearchPackages_TagFilter_CombinesWithTitleFilter()
    {
        var tag = await CreateTag("2024");
        var pkg1 = await CreatePackage("Кубок 2024");
        var pkg2 = await CreatePackage("Ліга 2024");
        var pkg3 = await CreatePackage("Кубок 2023");
        await AddPackageTag(pkg1.Id, tag.Id);
        await AddPackageTag(pkg2.Id, tag.Id);

        var filter = new PackageListFilter(TitleSearch: "Кубок", TagId: tag.Id);
        var result = await _service.SearchPackages(filter, CreateAnonymousAccessContext());

        result.TotalCount.Should().Be(1);
        result.Packages.Should().ContainSingle(p => p.Title == "Кубок 2024");
    }

    [SkippableFact]
    public async Task SearchPackages_TagFilter_CombinesWithEditorFilter()
    {
        var tag = await CreateTag("фінал");
        var author = await CreateAuthor("Іван", "Петренко");
        var pkg1 = await CreatePackage("Package A");
        var pkg2 = await CreatePackage("Package B");
        await AddPackageTag(pkg1.Id, tag.Id);
        await AddPackageTag(pkg2.Id, tag.Id);
        await AddPackageEditor(pkg1.Id, author.Id);

        var filter = new PackageListFilter(EditorId: author.Id, TagId: tag.Id);
        var result = await _service.SearchPackages(filter, CreateAnonymousAccessContext());

        result.TotalCount.Should().Be(1);
        result.Packages.Should().ContainSingle(p => p.Title == "Package A");
    }

    [SkippableFact]
    public async Task SearchPackages_TagFilter_ReturnsTagsInDto()
    {
        var tag1 = await CreateTag("кубок");
        var tag2 = await CreateTag("2024");
        var pkg = await CreatePackage("Кубок 2024");
        await AddPackageTag(pkg.Id, tag1.Id);
        await AddPackageTag(pkg.Id, tag2.Id);

        var filter = new PackageListFilter();
        var result = await _service.SearchPackages(filter, CreateAnonymousAccessContext());

        var card = result.Packages.First();
        card.Tags.Should().HaveCount(2);
        card.Tags.Select(t => t.Name).Should().Contain("кубок");
        card.Tags.Select(t => t.Name).Should().Contain("2024");
    }

    [SkippableFact]
    public async Task SearchPackages_NoTagFilter_ReturnsAllPackages()
    {
        var tag = await CreateTag("кубок");
        await CreatePackage("Package A");
        var pkg2 = await CreatePackage("Package B");
        await AddPackageTag(pkg2.Id, tag.Id);

        var filter = new PackageListFilter(TagId: null);
        var result = await _service.SearchPackages(filter, CreateAnonymousAccessContext());

        result.TotalCount.Should().Be(2);
    }

    #endregion

    #region Game-Type Filter

    [SkippableFact]
    public async Task SearchPackages_TypeFilter_ReturnsOnlyMatchingType()
    {
        await CreatePackage("ЩДК пакет");
        await CreatePackage("Швагер пакет", type: PackageType.Shvager);

        var wwwResult = await _service.SearchPackages(
            new PackageListFilter(Type: PackageType.Www), CreateAnonymousAccessContext());
        var shvagerResult = await _service.SearchPackages(
            new PackageListFilter(Type: PackageType.Shvager), CreateAnonymousAccessContext());
        var allResult = await _service.SearchPackages(
            new PackageListFilter(), CreateAnonymousAccessContext());

        wwwResult.Packages.Should().ContainSingle().Which.Title.Should().Be("ЩДК пакет");
        shvagerResult.Packages.Should().ContainSingle().Which.Title.Should().Be("Швагер пакет");
        allResult.TotalCount.Should().Be(2);
    }

    [SkippableFact]
    public async Task SearchPackages_CardDto_CarriesTypeAndToursCount()
    {
        var package = await CreatePackage("Швагер пакет", type: PackageType.Shvager);

        using (var context = _dbFactory.CreateDbContext())
        {
            context.Tours.Add(new Tour { PackageId = package.Id, Number = "1", Title = "Жереб", OrderIndex = 0 });
            context.Tours.Add(new Tour { PackageId = package.Id, Number = "2", Title = "Змії", OrderIndex = 1 });
            await context.SaveChangesAsync();
        }

        var result = await _service.SearchPackages(new PackageListFilter(), CreateAnonymousAccessContext());

        var card = result.Packages.Should().ContainSingle().Subject;
        card.Type.Should().Be(PackageType.Shvager);
        card.ToursCount.Should().Be(2);
    }

    [SkippableFact]
    public async Task GetEditorsForFilter_TypeFilter_ReturnsOnlyEditorsOfThatType()
    {
        var wwwPackage = await CreatePackage("ЩДК пакет");
        var shvagerPackage = await CreatePackage("Швагер пакет", type: PackageType.Shvager);

        using (var context = _dbFactory.CreateDbContext())
        {
            var wwwEditor = new Author { FirstName = "Іван", LastName = "ЩДКівський" };
            var shvagerEditor = new Author { FirstName = "Петро", LastName = "Швагерський" };
            context.Authors.AddRange(wwwEditor, shvagerEditor);

            context.Tours.Add(new Tour { PackageId = wwwPackage.Id, Number = "1", OrderIndex = 0, Editors = [wwwEditor] });
            context.Tours.Add(new Tour { PackageId = shvagerPackage.Id, Number = "1", OrderIndex = 0, Editors = [shvagerEditor] });
            await context.SaveChangesAsync();
        }

        var wwwEditors = await _service.GetEditorsForFilter(PackageAccessContext.Anonymous, type: PackageType.Www);
        var shvagerEditors = await _service.GetEditorsForFilter(PackageAccessContext.Anonymous, type: PackageType.Shvager);
        var allEditors = await _service.GetEditorsForFilter(PackageAccessContext.Anonymous);

        wwwEditors.Should().ContainSingle().Which.FullName.Should().Contain("ЩДКівський");
        shvagerEditors.Should().ContainSingle().Which.FullName.Should().Contain("Швагерський");
        allEditors.Should().HaveCount(2);
    }

    #endregion

    #region Results Indicator

    private async Task AddResultsSource(int packageId, DateTime? loadedAt, int? teamsCount)
    {
        using var context = _dbFactory.CreateDbContext();
        context.ResultsSources.Add(new ResultsSource
        {
            PackageId = packageId,
            Platform = ResultsPlatform.Rating,
            Url = "https://rating.chgk.info/tournament/1",
            LoadedAt = loadedAt,
            TeamsCount = teamsCount
        });
        await context.SaveChangesAsync();
    }

    [SkippableFact]
    public async Task SearchPackages_HasResults_TrueWhenSourceLoaded()
    {
        var package = await CreatePackage("Package with results");
        await AddResultsSource(package.Id, loadedAt: DateTime.UtcNow, teamsCount: 42);

        var result = await _service.SearchPackages(new PackageListFilter(), CreateAnonymousAccessContext());

        result.Packages.Should().ContainSingle().Which.HasResults.Should().BeTrue();
    }

    [SkippableFact]
    public async Task SearchPackages_HasResults_FalseWhenNoSources()
    {
        await CreatePackage("Package without results");

        var result = await _service.SearchPackages(new PackageListFilter(), CreateAnonymousAccessContext());

        result.Packages.Should().ContainSingle().Which.HasResults.Should().BeFalse();
    }

    [SkippableFact]
    public async Task SearchPackages_HasResults_FalseWhenSourceAttachedButNotLoaded()
    {
        // A source may be attached (link entered) yet never successfully loaded.
        var package = await CreatePackage("Package with pending source");
        await AddResultsSource(package.Id, loadedAt: null, teamsCount: null);

        var result = await _service.SearchPackages(new PackageListFilter(), CreateAnonymousAccessContext());

        result.Packages.Should().ContainSingle().Which.HasResults.Should().BeFalse();
    }

    #endregion
}
