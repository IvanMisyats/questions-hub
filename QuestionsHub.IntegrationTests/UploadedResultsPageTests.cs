using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Infrastructure.Training;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// An uploaded table on the public pages: alone it is shown as its organizers ranked it, next to another source or the
/// trainee's row it is ranked by points, and the other platforms' pages don't change.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed partial class UploadedResultsPageTests(PostgresFixture database)
{
    private const string Note = "Місця турніру — у таблиці без вас";

    /// <summary>
    /// For <see cref="TestData.CreatePackage"/> (tours of 2 and 1 questions), standings only. «Бета» won a tie that points
    /// don't show; «Гамма» has no tour sums.
    /// </summary>
    private const string League = """
        {
          "format": "qh-results/1", "title": "Кубок, <b>перша</b> ліга", "sourceUrl": "https://example.org/cup",
          "provenance": "Приватна нотатка", "tiebreakLabel": "Сума місць",
          "teams": [
            { "name": "Команда Альфа", "points": 2, "position": 2, "tiebreak": 10.25, "tourPoints": [1, 1] },
            { "name": "Команда Бета", "points": 2, "position": 1, "tiebreak": 20, "tourPoints": [2, 0] },
            { "name": "Команда Гамма", "points": 1, "position": 3, "tiebreak": -3 } ],
          "notes": ["Секретна примітка"]
        }
        """;

    private const string OtherLeague = """
        {
          "format": "qh-results/1", "title": "Кубок, друга ліга",
          "teams": [
            { "name": "Команда Дельта", "points": 2, "position": 2, "tiebreak": 7, "tourPoints": [2, 0] },
            { "name": "Команда Епсилон", "points": 1, "position": 1, "tiebreak": 5, "tourPoints": [0, 1] } ]
        }
        """;

    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    private static Task<Package> Published(QuestionsHubAppFactory factory) =>
        TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);

    private static async Task<int> Upload(QuestionsHubAppFactory factory, int packageId, string json)
    {
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<PackageResultsService>();
        var source = await service.UploadSource(packageId, JsonSerializer.Deserialize<JsonElement>(json));
        source.LoadError.Should().BeNull(source.LoadErrorDetail);
        return source.Id;
    }

    /// <summary>A loaded Rating source whose places contradict the order by points, as after a shoot-out.</summary>
    private static async Task<int> AddRating(QuestionsHubAppFactory factory, int packageId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var source = new ResultsSource
        {
            PackageId = packageId,
            Platform = ResultsPlatform.Rating,
            Url = $"https://rating.chgk.info/tournament/{Random.Shared.Next(100_000, 999_999)}",
            DisplayUrl = "https://rating.chgk.info/tournament/1",
            Title = "Турнір рейтингу",
            LoadedAt = DateTime.UtcNow,
            TeamsCount = 2,
            CreatedAt = DateTime.UtcNow,
            TeamResults =
            [
                new TeamResult { Name = "Команда Йота", Points = 2, Position = 2 },
                new TeamResult { Name = "Команда Каппа", Points = 1, Position = 1 }
            ]
        };
        db.ResultsSources.Add(source);
        await db.SaveChangesAsync();
        return source.Id;
    }

    private static async Task<string> Anonymous(QuestionsHubAppFactory factory, string url)
    {
        using var browser = TestBrowser.Create(factory);
        return await TestBrowser.GetDecodedHtml(browser, url);
    }

    [GeneratedRegex(@"<t[hd][^>]*>\s*(.*?)\s*</t[hd]>", RegexOptions.Singleline)]
    private static partial Regex Cell();

    /// <summary>The standings table, header first, cells joined by «|».</summary>
    private static List<string> Rows(string html) =>
        Regex.Matches(html, "<tr.*?</tr>", RegexOptions.Singleline)
            .Select(row => string.Join('|', Cell().Matches(row.Value).Select(c => c.Groups[1].Value)))
            .ToList();

    [SkippableFact]
    public async Task OneUpload_ItsPlaces_TiebreakColumn_AndTourSums()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, League);

        using var browser = TestBrowser.Create(factory);
        var raw = await browser.GetStringAsync($"/package/{package.Id}/results");
        var page = WebUtility.HtmlDecode(raw);

        Rows(page).Should().Equal(
            "Місце|Команда|1|2|Сума місць|Разом",
            "1|Команда Бета|2|0|20|2",
            "2|Команда Альфа|1|1|10,25|2",
            "3|Команда Гамма|—|—|-3|1");
        page.Should().MatchRegex("<a href=\"https://example.org/cup\"[^>]*class=\"results-source-icon flex-shrink-0\"");
        raw.Should().NotContain("<b>перша</b>", "the uploaded title is text, never markup");
        page.Should().MatchRegex("<span class=\"text-break\"[^>]*>Кубок, <b>перша</b> ліга</span>");
        page.Should().MatchRegex("<th(?![^>]*title=)[^>]*>Сума місць</th>", "the label itself needs no tooltip");
        page.Should().NotContain(Note);
    }

    [SkippableFact]
    public async Task ATiebreakOfSomeTeams_IsShown_WithADashForTheRest()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, """
            {
              "format": "qh-results/1", "title": "Кубок",
              "teams": [
                { "name": "Команда Альфа", "points": 2, "position": 1, "tiebreak": 3 },
                { "name": "Команда Бета", "points": 1, "position": 2 } ]
            }
            """);

        Rows(await Anonymous(factory, $"/package/{package.Id}/results")).Should().Equal(
            "Місце|Команда|Рейт.|Разом", "1|Команда Альфа|3|2", "2|Команда Бета|—|1");
    }

    [SkippableFact]
    public async Task EmptyTourColumns_AreHidden_OnlyWhenNoSelectedUploadHasTourSums()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, TotalsOnly("Кубок, друга ліга", "Команда Дельта"));
        var url = $"/package/{package.Id}/results";

        Rows(await Anonymous(factory, url)).Should().Equal("Місце|Команда|Разом", "1|Команда Дельта|1");

        await Upload(factory, package.Id, TotalsOnly("Кубок, третя ліга", "Команда Епсилон"));
        Rows(await Anonymous(factory, url)).Should().Equal("Місце|Команда|Разом", "1–2|Команда Дельта|1", "1–2|Команда Епсилон|1");

        // The trainee's own tours are worth showing, and so are another upload's sums
        using var trainee = await TraineeWhoPlayed(factory, package, 3);
        Rows(await TestBrowser.GetDecodedHtml(trainee, url)).Should().StartWith(
            ["Місце|Команда|1|2|Разом", $"1|{TrainingComparison.TraineeName}|2|1|3", "2–3|Команда Дельта|—|—|1"]);
        await Upload(factory, package.Id, League);
        Rows(await Anonymous(factory, url)).Should().Contain("Місце|Команда|1|2|Разом").And.Contain("3–5|Команда Дельта|—|—|1");
    }

    [SkippableFact]
    public async Task EmptyTourColumns_StayNextToAnotherPlatform()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, TotalsOnly("Кубок", "Команда Дельта"));
        await AddRating(factory, package.Id);

        Rows(await Anonymous(factory, $"/package/{package.Id}/results"))[0].Should().Be("Місце|Команда|1|2|Разом");
    }

    private static string TotalsOnly(string title, string team) =>
        $$"""{ "format": "qh-results/1", "title": "{{title}}", "teams": [ { "name": "{{team}}", "points": 1 } ] }""";

    [SkippableFact]
    public async Task DefaultTiebreakLabel_IsShort_WithATooltip()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, OtherLeague);

        var page = await Anonymous(factory, $"/package/{package.Id}/results");

        page.Should().MatchRegex("<th[^>]*title=\"Рейтинг\"[^>]*>Рейт\\.</th>");
        Rows(page).Skip(1).Should().Equal("1|Команда Епсилон|0|1|5|1", "2|Команда Дельта|2|0|7|2");
    }

    [SkippableFact]
    public async Task ProvenanceAndNotes_NeverReachAPublicPage()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, League);
        await Upload(factory, package.Id, OtherLeague);

        foreach (var url in new[] { $"/package/{package.Id}/results", $"/package/{package.Id}" })
        {
            var page = await Anonymous(factory, url);
            page.Should().Contain("Кубок, ").And.NotContain("Приватна нотатка").And.NotContain("Секретна примітка");
        }
    }

    [SkippableFact]
    public async Task TwoUploads_ByPoints_WithoutTheTiebreak_AndEachAloneByItsOwnPlaces()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, League);
        var other = await Upload(factory, package.Id, OtherLeague);
        var url = $"/package/{package.Id}/results";

        var both = await Anonymous(factory, url);
        var one = await Anonymous(factory, $"{url}?sources=selected&source={other}");

        Rows(both).Should().Equal(
            "Місце|Команда|1|2|Разом",
            "1–3|Команда Альфа|1|1|2",
            "1–3|Команда Бета|2|0|2",
            "1–3|Команда Дельта|2|0|2",
            "4–5|Команда Гамма|—|—|1",
            "4–5|Команда Епсилон|0|1|1");
        Rows(one).Should().Equal(
            "Місце|Команда|1|2|Рейт.|Разом", "1|Команда Епсилон|0|1|5|1", "2|Команда Дельта|2|0|7|2");
    }

    [SkippableFact]
    public async Task UploadNextToRating_ByPoints_AndRatingAlone_AsBefore()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, League);
        var rating = await AddRating(factory, package.Id);
        var url = $"/package/{package.Id}/results";

        var both = Rows(await Anonymous(factory, url));
        var ratingChosen = Rows(await Anonymous(factory, $"{url}?sources=selected&source={rating}"));

        both[0].Should().Be("Місце|Команда|1|2|Разом");
        both.Should().Contain("1–3|Команда Бета|2|0|2", "the tour sums stay");
        ratingChosen.Should().Equal("Місце|Команда|1|2|Разом", "1|Команда Йота|—|—|2", "2|Команда Каппа|—|—|1");
    }

    [SkippableFact]
    public async Task OnlyARatingSource_ByPoints_IconWithATooltip_NoCaption()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await AddRating(factory, package.Id);

        var page = await Anonymous(factory, $"/package/{package.Id}/results");

        Rows(page).Should().Equal("Місце|Команда|1|2|Разом", "1|Команда Йота|—|—|2", "2|Команда Каппа|—|—|1");
        page.Should().Contain("title=\"Турнір рейтингу\"").And.NotContain(">Турнір рейтингу<");
    }

    [SkippableTheory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Trainee_ByPoints_WithANoteWhereTheTournamentsPlacesAre(int played)
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, League);
        var url = $"/package/{package.Id}/results";
        using var trainee = await TraineeWhoPlayed(factory, package, played);

        var own = await TestBrowser.GetDecodedHtml(trainee, url);
        var hidden = await TestBrowser.GetDecodedHtml(trainee, $"{url}?mine=0");

        if (played == 3)
        {
            // Finished, all three taken: first by points, and the teams' own places give way
            Rows(own).Should().Equal(
                "Місце|Команда|1|2|Разом",
                $"1|{TrainingComparison.TraineeName}|2|1|3",
                "2–3|Команда Альфа|1|1|2",
                "2–3|Команда Бета|2|0|2",
                "4|Команда Гамма|—|—|1");
            own.Should().Contain(Note);
        }
        else
        {
            // Unfinished: teams without per-question data can't be compared yet, so the ordinary table is shown
            Rows(own)[1].Should().Be("1|Команда Бета|2|0|20|2");
            own.Should().NotContain(Note);
        }

        Rows(hidden)[1].Should().Be("1|Команда Бета|2|0|20|2");
        hidden.Should().NotContain(Note);
    }

    [SkippableFact]
    public async Task Trainee_TheNote_IsOnlyForASingleUpload()
    {
        // Rating rows have places too, but that page never shows them: there is no table with the tournament's places
        await using var factory = CreateFactory();
        var package = await Published(factory);
        var upload = await Upload(factory, package.Id, League);
        var rating = await AddRating(factory, package.Id);
        var url = $"/package/{package.Id}/results";
        using var trainee = await TraineeWhoPlayed(factory, package, 3);

        foreach (var (query, noted) in new[]
                 {
                     ("", false), ($"?sources=selected&source={rating}", false), ($"?sources=selected&source={upload}", true)
                 })
        {
            var page = await TestBrowser.GetDecodedHtml(trainee, url + query);
            page.Should().Contain(TrainingComparison.TraineeName);
            page.Contains(Note, StringComparison.Ordinal).Should().Be(noted, query);
        }
    }

    [SkippableFact]
    public async Task Trainee_Unfinished_ComparedOverTheUploadedAnswers_WithTheNote()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, """
            {
              "format": "qh-results/1", "title": "Кубок",
              "questions": [ { "name": "1", "kind": "regular" }, { "name": "2", "kind": "regular" }, { "name": "3", "kind": "regular" } ],
              "teams": [
                { "name": "Команда Альфа", "points": 2, "position": 1, "answers": [0, 1, 1] },
                { "name": "Команда Бета", "points": 1, "position": 2, "answers": [1, 0, 0] } ]
            }
            """);
        using var trainee = await TraineeWhoPlayed(factory, package, 1);

        var page = await TestBrowser.GetDecodedHtml(trainee, $"/package/{package.Id}/results");

        page.Should().Contain("За 1 зіграними вами запитаннями").And.Contain(Note);
        Rows(page).Should().Equal(
            "Місце|Команда|1|2|Разом",
            $"1–2|{TrainingComparison.TraineeName}|1|—|1",
            "1–2|Команда Бета|1|—|1",
            "3|Команда Альфа|0|—|0");
    }

    [SkippableFact]
    public async Task Trainee_OnATableRankedByPointsAnyway_GetsNoNote()
    {
        await using var factory = CreateFactory();
        var package = await Published(factory);
        await Upload(factory, package.Id, """
            { "format": "qh-results/1", "title": "Кубок", "teams": [ { "name": "Команда Альфа", "points": 2, "position": 1 }, { "name": "Команда Бета", "points": 1 } ] }
            """);
        using var trainee = await TraineeWhoPlayed(factory, package, 3);

        var page = await TestBrowser.GetDecodedHtml(trainee, $"/package/{package.Id}/results");

        page.Should().Contain(TrainingComparison.TraineeName).And.NotContain(Note);
    }

    /// <summary>A signed-in user who took the first <paramref name="count"/> questions.</summary>
    private static async Task<HttpClient> TraineeWhoPlayed(QuestionsHubAppFactory factory, Package package, int count)
    {
        var user = await TestBrowser.CreateUser(factory, role: null);
        var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, user.Email, user.Password);
        var questions = package.Tours.OrderBy(t => t.OrderIndex).SelectMany(t => t.Questions.OrderBy(q => q.OrderIndex));
        foreach (var question in questions.Take(count))
        {
            var pageUrl = $"/package/{package.Id}/training/{question.Id}";
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["part"] = question.Answer,
                ["timer"] = "Regular",
                ["__RequestVerificationToken"] = await TestBrowser.GetAntiforgeryToken(browser, pageUrl)
            });
            using var response = await browser.PostAsync($"{pageUrl}/answer", content);
            response.StatusCode.Should().Be(HttpStatusCode.SeeOther);
        }

        return browser;
    }
}
