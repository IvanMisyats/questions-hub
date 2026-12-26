using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// PackageManagementService: the writes of the editor about the package itself (card, status, publication date) and the stages of its themes.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PackageManagementServicePostgresTests
{
    private readonly PostgresContexts _dbFactory;
    private readonly PackageManagementService _service;

    public PackageManagementServicePostgresTests(PostgresFixture database)
    {
        _dbFactory = database.EmptyDatabase();
        _service = new PackageManagementService(_dbFactory,
            new PackageListService(_dbFactory, new MemoryCache(new MemoryCacheOptions())), NullLogger<PackageManagementService>.Instance);
    }

    #region Package Tests

    private static readonly DateTime Published = new(2026, 1, 17, 18, 5, 12, DateTimeKind.Utc);

    /// <summary>
    /// A draft as an editor's tab loaded it, and the same package after it was published and changed elsewhere.
    /// </summary>
    private async Task<Package> CreateDraftPublishedMeanwhile()
    {
        var page = await CreatePackage();

        await using var context = _dbFactory.CreateDbContext();
        var package = await context.Packages.SingleAsync(p => p.Id == page.Id);
        package.Status = PackageStatus.Published;
        package.PublicationDate = Published;
        package.Title = "Назва з іншої вкладки";
        package.Description = "Опис з іншої вкладки";
        package.Preamble = "Преамбула з іншої вкладки";
        package.AccessLevel = PackageAccessLevel.EditorsOnly;
        package.PlayedFrom = new DateOnly(2025, 12, 20);
        package.PlayedTo = new DateOnly(2025, 12, 21);
        await context.SaveChangesAsync();
        return page;
    }

    private async Task<Package> Stored(int packageId)
    {
        await using var context = _dbFactory.CreateDbContext();
        return await context.Packages.AsNoTracking().SingleAsync(p => p.Id == packageId);
    }

    private static readonly PackageCard ChangedMeanwhile = new("Назва з іншої вкладки", "Опис з іншої вкладки", "Преамбула з іншої вкладки",
        PackageAccessLevel.EditorsOnly, new DateOnly(2025, 12, 20), new DateOnly(2025, 12, 21));

    public static TheoryData<Func<PackageCard, PackageCard>> CardEdits() => new()
    {
        card => card,
        card => card with { Title = "Нова назва" },
        card => card with { Description = "Опис" },
        card => card with { Preamble = "Преамбула" },
        card => card with { AccessLevel = PackageAccessLevel.RegisteredOnly },
        card => card with { PlayedFrom = new DateOnly(2026, 2, 1) },
        card => card with { PlayedTo = new DateOnly(2026, 2, 2) },
        card => card with { Title = "Нова назва", Preamble = "", PlayedTo = new DateOnly(2026, 2, 2) }
    };

    [SkippableTheory]
    [MemberData(nameof(CardEdits), DisableDiscoveryEnumeration = true)]
    public async Task SavePackageCard_FromAnOldTab_WritesOnlyWhatWasEditedThere(Func<PackageCard, PackageCard> edit)
    {
        var page = await CreateDraftPublishedMeanwhile();
        var loaded = PackageCard.Of(page);

        (await _service.SavePackageCard(page.Id, loaded, edit(loaded))).Success.Should().BeTrue();

        // The same edit of what the package has now: everything else is as the other tab left it
        var stored = await Stored(page.Id);
        PackageCard.Of(stored).Should().Be(edit(ChangedMeanwhile));
        stored.Status.Should().Be(PackageStatus.Published);
        stored.PublicationDate.Should().Be(Published);
    }

    [SkippableFact]
    public async Task SavePackageCard_WritesAFieldThatWasCleared()
    {
        var page = await CreateDraftPublishedMeanwhile();
        var loaded = ChangedMeanwhile;

        (await _service.SavePackageCard(page.Id, loaded, loaded with { Description = null, PlayedFrom = null })).Success.Should().BeTrue();

        PackageCard.Of(await Stored(page.Id)).Should().Be(ChangedMeanwhile with { Description = null, PlayedFrom = null });
    }

    [SkippableTheory]
    [InlineData(PackageStatus.Draft)]
    [InlineData(PackageStatus.Archived)]
    public async Task SetStatus_WritesOnlyTheStatus_SoTheNextPublicationKeepsItsDate(PackageStatus status)
    {
        var page = await CreateDraftPublishedMeanwhile();

        (await _service.SetStatus(page.Id, status)).Success.Should().BeTrue();

        var stored = await Stored(page.Id);
        stored.Status.Should().Be(status);
        stored.PublicationDate.Should().Be(Published);
    }

    [SkippableFact]
    public async Task SetStatus_DoesNotPublish()
    {
        var package = await CreatePackage();

        var publish = () => _service.SetStatus(package.Id, PackageStatus.Published);

        await publish.Should().ThrowAsync<ArgumentException>();
        (await Stored(package.Id)).Status.Should().Be(PackageStatus.Draft);
    }

    [SkippableFact]
    public async Task SetPublicationDate_WritesOnlyTheDate()
    {
        var page = await CreateDraftPublishedMeanwhile();
        var date = new DateTime(2024, 5, 6, 7, 8, 0, DateTimeKind.Utc);

        (await _service.SetPublicationDate(page.Id, date)).Success.Should().BeTrue();

        var stored = await Stored(page.Id);
        stored.PublicationDate.Should().Be(date);
        stored.Status.Should().Be(PackageStatus.Published);

        (await _service.SetPublicationDate(page.Id, null)).Success.Should().BeTrue();
        (await Stored(page.Id)).PublicationDate.Should().BeNull();
    }

    [SkippableFact]
    public async Task ADeletedPackage_IsAFailure_NotASilentSuccess()
    {
        (await _service.SavePackageCard(404, ChangedMeanwhile, ChangedMeanwhile with { Title = "Немає" })).Success.Should().BeFalse();
        (await _service.SetStatus(404, PackageStatus.Archived)).Success.Should().BeFalse();
        (await _service.SetPublicationDate(404, null)).Success.Should().BeFalse();
    }

    #endregion

    #region Helper Methods

    private async Task<Package> CreatePackage(
        QuestionNumberingMode numberingMode = QuestionNumberingMode.Global,
        int tourCount = 0,
        int questionsPerTour = 0,
        PackageType type = PackageType.Www)
    {
        using var context = _dbFactory.CreateDbContext();

        var package = new Package
        {
            Title = "Test Package",
            Type = type,
            NumberingMode = numberingMode,
            TotalQuestions = tourCount * questionsPerTour,
            Tours = []
        };

        for (int t = 0; t < tourCount; t++)
        {
            var tour = new Tour
            {
                Number = (t + 1).ToString(CultureInfo.InvariantCulture),
                OrderIndex = t,
                Questions = [],
                Editors = [],
                Blocks = []
            };

            for (int q = 0; q < questionsPerTour; q++)
            {
                var globalIndex = t * questionsPerTour + q;
                tour.Questions.Add(new Question
                {
                    Number = (globalIndex + 1).ToString(CultureInfo.InvariantCulture),
                    OrderIndex = q,
                    Text = $"Question {globalIndex + 1}",
                    Answer = $"Answer {globalIndex + 1}"
                });
            }

            package.Tours.Add(tour);
        }

        context.Packages.Add(package);
        await context.SaveChangesAsync();

        return package;
    }

    private async Task<Package> GetPackageWithToursAndQuestions(int packageId)
    {
        using var context = _dbFactory.CreateDbContext();
        return (await context.Packages
            .Include(p => p.Tours)
            .ThenInclude(t => t.Questions)
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == packageId))!;
    }

    #endregion

    #region Stage Tests

    private static int TourId(Package package, int number) => package.Tours.Single(t => t.Number == $"{number}").Id;

    /// <summary>Themes 1–4; stages start at 1 («Етап 1») and 3 («Етап 2»).</summary>
    private async Task<Package> CreateStagedPackage()
    {
        var package = await CreatePackage(tourCount: 4, questionsPerTour: 5, type: PackageType.Shvager);
        (await _service.SetTourStage(package.Id, TourId(package, 1), "Етап 1")).Success.Should().BeTrue();
        (await _service.SetTourStage(package.Id, TourId(package, 3), "Етап 2")).Success.Should().BeTrue();
        return package;
    }

    /// <summary>The themes in order, by number before the test, with the stages that start at them: "1[Етап 1] 2 3[Етап 2] 4".</summary>
    private async Task<string> Layout(Package package) =>
        string.Join(' ', (await GetPackageWithToursAndQuestions(package.Id)).Tours.OrderBy(t => t.OrderIndex)
            .Select(t => package.Tours.Single(original => original.Id == t.Id).Number + (t.Stage == null ? "" : $"[{t.Stage}]")));

    [SkippableFact]
    public async Task SetTourStage_NormalizesTheName_AndEmptyClearsIt()
    {
        var package = await CreateStagedPackage();

        await _service.SetTourStage(package.Id, TourId(package, 2), "  Коло   2 ");
        (await Layout(package)).Should().Be("1[Етап 1] 2[Коло 2] 3[Етап 2] 4");

        await _service.SetTourStage(package.Id, TourId(package, 2), "  ");
        await _service.SetTourStage(package.Id, TourId(package, 3), null);
        (await Layout(package)).Should().Be("1[Етап 1] 2 3 4");
    }

    [SkippableFact]
    public async Task SetTourStage_ForAWwwTour_OrTooLong_IsRefused()
    {
        var www = await CreatePackage(tourCount: 1);
        var package = await CreateStagedPackage();

        (await _service.SetTourStage(www.Id, TourId(www, 1), "Етап 1")).Success.Should().BeFalse();
        (await _service.SetTourStage(package.Id, TourId(package, 2), new string('е', 101))).Success.Should().BeFalse();
        (await _service.SetTourStage(package.Id, 99999, "Етап 1")).Success.Should().BeFalse();

        (await Layout(www)).Should().Be("1");
        (await Layout(package)).Should().Be("1[Етап 1] 2 3[Етап 2] 4");
        (await _service.SetTourStage(package.Id, TourId(package, 2), new string('е', 100))).Success.Should().BeTrue();
    }

    #endregion
}
