using System.Globalization;

using FluentAssertions;

using Microsoft.EntityFrameworkCore;

using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.UnitTests.TestInfrastructure;

using Xunit;

namespace QuestionsHub.UnitTests;

public class PackageManagementServiceTests : IDisposable
{
    private readonly InMemoryDbContextFactory _dbFactory;
    private readonly PackageManagementService _service;

    public PackageManagementServiceTests()
    {
        _dbFactory = new InMemoryDbContextFactory();
        var renumberingService = new PackageRenumberingService(_dbFactory);
        _service = new PackageManagementService(_dbFactory, renumberingService);
    }

    public void Dispose()
    {
        using var context = _dbFactory.CreateDbContext();
        context.Database.EnsureDeleted();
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

    [Theory]
    [MemberData(nameof(CardEdits))]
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

    [Fact]
    public async Task SavePackageCard_WritesAFieldThatWasCleared()
    {
        var page = await CreateDraftPublishedMeanwhile();
        var loaded = ChangedMeanwhile;

        (await _service.SavePackageCard(page.Id, loaded, loaded with { Description = null, PlayedFrom = null })).Success.Should().BeTrue();

        PackageCard.Of(await Stored(page.Id)).Should().Be(ChangedMeanwhile with { Description = null, PlayedFrom = null });
    }

    [Fact]
    public void PackageCard_SpacesAroundATextAreNotAnEdit()
    {
        var package = new Package { Title = " Пакет ", Description = "Опис" + Environment.NewLine, Preamble = null };
        var loaded = PackageCard.Of(package);

        package.Title = "Пакет";
        package.Description = "  Опис";

        PackageCard.Of(package).Should().Be(loaded).And.Be(new PackageCard("Пакет", "Опис", null, PackageAccessLevel.All, null, null));
    }

    [Fact]
    public void PackageCard_UnsavedEdits_MoveToThePackageReadAgain_AndStayUnsaved()
    {
        var page = new Package { Title = "Стара назва", Preamble = "Стара преамбула" };
        var loaded = PackageCard.Of(page);
        page.Title = "Ще не збережена назва";
        var readAgain = new Package { Title = "Стара назва", Preamble = "Нова преамбула", AccessLevel = PackageAccessLevel.EditorsOnly };

        var nowLoaded = PackageCard.MoveEdits(page, loaded, readAgain);

        nowLoaded.Should().Be(new PackageCard("Стара назва", null, "Нова преамбула", PackageAccessLevel.EditorsOnly, null, null));
        PackageCard.Of(readAgain).Should().Be(nowLoaded with { Title = "Ще не збережена назва" });
    }

    [Theory]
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

    [Fact]
    public async Task SetStatus_DoesNotPublish()
    {
        var package = await CreatePackage();

        var publish = () => _service.SetStatus(package.Id, PackageStatus.Published);

        await publish.Should().ThrowAsync<ArgumentException>();
        (await Stored(package.Id)).Status.Should().Be(PackageStatus.Draft);
    }

    [Fact]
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

    [Fact]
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

    #region Tour Reordering Tests

    /// <summary>The tours in order by number before the test: "2 3 1".</summary>
    private async Task<string> Order(Package package) =>
        string.Join(' ', (await GetPackageWithToursAndQuestions(package.Id)).Tours.OrderBy(t => t.OrderIndex)
            .Select(t => package.Tours.Single(original => original.Id == t.Id).Number));

    private static int TourId(Package package, int number) => package.Tours.Single(t => t.Number == $"{number}").Id;

    [Theory]
    [InlineData(1, 2, "2 1 3 4")] // down
    [InlineData(1, 4, "2 3 4 1")] // to the end
    [InlineData(4, 1, "1 4 2 3")] // up
    [InlineData(3, null, "3 1 2 4")] // to the front
    [InlineData(3, 2, "1 2 3 4")] // where it was
    public async Task MoveTour_PutsTheTourAfterTheGivenOne(int moved, int? after, string expected)
    {
        var package = await CreatePackage(tourCount: 4);

        var result = await _service.MoveTour(package.Id, TourId(package, moved), after is { } number ? TourId(package, number) : null);

        result.Success.Should().BeTrue();
        (await Order(package)).Should().Be(expected);
        (await GetPackageWithToursAndQuestions(package.Id)).Tours.OrderBy(t => t.OrderIndex)
            .Select(t => t.Number).Should().Equal("1", "2", "3", "4");
    }

    [Fact]
    public async Task MoveTour_KeepsAnOrderChangedSinceThePageWasOpened()
    {
        var package = await CreatePackage(tourCount: 4);

        // Two tabs opened at "1 2 3 4": one moves 4 to the front, the other moves 1 after 2
        await _service.MoveTour(package.Id, TourId(package, 4), null);
        await _service.MoveTour(package.Id, TourId(package, 1), TourId(package, 2));

        (await Order(package)).Should().Be("4 2 1 3");
    }

    [Fact]
    public async Task MoveTour_OfAnotherPackageOrDeleted_IsRefused()
    {
        var package = await CreatePackage(tourCount: 2);
        var other = await CreatePackage(tourCount: 2);

        (await _service.MoveTour(package.Id, TourId(other, 2), null)).Success.Should().BeFalse();
        (await _service.MoveTour(package.Id, TourId(other, 1), TourId(other, 2))).Success.Should().BeFalse();
        (await _service.MoveTour(package.Id, 99999, null)).Success.Should().BeFalse();

        (await Order(package)).Should().Be("1 2");
        (await Order(other)).Should().Be("1 2");
    }

    [Fact]
    public async Task MoveTour_AfterATourOfAnotherPackageOrDeleted_IsRefused()
    {
        var package = await CreatePackage(tourCount: 2);
        var other = await CreatePackage(tourCount: 1);

        (await _service.MoveTour(package.Id, TourId(package, 1), TourId(other, 1))).Success.Should().BeFalse();
        (await _service.MoveTour(package.Id, TourId(package, 1), 99999)).Success.Should().BeFalse();
        (await _service.MoveTour(package.Id, TourId(package, 1), TourId(package, 1))).Success.Should().BeFalse();

        (await Order(package)).Should().Be("1 2");
    }

    [Fact]
    public async Task MoveTour_WithQuestions_RenumbersQuestionsCorrectly()
    {
        // Arrange - Package with 2 tours, 3 questions each (1-3, 4-6)
        var package = await CreatePackage(tourCount: 2, questionsPerTour: 3);

        // Act - The second tour becomes first
        var result = await _service.MoveTour(package.Id, TourId(package, 2), null);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var firstTour = reloaded.Tours.OrderBy(t => t.OrderIndex).First();
        var secondTour = reloaded.Tours.OrderBy(t => t.OrderIndex).Last();

        firstTour.Id.Should().Be(TourId(package, 2));
        firstTour.Questions.OrderBy(q => q.OrderIndex).Select(q => q.Number).Should().Equal("1", "2", "3");
        secondTour.Questions.OrderBy(q => q.OrderIndex).Select(q => q.Number).Should().Equal("4", "5", "6");
    }

    #endregion

    #region Stage Tests

    /// <summary>Themes 1–4; stages start at 1 («Етап 1») and 3 («Етап 2»).</summary>
    private async Task<Package> CreateStagedPackage()
    {
        var package = await CreatePackage(tourCount: 4, questionsPerTour: 5, type: PackageType.Shvager);
        (await _service.SetTourStage(TourId(package, 1), "Етап 1")).Success.Should().BeTrue();
        (await _service.SetTourStage(TourId(package, 3), "Етап 2")).Success.Should().BeTrue();
        return package;
    }

    /// <summary>The themes in order, by number before the test, with the stages that start at them: "1[Етап 1] 2 3[Етап 2] 4".</summary>
    private async Task<string> Layout(Package package) =>
        string.Join(' ', (await GetPackageWithToursAndQuestions(package.Id)).Tours.OrderBy(t => t.OrderIndex)
            .Select(t => package.Tours.Single(original => original.Id == t.Id).Number + (t.Stage == null ? "" : $"[{t.Stage}]")));

    [Theory]
    [InlineData(1, 2, "2[Етап 1] 1 3[Етап 2] 4")] // a stage's first theme inside its stage
    [InlineData(1, 4, "2[Етап 1] 3[Етап 2] 4 1")] // out of the stage
    [InlineData(3, 1, "1[Етап 1] 3 2 4[Етап 2]")] // out, upwards
    [InlineData(3, null, "3[Етап 1] 1 2 4[Етап 2]")] // to the front
    [InlineData(4, 2, "1[Етап 1] 2 4 3[Етап 2]")] // right before a stage: joins the previous one
    [InlineData(2, null, "2[Етап 1] 1 3[Етап 2] 4")] // before the first theme
    [InlineData(3, 2, "1[Етап 1] 2 3[Етап 2] 4")] // where it was
    public async Task MoveTour_LeavesStageNamesInPlace(int moved, int? after, string expected)
    {
        var package = await CreateStagedPackage();

        await _service.MoveTour(package.Id, TourId(package, moved), after is { } number ? TourId(package, number) : null);

        (await Layout(package)).Should().Be(expected);
    }

    [Fact]
    public async Task MoveTour_KeepsAStageRenamedSinceThePageWasOpened()
    {
        var package = await CreateStagedPackage();
        await _service.SetTourStage(TourId(package, 3), "Фінал");

        await _service.MoveTour(package.Id, TourId(package, 2), TourId(package, 4));
        await _service.MoveTour(package.Id, TourId(package, 3), null);

        (await Layout(package)).Should().Be("3[Етап 1] 1 4[Фінал] 2");
    }

    [Theory]
    [InlineData(1, "2[Етап 1] 3[Етап 2] 4")]
    [InlineData(2, "1[Етап 1] 3[Етап 2] 4")]
    [InlineData(3, "1[Етап 1] 2 4[Етап 2]")]
    public async Task DeleteTour_HandsTheStageToItsNextTheme(int deleted, string expected)
    {
        var package = await CreateStagedPackage();

        (await _service.DeleteTour(TourId(package, deleted))).Success.Should().BeTrue();

        (await Layout(package)).Should().Be(expected);
    }

    [Fact]
    public async Task DeleteTour_TheOnlyThemeOfItsStage_LeavesTheNextStageAlone()
    {
        var package = await CreateStagedPackage();
        await _service.SetTourStage(TourId(package, 2), "Півфінал");

        await _service.DeleteTour(TourId(package, 2));

        (await Layout(package)).Should().Be("1[Етап 1] 3[Етап 2] 4");
    }

    [Fact]
    public async Task SetTourStage_NormalizesTheName_AndEmptyClearsIt()
    {
        var package = await CreateStagedPackage();

        await _service.SetTourStage(TourId(package, 2), "  Коло   2 ");
        (await Layout(package)).Should().Be("1[Етап 1] 2[Коло 2] 3[Етап 2] 4");

        await _service.SetTourStage(TourId(package, 2), "  ");
        await _service.SetTourStage(TourId(package, 3), null);
        (await Layout(package)).Should().Be("1[Етап 1] 2 3 4");
    }

    [Fact]
    public async Task SetTourStage_ForAWwwTour_OrTooLong_IsRefused()
    {
        var www = await CreatePackage(tourCount: 1);
        var package = await CreateStagedPackage();

        (await _service.SetTourStage(TourId(www, 1), "Етап 1")).Success.Should().BeFalse();
        (await _service.SetTourStage(TourId(package, 2), new string('е', 101))).Success.Should().BeFalse();
        (await _service.SetTourStage(99999, "Етап 1")).Success.Should().BeFalse();

        (await Layout(www)).Should().Be("1");
        (await Layout(package)).Should().Be("1[Етап 1] 2 3[Етап 2] 4");
        (await _service.SetTourStage(TourId(package, 2), new string('е', 100))).Success.Should().BeTrue();
    }

    #endregion

    #region Tour Creation Tests

    [Fact]
    public async Task CreateTour_EmptyPackage_CreatesFirstTour()
    {
        // Arrange
        var package = await CreatePackage();

        // Act
        var result = await _service.CreateTour(package.Id);

        // Assert
        result.Success.Should().BeTrue();
        result.Entity.Should().NotBeNull();
        result.Entity!.Number.Should().Be("1");
        result.Entity.OrderIndex.Should().Be(0);
        result.Entity.Type.Should().Be(TourType.Regular);
    }

    [Fact]
    public async Task CreateTour_ExistingTours_AppendsToEnd()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2);

        // Act
        var result = await _service.CreateTour(package.Id);

        // Assert
        result.Success.Should().BeTrue();
        result.Entity.Should().NotBeNull();
        result.Entity!.Number.Should().Be("3");
        result.Entity.OrderIndex.Should().Be(2);
    }

    [Fact]
    public async Task CreateTour_WithWarmupTour_CountsOnlyMainTours()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2);
        var firstTourId = package.Tours.First(t => t.OrderIndex == 0).Id;
        await _service.SetTourType(firstTourId, TourType.Warmup);

        // Act
        var result = await _service.CreateTour(package.Id);

        // Assert
        result.Success.Should().BeTrue();
        result.Entity!.Number.Should().Be("2"); // Only 1 main tour exists, so new is #2
    }

    #endregion

    #region Tour Deletion Tests

    [Fact]
    public async Task DeleteTour_WithQuestions_UpdatesPackageTotalQuestions()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2, questionsPerTour: 5);
        var tourToDelete = package.Tours.First();

        // Act
        var result = await _service.DeleteTour(tourToDelete.Id);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        reloaded.Tours.Should().HaveCount(1);
        reloaded.TotalQuestions.Should().Be(5); // 10 - 5 = 5
    }

    [Fact]
    public async Task DeleteTour_RenumbersSurvivingTour()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2, questionsPerTour: 3);
        var firstTour = package.Tours.First(t => t.OrderIndex == 0);

        // Act - Delete first tour
        var result = await _service.DeleteTour(firstTour.Id);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var survivingTour = reloaded.Tours.Single();

        survivingTour.Number.Should().Be("1");
        survivingTour.Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().BeEquivalentTo(["1", "2", "3"]);
    }

    #endregion

    #region Warmup Tour Tests

    [Fact]
    public async Task SetWarmup_True_MovesTourToFirstPosition()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 3);
        var lastTour = package.Tours.First(t => t.OrderIndex == 2);

        // Act
        var result = await _service.SetTourType(lastTour.Id, TourType.Warmup);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var warmupTour = reloaded.Tours.First(t => t.IsWarmup);

        warmupTour.Id.Should().Be(lastTour.Id);
        warmupTour.OrderIndex.Should().Be(0);
        warmupTour.Number.Should().Be("0");
    }

    [Fact]
    public async Task SetWarmup_WithQuestions_WarmupQuestionsNumberedFrom1()
    {
        // Arrange - Package with 1 tour with 31 questions
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 31);

        // Add a second tour and set it as warmup
        var createResult = await _service.CreateTour(package.Id);
        var newTourId = createResult.Entity!.Id;

        // Add a question to the new tour
        await _service.CreateQuestion(newTourId);

        // Act - Set new tour as warmup
        var result = await _service.SetTourType(newTourId, TourType.Warmup);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var warmupTour = reloaded.Tours.First(t => t.IsWarmup);
        var mainTour = reloaded.Tours.First(t => !t.IsWarmup);

        // Warmup question should be numbered 1
        warmupTour.Questions.Single().Number.Should().Be("1");

        // Main tour questions should still be 1-31
        mainTour.Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().BeEquivalentTo(
                Enumerable.Range(1, 31).Select(i => i.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task SetWarmup_False_UnsetsWarmupAndRenumbers()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2, questionsPerTour: 2);
        var firstTour = package.Tours.First(t => t.OrderIndex == 0);
        await _service.SetTourType(firstTour.Id, TourType.Warmup);

        // Act
        var result = await _service.SetTourType(firstTour.Id, TourType.Regular);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        reloaded.Tours.Should().NotContain(t => t.IsWarmup);

        // All tours should have number "1" and "2"
        reloaded.Tours.OrderBy(t => t.OrderIndex)
            .Select(t => t.Number)
            .Should().BeEquivalentTo(["1", "2"]);
    }

    [Fact]
    public async Task SetWarmup_OnDifferentTour_UnsetsExistingWarmup()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 3);
        var tour1 = package.Tours.First(t => t.OrderIndex == 0);
        var tour3 = package.Tours.First(t => t.OrderIndex == 2);

        await _service.SetTourType(tour1.Id, TourType.Warmup);

        // Act - Set tour3 as warmup
        var result = await _service.SetTourType(tour3.Id, TourType.Warmup);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var warmupTours = reloaded.Tours.Where(t => t.IsWarmup).ToList();

        warmupTours.Should().HaveCount(1);
        warmupTours.Single().Id.Should().Be(tour3.Id);
    }

    #endregion

    #region Question Creation Tests

    [Fact]
    public async Task CreateQuestion_EmptyTour_CreatesQuestionWithNumber1()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1);
        var tour = package.Tours.First();

        // Act
        var result = await _service.CreateQuestion(tour.Id);

        // Assert
        result.Success.Should().BeTrue();
        result.Entity.Should().NotBeNull();
        result.Entity!.Number.Should().Be("1");
        result.Entity.OrderIndex.Should().Be(0);
    }

    [Fact]
    public async Task CreateQuestion_ExistingQuestions_AppendsWithCorrectNumber()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 5);
        var tour = package.Tours.First();

        // Act
        var result = await _service.CreateQuestion(tour.Id);

        // Assert
        result.Success.Should().BeTrue();
        result.Entity!.Number.Should().Be("6");
        result.Entity.OrderIndex.Should().Be(5);
    }

    [Fact]
    public async Task CreateQuestion_InWarmupTour_NumbersFrom1Independently()
    {
        // Arrange - Create package with main tour having 10 questions
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 10);

        // Add warmup tour
        var warmupResult = await _service.CreateTour(package.Id);
        await _service.SetTourType(warmupResult.Entity!.Id, TourType.Warmup);

        // Act - Add question to warmup tour
        var result = await _service.CreateQuestion(warmupResult.Entity.Id);

        // Assert
        result.Success.Should().BeTrue();
        result.Entity!.Number.Should().Be("1"); // Not 11!
    }

    [Fact]
    public async Task CreateQuestion_InSecondTour_GlobalNumbering()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2, questionsPerTour: 5);
        var secondTour = package.Tours.First(t => t.OrderIndex == 1);

        // Act
        var result = await _service.CreateQuestion(secondTour.Id);

        // Assert
        result.Success.Should().BeTrue();
        result.Entity!.Number.Should().Be("11"); // 10 existing + 1
    }

    [Fact]
    public async Task CreateQuestion_InBlock_SetsBlockId()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1);
        var tour = package.Tours.First();

        using var context = _dbFactory.CreateDbContext();
        var block = new Block
        {
            TourId = tour.Id,
            Name = "Block 1",
            OrderIndex = 0
        };
        context.Blocks.Add(block);
        await context.SaveChangesAsync();

        // Act
        var result = await _service.CreateQuestion(tour.Id, block.Id);

        // Assert
        result.Success.Should().BeTrue();
        result.Entity!.BlockId.Should().Be(block.Id);
    }

    [Fact]
    public async Task CreateQuestion_UpdatesPackageTotalQuestions()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 5);
        var tour = package.Tours.First();

        // Act
        await _service.CreateQuestion(tour.Id);

        // Assert
        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        reloaded.TotalQuestions.Should().Be(6);
    }

    #endregion

    #region Question Deletion Tests

    [Fact]
    public async Task DeleteQuestion_UpdatesPackageTotalQuestions()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 5);
        var question = package.Tours.First().Questions.First();

        // Act
        var result = await _service.DeleteQuestion(question.Id);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        reloaded.TotalQuestions.Should().Be(4);
    }

    [Fact]
    public async Task DeleteQuestion_RenumbersRemainingQuestions()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 5);
        var firstQuestion = package.Tours.First().Questions.First(q => q.OrderIndex == 0);

        // Act
        var result = await _service.DeleteQuestion(firstQuestion.Id);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var tour = reloaded.Tours.First();

        tour.Questions.Should().HaveCount(4);
        tour.Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().BeEquivalentTo(["1", "2", "3", "4"]);
    }

    #endregion

    #region Question Moving Tests

    [Fact]
    public async Task MoveQuestion_WithinSameTour_ReordersCorrectly()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 5);
        var tour = package.Tours.First();
        var questionToMove = tour.Questions.First(q => q.OrderIndex == 0);

        // Act - Move first question to position 3 (0-indexed)
        var result = await _service.MoveQuestion(
            questionToMove.Id, tour.Id, tour.Id, 3);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var reorderedQuestions = reloaded.Tours.First().Questions.OrderBy(q => q.OrderIndex).ToList();

        // Original Q1 should now be at position 3
        reorderedQuestions[3].Id.Should().Be(questionToMove.Id);
    }

    [Fact]
    public async Task MoveQuestion_BetweenTours_UpdatesTourIdAndReorders()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2, questionsPerTour: 3);
        var tour1 = package.Tours.First(t => t.OrderIndex == 0);
        var tour2 = package.Tours.First(t => t.OrderIndex == 1);
        var questionToMove = tour1.Questions.First(q => q.OrderIndex == 0);

        // Act - Move first question from tour1 to tour2 at position 0
        var result = await _service.MoveQuestion(
            questionToMove.Id, tour1.Id, tour2.Id, 0);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var reloadedTour1 = reloaded.Tours.First(t => t.Id == tour1.Id);
        var reloadedTour2 = reloaded.Tours.First(t => t.Id == tour2.Id);

        reloadedTour1.Questions.Should().HaveCount(2);
        reloadedTour2.Questions.Should().HaveCount(4);
        reloadedTour2.Questions.Should().Contain(q => q.Id == questionToMove.Id);
    }

    [Fact]
    public async Task MoveQuestion_BetweenTours_RenumbersCorrectly()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2, questionsPerTour: 3);
        var tour1 = package.Tours.First(t => t.OrderIndex == 0);
        var tour2 = package.Tours.First(t => t.OrderIndex == 1);
        var questionToMove = tour1.Questions.First(q => q.OrderIndex == 0);

        // Act - Move first question from tour1 to beginning of tour2
        var result = await _service.MoveQuestion(
            questionToMove.Id, tour1.Id, tour2.Id, 0);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var reloadedTour1 = reloaded.Tours.First(t => t.Id == tour1.Id);
        var reloadedTour2 = reloaded.Tours.First(t => t.Id == tour2.Id);

        // Tour 1: now has 2 questions, numbered 1-2
        reloadedTour1.Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().BeEquivalentTo(["1", "2"]);

        // Tour 2: now has 4 questions, numbered 3-6
        reloadedTour2.Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().BeEquivalentTo(["3", "4", "5", "6"]);
    }

    [Fact]
    public async Task MoveQuestion_ToWarmupTour_NumbersIndependently()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2, questionsPerTour: 3);
        var mainTour = package.Tours.First(t => t.OrderIndex == 0);
        var warmupTour = package.Tours.First(t => t.OrderIndex == 1);
        await _service.SetTourType(warmupTour.Id, TourType.Warmup);

        // Reload to get updated warmup tour
        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        mainTour = reloaded.Tours.First(t => !t.IsWarmup);
        warmupTour = reloaded.Tours.First(t => t.IsWarmup);

        var questionToMove = mainTour.Questions.First(q => q.OrderIndex == 0);

        // Act - Move question from main tour to warmup
        var result = await _service.MoveQuestion(
            questionToMove.Id, mainTour.Id, warmupTour.Id, 0);

        // Assert
        result.Success.Should().BeTrue();

        reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var reloadedWarmup = reloaded.Tours.First(t => t.IsWarmup);
        var reloadedMain = reloaded.Tours.First(t => !t.IsWarmup);

        // Warmup now has 4 questions, numbered 1-4
        reloadedWarmup.Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().BeEquivalentTo(["1", "2", "3", "4"]);

        // Main tour has 2 questions, numbered 1-2
        reloadedMain.Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().BeEquivalentTo(["1", "2"]);
    }

    #endregion

    #region Question Reordering Tests

    [Fact]
    public async Task ReorderQuestions_WithinSingleTour_ReordersCorrectly()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 3);
        var tour = package.Tours.First();
        var questions = tour.Questions.OrderBy(q => q.OrderIndex).ToList();

        // Reverse the order
        var newOrder = questions
            .Reverse<Question>()
            .Select(q => new PackageManagementService.QuestionOrderItem(q.Id, null))
            .ToList();

        // Act
        var result = await _service.ReorderQuestions(package.Id, tour.Id, newOrder);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var reorderedQuestions = reloaded.Tours.First().Questions.OrderBy(q => q.OrderIndex).ToList();

        reorderedQuestions[0].Id.Should().Be(questions[2].Id);
        reorderedQuestions[1].Id.Should().Be(questions[1].Id);
        reorderedQuestions[2].Id.Should().Be(questions[0].Id);
    }

    [Fact]
    public async Task ReorderQuestions_MoveBetweenTours_TransfersCorrectly()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2, questionsPerTour: 2);
        var tour1 = package.Tours.First(t => t.OrderIndex == 0);
        var tour2 = package.Tours.First(t => t.OrderIndex == 1);

        var q1 = tour1.Questions.First(q => q.OrderIndex == 0);
        var q2 = tour1.Questions.First(q => q.OrderIndex == 1);
        var q3 = tour2.Questions.First(q => q.OrderIndex == 0);
        var q4 = tour2.Questions.First(q => q.OrderIndex == 1);

        // Move q1 to tour2, keeping q3 and q4 in tour2
        var tour2Order = new List<PackageManagementService.QuestionOrderItem>
        {
            new(q1.Id, null),
            new(q3.Id, null),
            new(q4.Id, null)
        };

        var tour1Order = new List<PackageManagementService.QuestionOrderItem>
        {
            new(q2.Id, null)
        };

        // Act
        var result = await _service.ReorderQuestions(
            package.Id, tour2.Id, tour2Order, tour1.Id, tour1Order);

        // Assert
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var reloadedTour1 = reloaded.Tours.First(t => t.Id == tour1.Id);
        var reloadedTour2 = reloaded.Tours.First(t => t.Id == tour2.Id);

        reloadedTour1.Questions.Should().HaveCount(1);
        reloadedTour2.Questions.Should().HaveCount(3);
        reloadedTour2.Questions.Should().Contain(q => q.Id == q1.Id);
    }

    #endregion

    #region Block Reordering Tests

    [Fact]
    public async Task ReorderBlocks_ReverseOrder_UpdatesOrderIndices()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1);
        var tour = package.Tours.First();

        using var context = _dbFactory.CreateDbContext();
        var block1 = new Block { TourId = tour.Id, Name = "Block 1", OrderIndex = 0 };
        var block2 = new Block { TourId = tour.Id, Name = "Block 2", OrderIndex = 1 };
        var block3 = new Block { TourId = tour.Id, Name = "Block 3", OrderIndex = 2 };
        context.Blocks.AddRange(block1, block2, block3);
        await context.SaveChangesAsync();

        var reversedBlockIds = new[] { block3.Id, block2.Id, block1.Id };

        // Act
        var result = await _service.ReorderBlocks(tour.Id, reversedBlockIds);

        // Assert
        result.Success.Should().BeTrue();

        using var verifyContext = _dbFactory.CreateDbContext();
        var reorderedBlocks = await verifyContext.Blocks
            .Where(b => b.TourId == tour.Id)
            .OrderBy(b => b.OrderIndex)
            .ToListAsync();

        reorderedBlocks[0].Id.Should().Be(block3.Id);
        reorderedBlocks[1].Id.Should().Be(block2.Id);
        reorderedBlocks[2].Id.Should().Be(block1.Id);
    }

    #endregion

    #region Edge Cases

    [Fact]
    public async Task CreateQuestion_InvalidTourId_ReturnsFail()
    {
        // Act
        var result = await _service.CreateQuestion(99999);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Tour not found");
    }

    [Fact]
    public async Task DeleteQuestion_InvalidQuestionId_ReturnsFail()
    {
        // Act
        var result = await _service.DeleteQuestion(99999);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Question not found");
    }

    [Fact]
    public async Task MoveQuestion_InvalidQuestionId_ReturnsFail()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1);
        var tour = package.Tours.First();

        // Act
        var result = await _service.MoveQuestion(99999, tour.Id, tour.Id, 0);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Question not found");
    }

    [Fact]
    public async Task SetWarmup_InvalidTourId_ReturnsFail()
    {
        // Act
        var result = await _service.SetTourType(99999, TourType.Warmup);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Tour not found");
    }

    #endregion

    #region Regression Tests for Original Defect

    [Fact]
    public async Task Scenario_ImportPackageThenAddWarmupTour_QuestionsNumberedCorrectly()
    {
        // This is the exact scenario from the original bug report:
        // 1. Import package with 1 tour containing 31 questions
        // 2. Add new tour, drag to first position
        // 3. Add question and mark as warmup
        // Expected: warmup question = 1, main tour questions = 1-31

        // Arrange - Step 1: Create package simulating import
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 31);

        // Step 2: Add new tour
        var newTourResult = await _service.CreateTour(package.Id);
        var newTourId = newTourResult.Entity!.Id;

        // Step 3: Drag to first position
        await _service.MoveTour(package.Id, newTourId, null);

        // Step 4: Add question to new tour
        var questionResult = await _service.CreateQuestion(newTourId);

        // Step 5: Mark as warmup
        await _service.SetTourType(newTourId, TourType.Warmup);

        // Assert
        var final = await GetPackageWithToursAndQuestions(package.Id);
        var warmupTour = final.Tours.First(t => t.IsWarmup);
        var mainTour = final.Tours.First(t => !t.IsWarmup);

        // Warmup question should be 1
        warmupTour.Questions.Single().Number.Should().Be("1");

        // Main tour questions should be 1-31
        mainTour.Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().BeEquivalentTo(
                Enumerable.Range(1, 31).Select(i => i.ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task Scenario_AddTourWithQuestionsThenDragFirst_QuestionsRenumbered()
    {
        // Scenario:
        // 1. Package has 1 tour with 12 questions (1-12)
        // 2. Add new tour, add 3 questions
        // 3. Drag new tour to first position
        // Expected: new tour questions = 1-3, original tour = 4-15

        // Arrange - Step 1
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 12);

        // Step 2: Add new tour with 3 questions
        var newTourResult = await _service.CreateTour(package.Id);
        var newTourId = newTourResult.Entity!.Id;
        await _service.CreateQuestion(newTourId);
        await _service.CreateQuestion(newTourId);
        await _service.CreateQuestion(newTourId);

        // Step 3: Drag to first position
        await _service.MoveTour(package.Id, newTourId, null);

        // Assert
        var final = await GetPackageWithToursAndQuestions(package.Id);
        var firstTour = final.Tours.OrderBy(t => t.OrderIndex).First();
        var secondTour = final.Tours.OrderBy(t => t.OrderIndex).Last();

        // First tour (new) should have questions 1-3
        firstTour.Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().BeEquivalentTo(["1", "2", "3"]);

        // Second tour (original) should have questions 4-15
        secondTour.Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().BeEquivalentTo(
                Enumerable.Range(4, 12).Select(i => i.ToString(CultureInfo.InvariantCulture)));
    }

    #endregion

    #region Split Tour Into Blocks Tests

    [Fact]
    public async Task SplitTourIntoBlocks_EvenQuestionCount_SplitsEvenly()
    {
        // Arrange - 6 questions split into 2 blocks → 3 + 3
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 6);
        var tour = package.Tours.First();

        // Act
        var result = await _service.SplitTourIntoBlocks(tour.Id);

        // Assert
        result.Success.Should().BeTrue();
        result.Entity.Should().HaveCount(2);

        using var context = _dbFactory.CreateDbContext();
        var blocks = await context.Blocks
            .Where(b => b.TourId == tour.Id)
            .OrderBy(b => b.OrderIndex)
            .ToListAsync();

        blocks.Should().HaveCount(2);
        blocks[0].OrderIndex.Should().Be(0);
        blocks[1].OrderIndex.Should().Be(1);

        var block1Questions = await context.Questions
            .Where(q => q.BlockId == blocks[0].Id)
            .OrderBy(q => q.OrderIndex)
            .ToListAsync();

        var block2Questions = await context.Questions
            .Where(q => q.BlockId == blocks[1].Id)
            .OrderBy(q => q.OrderIndex)
            .ToListAsync();

        block1Questions.Should().HaveCount(3);
        block2Questions.Should().HaveCount(3);
    }

    [Fact]
    public async Task SplitTourIntoBlocks_OddQuestionCount_FirstBlockGetsMore()
    {
        // Arrange - 7 questions split into 2 blocks → 4 + 3
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 7);
        var tour = package.Tours.First();

        // Act
        var result = await _service.SplitTourIntoBlocks(tour.Id);

        // Assert
        result.Success.Should().BeTrue();

        using var context = _dbFactory.CreateDbContext();
        var blocks = await context.Blocks
            .Where(b => b.TourId == tour.Id)
            .OrderBy(b => b.OrderIndex)
            .ToListAsync();

        var block1Questions = await context.Questions
            .Where(q => q.BlockId == blocks[0].Id)
            .ToListAsync();
        var block2Questions = await context.Questions
            .Where(q => q.BlockId == blocks[1].Id)
            .ToListAsync();

        block1Questions.Should().HaveCount(4);
        block2Questions.Should().HaveCount(3);
    }

    [Fact]
    public async Task SplitTourIntoBlocks_NoQuestions_CreatesTwoEmptyBlocks()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 0);
        var tour = package.Tours.First();

        // Act
        var result = await _service.SplitTourIntoBlocks(tour.Id);

        // Assert
        result.Success.Should().BeTrue();
        result.Entity.Should().HaveCount(2);

        using var context = _dbFactory.CreateDbContext();
        var blocks = await context.Blocks
            .Where(b => b.TourId == tour.Id)
            .ToListAsync();

        blocks.Should().HaveCount(2);

        var questions = await context.Questions
            .Where(q => q.TourId == tour.Id)
            .ToListAsync();
        questions.Should().BeEmpty();
    }

    [Fact]
    public async Task SplitTourIntoBlocks_SingleQuestion_GoesToFirstBlock()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 1);
        var tour = package.Tours.First();

        // Act
        var result = await _service.SplitTourIntoBlocks(tour.Id);

        // Assert
        result.Success.Should().BeTrue();

        using var context = _dbFactory.CreateDbContext();
        var blocks = await context.Blocks
            .Where(b => b.TourId == tour.Id)
            .OrderBy(b => b.OrderIndex)
            .ToListAsync();

        var block1Questions = await context.Questions
            .Where(q => q.BlockId == blocks[0].Id)
            .ToListAsync();
        var block2Questions = await context.Questions
            .Where(q => q.BlockId == blocks[1].Id)
            .ToListAsync();

        block1Questions.Should().HaveCount(1);
        block2Questions.Should().BeEmpty();
    }

    [Fact]
    public async Task SplitTourIntoBlocks_PreservesQuestionOrder()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 6);
        var tour = package.Tours.First();
        var originalTexts = tour.Questions.OrderBy(q => q.OrderIndex).Select(q => q.Text).ToList();

        // Act
        var result = await _service.SplitTourIntoBlocks(tour.Id);

        // Assert
        result.Success.Should().BeTrue();

        using var context = _dbFactory.CreateDbContext();
        var blocks = await context.Blocks
            .Where(b => b.TourId == tour.Id)
            .OrderBy(b => b.OrderIndex)
            .ToListAsync();

        var block1Questions = await context.Questions
            .Where(q => q.BlockId == blocks[0].Id)
            .OrderBy(q => q.OrderIndex)
            .Select(q => q.Text)
            .ToListAsync();
        var block2Questions = await context.Questions
            .Where(q => q.BlockId == blocks[1].Id)
            .OrderBy(q => q.OrderIndex)
            .Select(q => q.Text)
            .ToListAsync();

        // First 3 questions should be in block 1, next 3 in block 2
        block1Questions.Should().BeEquivalentTo(originalTexts.Take(3), o => o.WithStrictOrdering());
        block2Questions.Should().BeEquivalentTo(originalTexts.Skip(3), o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task SplitTourIntoBlocks_QuestionsGetZeroBasedOrderIndex()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 4);
        var tour = package.Tours.First();

        // Act
        var result = await _service.SplitTourIntoBlocks(tour.Id);

        // Assert
        result.Success.Should().BeTrue();

        using var context = _dbFactory.CreateDbContext();
        var blocks = await context.Blocks
            .Where(b => b.TourId == tour.Id)
            .OrderBy(b => b.OrderIndex)
            .ToListAsync();

        var block1Indices = await context.Questions
            .Where(q => q.BlockId == blocks[0].Id)
            .OrderBy(q => q.OrderIndex)
            .Select(q => q.OrderIndex)
            .ToListAsync();
        var block2Indices = await context.Questions
            .Where(q => q.BlockId == blocks[1].Id)
            .OrderBy(q => q.OrderIndex)
            .Select(q => q.OrderIndex)
            .ToListAsync();

        // Each block's questions should have 0-based OrderIndex
        block1Indices.Should().BeEquivalentTo([0, 1], o => o.WithStrictOrdering());
        block2Indices.Should().BeEquivalentTo([0, 1], o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task SplitTourIntoBlocks_TourAlreadyHasBlocks_ReturnsFail()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1);
        var tour = package.Tours.First();

        using (var context = _dbFactory.CreateDbContext())
        {
            context.Blocks.Add(new Block { TourId = tour.Id, OrderIndex = 0 });
            await context.SaveChangesAsync();
        }

        // Act
        var result = await _service.SplitTourIntoBlocks(tour.Id);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Tour already has blocks");
    }

    [Fact]
    public async Task SplitTourIntoBlocks_InvalidTourId_ReturnsFail()
    {
        // Act
        var result = await _service.SplitTourIntoBlocks(99999);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Tour not found");
    }

    #endregion

    #region Shvager (Своя гра) Guard Tests

    [Fact]
    public async Task SplitTourIntoBlocks_ShvagerPackage_ReturnsFail()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 5, type: PackageType.Shvager);
        var theme = package.Tours.First();

        // Act
        var result = await _service.SplitTourIntoBlocks(theme.Id);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not supported");

        using var context = _dbFactory.CreateDbContext();
        (await context.Blocks.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SetTourType_ShvagerPackage_NonRegularType_ReturnsFail()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 2, questionsPerTour: 5, type: PackageType.Shvager);
        var theme = package.Tours.First();

        // Act
        var result = await _service.SetTourType(theme.Id, TourType.Warmup);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not supported");

        using var context = _dbFactory.CreateDbContext();
        var reloaded = await context.Tours.FindAsync(theme.Id);
        reloaded!.Type.Should().Be(TourType.Regular);
    }

    [Fact]
    public async Task SetTourType_ShvagerPackage_RegularType_Succeeds()
    {
        // Setting Regular on a Shvager theme is a no-op but must not fail
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 5, type: PackageType.Shvager);
        var theme = package.Tours.First();

        // Act
        var result = await _service.SetTourType(theme.Id, TourType.Regular);

        // Assert
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task CreateQuestion_ShvagerPackage_AssignsValueByPosition()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 2, type: PackageType.Shvager);
        var theme = package.Tours.First();

        // Act - add a third question
        var result = await _service.CreateQuestion(theme.Id);

        // Assert - renumbering assigns the value 30 (position 3)
        result.Success.Should().BeTrue();
        result.Entity!.Number.Should().Be("30");
    }

    [Fact]
    public async Task DeleteTour_ShvagerPackage_RenumbersSurvivingThemes()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 3, questionsPerTour: 5, type: PackageType.Shvager);
        var firstTheme = package.Tours.First(t => t.OrderIndex == 0);

        // Act - delete the first theme
        var result = await _service.DeleteTour(firstTheme.Id);

        // Assert - surviving themes become 1 and 2, values stay 10..50
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        var survivingThemes = reloaded.Tours.OrderBy(t => t.OrderIndex).ToList();

        survivingThemes.Select(t => t.OrderIndex).Should().Equal(0, 1);
        survivingThemes.Select(t => t.Number).Should().Equal("1", "2");

        foreach (var theme in survivingThemes)
        {
            theme.Questions.OrderBy(q => q.OrderIndex)
                .Select(q => q.Number)
                .Should().Equal("10", "20", "30", "40", "50");
        }
    }

    [Fact]
    public async Task DeleteQuestion_ShvagerPackage_RenumbersSurvivingValues()
    {
        // Arrange
        var package = await CreatePackage(tourCount: 1, questionsPerTour: 5, type: PackageType.Shvager);
        var theme = package.Tours.First();
        var secondQuestion = theme.Questions.First(q => q.OrderIndex == 1);

        // Act - delete the 20-point question
        var result = await _service.DeleteQuestion(secondQuestion.Id);

        // Assert - the remaining four collapse to 10..40
        result.Success.Should().BeTrue();

        var reloaded = await GetPackageWithToursAndQuestions(package.Id);
        reloaded.Tours.Single().Questions.OrderBy(q => q.OrderIndex)
            .Select(q => q.Number)
            .Should().Equal("10", "20", "30", "40");
    }

    #endregion
}
