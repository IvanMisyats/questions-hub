using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.Api;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>Stages of a Своя гра package over HTTP.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class ShvagerStagesHttpTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    /// <summary>A published package: three themes of two questions; with <paramref name="stages"/> «Етап 1» starts at the first and <paramref name="last"/> at the third.</summary>
    private static async Task<Package> CreatePackage(QuestionsHubAppFactory factory, string? ownerId, bool stages = true, bool results = false, string? last = "Фінал")
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var package = new Package
        {
            Title = "Своя гра з етапами", Type = PackageType.Shvager, OwnerId = ownerId, Status = PackageStatus.Published, TotalQuestions = 6,
            Tours = new[] { ("Річки", "Етап 1"), ("Гори", null), ("Озера", last) }
                .Select(((string Title, string? Stage) t, int i) => new Tour
                {
                    OrderIndex = i, Number = $"{i + 1}", Title = t.Title, Stage = stages ? t.Stage : null,
                    Questions =
                    [
                        new Question { OrderIndex = 0, Number = "10", Text = $"{t.Title} за десять", Answer = "Так" },
                        new Question { OrderIndex = 1, Number = "20", Text = $"{t.Title} за двадцять", Answer = "Ні" }
                    ]
                })
                .ToList()
        };
        db.Packages.Add(package);
        await db.SaveChangesAsync();

        if (results)
        {
            db.ResultsSources.Add(new ResultsSource
            {
                PackageId = package.Id, Platform = ResultsPlatform.GoogleSheets, Title = "Таблиця", Url = $"https://docs.google.com/spreadsheets/d/{Guid.NewGuid():N}/edit#gid=1",
                LoadedAt = DateTime.UtcNow, TeamsCount = 1, BattlesCount = 1, StatsMapped = true, CreatedAt = DateTime.UtcNow,
                TeamResults =
                [
                    new TeamResult
                    {
                        Name = "Гравець Перший", BattleNumber = 1, Points = 30,
                        ResultsByQuestionJson = System.Text.Json.JsonSerializer.Serialize(
                            package.Tours.SelectMany(t => t.Questions).ToDictionary(q => q.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), _ => 1))
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        return package;
    }

    [SkippableFact]
    public async Task Agent_ReadsTheStage_AndSetsItWithResultsAttached()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await CreatePackage(factory, editor.Id, results: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await TestData.CreateToken(factory, editor.Id));

        var read = await client.GetFromJsonAsync<ManagePackageDto>($"/api/v1/manage/packages/{package.Id}");
        read!.HasResults.Should().BeTrue();
        read.Tours.Select(t => t.Stage).Should().Equal("Етап 1", null, "Фінал");

        var json = $$"""
            { "dryRun": false, "expectedVersion": "{{read.Version}}", "requestId": "{{Guid.NewGuid()}}",
              "operations": [ { "op": "updateTour", "tourId": {{read.Tours[1].Id}}, "set": { "stage": "Етап 2" } } ] }
            """;
        using var response = await client.PostAsync($"/api/v1/manage/packages/{package.Id}/changesets", new StringContent(json, Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var after = await client.GetFromJsonAsync<ManagePackageDto>($"/api/v1/manage/packages/{package.Id}");
        after!.Tours.Select(t => t.Stage).Should().Equal("Етап 1", "Етап 2", "Фінал");
        after.Version.Should().NotBe(read.Version);
    }

    [SkippableFact]
    public async Task PublicApi_CarriesTheStage()
    {
        await using var factory = CreateFactory();
        var package = await CreatePackage(factory, ownerId: null);
        using var client = factory.CreateClient();
        using (var scope = factory.Services.CreateScope())
        {
            var (_, key) = await scope.ServiceProvider.GetRequiredService<ApiKeyService>().Create("stages");
            client.DefaultRequestHeaders.Add(ApiKeyAuthenticationOptions.HeaderName, key);
        }

        var detail = JsonNode.Parse(await client.GetStringAsync($"/api/v1/packages/{package.Id}"))!;

        detail["tours"]!.AsArray().Select(t => (string?)t!["stage"]).Should().Equal("Етап 1", null, "Фінал");
    }

    [SkippableFact]
    public async Task PackagePage_NamesTheStageInItsFirstThemesSection_AndLinksAllStages()
    {
        await using var factory = CreateFactory();
        var package = await CreatePackage(factory, ownerId: null);
        var ids = package.Tours.Select(t => t.Id).ToList();
        using var browser = TestBrowser.Create(factory);

        var html = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}");

        // The heading is inside the section, so the link to the first theme is the link to the stage
        var sections = ids.Select((id, i) => Between(html, $"id=\"tour-{id}\"", i + 1 < ids.Count ? $"id=\"tour-{ids[i + 1]}\"" : null)).ToList();
        sections.Select(section => StageHeadings(section).SingleOrDefault()).Should().Equal("Етап 1", null, "Фінал");
        sections.Select(section => Regex.Match(section, "onclick=\"([^\"]*)\"\\s+title=\"Скопіювати посилання на етап\"").Groups[1].Value)
            .Should().Equal($"copyTourLink(this, {package.Id}, {ids[0]})", "", $"copyTourLink(this, {package.Id}, {ids[2]})");

        // Every heading has the links to all stages, its own one marked; they show where the sidebar doesn't
        Regex.Matches(html, "class=\"stage-links d-lg-none\"").Should().HaveCount(2);
        sections.Select(section => string.Join(' ', Texts(section, "a", "stage-link"))).Should().Equal("Етап 1 Фінал", "", "Етап 1 Фінал");
        sections.Select(section => Texts(section, "a", "stage-link current").SingleOrDefault()).Should().Equal("Етап 1", null, "Фінал");
        sections[0].Should().Contain($"href=\"/package/{package.Id}#tour-{ids[2]}\"");

        // The sidebar: each stage above its themes
        var sidebar = Between(html, "<nav class=\"tour-navigation\"", "</nav>");
        Regex.Matches(sidebar, "class=\"nav-link (?:stage|tour)-link\"[^>]*>\\s*([^<]+?)\\s*<").Select(m => m.Groups[1].Value)
            .Should().Equal("Етап 1", "Річки", "Гори", "Фінал", "Озера");
    }

    [SkippableFact]
    public async Task PackagePage_WithOneStage_NamesIt_WithoutLinks()
    {
        await using var factory = CreateFactory();
        var package = await CreatePackage(factory, ownerId: null, last: null);
        using var browser = TestBrowser.Create(factory);

        var html = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}");

        StageHeadings(html).Should().Equal("Етап 1");
        html.Should().NotContain("class=\"stage-links");
    }

    [SkippableFact]
    public async Task ResultsPage_NamesTheStageAboveItsFirstTheme_InBothTables()
    {
        await using var factory = CreateFactory();
        var package = await CreatePackage(factory, ownerId: null, results: true);
        using var browser = TestBrowser.Create(factory);

        var html = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}/results");

        var board = Between(html, "<table class=\"shvager-board\"", "</table>");
        Regex.Matches(board, "<th[^>]* class=\"(?:theme|stage)\"[^>]*>([^<]+)<|<th class=\"stage\"[^>]*>([^<]+)<").Select(m => m.Groups[1].Value + m.Groups[2].Value)
            .Should().Equal("Тема", "Етап 1", "Річки", "Гори", "Фінал", "Озера");
        var themes = Between(html, "shvager-themes\"", "</table>");
        Regex.Matches(themes, "<th class=\"stage\"[^>]*>([^<]+)<|<td>([^<]+)</td>").Select(m => m.Groups[1].Value + m.Groups[2].Value)
            .Should().Equal("Етап 1", "Річки", "Гори", "Фінал", "Озера");
    }

    [SkippableFact]
    public async Task TrainingPage_NamesTheStage_OnTheCardAndInTheList()
    {
        await using var factory = CreateFactory();
        var package = await CreatePackage(factory, ownerId: null);
        var user = await TestBrowser.CreateUser(factory, role: null);
        using var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, user.Email, user.Password);

        // A question of the second theme: the stage started one theme earlier
        var question = package.Tours.ElementAt(1).Questions.First();
        var html = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}/training/{question.Id}");

        var heading = Regex.Replace(Between(html, "class=\"training-heading\"", "</div>"), "^[^>]*>|<[^>]+>", " ");
        Regex.Replace(heading, "\\s+", " ").Trim().Should().Be("Етап 1 · Тема 2. Гори");
        Texts(html, "div", "training-list-stage").Should().Equal("Етап 1", "Фінал");
    }

    [SkippableFact]
    public async Task PagesOfAPackageWithoutStages_HaveNoTraceOfThem()
    {
        await using var factory = CreateFactory();
        var package = await CreatePackage(factory, ownerId: null, stages: false, results: true);
        var user = await TestBrowser.CreateUser(factory, role: null);
        using var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, user.Email, user.Password);

        foreach (var page in new[] { "", "/results", $"/training/{package.Tours.First().Questions.First().Id}" })
        {
            (await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}{page}"))
                .Should().NotMatchRegex("class=\"[^\"]*\\bstage\\b", page);
        }
    }

    /// <summary>The page from one text to the next occurrence of another (null = to the end).</summary>
    private static string Between(string html, string from, string? to)
    {
        var start = html.IndexOf(from, StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, $"the page has «{from}»");
        var end = to == null ? -1 : html.IndexOf(to, start, StringComparison.Ordinal);
        return end < 0 ? html[start..] : html[start..end];
    }

    /// <summary>The stage names above the themes of a package page.</summary>
    private static List<string> StageHeadings(string html) =>
        Regex.Matches(html, "<div class=\"stage-heading\"[^>]*>\\s*<h2[^>]*>([^<]*)<").Select(m => m.Groups[1].Value).ToList();

    /// <summary>The texts of the elements with a class (or exactly these classes, one after another).</summary>
    private static List<string> Texts(string html, string tag, string classes) =>
        Regex.Matches(html, $"<{tag}\\b[^>]*class=\"(?:[^\"]*\\s)?{classes}(?:\\s[^\"]*)?\"[^>]*>([^<]*)<").Select(m => m.Groups[1].Value.Trim()).ToList();
}
