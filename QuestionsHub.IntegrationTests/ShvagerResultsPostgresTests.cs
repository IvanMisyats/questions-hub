using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The results of a Своя гра package from the link to the pages: attaching, loading, reloading and deleting in the app, and what
/// the pages show. Google is replaced by a stub that answers the tab export with a small synthetic tab: the league template's or another
/// tournament's grid.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class ShvagerResultsPostgresTests(PostgresFixture database)
{
    private const string SheetId = "0123456789abcdefghijABCDEFGHIJ0123456789_-xy"; // placeholder, not a real sheet

    private static readonly string[][] Texts =
    [
        ["Столиця Франції стоїть на річці Сена", "Найвища гора Європи розташована на Кавказі", "Химерний птах ківі живе в Новій Зеландії",
         "Відомий композитор Бетховен оглух наприкінці життя", "Перший супутник запустили восени тисяча девʼятсот пʼятдесят сьомого"],
        ["Маяковський писав рядки драбинкою", "Пінгвіни мешкають переважно в південній півкулі", "Головоломку Рубіка винайшов угорський архітектор",
         "Шахіст Капабланка походив із Куби", "Найдовша ріка Африки називається Ніл"]
    ];

    /// <summary>Two themes; battle 1 (4 players) and battle 2 (3 players): player p's mark on theme t, question q.</summary>
    private static string SheetCsv(Func<int, int, int, int> mark)
    {
        var lines = new List<string>
        {
            ",,кільк. плюсів,кільк. мінусів,,\"Ліга А, червоний\",,,,,\"Ліга Б1, жовтий\",,,",
            ",,,,,Гравець 1,Гравець 2,Гравець 3,Гравець 4,,Гравець 5,Гравець 6,Гравець 7,"
        };
        for (var t = 0; t < 2; t++)
        {
            lines.Add($"junk,Тема {t + 1}: Тема {t + 1},,,,,,,,,,,,");
            for (var q = 0; q < 5; q++)
            {
                var marks = Enumerable.Range(0, 7).Select(p => mark(p, t, q)).Select(m => m == 0 ? "" : m.ToString(CultureInfo.InvariantCulture)).ToList();
                marks.Insert(4, "");
                lines.Add($"{(q + 1) * 10},\"{(q + 1) * 10}. {Texts[t][q]}\nВідповідь: щось\",0,0,,{string.Join(",", marks)}");
            }

            lines.Add($"Ʃ за тему,,,,,,,,,,,,,");
        }

        return string.Join("\r\n", lines) + "\r\n";
    }

    /// <summary>
    /// Another tournament's grid with one battle of 3: the package's themes in reverse order, theme 1 with its questions
    /// in reverse order (so four of them at another value) and its question for 50 replaced. Player 1 takes everything.
    /// </summary>
    private static string GridCsv()
    {
        var lines = new List<string> { ",,,Бій 1,,,", ",Плюс,Мінус,Гравець 1,Гравець 2,Гравець 3," };
        foreach (var (title, texts) in new[] { ("Тема 2", Texts[1]), ("Тема 1", [.. Texts[0].Take(4).Reverse(), "Зовсім нове питання без жодного збігу"]) })
        {
            lines.Add($"{title},,,,,,");
            lines.AddRange(texts.Select((text, q) => $"\"{(q + 1) * 10}. {text}\nВідповідь: щось\",1,0,1,,,"));
        }

        return string.Join("\r\n", lines) + "\r\n";
    }

    private sealed class SheetStub : HttpMessageHandler
    {
        public string Csv { get; set; } = "";

        /// <summary>The second tab of the workbook (gid 43).</summary>
        public string SecondCsv { get; set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var second = request.RequestUri!.Query.Contains("gid=43");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(second ? SecondCsv : Csv, Encoding.UTF8, "text/csv") };
            response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
            {
                FileNameStar = second ? "Інший турнір - Ліга 2.csv" : "ШЛ Тест - Коло 1.csv"
            };
            return Task.FromResult(response);
        }
    }

    /// <summary>Q1 of theme 1: player 1 takes it in battle 1, player 6 misses it in battle 2; everything else silent.</summary>
    private static int FirstScenario(int p, int t, int q) => (p, t, q) switch { (0, 0, 0) => 1, (5, 0, 0) => -1, _ => 0 };

    private static QuestionsHubAppFactory Factory(PostgresFixture database, SheetStub stub) =>
        new(database, configureServices: services => services
            .AddHttpClient(PackageResultsServiceExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => stub));

    /// <summary>The two-theme package matching <see cref="Texts"/>; returns its id and its first question's id.</summary>
    private static async Task<(int PackageId, int FirstQuestionId)> CreatePackage(QuestionsHubAppFactory factory, string ownerId, PackageStatus status)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var package = new Package
        {
            Title = "Своя гра з результатами", OwnerId = ownerId, Type = PackageType.Shvager, Status = status, PackageEditors = [],
            Tours = Enumerable.Range(0, 2).Select(t => new Tour
            {
                OrderIndex = t, Number = (t + 1).ToString(CultureInfo.InvariantCulture), Title = $"Тема {t + 1}",
                Questions = Enumerable.Range(0, 5).Select(q => new Question
                {
                    OrderIndex = q, Number = ((q + 1) * 10).ToString(CultureInfo.InvariantCulture), Text = Texts[t][q], Answer = "щось"
                }).ToList()
            }).ToList()
        };
        db.Packages.Add(package);
        await db.SaveChangesAsync();
        return (package.Id, package.Tours[0].Questions[0].Id);
    }

    private static async Task<HttpClient> AgentClient(QuestionsHubAppFactory factory, string userId, int packageId)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await TestData.CreateToken(factory, userId, packageIds: [packageId]));
        return client;
    }

    [SkippableFact]
    public async Task PublicPages_ShowBattleStats_AndNeverAPlayerName()
    {
        database.SkipIfUnavailable();
        var stub = new SheetStub { Csv = SheetCsv(FirstScenario) };
        await using var factory = Factory(database, stub);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var (packageId, firstQuestionId) = await CreatePackage(factory, editor.Id, PackageStatus.Published);
        using (var agent = await AgentClient(factory, editor.Id, packageId))
        {
            using var attached = await agent.PostAsJsonAsync($"/api/v1/manage/packages/{packageId}/results",
                new { url = $"https://docs.google.com/spreadsheets/d/{SheetId}/edit#gid=42" });
            attached.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using var visitor = TestBrowser.Create(factory);
        var results = await TestBrowser.GetDecodedHtml(visitor, $"/package/{packageId}/results");
        var package = await TestBrowser.GetDecodedHtml(visitor, $"/package/{packageId}");
        var question = await TestBrowser.GetDecodedHtml(visitor, $"/question/{firstQuestionId}");

        results.Should().Contain("Статистика").And.Contain("Окремо по темах").And.Contain("Сер. очок за бій").And.Contain("class=\"shvager-board\"")
            .And.Contain("Боїв: <strong>2</strong>").And.Contain("гравців: <strong>7</strong>")
            .And.Contain($"href=\"/package/{packageId}#question-{firstQuestionId}\"")
            .And.Contain("<span class=\"pct\">50%</span>").And.Contain("<span class=\"wrong\">✗1</span>")
            .And.Contain("взяли в боях 1 з 2 (50%), мінусів: 1", "the exact counts stay in the cell's tooltip")
            .And.NotContain("Підсумкова таблиця").And.NotContain("class=\"battles\"", "every question was played in both battles")
            .And.NotContain("«боїв: N»");
        results.Should().MatchRegex(@"середній результат гравця: <strong[^>]*>0</strong>");
        package.Should().Contain("боїв: 2").And.Contain("Взяли в боях:").And.Contain("мінусів: 1");
        question.Should().Contain("Взяли в боях:");
        foreach (var page in new[] { results, package, question })
        {
            page.Should().NotContain("Гравець", "player names are stored for later but never shown");
        }
    }

    [SkippableFact]
    public async Task ResultsPage_TwoSourcesWithDifferentQuestions_ShowsBattleCountsAndAMeanPerSource()
    {
        database.SkipIfUnavailable();
        var stub = new SheetStub { Csv = SheetCsv(FirstScenario), SecondCsv = GridCsv() };
        await using var factory = Factory(database, stub);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var (packageId, _) = await CreatePackage(factory, editor.Id, PackageStatus.Published);
        var sourceIds = new List<int>();
        using (var agent = await AgentClient(factory, editor.Id, packageId))
        {
            foreach (var gid in new[] { 42, 43 })
            {
                using var attached = await agent.PostAsJsonAsync($"/api/v1/manage/packages/{packageId}/results",
                    new { url = $"https://docs.google.com/spreadsheets/d/{SheetId}/edit#gid={gid}" });
                sourceIds.Add((await attached.Content.ReadFromJsonAsync<ManageResultsSourceDto>())!.Id);
            }
        }

        using var visitor = TestBrowser.Create(factory);
        var both = await TestBrowser.GetDecodedHtml(visitor, $"/package/{packageId}/results");

        both.Should().Contain("Боїв: <strong>3</strong>").And.Contain("гравців: <strong>10</strong>");
        both.Should().MatchRegex(@"ШЛ Тест - Коло 1: боїв <strong[^>]*>2</strong>, гравців <strong[^>]*>7</strong>,\s*<span[^>]*>\s*середній результат гравця <strong[^>]*>0</strong>");
        // Player 1 took all ten questions of the grid, at the sheet's values: 300 over three players
        both.Should().MatchRegex(@"Інший турнір - Ліга 2: боїв <strong[^>]*>1</strong>, гравців <strong[^>]*>3</strong>,\s*<span[^>]*>\s*середній результат гравця <strong[^>]*>100</strong>");
        System.Text.RegularExpressions.Regex.Matches(both, "середній результат гравця").Should().HaveCount(2, "one mean per source and none over both");
        // Nine questions were played in all three battles; the grid doesn't have the question for 50 of theme 1
        System.Text.RegularExpressions.Regex.Matches(both, @"<span class=""battles"">боїв: (\d+)</span>").Select(m => m.Groups[1].Value).Should().Equal("2");
        both.Should().Contain("«боїв: N»").And.NotContain("Гравець");

        // One of the two selected: the page of a single source
        var second = await TestBrowser.GetDecodedHtml(visitor, $"/package/{packageId}/results?sources=selected&source={sourceIds[1]}");
        second.Should().Contain("Боїв: <strong>1</strong>").And.Contain("середній результат гравця: <strong>100</strong>")
            .And.NotContain("class=\"battles\"").And.NotContain("«боїв: N»").And.NotContain("Гравець");
    }

    [SkippableFact]
    public async Task GridOfAnotherTournament_IsPairedByText_AndAnUnrelatedTabKeepsTheOldData()
    {
        database.SkipIfUnavailable();
        var stub = new SheetStub { Csv = GridCsv() };
        await using var factory = Factory(database, stub);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var (packageId, _) = await CreatePackage(factory, editor.Id, PackageStatus.Draft);
        using var client = await AgentClient(factory, editor.Id, packageId);
        var path = $"/api/v1/manage/packages/{packageId}/results";

        using var attached = await client.PostAsJsonAsync(path, new { url = $"https://docs.google.com/spreadsheets/d/{SheetId}/edit#gid=42" });
        var source = (await attached.Content.ReadFromJsonAsync<ManageResultsSourceDto>())!;

        source.LoadError.Should().BeNull();
        source.TeamsCount.Should().Be(3);
        source.BattlesCount.Should().Be(1);
        source.Warnings.Should().HaveCount(2).And.Contain(w => w.Contains("(тема 2: 50)")).And.Contain(w => w.Contains("іншим номіналом, ніж у пакеті: 4"));
        await StatsAreThoseOfTheGrid();

        stub.Csv = GridCsv().Replace(Texts[1][0], "інше").Replace(Texts[1][1], "геть").Replace(Texts[1][2], "чуже").Replace(Texts[1][3], "зовсім")
            .Replace(Texts[0][0], "нічого").Replace(Texts[0][1], "спільного").Replace(Texts[0][2], "жодного");
        using var reload = await client.PostAsync($"{path}/{source.Id}/reload", null);
        (await reload.Content.ReadAsStringAsync()).Should().Contain("не відповідає пакету");
        await StatsAreThoseOfTheGrid();

        async Task StatsAreThoseOfTheGrid()
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            var stats = await db.QuestionStats.Where(s => s.Question.Tour.PackageId == packageId).Select(s => new { s.Question.Text, s.CorrectCount, s.TotalTeams }).ToListAsync();
            stats.Should().OnlyContain(s => s.CorrectCount == 1 && s.TotalTeams == 1);
            stats.Select(s => s.Text).Should().BeEquivalentTo(Texts[1].Concat(Texts[0].Take(4)));
        }
    }

    [SkippableFact]
    public async Task SheetResults_AttachLoadReloadDelete()
    {
        database.SkipIfUnavailable();
        var stub = new SheetStub { Csv = SheetCsv(FirstScenario) };
        await using var factory = Factory(database, stub);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var (packageId, _) = await CreatePackage(factory, editor.Id, PackageStatus.Draft);
        using var client = await AgentClient(factory, editor.Id, packageId);
        var path = $"/api/v1/manage/packages/{packageId}/results";

        using var attached = await client.PostAsJsonAsync(path, new { url = $"https://docs.google.com/spreadsheets/d/{SheetId}/edit#gid=42" });
        attached.StatusCode.Should().Be(HttpStatusCode.Created);
        var source = (await attached.Content.ReadFromJsonAsync<ManageResultsSourceDto>())!;
        source.Platform.Should().Be("googleSheets");
        source.LoadError.Should().BeNull();
        source.LoadedAt.Should().NotBeNull();
        source.TeamsCount.Should().Be(7);
        source.BattlesCount.Should().Be(2);
        source.Title.Should().Be("ШЛ Тест - Коло 1");

        // The editor's «Результати» card shows the Своя гра source with players and battles
        using (var browser = TestBrowser.Create(factory))
        {
            await TestBrowser.Login(browser, editor.Email, editor.Password);
            (await TestBrowser.GetDecodedHtml(browser, $"/manage/package/{packageId}"))
                .Should().Contain("Google Таблиці").And.Contain("Завантажено: гравців — 7, боїв — 2")
                .And.MatchRegex(@"<span class=""fw-semibold me-2""[^>]*>ШЛ Тест - Коло 1</span>");
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            var stored = await db.ResultsSources.SingleAsync(s => s.Id == source.Id);
            stored.BattlesCount.Should().Be(2);
            JsonSerializer.Deserialize<string>(stored.RawPayload!).Should().Be(stub.Csv);
            var stats = await db.QuestionStats.Where(s => s.Question.Tour.PackageId == packageId).ToListAsync();
            stats.Should().HaveCount(10).And.OnlyContain(s => s.TotalTeams == 2 && s.WrongCount != null);
            stats.Should().ContainSingle(s => s.CorrectCount == 1 && s.WrongCount == 1);
            (await db.TeamResults.Where(t => t.ResultsSourceId == source.Id).Select(t => t.BattleNumber).Distinct().CountAsync()).Should().Be(2);
        }

        // Reload with a changed tab: the stats follow (full re-aggregation)
        stub.Csv = SheetCsv((p, t, q) => (p, t, q) switch { (0, 1, 4) => 1, _ => 0 });
        using var reload = await client.PostAsync($"{path}/{source.Id}/reload", null);
        reload.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            var stats = await db.QuestionStats.Where(s => s.Question.Tour.PackageId == packageId).ToListAsync();
            stats.Should().ContainSingle(s => s.CorrectCount == 1).Which.WrongCount.Should().Be(0);
            stats.Sum(s => s.WrongCount).Should().Be(0);
        }

        using var deleted = await client.DeleteAsync($"{path}/{source.Id}");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            (await db.QuestionStats.CountAsync(s => s.Question.Tour.PackageId == packageId)).Should().Be(0);
            (await db.TeamResults.CountAsync(t => t.ResultsSourceId == source.Id)).Should().Be(0);
        }
    }
}
