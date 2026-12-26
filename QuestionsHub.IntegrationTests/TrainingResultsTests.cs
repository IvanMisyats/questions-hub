using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Training;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The training comparison on the results page, and its privacy: the trainee's row, summary and chart marks are
/// shown to that user only — never to another user or an anonymous visitor.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class TrainingResultsTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    /// <summary>A published package with one loaded Rating source: two teams with per-question data.</summary>
    private static async Task<(Package Package, List<Question> Questions)> SeedWithResults(QuestionsHubAppFactory factory)
    {
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var questions = package.Tours.OrderBy(t => t.OrderIndex).SelectMany(t => t.Questions.OrderBy(q => q.OrderIndex)).ToList();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        string Json(params int[] outcomes) =>
            JsonSerializer.Serialize(questions.Select((q, i) => (q.Id, outcomes[i])).ToDictionary(x => x.Id, x => x.Item2));
        db.ResultsSources.Add(new ResultsSource
        {
            PackageId = package.Id,
            Platform = ResultsPlatform.Rating,
            Url = $"https://rating.chgk.info/tournament/{Random.Shared.Next(100_000, 999_999)}",
            LoadedAt = DateTime.UtcNow,
            TeamsCount = 2,
            StatsMapped = true,
            CreatedAt = DateTime.UtcNow,
            TeamResults =
            [
                new TeamResult { Name = "Команда Альфа", Points = 3, ResultsByQuestionJson = Json(1, 1, 1) },
                new TeamResult { Name = "Команда Бета", Points = 0, ResultsByQuestionJson = Json(0, 0, 0) }
            ]
        });
        await db.SaveChangesAsync();
        return (package, questions);
    }

    private static async Task<HttpClient> SignedIn(QuestionsHubAppFactory factory)
    {
        var user = await TestBrowser.CreateUser(factory, role: null);
        var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, user.Email, user.Password);
        return browser;
    }

    private static async Task Lock(HttpClient browser, int packageId, Question question, string answer)
    {
        var pageUrl = $"/package/{packageId}/training/{question.Id}";
        var token = await TestBrowser.GetAntiforgeryToken(browser, pageUrl);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["part"] = answer,
            ["timer"] = "Regular",
            ["__RequestVerificationToken"] = token
        });
        using var response = await browser.PostAsync($"{pageUrl}/answer", content);
        response.StatusCode.Should().Be(HttpStatusCode.SeeOther);
    }

    [SkippableFact]
    public async Task Trainee_SeesTheirRowSummaryAndMarks_OthersNever()
    {
        await using var factory = CreateFactory();
        var (package, questions) = await SeedWithResults(factory);
        var resultsUrl = $"/package/{package.Id}/results";

        using var trainee = await SignedIn(factory);
        await Lock(trainee, package.Id, questions[0], questions[0].Answer); // taken
        await Lock(trainee, package.Id, questions[1], "не те");             // missed

        using var response = await trainee.GetAsync(resultsUrl);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var own = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        own.Should().Contain(TrainingComparison.TraineeName);
        own.Should().Contain("Ваш результат тренування").And.Contain("Продовжити тренування");
        own.Should().Contain("За 2 зіграними вами запитаннями");
        own.Should().Contain("chart-training-mark taken").And.Contain("chart-training-mark missed");
        own.Should().MatchRegex(@"Взято <strong[^>]*>1</strong> з 2");

        // Another signed-in user and an anonymous visitor: the ordinary page, nothing of the trainee's
        using var other = await SignedIn(factory);
        using var anonymous = TestBrowser.Create(factory);
        foreach (var page in new[]
                 {
                     await TestBrowser.GetDecodedHtml(other, resultsUrl),
                     await TestBrowser.GetDecodedHtml(anonymous, resultsUrl)
                 })
        {
            page.Should().Contain("Команда Альфа", "the standings are public");
            page.Should().NotContain(TrainingComparison.TraineeName);
            page.Should().NotContain("Ваш результат тренування");
            page.Should().NotContain("chart-training-mark");
            page.Should().NotContain("standings-trainee");
        }
    }

    [SkippableFact]
    public async Task Trainee_CanHideTheirRow_AndTheOrdinaryTableComesBack()
    {
        await using var factory = CreateFactory();
        var (package, questions) = await SeedWithResults(factory);
        using var trainee = await SignedIn(factory);
        await Lock(trainee, package.Id, questions[0], questions[0].Answer);

        var hidden = await TestBrowser.GetDecodedHtml(trainee, $"/package/{package.Id}/results?mine=0");

        hidden.Should().NotContain(TrainingComparison.TraineeName);
        hidden.Should().Contain("Ваш результат тренування", "the summary stays");
        hidden.Should().Contain("Показати мене в таблиці");
    }

    [SkippableFact]
    public async Task MyTrainings_OnlyTheUsersOwn_OnlyVisiblePackages_WithThePlace()
    {
        await using var factory = CreateFactory();
        var (withResults, questions) = await SeedWithResults(factory);
        var later = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published, title: $"Пакет-приховано {Guid.NewGuid():N}");
        var othersOnly = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published, title: $"Пакет-чужий {Guid.NewGuid():N}");

        using var trainee = await SignedIn(factory);
        await Lock(trainee, withResults.Id, questions[0], questions[0].Answer);
        var laterQuestion = later.Tours.OrderBy(t => t.OrderIndex).First().Questions.OrderBy(q => q.OrderIndex).First();
        await Lock(trainee, later.Id, laterQuestion, "x");

        using var other = await SignedIn(factory);
        var othersQuestion = othersOnly.Tours.OrderBy(t => t.OrderIndex).First().Questions.OrderBy(q => q.OrderIndex).First();
        await Lock(other, othersOnly.Id, othersQuestion, "x");

        // The second package becomes a draft of someone else: the user can no longer see it
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            var package = db.Packages.Single(p => p.Id == later.Id);
            package.Status = PackageStatus.Draft;
            package.OwnerId = await TestData.AdminId(factory);
            await db.SaveChangesAsync();
        }

        using var response = await trainee.GetAsync("/training");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        page.Should().Contain($"href=\"/package/{withResults.Id}/training\"");
        page.Should().MatchRegex(@"місце <strong[^>]*>1–2</strong> з 3", "one of one taken ties with Альфа (1 of 1)");
        page.Should().NotContain($"/package/{later.Id}/training", "a package the user can no longer view is not listed");
        page.Should().NotContain($"/package/{othersOnly.Id}/training", "another user's training is theirs");
        page.Should().Contain("href=\"training\"", "the menu links «Мої тренування» for a signed-in user");

        var othersPage = await TestBrowser.GetDecodedHtml(other, "/training");
        othersPage.Should().Contain($"/package/{othersOnly.Id}/training").And.NotContain($"/package/{withResults.Id}/training");
    }

    [SkippableFact]
    public async Task MyTrainings_Anonymous_RedirectsToLogin_AndHasNoNavLink()
    {
        await using var factory = CreateFactory();
        using var browser = TestBrowser.Create(factory);

        using var response = await browser.GetAsync("/training");
        var home = await browser.GetStringAsync("/");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Contain("/Account/Login");
        home.Should().NotContain("href=\"training\"");
    }

    [SkippableFact]
    public async Task Finished_OrdinaryTableWithTheTraineeAtTheirPlace()
    {
        await using var factory = CreateFactory();
        var (package, questions) = await SeedWithResults(factory);
        using var trainee = await SignedIn(factory);
        await Lock(trainee, package.Id, questions[0], questions[0].Answer);
        await Lock(trainee, package.Id, questions[1], questions[1].Answer);
        await Lock(trainee, package.Id, questions[2], "ні");

        var page = await TestBrowser.GetDecodedHtml(trainee, $"/package/{package.Id}/results");

        page.Should().NotContain("Продовжити тренування").And.NotContain("зіграними вами запитаннями");
        page.Should().MatchRegex(@"місце <strong[^>]*>2</strong> з 3");
    }

    /// <summary>
    /// A published Своя гра package, one theme «Річки» (10…50, every answer «Дніпро»), and a loaded «Швагер-ліга» sheet:
    /// two battles of two players. Mean player score 20; over 10–30 only, 10.
    /// </summary>
    private static async Task<(Package Package, List<Question> Questions)> SeedShvagerWithResults(QuestionsHubAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var package = new Package
        {
            Title = $"Своя гра {Guid.NewGuid():N}", Type = PackageType.Shvager, Status = PackageStatus.Published, PackageEditors = [],
            Tours =
            [
                new Tour
                {
                    OrderIndex = 0, Number = "1", Title = "Річки",
                    Questions = Enumerable.Range(1, 5)
                        .Select(i => new Question { OrderIndex = i - 1, Number = (i * 10).ToString(CultureInfo.InvariantCulture), Text = $"Питання за {i * 10}", Answer = "Дніпро" })
                        .ToList()
                }
            ]
        };
        db.Packages.Add(package);
        await db.SaveChangesAsync();

        var questions = package.Tours[0].Questions.OrderBy(q => q.OrderIndex).ToList();
        string Json(params int[] outcomes) =>
            JsonSerializer.Serialize(questions.Select((q, i) => (q.Id, outcomes[i])).ToDictionary(x => x.Id, x => x.Item2));
        db.ResultsSources.Add(new ResultsSource
        {
            PackageId = package.Id,
            Platform = ResultsPlatform.GoogleSheets,
            Url = $"https://docs.google.com/spreadsheets/d/{Guid.NewGuid():N}/edit#gid=1",
            LoadedAt = DateTime.UtcNow,
            TeamsCount = 4,
            BattlesCount = 2,
            StatsMapped = true,
            CreatedAt = DateTime.UtcNow,
            TeamResults =
            [
                new TeamResult { Name = "Гравець Перший", BattleNumber = 1, Points = 30, ResultsByQuestionJson = Json(1, -1, 0, 1, 0) },
                new TeamResult { Name = "Гравець Другий", BattleNumber = 1, Points = 0, ResultsByQuestionJson = Json(0, 1, 1, 0, -1) },
                new TeamResult { Name = "Гравець Третій", BattleNumber = 2, Points = 40, ResultsByQuestionJson = Json(-1, 0, 0, 0, 1) },
                new TeamResult { Name = "Гравець Четвертий", BattleNumber = 2, Points = 10, ResultsByQuestionJson = Json(1, 0, 0, 0, 0) }
            ]
        });
        await db.SaveChangesAsync();
        return (package, questions);
    }

    /// <summary>
    /// A second loaded sheet of the package: one battle of two players over the first <paramref name="questions"/> only, played
    /// at other values than the package's, so the players' own points are no measure for the trainee.
    /// </summary>
    private static async Task AddShvagerSource(QuestionsHubAppFactory factory, int packageId, string title, params Question[] questions)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        string Json(int outcome) => JsonSerializer.Serialize(questions.ToDictionary(q => q.Id, _ => outcome));
        db.ResultsSources.Add(new ResultsSource
        {
            PackageId = packageId, Platform = ResultsPlatform.GoogleSheets, Title = title,
            Url = $"https://docs.google.com/spreadsheets/d/{Guid.NewGuid():N}/edit#gid=2",
            LoadedAt = DateTime.UtcNow, TeamsCount = 2, BattlesCount = 1, StatsMapped = true, CreatedAt = DateTime.UtcNow,
            TeamResults =
            [
                new TeamResult { Name = "Гравець Пʼятий", BattleNumber = 1, Points = 700, ResultsByQuestionJson = Json(1) },
                new TeamResult { Name = "Гравець Шостий", BattleNumber = 1, Points = 0, ResultsByQuestionJson = Json(0) }
            ]
        });
        await db.SaveChangesAsync();
    }

    private static async Task LockShvager(HttpClient browser, int packageId, Question question, string answer, bool pressed)
    {
        var pageUrl = $"/package/{packageId}/training/{question.Id}";
        var token = await TestBrowser.GetAntiforgeryToken(browser, pageUrl);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["part"] = answer,
            ["timer"] = "Shvager",
            ["pressed"] = pressed ? "true" : "false",
            ["__RequestVerificationToken"] = token
        });
        using var response = await browser.PostAsync($"{pageUrl}/answer", content);
        response.StatusCode.Should().Be(HttpStatusCode.SeeOther);
    }

    [SkippableFact]
    public async Task Shvager_TraineeSeesTheirMarksPointsAndTheMeanOverTheSameQuestions_OthersNever()
    {
        await using var factory = CreateFactory();
        var (package, questions) = await SeedShvagerWithResults(factory);
        var resultsUrl = $"/package/{package.Id}/results";

        using var trainee = await SignedIn(factory);
        await LockShvager(trainee, package.Id, questions[0], "Дніпро", pressed: true); // +10
        await LockShvager(trainee, package.Id, questions[1], "Дунай", pressed: true);  // −20
        await LockShvager(trainee, package.Id, questions[2], "Дніпро", pressed: false); // pass

        using var response = await trainee.GetAsync(resultsUrl);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var own = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        own.Should().Contain("Ваш результат тренування").And.Contain("Продовжити тренування").And.Contain("Табло без мене");
        own.Should().MatchRegex(@"разом <strong[^>]*>−10</strong>");
        // Players re-scored on 10–30 only: −10, 50, −10, 10 → 10 (over the whole package it would be 20)
        own.Should().MatchRegex(@"· середній результат гравця: <strong[^>]*>10</strong>");
        own.Should().Contain("Зіграно 3 з 5 запитань — середній результат гравця пораховано лише за ними.");
        own.Should().NotContain("спільним", "one source with every played question needs no line of its own");
        own.Should().Contain("board-mine plus\">+10<").And.Contain("board-mine minus\">−20<").And.Contain("board-mine pass\">пас<");
        own.Should().Contain("Ваші очки").And.MatchRegex(@"<strong[^>]*>−10</strong>\s*<span[^>]*><span[^>]*>за 3 з 5</span> · <span[^>]*>бій: 20</span>");
        own.Should().NotContain("Гравець", "player names never reach the page");

        // Another signed-in user and an anonymous visitor: the public statistics, nothing of the trainee's
        using var other = await SignedIn(factory);
        using var anonymous = TestBrowser.Create(factory);
        foreach (var page in new[]
                 {
                     await TestBrowser.GetDecodedHtml(other, resultsUrl),
                     await TestBrowser.GetDecodedHtml(anonymous, resultsUrl)
                 })
        {
            page.Should().Contain("середній результат гравця: <strong>20</strong>", "the statistics are public");
            page.Should().NotContain("Ваш результат тренування");
            page.Should().NotContain("board-mine");
            page.Should().NotContain("Ваші очки");
        }
    }

    [SkippableFact]
    public async Task Shvager_SeveralSources_ALinePerSourceOverTheCommonQuestions_OnlyForTheTrainee()
    {
        await using var factory = CreateFactory();
        var (package, questions) = await SeedShvagerWithResults(factory);
        await AddShvagerSource(factory, package.Id, "Ліга 2", questions[1], questions[3]);
        await AddShvagerSource(factory, package.Id, "Ліга 3", questions[4]);
        var resultsUrl = $"/package/{package.Id}/results";

        using var trainee = await SignedIn(factory);
        await LockShvager(trainee, package.Id, questions[0], "Дніпро", pressed: true); // +10
        await LockShvager(trainee, package.Id, questions[1], "Дунай", pressed: true);  // −20
        await LockShvager(trainee, package.Id, questions[2], "Дніпро", pressed: true); // +30

        var own = await TestBrowser.GetDecodedHtml(trainee, resultsUrl);

        own.Should().MatchRegex(@"разом <strong[^>]*>20</strong>").And.NotContain("· середній результат гравця:");
        // The first sheet has all three: the players' −10, 50, −10, 10 there → 10
        own.Should().MatchRegex(@"Google Таблиці — за 3 спільними запитаннями:\s*ви <strong[^>]*>20</strong>, гравець у середньому <strong[^>]*>10</strong>");
        // The second one only the question for 20: +20 and 0 at the package's value, not the sheet's 700
        own.Should().MatchRegex(@"Ліга 2 — за 1 спільним запитанням:\s*ви <strong[^>]*>−20</strong>, гравець у середньому <strong[^>]*>10</strong>");
        own.Should().NotContain("Ліга 3 — за", "the user hasn't played its question");
        own.Should().Contain("Зіграно 3 з 5 запитань.").And.NotContain("Гравець Пʼятий").And.NotContain("Гравець Перший");

        // The second sheet alone doesn't have every question they played: one line without its title
        int secondId;
        using (var scope = factory.Services.CreateScope())
            secondId = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().ResultsSources.Single(s => s.PackageId == package.Id && s.Title == "Ліга 2").Id;
        var second = await TestBrowser.GetDecodedHtml(trainee, $"{resultsUrl}?sources=selected&source={secondId}");
        second.Should().MatchRegex(@"За 1 спільним запитанням:\s*ви <strong[^>]*>−20</strong>, гравець у середньому <strong[^>]*>10</strong>");
        second.Should().NotContain("· середній результат гравця:", "the box compares over the common question only");

        // The first sheet and one without a common question: still a titled line, not the one-source form
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            var ids = db.ResultsSources.Where(s => s.PackageId == package.Id && s.Title != "Ліга 2").Select(s => s.Id).ToList();
            var firstAndThird = await TestBrowser.GetDecodedHtml(trainee, $"{resultsUrl}?sources=selected&source={ids[0]}&source={ids[1]}");
            firstAndThird.Should().Contain("Google Таблиці — за 3 спільними запитаннями:").And.NotContain("Ліга 3 — за")
                .And.NotContain("· середній результат гравця:");
        }

        using var other = await SignedIn(factory);
        using var anonymous = TestBrowser.Create(factory);
        foreach (var page in new[]
                 {
                     await TestBrowser.GetDecodedHtml(other, resultsUrl),
                     await TestBrowser.GetDecodedHtml(anonymous, resultsUrl)
                 })
        {
            page.Should().Contain("Ліга 2: боїв", "the statistics are public");
            page.Should().NotContain("спільним").And.NotContain("Ваш результат тренування").And.NotContain("board-mine").And.NotContain("Гравець");
        }
    }

    [SkippableFact]
    public async Task Shvager_Finished_ASheetWithOtherValues_SaysWhatIsCompared()
    {
        await using var factory = CreateFactory();
        var (package, questions) = await SeedShvagerWithResults(factory);
        await AddShvagerSource(factory, package.Id, "Інша редакція", [.. questions]);
        int sourceId;
        using (var scope = factory.Services.CreateScope())
            sourceId = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().ResultsSources.Single(s => s.PackageId == package.Id && s.Title == "Інша редакція").Id;
        using var trainee = await SignedIn(factory);
        foreach (var question in questions)
            await LockShvager(trainee, package.Id, question, "Дніпро", pressed: true); // +150

        var page = await TestBrowser.GetDecodedHtml(trainee, $"/package/{package.Id}/results?sources=selected&source={sourceId}");

        // The players' own points give 350; at the package's values they are 150 and 0 → 75
        page.Should().Contain("середній результат гравця: <strong>350</strong>");
        page.Should().MatchRegex(@"За 5 спільними запитаннями:\s*ви <strong[^>]*>150</strong>, гравець у середньому <strong[^>]*>75</strong>");
        page.Should().NotContain("· середній результат гравця:", "one label never carries two numbers");
    }

    [SkippableFact]
    public async Task Shvager_TraineeCanHideTheirMarks_Finished_ComparesWithTheOrdinaryMean()
    {
        await using var factory = CreateFactory();
        var (package, questions) = await SeedShvagerWithResults(factory);
        using var trainee = await SignedIn(factory);
        foreach (var question in questions)
            await LockShvager(trainee, package.Id, question, "Дніпро", pressed: true); // +150

        var finished = await TestBrowser.GetDecodedHtml(trainee, $"/package/{package.Id}/results");
        finished.Should().MatchRegex(@"разом <strong[^>]*>150</strong>").And.MatchRegex(@"· середній результат гравця: <strong[^>]*>20</strong>");
        finished.Should().NotContain("Продовжити тренування").And.NotContain("за 5 з 5").And.NotContain("спільним");

        var hidden = await TestBrowser.GetDecodedHtml(trainee, $"/package/{package.Id}/results?mine=0");
        hidden.Should().Contain("Ваш результат тренування", "the summary stays").And.Contain("Показати мене на табло");
        hidden.Should().NotContain("board-mine").And.NotContain("Ваші очки");

        var myTrainings = await TestBrowser.GetDecodedHtml(trainee, "/training");
        myTrainings.Should().Contain($"href=\"/package/{package.Id}/results#my-training\"").And.Contain("порівняти з турніром");
    }
}
