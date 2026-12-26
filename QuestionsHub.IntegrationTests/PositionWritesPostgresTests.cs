using System.Data.Common;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Import;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// Tours, blocks and questions that exchange their places are saved, however many of them one change moves, and a writer that
/// gives one place twice is told so in its own words. One change of the editor at a time: <see cref="PackageStructurePostgresTests"/>.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed partial class PositionWritesPostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private const string Start = "0[w1] 1[a1 a2 a3] 2[Б1(b1 b2) Б2(b3) Б3(b4) b5] 3[c1] П[s1]";

    private readonly BeforeCommit _beforeCommit = new();
    private readonly BeforeSave _beforeSave = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.ConfigureDbContext<QuestionsHubDbContext>(options => options.AddInterceptors(_beforeCommit, _beforeSave));
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)
            && d.ImplementationType == typeof(PackageImportBackgroundService)).ToArray())
            services.Remove(descriptor);
    }

    private async Task<T> With<TService, T>(Func<TService, Task<T>> action) where TService : notnull
    {
        using var scope = Factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    /// <summary>A client of the agent API with a token of its own.</summary>
    private async Task<HttpClient> Agent()
    {
        var user = await TestBrowser.CreateUser(Factory, "Admin");
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await TestData.CreateToken(Factory, user.Id));
        return client;
    }

    /// <summary>Sends a changeset; in its operations <c>&lt;a1&gt;</c> is the id of the tour, block or question called a1 in the layout.</summary>
    private static async Task<(HttpStatusCode Status, JsonNode Body)> Send(
        HttpClient agent, Package package, string operations, Guid? requestId = null)
    {
        using var content = new StringContent(
            $$"""{ "requestId": "{{requestId ?? Guid.NewGuid()}}", "operations": {{WithIds(operations, package)}} }""", Encoding.UTF8, "application/json");
        using var response = await agent.PostAsync($"/api/v1/manage/packages/{package.Id}/changesets", content);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    private static string WithIds(string operations, Package package)
    {
        var ids = package.TourIds().Concat(package.BlockIds()).Concat(package.QuestionIds()).ToDictionary();
        return NamePattern().Replace(operations, name => $"{ids[name.Groups[1].Value]}");
    }

    [GeneratedRegex("<([^>]+)>")]
    private static partial Regex NamePattern();

    private static readonly Dictionary<string, (string Operations, string Expected)> Moves = new()
    {
        ["the first and the last tour change places"] = (
            """[ { "op": "moveTour", "tourId": <1>, "position": 3 }, { "op": "moveTour", "tourId": <3>, "position": 1 } ]""",
            "0[w1] 1[c1] 2[Б1(b1 b2) Б2(b3) Б3(b4) b5] 3[a1 a2 a3] П[s1]"),
        ["tours go round"] = (
            """[ { "op": "moveTour", "tourId": <3>, "position": 1 } ]""",
            "0[w1] 1[c1] 2[a1 a2 a3] 3[Б1(b1 b2) Б2(b3) Б3(b4) b5] П[s1]"),
        ["a tour goes there and back"] = (
            """[ { "op": "moveTour", "tourId": <1>, "position": 3 }, { "op": "moveTour", "tourId": <1>, "position": 1 } ]""",
            Start),
        ["the warmup and the shootout change places"] = (
            """[ { "op": "setTourType", "tourId": <П>, "type": "warmup" }, { "op": "setTourType", "tourId": <0>, "type": "shootout" } ]""",
            "0[s1] 1[a1 a2 a3] 2[Б1(b1 b2) Б2(b3) Б3(b4) b5] 3[c1] П[w1]"),
        ["a new tour in the place of a deleted one"] = (
            """
            [ { "op": "deleteTour", "tourId": <1> },
              { "op": "addTour", "position": 1, "questions": [ { "set": { "text": "n1" } }, { "set": { "text": "n2" } } ] } ]
            """,
            "0[w1] 1[n1 n2] 2[Б1(b1 b2) Б2(b3) Б3(b4) b5] 3[c1] П[s1]"),
        ["the questions of a deleted tour in another one"] = (
            """
            [ { "op": "moveQuestion", "questionId": <a1>, "tourId": <3>, "position": 0 },
              { "op": "moveQuestion", "questionId": <a3>, "tourId": <3>, "position": 1 },
              { "op": "deleteTour", "tourId": <1> } ]
            """,
            "0[w1] 1[Б1(b1 b2) Б2(b3) Б3(b4) b5] 2[a1 a3 c1] П[s1]"),
        ["questions turned round"] = (
            """
            [ { "op": "moveQuestion", "questionId": <a3>, "tourId": <1>, "position": 0 },
              { "op": "moveQuestion", "questionId": <a2>, "tourId": <1>, "position": 1 } ]
            """,
            "0[w1] 1[a3 a2 a1] 2[Б1(b1 b2) Б2(b3) Б3(b4) b5] 3[c1] П[s1]"),
        ["questions of two tours change places"] = (
            """
            [ { "op": "moveQuestion", "questionId": <a1>, "tourId": <3>, "position": 0 },
              { "op": "moveQuestion", "questionId": <c1>, "tourId": <1>, "position": 0 } ]
            """,
            "0[w1] 1[c1 a2 a3] 2[Б1(b1 b2) Б2(b3) Б3(b4) b5] 3[a1] П[s1]"),
        ["questions go round the blocks"] = (
            """
            [ { "op": "moveQuestion", "questionId": <b1>, "tourId": <2>, "blockId": <Б2>, "position": 0 },
              { "op": "moveQuestion", "questionId": <b3>, "tourId": <2>, "blockId": <Б3>, "position": 0 },
              { "op": "moveQuestion", "questionId": <b4>, "tourId": <2>, "blockId": <Б1>, "position": 0 } ]
            """,
            "0[w1] 1[a1 a2 a3] 2[Б1(b4 b2) Б2(b1) Б3(b3) b5] 3[c1] П[s1]"),
        ["a new question in the place of a deleted one"] = (
            """
            [ { "op": "deleteQuestion", "questionId": <a1> },
              { "op": "addQuestion", "tourId": <1>, "position": 0, "set": { "text": "n1" } } ]
            """,
            "0[w1] 1[n1 a2 a3] 2[Б1(b1 b2) Б2(b3) Б3(b4) b5] 3[c1] П[s1]"),
        ["blocks turned round"] = (
            """[ { "op": "moveBlock", "blockId": <Б3>, "position": 0 }, { "op": "moveBlock", "blockId": <Б2>, "position": 1 } ]""",
            "0[w1] 1[a1 a2 a3] 2[Б3(b4) Б2(b3) Б1(b1 b2) b5] 3[c1] П[s1]"),
        ["blocks and their questions change places"] = (
            """
            [ { "op": "moveBlock", "blockId": <Б2>, "position": 0 },
              { "op": "moveQuestion", "questionId": <b3>, "tourId": <2>, "blockId": <Б1>, "position": 0 },
              { "op": "moveQuestion", "questionId": <b1>, "tourId": <2>, "blockId": <Б2>, "position": 0 } ]
            """,
            "0[w1] 1[a1 a2 a3] 2[Б2(b1) Б1(b3 b2) Б3(b4) b5] 3[c1] П[s1]"),
        ["a new block in the place of a deleted one"] = (
            """
            [ { "op": "moveQuestion", "questionId": <b1>, "tourId": <2>, "blockId": <Б2> },
              { "op": "moveQuestion", "questionId": <b2>, "tourId": <2>, "blockId": <Б2> },
              { "op": "deleteBlock", "blockId": <Б1> },
              { "op": "addBlock", "tourId": <2>, "position": 0, "set": { "name": "Б4" }, "questionIds": [ <b4> ] } ]
            """,
            "0[w1] 1[a1 a2 a3] 2[Б4(b4) Б2(b3 b1 b2) Б3() b5] 3[c1] П[s1]"),
        ["tours, blocks and questions at once"] = (
            """
            [ { "op": "moveTour", "tourId": <2>, "position": 1 },
              { "op": "moveBlock", "blockId": <Б1>, "position": 2 },
              { "op": "moveQuestion", "questionId": <a2>, "tourId": <2>, "blockId": <Б3>, "position": 0 },
              { "op": "moveQuestion", "questionId": <b2>, "tourId": <1>, "position": 0 },
              { "op": "addTour", "position": 2, "questions": [ { "set": { "text": "n1" } } ] },
              { "op": "deleteTour", "tourId": <3> } ]
            """,
            "0[w1] 1[Б2(b3) Б3(a2 b4) Б1(b1) b5] 2[n1] 3[b2 a1 a3] П[s1]"),
    };

    public static TheoryData<string> AllMoves => new(Moves.Keys);

    [SkippableTheory]
    [MemberData(nameof(AllMoves))]
    public async Task AChangeset_MayExchangePlaces(string name)
    {
        var (operations, expected) = Moves[name];
        var package = await PackageLayout.Seed(Factory, Start);
        using var agent = await Agent();

        var (status, body) = await Send(agent, package, operations);

        status.Should().Be(HttpStatusCode.OK, body.ToJsonString());
        (await PackageLayout.Of(Factory, package.Id)).Should().Be(expected);
    }

    /// <summary>Everybody wants the last place: the editor's changes and the changesets wait for each other.</summary>
    [SkippableFact]
    public async Task TheEditorAndAnAgent_AtTheSameTime()
    {
        var package = await PackageLayout.Seed(Factory, Start);
        var (tour, blocks) = (package.TourIds()["1"], package.BlockIds());
        using var agent = await Agent();
        Task<StructureResult> Edit(Func<PackageStructureService, Task<StructureResult>> change) => With(change);

        var edits = Task.WhenAll(
            Edit(s => s.AddTour(package.Id)),
            Edit(s => s.AddQuestion(package.Id, tour, null)),
            Edit(s => s.MoveBlock(package.Id, blocks["Б1"], package.TourIds()["2"], blocks["Б3"])));
        var changesets = Task.WhenAll(
            Send(agent, package, """[ { "op": "addTour" } ]"""),
            Send(agent, package, """[ { "op": "addQuestion", "tourId": <1> } ]"""),
            Send(agent, package, """[ { "op": "moveQuestion", "questionId": <b5>, "tourId": <3> }, { "op": "addTour" } ]"""));

        (await edits).Should().OnlyContain(r => r.Success);
        (await changesets).Should().OnlyContain(r => r.Status == HttpStatusCode.OK);
        (await PackageLayout.Of(Factory, package.Id)).Should()
            .Be("0[w1] 1[a1 a2 a3 new new] 2[Б2(b3) Б3(b4) Б1(b1 b2)] 3[c1 b5] 4[] 5[] 6[] П[s1]");
    }

    #region One place given twice

    private const string PlaceTaken =
        "Another change put tours, blocks or questions of this package in the same places at the same moment. " +
        "Nothing was saved: re-read the package and retry the changeset.";

    /// <summary>What a commit answers when two rows have one position, for each of the constraints.</summary>
    public static TheoryData<string> Constraints => new(QuestionsHubDbContext.PositionConstraints);

    private static string Violation(string constraint) =>
        $"DO $$ BEGIN RAISE unique_violation USING CONSTRAINT = '{constraint}'; END $$";

    [SkippableTheory]
    [MemberData(nameof(Constraints))]
    public async Task InAChangeset_IsAConflict_AndNothingIsSaved(string constraint)
    {
        var package = await PackageLayout.Seed(Factory, Start);
        using var agent = await Agent();
        const string operations = """[ { "op": "moveTour", "tourId": <3>, "position": 1 } ]""";
        var requestId = Guid.NewGuid();
        _beforeCommit.Sql = Violation(constraint);

        var (status, body) = await Send(agent, package, operations, requestId);

        _beforeCommit.Sql.Should().BeNull("the commit has failed");
        status.Should().Be(HttpStatusCode.Conflict);
        body["error"]!.GetValue<string>().Should().Be(PlaceTaken);
        (await PackageLayout.Of(Factory, package.Id)).Should().Be(Start);
        (await Read(db => db.PackageChangesets.AnyAsync(c => c.PackageId == package.Id))).Should().BeFalse();

        // The same request once more: nothing of the first one is in the way
        (status, body) = await Send(agent, package, operations, requestId);
        status.Should().Be(HttpStatusCode.OK, body.ToJsonString());
        body["replayed"]!.GetValue<bool>().Should().BeFalse();
        (await PackageLayout.Of(Factory, package.Id)).Should().StartWith("0[w1] 1[c1] 2[a1 a2 a3]");
    }

    /// <summary>A constraint that isn't deferred refuses the statement, not the commit.</summary>
    [SkippableFact]
    public async Task InAChangeset_IsAConflict_WhenTheSaveIsRefused()
    {
        var package = await PackageLayout.Seed(Factory, Start);
        using var agent = await Agent();
        // Where the save puts a moved block for a moment
        _beforeSave.Run = () => Read(db =>
        {
            db.Blocks.Add(new Block { TourId = package.TourIds()["2"], OrderIndex = -1 });
            return db.SaveChangesAsync();
        });

        var (status, body) = await Send(agent, package, """[ { "op": "moveBlock", "blockId": <Б3>, "position": 0 } ]""");

        _beforeSave.Run.Should().BeNull();
        status.Should().Be(HttpStatusCode.Conflict, body.ToJsonString());
        body["error"]!.GetValue<string>().Should().Be(PlaceTaken);
        (await Read(db => db.PackageChangesets.AnyAsync(c => c.PackageId == package.Id))).Should().BeFalse();
        (await Read(db => db.Blocks.SingleAsync(b => b.Id == package.BlockIds()["Б3"]))).OrderIndex.Should().Be(2);
    }

    [SkippableFact]
    public async Task OverMcp_IsAnErrorOfTheTool()
    {
        var package = await PackageLayout.Seed(Factory, Start);
        var http = await Agent();
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            http, NullLoggerFactory.Instance, ownsHttpClient: true));
        _beforeCommit.Sql = Violation("IX_Tours_PackageId_OrderIndex");

        var result = await client.CallToolAsync("apply_changeset", new Dictionary<string, object?>
        {
            ["packageId"] = package.Id,
            ["operations"] = JsonDocument.Parse(WithIds("""[ { "op": "moveTour", "tourId": <3>, "position": 1 } ]""", package)).RootElement,
            ["dryRun"] = false,
            ["requestId"] = Guid.NewGuid()
        });

        result.IsError.Should().BeTrue();
        string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text)).Should().Contain(PlaceTaken);
        (await PackageLayout.Of(Factory, package.Id)).Should().Be(Start);
    }

    [SkippableTheory]
    [MemberData(nameof(Constraints))]
    public async Task InTheEditor_IsARefusal_AndNothingIsSaved(string constraint)
    {
        var package = await PackageLayout.Seed(Factory, Start);
        var tours = package.TourIds();
        Task<StructureResult> Move() => With<PackageStructureService, StructureResult>(s => s.MoveTour(package.Id, tours["3"], tours["0"]));
        _beforeCommit.Sql = Violation(constraint);

        (await Move()).Refusal.Should().Be("Не вдалося зберегти зміну. Спробуйте ще раз.");

        _beforeCommit.Sql.Should().BeNull("the commit has failed");
        (await PackageLayout.Of(Factory, package.Id)).Should().Be(Start);
        (await Move()).Refusal.Should().BeNull();
    }

    [SkippableFact]
    public async Task InAnImport_FailsTheJob_AndNothingIsLeft()
    {
        var owner = await TestData.AdminId(Factory);
        var title = $"Імпорт {Guid.NewGuid():N}";
        _beforeCommit.Sql = Violation("IX_Questions_TourId_OrderIndex");

        var job = await With<PackageImportService, PackageImportJob>(async imports =>
        {
            using var file = Qhub(title);
            var queued = await imports.Enqueue(owner, "positions.qhub", file, file.Length, PackageType.Www);
            await imports.Process(queued.Id, default);
            return await Read(db => db.PackageImportJobs.AsNoTracking().SingleAsync(j => j.Id == queued.Id));
        });

        _beforeCommit.Sql.Should().BeNull("the commit has failed");
        job.Status.Should().Be(ImportJobStatus.Failed);
        job.ErrorMessage.Should().Be("Не вдалося зберегти пакет в базу даних");
        job.PackageId.Should().BeNull();
        (await Read(db => db.Packages.AnyAsync(p => p.Title == title))).Should().BeFalse();
        var media = Path.Combine(Factory.Services.GetRequiredService<IOptions<MediaUploadOptions>>().Value.UploadsPath, "handouts");
        Directory.EnumerateFiles(media).Should().BeEmpty("the picture went with the package");
    }

    private static MemoryStream Qhub(string title)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var json = new StreamWriter(zip.CreateEntry("package.json").Open(), new UTF8Encoding(false)))
                json.Write($$"""
                    { "formatVersion": "1.2", "title": "{{title}}", "tours": [ { "number": "1", "questions": [
                      { "number": "1", "text": "Перше", "answer": "Відповідь", "handoutAssetFileName": "h.png" },
                      { "number": "2", "text": "Друге", "answer": "Відповідь" } ] } ] }
                    """);
            using var asset = zip.CreateEntry("assets/h.png").Open();
            asset.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3]);
        }
        stream.Position = 0;
        return stream;
    }

    /// <summary>Runs something once, when a writer has read the package and is about to save.</summary>
    private sealed class BeforeSave : SaveChangesInterceptor
    {
        public Func<Task>? Run;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Tour>().Any() && Interlocked.Exchange(ref Run, null) is { } run)
                await run();
            return result;
        }
    }

    /// <summary>Runs a statement once in the transaction of a writer of tours, right before its commit.</summary>
    private sealed class BeforeCommit : DbTransactionInterceptor
    {
        public string? Sql;

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<Tour>().Any() == true && Interlocked.Exchange(ref Sql, null) is { } sql)
            {
                await using var command = transaction.Connection!.CreateCommand();
                (command.CommandText, command.Transaction) = (sql, transaction);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            return result;
        }
    }

    #endregion
}
