using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Controllers.Api.Manage;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The Своя гра results lifecycle on real Postgres — the retrying execution strategy, jsonb columns (the CSV kept
/// as a JSON string, the players' dictionaries) and the stats recompute that InMemory tests can't exercise.
/// Google is replaced by a stub that answers the tab export with a small synthetic tab of the league template.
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
                var marks = Enumerable.Range(0, 7).Select(p => mark(p, t, q)).Select(m => m == 0 ? "" : m.ToString()).ToList();
                marks.Insert(4, "");
                lines.Add($"{(q + 1) * 10},\"{(q + 1) * 10}. {Texts[t][q]}\nВідповідь: щось\",0,0,,{string.Join(",", marks)}");
            }

            lines.Add($"Ʃ за тему,,,,,,,,,,,,,");
        }

        return string.Join("\r\n", lines) + "\r\n";
    }

    private sealed class SheetStub : HttpMessageHandler
    {
        public string Csv { get; set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Csv, Encoding.UTF8, "text/csv") };
            response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = "ШЛ Тест - Коло 1.csv" };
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
                OrderIndex = t, Number = (t + 1).ToString(), Title = $"Тема {t + 1}",
                Questions = Enumerable.Range(0, 5).Select(q => new Question
                {
                    OrderIndex = q, Number = ((q + 1) * 10).ToString(), Text = Texts[t][q], Answer = "щось"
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
            .And.NotContain("Підсумкова таблиця");
        package.Should().Contain("боїв: 2").And.Contain("Взяли в боях:").And.Contain("мінусів: 1");
        question.Should().Contain("Взяли в боях:");
        foreach (var page in new[] { results, package, question })
        {
            page.Should().NotContain("Гравець", "player names are stored for later but never shown");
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
                .Should().Contain("Google Таблиці").And.Contain("Завантажено: гравців — 7, боїв — 2");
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
