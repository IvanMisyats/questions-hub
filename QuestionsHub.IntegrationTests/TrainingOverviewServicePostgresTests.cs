using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Training;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The list of packages a user has trained on: order, scores, whether there are results to compare with, paging.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class TrainingOverviewServicePostgresTests
{
    private readonly PostgresContexts _dbFactory;
    private readonly MutableTimeProvider _clock = new(new DateTimeOffset(2026, 12, 15, 20, 0, 0, TimeSpan.Zero));
    private readonly TrainingService _training;
    private readonly TrainingOverviewService _overview;

    public TrainingOverviewServicePostgresTests(PostgresFixture database)
    {
        _dbFactory = database.EmptyDatabase();
        _training = new TrainingService(_dbFactory, _clock);
        _overview = new TrainingOverviewService(_dbFactory);
    }

    [SkippableFact]
    public async Task Page_MostRecentlyPlayedFirst_WithScores_OnlyTheUsersOwn()
    {
        var user = await CreateUser();
        var other = await CreateUser();
        var (older, olderQuestions) = await CreatePackage("Старший", PackageType.Www, "1", "2");
        var (newer, newerQuestions) = await CreatePackage("Новіший", PackageType.Shvager, "10", "20");
        var (othersOnly, othersQuestions) = await CreatePackage("Чужий", PackageType.Www, "1");

        await _training.Lock(user, olderQuestions[0], ["відповідь"], TrainingTimer.Regular, false);
        _clock.Advance(TimeSpan.FromHours(1));
        await _training.Lock(user, newerQuestions[0], ["відповідь"], TrainingTimer.Shvager, pressed: true);
        await _training.Lock(user, newerQuestions[1], ["не те"], TrainingTimer.Shvager, pressed: true);
        await _training.Lock(other, othersQuestions[0], ["x"], TrainingTimer.Regular, false);

        var page = await _overview.GetPage(user, 1);

        page.TotalCount.Should().Be(2);
        page.Items.Select(i => i.PackageId).Should().Equal(newer, older);
        page.Items[0].Score.Should().Be(new TrainingScore(Total: 2, Played: 2, Taken: 1, PlusPoints: 10, Minuses: 1, MinusPoints: 20));
        page.Items[0].Comparison.Should().BeNull("Своя гра compares with statistics only");
        page.Items[0].HasResults.Should().BeFalse();
        page.Items[1].Score.Played.Should().Be(1);
        page.Items[1].Score.Taken.Should().Be(1);
        page.Items[1].LastPlayedAt.Should().Be(_clock.Now.UtcDateTime.AddHours(-1));
        page.Items.Should().NotContain(i => i.PackageId == othersOnly);
    }

    [SkippableFact]
    public async Task Page_Shvager_HasResults_OnlyWithALoadedSource()
    {
        var user = await CreateUser();
        var (loaded, loadedQuestions) = await CreatePackage("З результатами", PackageType.Shvager, "10");
        var (pending, pendingQuestions) = await CreatePackage("Не завантажено", PackageType.Shvager, "10");
        using (var context = _dbFactory.CreateDbContext())
        {
            context.ResultsSources.AddRange(
                new ResultsSource { PackageId = loaded, Platform = ResultsPlatform.GoogleSheets, Url = "https://docs.google.com/a", LoadedAt = DateTime.UtcNow, TeamsCount = 4 },
                new ResultsSource { PackageId = pending, Platform = ResultsPlatform.GoogleSheets, Url = "https://docs.google.com/b", TeamsCount = 0 });
            await context.SaveChangesAsync();
        }

        await _training.Lock(user, loadedQuestions[0], ["відповідь"], TrainingTimer.Shvager, pressed: true);
        await _training.Lock(user, pendingQuestions[0], ["відповідь"], TrainingTimer.Shvager, pressed: true);

        var items = (await _overview.GetPage(user, 1)).Items.ToDictionary(i => i.PackageId);

        items[loaded].HasResults.Should().BeTrue();
        items[pending].HasResults.Should().BeFalse();
    }

    [SkippableFact]
    public async Task Page_Paged_AndEmptyForSomeoneWhoCannotTrain()
    {
        var user = await CreateUser();
        for (var i = 0; i < TrainingOverviewService.PageSize + 2; i++)
        {
            var (_, questions) = await CreatePackage($"Пакет {i}", PackageType.Www, "1");
            await _training.Lock(user, questions[0], ["x"], TrainingTimer.Regular, false);
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        var first = await _overview.GetPage(user, 1);
        var second = await _overview.GetPage(user, 2);
        var beyond = await _overview.GetPage(user, 99);

        first.Items.Should().HaveCount(TrainingOverviewService.PageSize);
        second.Items.Should().HaveCount(2);
        second.TotalCount.Should().Be(TrainingOverviewService.PageSize + 2);
        beyond.Items.Select(i => i.PackageId).Should().Equal(second.Items.Select(i => i.PackageId), "a page past the end shows the last one");
        (await _overview.GetPage(user with { HasVerifiedEmail = false }, 1)).TotalCount.Should().Be(0);
    }

    private async Task<PackageAccessContext> CreateUser()
    {
        using var context = _dbFactory.CreateDbContext();
        var user = new ApplicationUser { FirstName = "І", LastName = "Т", UserName = Guid.NewGuid().ToString(), EmailConfirmed = true };
        context.Users.Add(user);
        await context.SaveChangesAsync();
        return new PackageAccessContext(IsAdmin: false, IsEditor: false, HasVerifiedEmail: true, UserId: user.Id);
    }

    private async Task<(int PackageId, List<int> QuestionIds)> CreatePackage(string title, PackageType type, params string[] numbers)
    {
        using var context = _dbFactory.CreateDbContext();
        var questions = numbers
            .Select((n, i) => new Question { Number = n, Text = "Текст", Answer = "відповідь", OrderIndex = i })
            .ToList();
        var package = new Package
        {
            Title = title,
            Type = type,
            Status = PackageStatus.Published,
            Tours = [new Tour { Number = "1", Questions = questions }]
        };
        context.Packages.Add(package);
        await context.SaveChangesAsync();
        return (package.Id, questions.Select(q => q.Id).ToList());
    }
}
