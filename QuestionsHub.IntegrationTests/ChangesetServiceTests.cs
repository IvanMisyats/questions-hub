using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The transactional changeset service against PostgreSQL: atomic apply with audit and real ids,
/// dry runs, rollback, idempotent retries, version conflicts, access, limits and races.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class ChangesetServiceTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory(params (string Key, int Value)[] limits) => CreateFactory(null, limits);

    /// <param name="uploads">Media folder for this host (null: the shared Development folder).</param>
    private QuestionsHubAppFactory CreateFactory(TempUploads? uploads, params (string Key, int Value)[] limits)
    {
        database.SkipIfUnavailable();
        var settings = limits.ToDictionary(
            l => $"RateLimits:{l.Key}",
            l => (string?)l.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new QuestionsHubAppFactory(database, settings, uploads == null
            ? null
            : services => services.PostConfigure<MediaUploadOptions>(o => o.UploadsPath = uploads.Root));
    }

    /// <summary>A principal exactly as the token authentication handler builds it.</summary>
    private static async Task<ClaimsPrincipal> Agent(
        QuestionsHubAppFactory factory, string userId, IReadOnlyCollection<int>? packageIds = null)
    {
        var raw = await TestData.CreateToken(factory, userId, TokenScope.ReadWrite, packageIds);
        using var scope = factory.Services.CreateScope();
        var validated = await scope.ServiceProvider.GetRequiredService<PersonalAccessTokenService>().Validate(raw);
        return PersonalAccessTokenAuthenticationHandler.CreatePrincipal(validated!);
    }

    private static ChangesetRequest Request(string operationsJson, Guid? requestId = null, bool dryRun = false,
        string? expectedVersion = null, string? summary = null)
    {
        using var document = JsonDocument.Parse(operationsJson);
        return new ChangesetRequest(dryRun ? requestId : requestId ?? Guid.NewGuid(), expectedVersion, summary, dryRun,
            document.RootElement.Clone());
    }

    private static async Task<ChangesetResult> Execute(QuestionsHubAppFactory factory, ClaimsPrincipal agent, int packageId, ChangesetRequest request)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PackageChangesetService>().Execute(agent, packageId, request);
    }

    private static async Task<T> Query<T>(QuestionsHubAppFactory factory, Func<QuestionsHubDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>());
    }

    private static async Task<Question> FirstQuestion(QuestionsHubAppFactory factory, int packageId) =>
        await Query(factory, db => db.Questions.Include(q => q.Authors).AsNoTracking()
            .Where(q => q.Tour.PackageId == packageId && q.Tour.OrderIndex == 0)
            .OrderBy(q => q.OrderIndex).FirstAsync());

    private static async Task<string> CurrentVersion(QuestionsHubAppFactory factory, int packageId) =>
        await Query(factory, async db => PackageGraph.Fingerprint(
            await db.Packages.AsNoTracking().WithEditableGraph().FirstAsync(p => p.Id == packageId)));

    [SkippableFact]
    public async Task Apply_SavesChanges_AndAnAuditRowWithRealIds()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var question = await FirstQuestion(factory, package.Id);
        var newAuthor = $"Нова{Guid.NewGuid():N}"[..20];

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "text": "Виправлений текст" } },
              { "op": "setQuestionAuthors", "questionId": {{question.Id}}, "authors": [ { "firstName": "Авторка", "lastName": "{{newAuthor}}" } ] } ]
            """, summary: "Виправлення за листом"));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        var response = result.Response!;
        response.ChangesetId.Should().NotBeNull();
        response.DryRun.Should().BeFalse();
        response.Changes.Should().HaveCount(2);
        response.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id), "versionAfter matches a fresh read");

        (await FirstQuestion(factory, package.Id)).Text.Should().Be("Виправлений текст");

        var audit = await Query(factory, db => db.PackageChangesets.AsNoTracking().SingleAsync(c => c.Id == response.ChangesetId));
        audit.PackageId.Should().Be(package.Id);
        audit.UserId.Should().Be(editor.Id);
        audit.TokenName.Should().Be("test");
        audit.Summary.Should().Be("Виправлення за листом");
        audit.OperationCount.Should().Be(2);
        audit.VersionBefore.Should().Be(response.VersionBefore);
        var stored = JsonSerializer.Deserialize<List<ChangeDto>>(audit.ChangesJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        stored.Single(c => c.Field == "authors").After!.AsArray().Single()!["id"]!.GetValue<int>()
            .Should().BeGreaterThan(0, "the new author's generated id is in the audit");
    }

    [SkippableFact]
    public async Task DryRun_PreviewsWithoutWritingAnything()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var question = await FirstQuestion(factory, package.Id);
        var lastName = $"Чернетка{Guid.NewGuid():N}"[..20];
        var versionBefore = await CurrentVersion(factory, package.Id);

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "text": "Попередній перегляд" } },
              { "op": "setQuestionAuthors", "questionId": {{question.Id}}, "authors": [ { "firstName": "Тимчасова", "lastName": "{{lastName}}" } ] },
              { "op": "setTags", "tags": [ "тег{{lastName}}" ] } ]
            """, dryRun: true));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        result.Response!.DryRun.Should().BeTrue();
        result.Response.ChangesetId.Should().BeNull();
        result.Response.VersionBefore.Should().Be(versionBefore);
        result.Response.Changes.Should().HaveCount(3);

        (await FirstQuestion(factory, package.Id)).Text.Should().Be("Перше питання");
        (await Query(factory, db => db.Authors.AnyAsync(a => a.LastName == lastName))).Should().BeFalse();
        (await Query(factory, db => db.Tags.AnyAsync(t => t.Name.EndsWith(lastName)))).Should().BeFalse();
        (await Query(factory, db => db.PackageChangesets.AnyAsync(c => c.PackageId == package.Id))).Should().BeFalse();
        (await CurrentVersion(factory, package.Id)).Should().Be(versionBefore);
    }

    [SkippableFact]
    public async Task InvalidOperation_RollsBackEverything()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var question = await FirstQuestion(factory, package.Id);

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "text": "Не має зберегтися" } },
              { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "answer": null } } ]
            """));

        result.Status.Should().Be(ChangesetStatus.Invalid);
        result.OperationIndex.Should().Be(1);
        (await FirstQuestion(factory, package.Id)).Text.Should().Be("Перше питання");
        (await Query(factory, db => db.PackageChangesets.AnyAsync(c => c.PackageId == package.Id))).Should().BeFalse();
    }

    [SkippableFact]
    public async Task Retry_WithTheSameRequestId_ReturnsTheStoredResult_WithoutApplyingAgain()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var question = await FirstQuestion(factory, package.Id);
        var requestId = Guid.NewGuid();
        var json = $$"""[ { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "comment": "Раз" } } ]""";

        var first = await Execute(factory, agent, package.Id, Request(json, requestId));
        var retry = await Execute(factory, agent, package.Id, Request(json, requestId));

        first.Status.Should().Be(ChangesetStatus.Ok, first.Error);
        retry.Status.Should().Be(ChangesetStatus.Ok, retry.Error);
        retry.Response!.Replayed.Should().BeTrue();
        retry.Response.ChangesetId.Should().Be(first.Response!.ChangesetId);
        retry.Response.VersionBefore.Should().Be(first.Response.VersionBefore);
        retry.Response.VersionAfter.Should().Be(first.Response.VersionAfter);
        retry.Response.TotalQuestions.Should().Be(first.Response.TotalQuestions);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        JsonSerializer.Serialize(retry.Response.Changes, web).Should().Be(JsonSerializer.Serialize(first.Response.Changes, web));
        JsonSerializer.Serialize(retry.Response.Warnings, web).Should().Be(JsonSerializer.Serialize(first.Response.Warnings, web));
        (await Query(factory, db => db.PackageChangesets.CountAsync(c => c.PackageId == package.Id))).Should().Be(1);
    }

    /// <summary>
    /// A new diff has one position entry per question. A stored one can have several (each operation's step and the
    /// renumbering's): it is a record of what was answered, so nothing is merged when it is read.
    /// </summary>
    [SkippableFact]
    public async Task StoredDiff_WithSeveralPositionEntriesOfAQuestion_IsReturnedAsItIs()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var question = await FirstQuestion(factory, package.Id);
        var request = Request($$"""[ { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "comment": "К" } } ]""");
        var changesetId = (await Execute(factory, agent, package.Id, request)).Response!.ChangesetId!.Value;

        ChangeDto Position(int? operation, int before, int after) =>
            new(operation, "question", question.Id, "Тур 1, запитання 1", "orderIndex", before, after, null, null);
        List<ChangeDto> stored = [Position(0, 3, 0), Position(null, 0, 2)];
        var json = JsonSerializer.Serialize(stored, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await Query(factory, db => db.PackageChangesets.Where(c => c.Id == changesetId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ChangesJson, json)));

        static (int?, string?, int, int) Shape(ChangeDto c) =>
            (c.OperationIndex, c.Field, c.Before!.GetValue<int>(), c.After!.GetValue<int>());
        (int?, string?, int, int)[] expected = [(0, "orderIndex", 3, 0), (null, "orderIndex", 0, 2)];

        using var scope = factory.Services.CreateScope();
        var detail = await scope.ServiceProvider.GetRequiredService<PackageChangesetService>().GetChangeset(package.Id, changesetId);
        detail!.Changes.Select(Shape).Should().Equal(expected, "the history shows the row as stored");

        var replay = await Execute(factory, agent, package.Id, request);
        replay.Response!.Replayed.Should().BeTrue();
        replay.Response.Changes.Select(Shape).Should().Equal(expected, "a retry gets the answer of the first request");
    }

    [SkippableFact]
    public async Task RequestIdReused_ForADifferentBody_IsAConflict()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var question = await FirstQuestion(factory, package.Id);
        var requestId = Guid.NewGuid();

        await Execute(factory, agent, package.Id, Request($$"""[ { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "comment": "А" } } ]""", requestId));
        var reused = await Execute(factory, agent, package.Id, Request($$"""[ { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "comment": "Б" } } ]""", requestId));

        reused.Status.Should().Be(ChangesetStatus.Conflict);
        (await FirstQuestion(factory, package.Id)).Comment.Should().Be("А");
    }

    [SkippableFact]
    public async Task Apply_RequiresARequestId()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        using var document = JsonDocument.Parse("""[ { "op": "setSharedEditors", "value": true } ]""");

        var result = await Execute(factory, agent, package.Id,
            new ChangesetRequest(null, null, null, DryRun: false, document.RootElement.Clone()));

        result.Status.Should().Be(ChangesetStatus.Invalid);
        result.Error.Should().Contain("requestId");
    }

    [SkippableFact]
    public async Task ExpectedVersion_StaleIsAConflict_CurrentIsApplied()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var question = await FirstQuestion(factory, package.Id);
        var version = await CurrentVersion(factory, package.Id);

        // Someone edits the package in the UI after the agent read it.
        await Query(factory, async db =>
        {
            (await db.Questions.FirstAsync(q => q.Id == question.Id)).Comment = "Зміна з редактора";
            return await db.SaveChangesAsync();
        });

        var stale = await Execute(factory, agent, package.Id, Request(
            $$"""[ { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "comment": "Агент" } } ]""", expectedVersion: version));
        stale.Status.Should().Be(ChangesetStatus.Conflict);
        (await FirstQuestion(factory, package.Id)).Comment.Should().Be("Зміна з редактора");

        var current = await Execute(factory, agent, package.Id, Request(
            $$"""[ { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "comment": "Агент" } } ]""",
            expectedVersion: await CurrentVersion(factory, package.Id)));
        current.Status.Should().Be(ChangesetStatus.Ok, current.Error);
    }

    [SkippableFact]
    public async Task PackagesOutsideRightsOrAllowlist_AreNotFound()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var other = await TestBrowser.CreateUser(factory, "Editor");
        var own = await TestData.CreatePackage(factory, editor.Id);
        var foreign = await TestData.CreatePackage(factory, other.Id);
        var json = """[ { "op": "updatePackage", "set": { "title": "Захоплено" } } ]""";

        var editorAgent = await Agent(factory, editor.Id);
        (await Execute(factory, editorAgent, foreign.Id, Request(json))).Status.Should().Be(ChangesetStatus.NotFound);
        (await Execute(factory, editorAgent, 999_999, Request(json))).Status.Should().Be(ChangesetStatus.NotFound);

        var restrictedAdmin = await Agent(factory, (await TestBrowser.CreateUser(factory, "Admin")).Id, packageIds: [own.Id]);
        (await Execute(factory, restrictedAdmin, foreign.Id, Request(json))).Status.Should().Be(ChangesetStatus.NotFound);

        (await Query(factory, db => db.Packages.AsNoTracking().FirstAsync(p => p.Id == foreign.Id))).Title.Should().Be("Тестовий пакет");
    }

    [SkippableFact]
    public async Task TotalQuestions_IsRecounted()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        await Query(factory, async db =>
        {
            (await db.Packages.FirstAsync(p => p.Id == package.Id)).TotalQuestions = 99; // drifted counter
            return await db.SaveChangesAsync();
        });
        var agent = await Agent(factory, editor.Id);

        var result = await Execute(factory, agent, package.Id, Request("""[ { "op": "updatePackage", "set": { "description": "Опис" } } ]"""));

        result.Response!.TotalQuestions.Should().Be(3);
        (await Query(factory, db => db.Packages.AsNoTracking().FirstAsync(p => p.Id == package.Id))).TotalQuestions.Should().Be(3);
    }

    [SkippableFact]
    public async Task WriteBudget_IsPerToken_AndCountsDryRuns()
    {
        await using var factory = CreateFactory(("AgentWritePerMinute", 1));
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var otherAgent = await Agent(factory, editor.Id);
        var json = """[ { "op": "updatePackage", "set": { "description": "Опис" } } ]""";

        (await Execute(factory, agent, package.Id, Request(json, dryRun: true))).Status.Should().Be(ChangesetStatus.Ok);
        (await Execute(factory, agent, package.Id, Request(json))).Status.Should().Be(ChangesetStatus.RateLimited);
        (await Execute(factory, otherAgent, package.Id, Request(json))).Status.Should().Be(ChangesetStatus.Ok);
    }

    [SkippableFact]
    public async Task ConcurrentChangesets_OnOnePackage_AreBothApplied()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var questions = await Query(factory, db => db.Questions.AsNoTracking()
            .Where(q => q.Tour.PackageId == package.Id).OrderBy(q => q.Id).Select(q => q.Id).ToListAsync());

        var results = await Task.WhenAll(
            Execute(factory, agent, package.Id, Request($$"""[ { "op": "updateQuestion", "questionId": {{questions[0]}}, "set": { "comment": "Перший" } } ]""")),
            Execute(factory, agent, package.Id, Request($$"""[ { "op": "updateQuestion", "questionId": {{questions[1]}}, "set": { "comment": "Другий" } } ]""")));

        results.Should().OnlyContain(r => r.Status == ChangesetStatus.Ok);
        var comments = await Query(factory, db => db.Questions.AsNoTracking()
            .Where(q => questions.Contains(q.Id)).Select(q => q.Comment).ToListAsync());
        comments.Should().Contain(["Перший", "Другий"]);
        // Serialized: whichever ran second started from the other's result.
        var (a, b) = (results[0].Response!, results[1].Response!);
        (a.VersionAfter == b.VersionBefore || b.VersionAfter == a.VersionBefore).Should().BeTrue();
    }

    [SkippableFact]
    public async Task NewAuthor_CreatedConcurrentlyElsewhere_IsAConflict_NotAnError()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var question = await FirstQuestion(factory, package.Id);
        var lastName = $"Гонка{Guid.NewGuid():N}"[..20];

        // Another writer inserts the same author and keeps its transaction open: the changeset's
        // insert of that name blocks on the unique index, then fails once the other side commits.
        // (Raw connection: the app's retrying execution strategy forbids ad-hoc EF transactions.)
        await using var other = new NpgsqlConnection(database.ConnectionString);
        await other.OpenAsync();
        await using var otherTransaction = await other.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO \"Authors\" (\"FirstName\", \"LastName\") VALUES ('Одночасний', @last)", other, otherTransaction))
        {
            insert.Parameters.AddWithValue("last", lastName);
            await insert.ExecuteNonQueryAsync();
        }

        var changeset = Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "setQuestionAuthors", "questionId": {{question.Id}}, "authors": [ { "firstName": "Одночасний", "lastName": "{{lastName}}" } ] } ]
            """));
        await WaitForALockWait(database.ConnectionString!);
        await otherTransaction.CommitAsync();
        var result = await changeset;

        result.Status.Should().Be(ChangesetStatus.Conflict, result.Error);
        result.Error.Should().Be("Another change created the same author or tag at the same moment. Retry the changeset.");
        (await FirstQuestion(factory, package.Id)).Authors.Should().NotContain(a => a.LastName == lastName);
    }

    [SkippableFact]
    public async Task StructuralChangeset_ReportsCreatedIds_AndAuditsDeletedContent()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var tours = await Query(factory, db => db.Tours.AsNoTracking().Where(t => t.PackageId == package.Id)
            .OrderBy(t => t.OrderIndex).Select(t => t.Id).ToListAsync());
        var first = await FirstQuestion(factory, package.Id);

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "deleteQuestion", "questionId": {{first.Id}} },
              { "op": "addQuestion", "tourId": {{tours[0]}}, "position": 0, "set": { "text": "Замість першого", "answer": "А" } },
              { "op": "addTour", "set": { "preamble": "Додатковий тур" }, "questions": [ { "set": { "text": "Д1", "answer": "1" } } ] },
              { "op": "deleteTour", "tourId": {{tours[1]}} } ]
            """));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        var response = result.Response!;
        response.Created.Select(c => (c.OperationIndex, c.Entity)).Should().Equal((1, "question"), (2, "tour"), (2, "question"));
        response.Created.Should().OnlyContain(c => c.Id > 0, "ids are real after saving");
        response.TotalQuestions.Should().Be(3);
        response.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id));

        (await Query(factory, db => db.Questions.AnyAsync(q => q.Id == first.Id))).Should().BeFalse();
        (await Query(factory, db => db.Tours.AnyAsync(t => t.Id == tours[1]))).Should().BeFalse();
        (await Query(factory, db => db.Blocks.AnyAsync(b => b.TourId == tours[1]))).Should().BeFalse();

        var audit = await Query(factory, db => db.PackageChangesets.AsNoTracking().SingleAsync(c => c.Id == response.ChangesetId));
        var stored = JsonSerializer.Deserialize<List<ChangeDto>>(audit.ChangesJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        stored.Single(c => c.Kind == "deleted" && c.Entity == "question").Snapshot!["text"]!.GetValue<string>().Should().Be("Перше питання");
        stored.Single(c => c.Kind == "deleted" && c.Entity == "tour").Snapshot!["blocks"]!.AsArray().Should().ContainSingle();
        stored.Where(c => c.Kind == "added").Should().OnlyContain(c => c.Id > 0 && c.Snapshot!["id"]!.GetValue<int>() == c.Id);
    }

    [SkippableFact]
    public async Task DeletionSnapshots_GetTheRealIdsOfAuthorsCreatedInTheSameChangeset()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var first = await FirstQuestion(factory, package.Id);
        var tours = await Query(factory, db => db.Tours.AsNoTracking().Where(t => t.PackageId == package.Id)
            .OrderBy(t => t.OrderIndex).Select(t => t.Id).ToListAsync());
        var suffix = Guid.NewGuid().ToString("N")[..10];

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "setQuestionAuthors", "questionId": {{first.Id}}, "authors": [ { "firstName": "Свіжий", "lastName": "А{{suffix}}" } ] },
              { "op": "deleteQuestion", "questionId": {{first.Id}} },
              { "op": "setTourEditors", "tourId": {{tours[1]}}, "authors": [ { "firstName": "Свіжий", "lastName": "Б{{suffix}}" } ] },
              { "op": "deleteTour", "tourId": {{tours[1]}} } ]
            """));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        var audit = await Query(factory, db => db.PackageChangesets.AsNoTracking().SingleAsync(c => c.Id == result.Response!.ChangesetId));
        var stored = JsonSerializer.Deserialize<List<ChangeDto>>(audit.ChangesJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        stored.Single(c => c.Kind == "deleted" && c.Entity == "question").Snapshot!["authors"]!.AsArray()
            .Single()!["id"]!.GetValue<int>().Should().BeGreaterThan(0);
        stored.Single(c => c.Kind == "deleted" && c.Entity == "tour").Snapshot!["editors"]!.AsArray()
            .Single()!["id"]!.GetValue<int>().Should().BeGreaterThan(0);
    }

    [SkippableFact]
    public async Task StructuralChangeset_OnAPackageWithResults_IsRejected()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        await Query(factory, async db =>
        {
            db.ResultsSources.Add(new ResultsSource { PackageId = package.Id, Url = "https://rating.example/2" });
            return await db.SaveChangesAsync();
        });
        var agent = await Agent(factory, editor.Id);
        var first = await FirstQuestion(factory, package.Id);

        var structural = await Execute(factory, agent, package.Id, Request($$"""[ { "op": "deleteQuestion", "questionId": {{first.Id}} } ]"""));
        var field = await Execute(factory, agent, package.Id, Request($$"""[ { "op": "updateQuestion", "questionId": {{first.Id}}, "set": { "comment": "OK" } } ]"""));

        structural.Status.Should().Be(ChangesetStatus.Invalid);
        structural.Error.Should().Contain("results");
        field.Status.Should().Be(ChangesetStatus.Ok, field.Error);
    }

    [SkippableFact]
    public async Task UserCanEdit_UsesCurrentDatabaseRoles()
    {
        await using var factory = CreateFactory();
        var owner = await TestBrowser.CreateUser(factory, "Editor");
        var admin = await TestBrowser.CreateUser(factory, "Admin");
        var plain = await TestBrowser.CreateUser(factory, role: null);
        var package = await TestData.CreatePackage(factory, owner.Id);

        async Task<bool> CanEdit(string? userId)
        {
            using var scope = factory.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<PackageChangesetService>().UserCanEdit(userId, package.Id);
        }

        (await CanEdit(owner.Id)).Should().BeTrue();
        (await CanEdit(admin.Id)).Should().BeTrue();
        (await CanEdit(plain.Id)).Should().BeFalse();
        (await CanEdit(null)).Should().BeFalse();

        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
            var user = (await users.FindByIdAsync(admin.Id))!;
            await users.RemoveFromRoleAsync(user, "Admin");
            await users.AddToRoleAsync(user, "Editor");
        }

        (await CanEdit(admin.Id)).Should().BeFalse("a demoted admin keeps only own packages, whatever the session says");
    }

    [SkippableFact]
    public async Task TagNames_AreUniqueCaseInsensitively_InTheDatabase()
    {
        database.SkipIfUnavailable();
        var name = $"Наука{Guid.NewGuid():N}"[..20];
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();

        // Make sure the migrations ran (a factory starts the app once).
        await using (var factory = CreateFactory())
            _ = factory.Services;

        await using (var first = new NpgsqlCommand("INSERT INTO \"Tags\" (\"Name\") VALUES (@n)", connection))
        {
            first.Parameters.AddWithValue("n", name);
            await first.ExecuteNonQueryAsync();
        }

        await using var second = new NpgsqlCommand("INSERT INTO \"Tags\" (\"Name\") VALUES (@n)", connection);
        second.Parameters.AddWithValue("n", name.ToUpperInvariant());
        var act = () => second.ExecuteNonQueryAsync();

        (await act.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("IX_Tags_Name_Lower");
    }

    [SkippableFact]
    public async Task NewTag_CreatedConcurrentlyInAnotherCase_IsAConflict()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var name = $"Тег{Guid.NewGuid():N}"[..20];

        await using var other = new NpgsqlConnection(database.ConnectionString);
        await other.OpenAsync();
        await using var otherTransaction = await other.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand("INSERT INTO \"Tags\" (\"Name\") VALUES (@n)", other, otherTransaction))
        {
            insert.Parameters.AddWithValue("n", name.ToUpperInvariant());
            await insert.ExecuteNonQueryAsync();
        }

        var changeset = Execute(factory, agent, package.Id, Request($$"""[ { "op": "setTags", "tags": [ "{{name}}" ] } ]"""));
        await WaitForALockWait(database.ConnectionString!);
        await otherTransaction.CommitAsync();
        var result = await changeset;

        result.Status.Should().Be(ChangesetStatus.Conflict, result.Error);
    }

    /// <summary>Polls pg_stat_activity until some backend waits on a lock (the changeset's blocked insert).</summary>
    private static async Task WaitForALockWait(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database()", connection);
            if ((long)(await command.ExecuteScalarAsync())! > 0)
                return;
            await Task.Delay(50);
        }

        throw new TimeoutException("The changeset never blocked on the competing insert.");
    }

    [SkippableFact]
    public async Task Replay_AfterLosingRights_IsNotFound()
    {
        await using var factory = CreateFactory();
        var owner = await TestBrowser.CreateUser(factory, "Editor");
        var admin = await TestBrowser.CreateUser(factory, "Admin");
        var package = await TestData.CreatePackage(factory, owner.Id);
        var agent = await Agent(factory, admin.Id);
        var requestId = Guid.NewGuid();
        var json = """[ { "op": "updatePackage", "set": { "description": "Від адміна" } } ]""";
        (await Execute(factory, agent, package.Id, Request(json, requestId))).Status.Should().Be(ChangesetStatus.Ok);

        // Demoted to editor: the same token now acts with editor rights.
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
            var user = (await users.FindByIdAsync(admin.Id))!;
            await users.RemoveFromRoleAsync(user, "Admin");
            await users.AddToRoleAsync(user, "Editor");
        }
        var demoted = await Agent(factory, admin.Id);
        var sameToken = new ClaimsPrincipal(new ClaimsIdentity(
            demoted.Claims.Where(c => c.Type != AgentClaims.TokenId)
                .Append(agent.FindFirst(AgentClaims.TokenId)!), PersonalAccessTokenAuthenticationOptions.Scheme));

        var replay = await Execute(factory, sameToken, package.Id, Request(json, requestId));

        replay.Status.Should().Be(ChangesetStatus.NotFound);
        replay.Response.Should().BeNull("the stored diff of a package outside the caller's rights is not returned");
    }

    [SkippableFact]
    public async Task RequestId_ReusedOnAnotherEditablePackage_IsAConflict()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var first = await TestData.CreatePackage(factory, editor.Id);
        var second = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var requestId = Guid.NewGuid();
        var json = """[ { "op": "updatePackage", "set": { "description": "Опис" } } ]""";

        (await Execute(factory, agent, first.Id, Request(json, requestId))).Status.Should().Be(ChangesetStatus.Ok);
        (await Execute(factory, agent, second.Id, Request(json, requestId))).Status.Should().Be(ChangesetStatus.Conflict);
    }

    [SkippableFact]
    public async Task FailureWhileWritingTheAudit_RollsBackTheAlreadySavedMutations()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database, configureServices: services =>
            services.ConfigureDbContext<QuestionsHubDbContext>(options => options.AddInterceptors(new FailAuditInsert())));
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var question = await FirstQuestion(factory, package.Id);
        var lastName = $"Відкат{Guid.NewGuid():N}"[..20];

        var act = () => Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "updateQuestion", "questionId": {{question.Id}}, "set": { "text": "Не має лишитися" } },
              { "op": "setQuestionAuthors", "questionId": {{question.Id}}, "authors": [ { "firstName": "Відкат", "lastName": "{{lastName}}" } ] } ]
            """));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*audit*");
        (await FirstQuestion(factory, package.Id)).Text.Should().Be("Перше питання", "the first SaveChanges is rolled back");
        (await Query(factory, db => db.Authors.AnyAsync(a => a.LastName == lastName))).Should().BeFalse();
        (await Query(factory, db => db.PackageChangesets.AnyAsync(c => c.PackageId == package.Id))).Should().BeFalse();
    }

    /// <summary>Fails the second save of a changeset (the audit row), after the mutations were saved.</summary>
    private sealed class FailAuditInsert : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<PackageChangeset>().Any(e => e.State == EntityState.Added))
                throw new InvalidOperationException("Simulated failure while writing the audit row.");

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    #region Media fields

    /// <summary>A temporary uploads folder for one host, with real media files in its handouts folder.</summary>
    private sealed class TempUploads : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "qh-changeset-media-" + Guid.NewGuid().ToString("N"));

        private string Handouts => Path.Combine(Root, "handouts");

        public TempUploads() => Directory.CreateDirectory(Handouts);

        /// <summary>Writes a file under a fresh name and returns its stored URL (<c>/media/&lt;name&gt;</c>).</summary>
        public async Task<string> NewFile()
        {
            var name = $"{Guid.NewGuid():N}.png";
            await File.WriteAllBytesAsync(Path.Combine(Handouts, name), [0x89, 0x50, 0x4E, 0x47]);
            return "/media/" + name;
        }

        public Task Recreate(string url) => File.WriteAllBytesAsync(PathOf(url), [0x89, 0x50, 0x4E, 0x47]);

        public bool Exists(string url) => File.Exists(PathOf(url));

        private string PathOf(string url) => Path.Combine(Handouts, url["/media/".Length..]);

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, true);
        }
    }

    /// <summary>Question ids of a <see cref="TestData.CreatePackage"/> package: tour 1's two, then the block question.</summary>
    private static async Task<List<int>> QuestionIds(QuestionsHubAppFactory factory, int packageId) =>
        await Query(factory, db => db.Questions.AsNoTracking().Where(q => q.Tour.PackageId == packageId)
            .OrderBy(q => q.Tour.OrderIndex).ThenBy(q => q.OrderIndex).Select(q => q.Id).ToListAsync());

    private static async Task SetMedia(QuestionsHubAppFactory factory, int questionId, string? handout, string? comment = null) =>
        await Query(factory, async db =>
        {
            var question = await db.Questions.FirstAsync(q => q.Id == questionId);
            question.HandoutUrl = handout;
            question.CommentAttachmentUrl = comment;
            return await db.SaveChangesAsync();
        });

    private static async Task<Question> LoadQuestion(QuestionsHubAppFactory factory, int questionId) =>
        await Query(factory, db => db.Questions.AsNoTracking().FirstAsync(q => q.Id == questionId));

    private static async Task<ChangesetResult> ExecutePrecharged(QuestionsHubAppFactory factory, ClaimsPrincipal agent, int packageId,
        ChangesetRequest request, params string[] allowedNewMedia)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PackageChangesetService>()
            .ExecutePrecharged(agent, packageId, request, allowedNewMedia);
    }

    [SkippableFact]
    public async Task AppliedChangeset_DeletesReleasedMedia_UnlessAQuestionStillUsesIt()
    {
        using var uploads = new TempUploads();
        await using var factory = CreateFactory(uploads);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var otherPackage = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await QuestionIds(factory, package.Id);
        var (q1, q2, q3) = (ids[0], ids[1], ids[2]);
        var (cleared, replaced, moved, shared) = (await uploads.NewFile(), await uploads.NewFile(), await uploads.NewFile(), await uploads.NewFile());
        await SetMedia(factory, q1, handout: cleared, comment: replaced);
        await SetMedia(factory, q2, handout: moved, comment: shared);
        await SetMedia(factory, q3, handout: moved);
        await SetMedia(factory, (await QuestionIds(factory, otherPackage.Id))[0], handout: shared);

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "updateQuestion", "questionId": {{q1}}, "set": { "handoutUrl": null, "commentAttachmentUrl": "https://questions.com.ua{{moved}}" } },
              { "op": "updateQuestion", "questionId": {{q2}}, "set": { "handoutUrl": null, "commentAttachmentUrl": null } } ]
            """));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        uploads.Exists(cleared).Should().BeFalse("a cleared file that nothing uses is deleted after the commit");
        uploads.Exists(replaced).Should().BeFalse("a replaced file that nothing uses is deleted after the commit");
        uploads.Exists(moved).Should().BeTrue("questions 1 and 3 still use it");
        uploads.Exists(shared).Should().BeTrue("a question of another package still uses it");

        var first = await LoadQuestion(factory, q1);
        first.HandoutUrl.Should().BeNull();
        first.CommentAttachmentUrl.Should().Be(moved, "stored as the relative path");
        var second = await LoadQuestion(factory, q2);
        second.HandoutUrl.Should().BeNull();
        second.CommentAttachmentUrl.Should().BeNull();
        result.Response!.Changes.Single(c => c.Id == q1 && c.Field == "commentAttachmentUrl").After!.GetValue<string>().Should().Be(moved);
    }

    [SkippableFact]
    public async Task ReleasedMedia_IsKept_OnDryRun_Failure_Conflict_AndReplay()
    {
        using var uploads = new TempUploads();
        await using var factory = CreateFactory(uploads);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var q1 = (await QuestionIds(factory, package.Id))[0];
        var file = await uploads.NewFile();
        await SetMedia(factory, q1, handout: file);
        var clear = $$"""[ { "op": "updateQuestion", "questionId": {{q1}}, "set": { "handoutUrl": null } } ]""";

        var dryRun = await Execute(factory, agent, package.Id, Request(clear, dryRun: true));
        dryRun.Status.Should().Be(ChangesetStatus.Ok, dryRun.Error);
        dryRun.Response!.Changes.Should().ContainSingle(c => c.Field == "handoutUrl");
        uploads.Exists(file).Should().BeTrue("a dry run deletes nothing");

        var invalid = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "updateQuestion", "questionId": {{q1}}, "set": { "handoutUrl": null } },
              { "op": "updateQuestion", "questionId": {{q1}}, "set": { "answer": null } } ]
            """));
        invalid.Status.Should().Be(ChangesetStatus.Invalid);
        uploads.Exists(file).Should().BeTrue("a failed changeset deletes nothing");

        var staleVersion = await CurrentVersion(factory, package.Id);
        await Query(factory, async db =>
        {
            (await db.Questions.FirstAsync(q => q.Id == q1)).Comment = "Зміна з редактора";
            return await db.SaveChangesAsync();
        });
        var conflict = await Execute(factory, agent, package.Id, Request(clear, expectedVersion: staleVersion));
        conflict.Status.Should().Be(ChangesetStatus.Conflict);
        uploads.Exists(file).Should().BeTrue("a conflicting changeset deletes nothing");
        (await LoadQuestion(factory, q1)).HandoutUrl.Should().Be(file);

        var requestId = Guid.NewGuid();
        var applied = await Execute(factory, agent, package.Id, Request(clear, requestId));
        applied.Status.Should().Be(ChangesetStatus.Ok, applied.Error);
        uploads.Exists(file).Should().BeFalse();

        await uploads.Recreate(file);
        var replay = await Execute(factory, agent, package.Id, Request(clear, requestId));
        replay.Response!.Replayed.Should().BeTrue();
        uploads.Exists(file).Should().BeTrue("a replay applies nothing, so it deletes nothing");
    }

    [SkippableFact]
    public async Task ExecutePrecharged_AcceptsTheAllowedNewUrl_WithoutChargingTheWriteBudget()
    {
        using var uploads = new TempUploads();
        await using var factory = CreateFactory(uploads, ("AgentWritePerMinute", 1));
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var questions = await QuestionIds(factory, package.Id);
        var old = await uploads.NewFile();
        await SetMedia(factory, questions[0], handout: old);
        var (upload, secondUpload) = (await uploads.NewFile(), await uploads.NewFile());

        var first = await ExecutePrecharged(factory, agent, package.Id, Request(
            $$"""[ { "op": "updateQuestion", "questionId": {{questions[0]}}, "set": { "handoutUrl": "{{upload}}" } } ]"""), upload);
        var second = await ExecutePrecharged(factory, agent, package.Id, Request(
            $$"""[ { "op": "updateQuestion", "questionId": {{questions[1]}}, "set": { "commentAttachmentUrl": "{{secondUpload}}" } } ]"""), secondUpload);

        first.Status.Should().Be(ChangesetStatus.Ok, first.Error);
        second.Status.Should().Be(ChangesetStatus.Ok, second.Error);
        (await LoadQuestion(factory, questions[0])).HandoutUrl.Should().Be(upload);
        (await LoadQuestion(factory, questions[1])).CommentAttachmentUrl.Should().Be(secondUpload);
        uploads.Exists(upload).Should().BeTrue();
        uploads.Exists(old).Should().BeFalse("the replaced file is released and deleted");
        (await Query(factory, db => db.PackageChangesets.CountAsync(c => c.PackageId == package.Id))).Should().Be(2);

        // The budget of one call per minute is still unused: the public path is charged (and rejects a URL it was not given).
        var notAllowed = await Execute(factory, agent, package.Id, Request(
            $$"""[ { "op": "updateQuestion", "questionId": {{questions[2]}}, "set": { "handoutUrl": "/media/{{Guid.NewGuid():N}}.png" } } ]"""));
        notAllowed.Status.Should().Be(ChangesetStatus.Invalid);
        notAllowed.Error.Should().Contain($"PUT /api/v1/manage/packages/{package.Id}/questions/{questions[2]}/media/handout");

        var limited = await Execute(factory, agent, package.Id, Request("""[ { "op": "updatePackage", "set": { "description": "Опис" } } ]"""));
        limited.Status.Should().Be(ChangesetStatus.RateLimited);
    }

    #endregion

    #region Blocks

    /// <summary>The seeded package's ids: tours in order, tour 1's two questions, tour 2's block and its question.</summary>
    private sealed record SeededIds(int Tour1, int Tour2, int Q1, int Q2, int Q3, int BlockA);

    private static async Task<SeededIds> Ids(QuestionsHubAppFactory factory, int packageId) =>
        await Query(factory, async db =>
        {
            var tours = await db.Tours.AsNoTracking().Where(t => t.PackageId == packageId)
                .Include(t => t.Questions).Include(t => t.Blocks).OrderBy(t => t.OrderIndex).ToListAsync();
            var tour1 = tours[0].Questions.OrderBy(q => q.OrderIndex).ToList();
            return new SeededIds(tours[0].Id, tours[1].Id, tour1[0].Id, tour1[1].Id, tours[1].Questions.Single().Id, tours[1].Blocks.Single().Id);
        });

    /// <summary>A tour's blocks in order with their questions' ids (by <c>BlockId</c> in the database) in order.</summary>
    private static async Task<List<(int Id, string? Name, int OrderIndex, List<int> Questions)>> SavedBlocks(
        QuestionsHubAppFactory factory, int tourId) =>
        await Query(factory, async db =>
        {
            var blocks = await db.Blocks.AsNoTracking().Where(b => b.TourId == tourId).OrderBy(b => b.OrderIndex).ToListAsync();
            var questions = await db.Questions.AsNoTracking().Where(q => q.TourId == tourId).OrderBy(q => q.OrderIndex).ToListAsync();
            return blocks.Select(b => (b.Id, b.Name, b.OrderIndex, questions.Where(q => q.BlockId == b.Id).Select(q => q.Id).ToList())).ToList();
        });

    private static async Task<Dictionary<int, (int? BlockId, string Number)>> SavedQuestions(QuestionsHubAppFactory factory, int packageId) =>
        await Query(factory, db => db.Questions.AsNoTracking().Where(q => q.Tour.PackageId == packageId)
            .ToDictionaryAsync(q => q.Id, q => (q.BlockId, q.Number)));

    /// <summary>Saves a block in a tour, with one question (numbered <paramref name="number"/>) when given.</summary>
    private static async Task<(int Block, int? Question)> AddSavedBlock(
        QuestionsHubAppFactory factory, int tourId, int orderIndex, string name, string? number = null) =>
        await Query(factory, async db =>
        {
            var block = new Block { TourId = tourId, OrderIndex = orderIndex, Name = name };
            var question = number == null
                ? null
                : new Question { TourId = tourId, OrderIndex = 9, Number = number, Text = $"Питання {number}", Answer = "В" };
            if (question != null)
                block.Questions.Add(question);
            db.Blocks.Add(block);
            await db.SaveChangesAsync();
            return (block.Id, question?.Id);
        });

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static List<ChangeDto> StoredChanges(PackageChangeset audit) =>
        JsonSerializer.Deserialize<List<ChangeDto>>(audit.ChangesJson, WebJson)!;

    [SkippableFact]
    public async Task TwoNewBlocksInOneTour_AreSavedWithTheRightBlockIds_AndRealIdsInTheResponseAndAudit()
    {
        // Unsaved blocks all have id 0 under Npgsql: questions must reach the right one by reference.
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await Ids(factory, package.Id);
        var operations = $$"""
            [ { "op": "addQuestion", "tourId": {{ids.Tour1}}, "set": { "text": "Нове в турі 1", "answer": "Н" } },
              { "op": "addBlock", "tourId": {{ids.Tour1}}, "set": { "name": "Перший" } },
              { "op": "addBlock", "tourId": {{ids.Tour1}}, "position": 0, "set": { "name": "Другий" }, "questionIds": [ {{ids.Q2}} ] } ]
            """;
        var versionBefore = await CurrentVersion(factory, package.Id);

        var preview = await Execute(factory, agent, package.Id, Request(operations, dryRun: true));

        preview.Status.Should().Be(ChangesetStatus.Ok, preview.Error);
        preview.Response!.Created.Select(c => (c.OperationIndex, c.Entity, c.Id)).Should().Equal(
            (0, "question", null), (1, "block", null), (2, "block", null));
        preview.Response.Changes.Where(c => c.Field == "location" && c.OperationIndex == 2)
            .Should().ContainSingle().Which.After!["blockId"].Should().BeNull("a new block has no id in a dry run");
        (await SavedBlocks(factory, ids.Tour1)).Should().BeEmpty();
        (await CurrentVersion(factory, package.Id)).Should().Be(versionBefore);

        var result = await Execute(factory, agent, package.Id, Request(operations));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        var response = result.Response!;
        var blocks = await SavedBlocks(factory, ids.Tour1);
        blocks.Select(b => (b.Name, b.OrderIndex)).Should().Equal(("Другий", 0), ("Перший", 1));
        var newQuestion = response.Created.Single(c => c.Entity == "question").Id!.Value;
        blocks[0].Questions.Should().Equal(ids.Q2);
        blocks[1].Questions.Should().Equal(ids.Q1, newQuestion);

        var questions = await SavedQuestions(factory, package.Id);
        questions[ids.Q2].Should().Be(((int?)blocks[0].Id, "1"));
        questions[ids.Q1].Should().Be(((int?)blocks[1].Id, "2"));
        questions[newQuestion].Should().Be(((int?)blocks[1].Id, "3"));
        questions[ids.Q3].Should().Be(((int?)ids.BlockA, "4"));

        response.Created.Select(c => (c.OperationIndex, c.Entity)).Should().Equal((0, "question"), (1, "block"), (2, "block"));
        response.Created.Where(c => c.Entity == "block").Select(c => c.Id).Should().Equal(blocks[1].Id, blocks[0].Id);
        response.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id), "the tracked graph's block ids were fixed up on save");

        var audit = await Query(factory, db => db.PackageChangesets.AsNoTracking().SingleAsync(c => c.Id == response.ChangesetId));
        foreach (var changes in new[] { response.Changes.ToList(), StoredChanges(audit) })
        {
            var added = changes.Where(c => c.Kind == "added" && c.Entity == "block").ToList();
            added.Select(c => c.Id).Should().Equal(blocks[1].Id, blocks[0].Id);
            added.Should().OnlyContain(c => c.Snapshot!["id"]!.GetValue<int>() == c.Id);
            added[0].Snapshot!["questionIds"]!.AsArray().Select(n => n!.GetValue<int>()).Should().Equal(ids.Q1, newQuestion);
            added[1].Snapshot!["questionIds"]!.AsArray().Select(n => n!.GetValue<int>()).Should().Equal(ids.Q2);

            var q2Moves = changes.Where(c => c.Field == "location" && c.Id == ids.Q2).ToList();
            q2Moves.Select(c => c.OperationIndex).Should().Equal(1, 2);
            q2Moves[0].Before!["blockId"].Should().BeNull();
            q2Moves[0].After!["blockId"]!.GetValue<int>().Should().Be(blocks[1].Id);
            q2Moves[1].Before!["blockId"]!.GetValue<int>().Should().Be(blocks[1].Id);
            q2Moves[1].After!["blockId"]!.GetValue<int>().Should().Be(blocks[0].Id);
            q2Moves.Select(c => (c.Before!["position"]!.GetValue<int>(), c.After!["position"]!.GetValue<int>()))
                .Should().Equal((1, 1), (1, 0));
        }
    }

    [SkippableFact]
    public async Task DeletingTheToursOnlyBlock_SavesItsQuestionsOutsideBlocks()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await Ids(factory, package.Id);

        var result = await Execute(factory, agent, package.Id, Request($$"""[ { "op": "deleteBlock", "blockId": {{ids.BlockA}} } ]"""));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        (await SavedBlocks(factory, ids.Tour2)).Should().BeEmpty();
        (await SavedQuestions(factory, package.Id))[ids.Q3].Should().Be(((int?)null, "3"));
        result.Response!.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id));

        var audit = await Query(factory, db => db.PackageChangesets.AsNoTracking().SingleAsync(c => c.Id == result.Response.ChangesetId));
        var deleted = StoredChanges(audit).Single(c => c.Kind == "deleted");
        deleted.Entity.Should().Be("block");
        deleted.Id.Should().Be(ids.BlockA);
        deleted.Snapshot!["name"]!.GetValue<string>().Should().Be("Блок А");
        deleted.Snapshot["questionIds"]!.AsArray().Select(n => n!.GetValue<int>()).Should().Equal(ids.Q3);
    }

    [SkippableFact]
    public async Task MoveBlock_IsSaved_DespiteTheUniqueBlockOrder()
    {
        // (TourId, OrderIndex) is unique and checked row by row: swapping two blocks is a cycle EF cannot order.
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await Ids(factory, package.Id);
        var (blockB, q4) = await Query(factory, async db =>
        {
            var question = new Question { TourId = ids.Tour2, OrderIndex = 1, Number = "4", Text = "Питання в блоці Б", Answer = "Б" };
            var block = new Block { TourId = ids.Tour2, OrderIndex = 1, Name = "Блок Б", Questions = [question] };
            db.Blocks.Add(block);
            await db.SaveChangesAsync();
            return (block.Id, question.Id);
        });

        var result = await Execute(factory, agent, package.Id, Request($$"""[ { "op": "moveBlock", "blockId": {{blockB}}, "position": 0 } ]"""));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        (await SavedBlocks(factory, ids.Tour2)).Select(b => (b.Id, b.OrderIndex)).Should().Equal((blockB, 0), (ids.BlockA, 1));
        var questions = await SavedQuestions(factory, package.Id);
        questions[q4].Should().Be(((int?)blockB, "3"));
        questions[ids.Q3].Should().Be(((int?)ids.BlockA, "4"));
        result.Response!.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id));
        result.Response.Changes.Where(c => c.Entity == "block" && c.Field == "orderIndex").Select(c => c.Id)
            .Should().BeEquivalentTo(new int?[] { blockB, ids.BlockA });
    }

    [SkippableFact]
    public async Task QuestionsMovedToANewBlock_ThenTheirOldBlockDeleted_StayInTheNewBlock()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await Ids(factory, package.Id);

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "addBlock", "tourId": {{ids.Tour2}}, "set": { "name": "Новий" }, "questionIds": [ {{ids.Q3}} ] },
              { "op": "deleteBlock", "blockId": {{ids.BlockA}} } ]
            """));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        var block = (await SavedBlocks(factory, ids.Tour2)).Should().ContainSingle().Subject;
        block.Name.Should().Be("Новий");
        block.OrderIndex.Should().Be(0);
        block.Questions.Should().Equal(ids.Q3);
        result.Response!.Created.Should().ContainSingle().Which.Id.Should().Be(block.Id);
        result.Response.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id));
    }

    [SkippableFact]
    public async Task QuestionMovedToAnotherSavedBlock_ThenTakenByANewBlock_IsSavedInTheNewBlock()
    {
        // moveQuestion changes the foreign key, the new block only has a navigation (and id 0): the earlier
        // foreign key change must not pull the question back into block Б on save — nor in the diff.
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await Ids(factory, package.Id);
        var (blockB, _) = await AddSavedBlock(factory, ids.Tour2, 1, "Блок Б");
        var operations = $$"""
            [ { "op": "moveQuestion", "questionId": {{ids.Q3}}, "tourId": {{ids.Tour2}}, "blockId": {{blockB}} },
              { "op": "addBlock", "tourId": {{ids.Tour2}}, "set": { "name": "Новий" }, "questionIds": [ {{ids.Q3}} ] } ]
            """;

        var preview = await Execute(factory, agent, package.Id, Request(operations, dryRun: true));

        preview.Status.Should().Be(ChangesetStatus.Ok, preview.Error);
        preview.Response!.Changes.Single(c => c.Kind == "added").Snapshot!["questionIds"]!.AsArray()
            .Select(n => n!.GetValue<int>()).Should().Equal(ids.Q3);
        preview.Response.Changes.Last(c => c.Field == "location").After!["blockId"].Should().BeNull();

        var result = await Execute(factory, agent, package.Id, Request(operations));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        var blocks = await SavedBlocks(factory, ids.Tour2);
        blocks.Select(b => (b.Name, b.Questions.Count)).Should().Equal(("Блок А", 0), ("Блок Б", 0), ("Новий", 1));
        var newBlock = blocks[2].Id;
        (await SavedQuestions(factory, package.Id))[ids.Q3].Should().Be(((int?)newBlock, "3"));
        var response = result.Response!;
        response.Created.Single().Id.Should().Be(newBlock);
        response.Changes.Single(c => c.Kind == "added").Snapshot!["questionIds"]!.AsArray()
            .Select(n => n!.GetValue<int>()).Should().Equal(ids.Q3);
        response.Changes.Last(c => c.Field == "location").After!["blockId"]!.GetValue<int>().Should().Be(newBlock);
        response.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id));
    }

    [SkippableFact]
    public async Task QuestionsTakenByANewBlock_ThenMovedOn_AreSavedWhereTheyWereMoved()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await Ids(factory, package.Id);
        var (blockB, q4) = await AddSavedBlock(factory, ids.Tour2, 1, "Блок Б", number: "4");

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "addBlock", "tourId": {{ids.Tour2}}, "set": { "name": "Новий" }, "questionIds": [ {{ids.Q3}}, {{q4}} ] },
              { "op": "addBlock", "tourId": {{ids.Tour2}}, "set": { "name": "Ще новіший" }, "questionIds": [ {{q4}} ] },
              { "op": "moveQuestion", "questionId": {{ids.Q3}}, "tourId": {{ids.Tour2}}, "blockId": {{blockB}} },
              { "op": "moveQuestion", "questionId": {{q4}}, "tourId": {{ids.Tour1}} } ]
            """));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        var questions = await SavedQuestions(factory, package.Id);
        questions[ids.Q3].BlockId.Should().Be(blockB);
        questions[q4!.Value].BlockId.Should().BeNull();
        (await Query(factory, db => db.Questions.Where(q => q.Id == q4).Select(q => q.TourId).SingleAsync())).Should().Be(ids.Tour1);
        (await SavedBlocks(factory, ids.Tour2)).Select(b => (b.Name, b.Questions.Count))
            .Should().Equal(("Блок А", 0), ("Блок Б", 1), ("Новий", 0), ("Ще новіший", 0));
        result.Response!.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id));
    }

    [SkippableFact]
    public async Task AddBlockAtTheStart_ShiftsTheSavedBlocks()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await Ids(factory, package.Id);
        var (blockB, q4) = await AddSavedBlock(factory, ids.Tour2, 1, "Блок Б", number: "4");

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "addBlock", "tourId": {{ids.Tour2}}, "position": 0, "set": { "name": "Перший" }, "questionIds": [ {{q4}} ] } ]
            """));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        var blocks = await SavedBlocks(factory, ids.Tour2);
        blocks.Select(b => (b.Name, b.OrderIndex)).Should().Equal(("Перший", 0), ("Блок А", 1), ("Блок Б", 2));
        blocks[0].Questions.Should().Equal(q4!.Value);
        var questions = await SavedQuestions(factory, package.Id);
        questions[q4.Value].Should().Be(((int?)blocks[0].Id, "3"));
        questions[ids.Q3].Should().Be(((int?)ids.BlockA, "4"));
        result.Response!.Changes.Where(c => c.Entity == "block" && c.Field == "orderIndex")
            .Select(c => (c.Id, c.Before!.GetValue<int>(), c.After!.GetValue<int>()))
            .Should().BeEquivalentTo(new[] { ((int?)ids.BlockA, 0, 1), ((int?)blockB, 1, 2) });
        result.Response.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id));
    }

    [SkippableFact]
    public async Task DeletingAnEmptyFirstBlock_ShiftsTheOthersDown()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await Ids(factory, package.Id);
        await Query(factory, async db =>
        {
            (await db.Blocks.SingleAsync(b => b.Id == ids.BlockA)).OrderIndex = 1;
            return await db.SaveChangesAsync();
        });
        var (empty, _) = await AddSavedBlock(factory, ids.Tour2, 0, "Порожній");
        var (blockC, q4) = await AddSavedBlock(factory, ids.Tour2, 2, "Блок В", number: "4");

        var result = await Execute(factory, agent, package.Id, Request($$"""[ { "op": "deleteBlock", "blockId": {{empty}} } ]"""));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        (await SavedBlocks(factory, ids.Tour2)).Select(b => (b.Id, b.OrderIndex, b.Questions.Count))
            .Should().Equal((ids.BlockA, 0, 1), (blockC, 1, 1));
        var questions = await SavedQuestions(factory, package.Id);
        questions[ids.Q3].Should().Be(((int?)ids.BlockA, "3"));
        questions[q4!.Value].Should().Be(((int?)blockC, "4"));
        result.Response!.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id));
    }

    [SkippableFact]
    public async Task DeletedQuestion_OfANewBlock_HasTheBlocksRealIdInTheAudit()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await Ids(factory, package.Id);

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "addBlock", "tourId": {{ids.Tour1}}, "set": { "name": "Новий" } },
              { "op": "deleteQuestion", "questionId": {{ids.Q2}} } ]
            """));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        var block = (await SavedBlocks(factory, ids.Tour1)).Should().ContainSingle().Subject;
        block.Questions.Should().Equal(ids.Q1);
        (await SavedQuestions(factory, package.Id)).Should().NotContainKey(ids.Q2);
        var audit = await Query(factory, db => db.PackageChangesets.AsNoTracking().SingleAsync(c => c.Id == result.Response!.ChangesetId));
        var changes = StoredChanges(audit);
        changes.Single(c => c.Kind == "deleted").Snapshot!["blockId"]!.GetValue<int>().Should().Be(block.Id);
        changes.Single(c => c.Kind == "added").Snapshot!["questionIds"]!.AsArray().Select(n => n!.GetValue<int>()).Should().Equal(ids.Q1);
    }

    [SkippableFact]
    public async Task NewBlock_DroppedWithATourThatHadBlocks_LeavesNoTrace()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var agent = await Agent(factory, editor.Id);
        var ids = await Ids(factory, package.Id);

        var result = await Execute(factory, agent, package.Id, Request($$"""
            [ { "op": "addBlock", "tourId": {{ids.Tour2}}, "position": 0, "set": { "name": "Тимчасовий" }, "questionIds": [ {{ids.Q3}} ] },
              { "op": "deleteTour", "tourId": {{ids.Tour2}} } ]
            """));

        result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
        var response = result.Response!;
        response.Created.Should().BeEmpty();
        response.Changes.Should().NotContain(c => c.Field == "location");
        (await Query(factory, db => db.Tours.AnyAsync(t => t.Id == ids.Tour2))).Should().BeFalse();
        (await Query(factory, db => db.Blocks.AnyAsync(b => b.Name == "Тимчасовий" && b.TourId == ids.Tour2))).Should().BeFalse();
        (await Query(factory, db => db.Blocks.AnyAsync(b => b.Id == ids.BlockA))).Should().BeFalse();

        var audit = await Query(factory, db => db.PackageChangesets.AsNoTracking().SingleAsync(c => c.Id == response.ChangesetId));
        var snapshot = StoredChanges(audit).Single(c => c.Kind == "deleted").Snapshot!;
        snapshot["blocks"]!.AsArray().Select(b => b!["id"]!.GetValue<int>()).Should().Equal(ids.BlockA);
        snapshot["questions"]!.AsArray().Single()!["blockId"]!.GetValue<int>().Should().Be(ids.BlockA);
        response.VersionAfter.Should().Be(await CurrentVersion(factory, package.Id));
    }

    #endregion
}
