using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The lifecycle of an uploaded results table: concurrent calls, a client that goes away, and faults of the database.
/// What is stored of a table: <see cref="PackageResultsServicePostgresTests"/>.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class UploadedResultsPostgresTests(PostgresFixture database)
{
    /// <summary>For <see cref="TestData.CreatePackage"/>: tours of 2 and 1 questions.</summary>
    private static JsonElement Table(string title, string team = "Команда А", bool withExtras = true)
    {
        var first = new JsonObject { ["name"] = team, ["points"] = 2 };
        var second = new JsonObject { ["name"] = "Команда Б", ["points"] = 1 };
        var root = new JsonObject { ["format"] = "qh-results/1", ["title"] = title, ["teams"] = new JsonArray(first, second) };
        if (withExtras)
        {
            root["sourceUrl"] = "https://example.org/cup";
            root["provenance"] = "Архів клубу";
            root["tiebreakLabel"] = "Рейтинг";
            root["played"] = new JsonObject { ["from"] = "2004-01-17", ["to"] = null };
            root["questions"] = new JsonArray(Enumerable.Range(1, 3)
                .Select(i => (JsonNode)new JsonObject { ["name"] = $"{i}", ["kind"] = "regular" }).ToArray());
            (first["town"], first["position"], first["tiebreak"]) = ("Львів", 1.5, 312.1234m);
            (second["position"], second["tiebreak"]) = (3, -7);
            (first["tourPoints"], first["answers"]) = (new JsonArray(1, 1), new JsonArray(1, 0, 1));
            (second["tourPoints"], second["answers"]) = (new JsonArray(1, 0), new JsonArray(1, 0, null));
        }

        return JsonSerializer.SerializeToElement(root);
    }

    private static async Task<T> With<T>(QuestionsHubAppFactory factory, Func<PackageResultsService, Task<T>> action)
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<PackageResultsService>());
    }

    private static async Task<T> WithDb<T>(QuestionsHubAppFactory factory, Func<QuestionsHubDbContext, Task<T>> action)
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>());
    }

    private static Task<List<TeamResult>> Teams(QuestionsHubAppFactory factory, int sourceId) =>
        WithDb(factory, db => db.TeamResults.AsNoTracking().Where(t => t.ResultsSourceId == sourceId).OrderByDescending(t => t.Points).ToListAsync());

    private static Task<List<QuestionStat>> Stats(QuestionsHubAppFactory factory, int packageId) =>
        WithDb(factory, db => db.QuestionStats.AsNoTracking().Where(s => s.Question.Tour.PackageId == packageId).ToListAsync());

    [SkippableFact]
    public async Task Upload_Reload_Replace_Delete()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);
        var package = await TestData.CreatePackage(factory, null);

        var source = await With(factory, s => s.UploadSource(package.Id, Table("Кубок")));

        source.LoadError.Should().BeNull(source.LoadErrorDetail);
        source.WarningsJson.Should().BeNull();
        (source.TeamsCount, source.StatsMapped, source.Url, source.TiebreakLabel, source.Provenance)
            .Should().Be((2, true, "https://example.org/cup", "Рейтинг", "Архів клубу"));
        var teams = await Teams(factory, source.Id);
        (teams[0].Name, teams[0].Town, teams[0].Points, teams[0].Position, teams[0].Tiebreak).Should().Be(("Команда А", "Львів", 2m, 1.5m, 312.1234m));
        JsonSerializer.Deserialize<int[]>(teams[0].ResultsByTourJson!).Should().Equal(1, 1);
        teams[1].Tiebreak.Should().Be(-7);
        (await Stats(factory, package.Id)).Select(s => (s.CorrectCount, s.TotalTeams)).Should().BeEquivalentTo([(2, 2), (0, 2), (1, 1)]);
        (await WithDb(factory, db => db.Packages.Where(p => p.Id == package.Id).Select(p => p.PlayedFrom).SingleAsync())).Should().Be(new DateOnly(2004, 1, 17));

        // A reload reads the stored JSON (jsonb reorders its keys) and gives the same rows
        var reloaded = await With(factory, s => s.LoadSource(source.Id));
        reloaded.LoadError.Should().BeNull(reloaded.LoadErrorDetail);
        reloaded.LoadedAt.Should().BeAfter(source.LoadedAt!.Value);
        (await Teams(factory, source.Id)).Should().BeEquivalentTo(teams, o => o.Excluding(t => t.Id));

        var replaced = await With(factory, s => s.ReplaceUpload(source.Id, Table("Кубок, уточнено", withExtras: false)));
        replaced.LoadError.Should().BeNull(replaced.LoadErrorDetail);
        (replaced.Id, replaced.Title, replaced.Url, replaced.DisplayUrl, replaced.TiebreakLabel, replaced.Provenance, replaced.StatsMapped)
            .Should().Be((source.Id, "Кубок, уточнено", "", null, null, null, false));
        teams = await Teams(factory, source.Id);
        teams.Should().HaveCount(2).And.OnlyContain(t => t.Town == null && t.Position == null && t.Tiebreak == null
                                                         && t.ResultsByTourJson == null && t.ResultsByQuestionJson == null);
        (await Stats(factory, package.Id)).Should().BeEmpty();

        await With(factory, async s =>
        {
            await s.DeleteSource(source.Id);
            return true;
        });
        (await Teams(factory, source.Id)).Should().BeEmpty();
        (await With(factory, s => s.GetSourcesForPackage(package.Id))).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Reload_WaitingForAReplacement_LoadsTheReplacement()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);
        var package = await TestData.CreatePackage(factory, null);
        var source = await With(factory, s => s.UploadSource(package.Id, Table("Кубок")));

        Task<ResultsSource> reload;
        using (await PackageWriteLocks.Acquire(package.Id))
        {
            reload = With(factory, s => s.LoadSource(source.Id));
            await Task.Delay(500); // let the reload read whatever it reads before the lock
            reload.IsCompleted.Should().BeFalse("a reload waits for the package lock");
            await WithDb(factory, db => db.ResultsSources.Where(s => s.Id == source.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.RawPayload, Table("Кубок", team: "Нова команда").GetRawText())));
        }

        (await reload).LoadError.Should().BeNull();
        (await Teams(factory, source.Id))[0].Name.Should().Be("Нова команда");
    }

    [SkippableFact]
    public async Task ReplacementsAndReloads_AtOnce_LeaveRowsAndPayloadOfOneVersion()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);
        var package = await TestData.CreatePackage(factory, null);
        var source = await With(factory, s => s.UploadSource(package.Id, Table("Кубок")));

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => i % 2 == 0
            ? With(factory, s => s.ReplaceUpload(source.Id, Table("Кубок", team: $"Версія {i}")))
            : With(factory, s => s.LoadSource(source.Id))));

        var stored = await WithDb(factory, db => db.ResultsSources.AsNoTracking().SingleAsync(s => s.Id == source.Id));
        stored.LoadError.Should().BeNull(stored.LoadErrorDetail);
        var teams = await Teams(factory, source.Id);
        teams.Should().HaveCount(2);
        JsonNode.Parse(stored.RawPayload!)!["teams"]![0]!["name"]!.GetValue<string>().Should().Be(teams[0].Name);
    }

    [SkippableFact]
    public async Task FailedSave_OfAReplacement_KeepsTheOldContent_AndAReloadRestoresIt()
    {
        database.SkipIfUnavailable();
        var commits = new FailingCommits();
        await using var factory = Factory(commits);
        var package = await TestData.CreatePackage(factory, null);
        var source = await With(factory, s => s.UploadSource(package.Id, Table("Кубок")));
        var teams = await Teams(factory, source.Id);

        commits.Next = new InvalidOperationException("The commit failed.");
        var failed = await With(factory, s => s.ReplaceUpload(source.Id, Table("Інша назва", team: "Нова команда", withExtras: false)));

        failed.LoadError.Should().NotBeNullOrEmpty();
        (failed.Title, failed.Url, failed.Provenance, failed.TiebreakLabel).Should().Be(("Кубок", "https://example.org/cup", "Архів клубу", "Рейтинг"));
        (await Teams(factory, source.Id)).Should().BeEquivalentTo(teams);
        (await Stats(factory, package.Id)).Should().HaveCount(3);

        (await With(factory, s => s.LoadSource(source.Id))).LoadError.Should().BeNull();
        (await Teams(factory, source.Id)).Should().BeEquivalentTo(teams, o => o.Excluding(t => t.Id), "the old JSON is still the stored one");
    }

    [SkippableFact]
    public async Task FailedDelete_KeepsTheSource_ItsTeams_AndTheStatistics()
    {
        database.SkipIfUnavailable();
        var commits = new FailingCommits();
        await using var factory = Factory(commits);
        var package = await TestData.CreatePackage(factory, null);
        var source = await With(factory, s => s.UploadSource(package.Id, Table("Кубок")));
        var teams = await Teams(factory, source.Id);
        async Task<bool> Delete()
        {
            await With(factory, async s =>
            {
                await s.DeleteSource(source.Id);
                return true;
            });
            return true;
        }

        commits.Next = new InvalidOperationException("The commit failed.");
        await FluentActions.Awaiting(Delete).Should().ThrowAsync<InvalidOperationException>();

        (await With(factory, s => s.GetSourcesForPackage(package.Id))).Should().ContainSingle(s => s.TeamsCount == 2);
        (await Teams(factory, source.Id)).Should().BeEquivalentTo(teams);
        (await Stats(factory, package.Id)).Should().HaveCount(3);
        await Delete();
        (await Stats(factory, package.Id)).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task FailedSave_OfANewUpload_LeavesASourceThatAReloadLoads()
    {
        database.SkipIfUnavailable();
        var commits = new FailingCommits();
        await using var factory = Factory(commits);
        var package = await TestData.CreatePackage(factory, null);

        commits.Next = new InvalidOperationException("The commit failed.");
        var failed = await With(factory, s => s.UploadSource(package.Id, Table("Кубок")));

        failed.LoadError.Should().NotBeNullOrEmpty();
        failed.LoadedAt.Should().BeNull();
        failed.Title.Should().Be("Кубок");
        (await With(factory, s => s.LoadSource(failed.Id))).TeamsCount.Should().Be(2);
        (await Teams(factory, failed.Id)).Should().HaveCount(2);
    }

    [SkippableFact]
    public async Task ClientThatDisconnects_OnceTheSourceExists_StillGetsItLoaded()
    {
        database.SkipIfUnavailable();
        using var client = new CancellationTokenSource();
        var disconnect = new CancelOnSourceInsert(client);
        await using var factory = new QuestionsHubAppFactory(database,
            configureServices: services => services.AddDbContext<QuestionsHubDbContext>(o => o.AddInterceptors(disconnect)));
        var package = await TestData.CreatePackage(factory, null);

        var source = await With(factory, s => s.UploadSource(package.Id, Table("Кубок"), client.Token));

        client.IsCancellationRequested.Should().BeTrue("the disconnect happened during the insert");
        source.LoadedAt.Should().NotBeNull();
        (await Teams(factory, source.Id)).Should().HaveCount(2);
    }

    [SkippableFact]
    public async Task TransientFault_IsRetried_WithoutDuplicatingOrLosingAnything()
    {
        database.SkipIfUnavailable();
        var commits = new FailingCommits();
        await using var factory = Factory(commits);
        var package = await TestData.CreatePackage(factory, null);

        commits.Next = new NpgsqlException("The connection was lost.", new TimeoutException());
        var source = await With(factory, s => s.UploadSource(package.Id, Table("Кубок")));

        commits.Next.Should().BeNull("the fault fired");
        source.LoadError.Should().BeNull(source.LoadErrorDetail);
        var teams = await Teams(factory, source.Id);
        teams.Should().HaveCount(2).And.OnlyContain(t => t.Position != null && t.Tiebreak != null && t.ResultsByTourJson != null && t.ResultsByQuestionJson != null);
        (await Stats(factory, package.Id)).Should().HaveCount(3);
    }

    private QuestionsHubAppFactory Factory(FailingCommits commits) =>
        new(database, configureServices: services => services.AddDbContext<QuestionsHubDbContext>(o => o.AddInterceptors(commits)));

    /// <summary>Cancels the caller's token while the source row is being inserted.</summary>
    private sealed class CancelOnSourceInsert(CancellationTokenSource client) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"ResultsSources\""))
                client.Cancel();
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Throws <see cref="Next"/> once, in place of the next explicit transaction's commit.</summary>
    private sealed class FailingCommits : DbTransactionInterceptor
    {
        public Exception? Next { get; set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Next is not { } fault)
                return ValueTask.FromResult(result);

            Next = null;
            throw fault;
        }
    }
}
