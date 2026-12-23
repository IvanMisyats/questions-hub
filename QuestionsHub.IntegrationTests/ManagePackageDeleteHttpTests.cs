using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using QuestionsHub.Blazor.Controllers.Api.Manage;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// <c>DELETE /api/v1/manage/packages/{id}</c>: a draft goes with its rows, files and history; a media file another
/// package uses stays; published/archived packages, stale versions, missing rights and scope are refused untouched.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class ManagePackageDeleteHttpTests(PostgresFixture database) : IDisposable
{
    private static string NotDraftError(string status) =>
        $"Only drafts can be deleted through the API; this package is {status} — ask its owner to delete it in the editor.";

    private readonly string _files = Path.Combine(Path.GetTempPath(), "qh-delete-http-" + Guid.NewGuid().ToString("N"));

    private string Handouts => Path.Combine(_files, "handouts");

    private QuestionsHubAppFactory Factory(int? writePerMinute = null, IInterceptor? interceptor = null)
    {
        database.SkipIfUnavailable();
        Directory.CreateDirectory(Handouts);
        var settings = new Dictionary<string, string?>();
        if (writePerMinute is { } limit)
            settings["RateLimits:AgentWritePerMinute"] = limit.ToString(CultureInfo.InvariantCulture);
        return new(database, settings, services =>
        {
            services.PostConfigure<MediaUploadOptions>(o => o.UploadsPath = _files);
            if (interceptor != null)
                services.ConfigureDbContext<QuestionsHubDbContext>(options => options.AddInterceptors(interceptor));
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_files)) Directory.Delete(_files, true);
    }

    private static async Task<HttpClient> Client(QuestionsHubAppFactory factory, string user,
        TokenScope scope = TokenScope.ReadWrite, int[]? packages = null)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", await TestData.CreateToken(factory, user, scope, packages));
        return client;
    }

    private static string Route(int packageId, string? expectedVersion = null) => expectedVersion == null
        ? $"/api/v1/manage/packages/{packageId}"
        : $"/api/v1/manage/packages/{packageId}?expectedVersion={Uri.EscapeDataString(expectedVersion)}";

    private static async Task Error(HttpResponseMessage response, HttpStatusCode status, string? message = null)
    {
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
        error.Should().NotBeNullOrEmpty();
        if (message != null) error.Should().Be(message);
    }

    private static async Task<T> Query<T>(QuestionsHubAppFactory factory, Func<QuestionsHubDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>());
    }

    private static Task<bool> Exists(QuestionsHubAppFactory factory, int packageId) =>
        Query(factory, db => db.Packages.AnyAsync(p => p.Id == packageId));

    private static Task<List<Question>> Questions(QuestionsHubAppFactory factory, int packageId) =>
        Query(factory, db => db.Questions.AsNoTracking().Where(q => q.Tour.PackageId == packageId)
            .OrderBy(q => q.Tour.OrderIndex).ThenBy(q => q.OrderIndex).ToListAsync());

    private static async Task<string> Version(HttpClient client, int packageId) =>
        (await client.GetFromJsonAsync<ManagePackageDto>($"/api/v1/manage/packages/{packageId}"))!.Version;

    /// <summary>
    /// A media file under a unique name: every test class shares the database, and "used by another question"
    /// looks at all of it.
    /// </summary>
    private (string Path, string Url) Handout(string name)
    {
        var fileName = $"{name}-{Guid.NewGuid():N}.png";
        var path = Path.Combine(Handouts, fileName);
        File.WriteAllBytes(path, [1, 2, 3]);
        return (path, "/media/" + fileName);
    }

    [SkippableFact]
    public async Task Draft_IsDeletedWithItsRowsFilesAndHistory_AndAMediaFileAnotherPackageUsesIsKept()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id, title: "Зламаний імпорт");
        var other = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);

        var ownFile = Handout("own");
        var sharedFile = Handout("shared");
        // An external URL is not a local file, even if a local file happens to share its last segment.
        var unrelatedFile = Handout("external");
        var jobId = Guid.NewGuid();
        var jobFolder = Directory.CreateDirectory(Path.Combine(_files, "jobs", jobId.ToString())).FullName;
        await File.WriteAllTextAsync(Path.Combine(jobFolder, "input.docx"), "x");
        var packageFolder = Directory.CreateDirectory(Path.Combine(_files, "packages", draft.Id.ToString(CultureInfo.InvariantCulture))).FullName;
        await File.WriteAllTextAsync(Path.Combine(packageFolder, "source.docx"), "x");

        var draftQuestions = await Questions(factory, draft.Id);
        var otherQuestionId = (await Questions(factory, other.Id))[0].Id;
        int sourceId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            var questions = await db.Questions.Where(q => q.Tour.PackageId == draft.Id)
                .OrderBy(q => q.Tour.OrderIndex).ThenBy(q => q.OrderIndex).ToListAsync();
            questions[0].HandoutUrl = ownFile.Url;
            questions[1].HandoutUrl = "https://example.com/pictures/" + Path.GetFileName(unrelatedFile.Path);
            questions[2].CommentAttachmentUrl = sharedFile.Url;
            (await db.Questions.SingleAsync(q => q.Id == otherQuestionId)).HandoutUrl = sharedFile.Url;

            db.PackageImportJobs.Add(new PackageImportJob
            {
                Id = jobId, OwnerId = editor.Id, InputFileName = "Зламаний.docx", InputFilePath = $"jobs/{jobId}/input.docx",
                Status = ImportJobStatus.Succeeded, PackageId = draft.Id, CreatedAt = DateTime.UtcNow
            });
            var source = new ResultsSource
            {
                PackageId = draft.Id, Url = "https://example.com/results", CreatedAt = DateTime.UtcNow,
                TeamResults = [new TeamResult { Name = "Команда" }]
            };
            db.ResultsSources.Add(source);
            db.QuestionStats.Add(new QuestionStat { QuestionId = questions[0].Id, CorrectCount = 1, TotalTeams = 2 });
            db.Favorites.Add(new Favorite { UserId = editor.Id, PackageId = draft.Id, QuestionId = questions[0].Id, CreatedAt = DateTime.UtcNow });
            db.TrainingAnswers.Add(new TrainingAnswer
            {
                UserId = editor.Id, PackageId = draft.Id, QuestionId = questions[0].Id, Answer = "Відповідь", AnsweredAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            sourceId = source.Id;
        }

        // A change history entry, applied through the API.
        using (var changeset = await client.PostAsync($"/api/v1/manage/packages/{draft.Id}/changesets", new StringContent(
            $$"""{ "requestId": "{{Guid.NewGuid()}}", "dryRun": false, "operations": [ { "op": "updateQuestion", "questionId": {{draftQuestions[0].Id}}, "set": { "text": "Виправлено" } } ] }""",
            Encoding.UTF8, "application/json")))
            changeset.StatusCode.Should().Be(HttpStatusCode.OK, await changeset.Content.ReadAsStringAsync());

        var tourIds = await Query(factory, db => db.Tours.Where(t => t.PackageId == draft.Id).Select(t => t.Id).ToListAsync());
        var blockIds = await Query(factory, db => db.Blocks.Where(b => tourIds.Contains(b.TourId)).Select(b => b.Id).ToListAsync());
        var questionIds = draftQuestions.Select(q => q.Id).ToList();
        blockIds.Should().NotBeEmpty("the seeded package has a block");

        using var response = await client.DeleteAsync(Route(draft.Id, await Version(client, draft.Id)));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        using (var read = await client.GetAsync($"/api/v1/manage/packages/{draft.Id}"))
            read.StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await Exists(factory, draft.Id)).Should().BeFalse();
        (await Query(factory, db => db.Tours.CountAsync(t => tourIds.Contains(t.Id)))).Should().Be(0);
        (await Query(factory, db => db.Blocks.CountAsync(b => blockIds.Contains(b.Id)))).Should().Be(0);
        (await Query(factory, db => db.Questions.CountAsync(q => questionIds.Contains(q.Id)))).Should().Be(0);
        (await Query(factory, db => db.PackageChangesets.CountAsync(c => c.PackageId == draft.Id))).Should().Be(0);
        (await Query(factory, db => db.ResultsSources.CountAsync(s => s.PackageId == draft.Id))).Should().Be(0);
        (await Query(factory, db => db.TeamResults.CountAsync(t => t.ResultsSourceId == sourceId))).Should().Be(0);
        (await Query(factory, db => db.QuestionStats.CountAsync(s => questionIds.Contains(s.QuestionId)))).Should().Be(0);
        (await Query(factory, db => db.Favorites.CountAsync(f => f.PackageId == draft.Id))).Should().Be(0);
        (await Query(factory, db => db.TrainingAnswers.CountAsync(a => a.PackageId == draft.Id))).Should().Be(0);
        (await Query(factory, db => db.PackageImportJobs.CountAsync(j => j.Id == jobId))).Should().Be(0);

        File.Exists(ownFile.Path).Should().BeFalse();
        File.Exists(sharedFile.Path).Should().BeTrue("a question of another package still uses it");
        File.Exists(unrelatedFile.Path).Should().BeTrue();
        Directory.Exists(jobFolder).Should().BeFalse();
        Directory.Exists(packageFolder).Should().BeFalse();

        (await Exists(factory, other.Id)).Should().BeTrue();
        (await Questions(factory, other.Id)).Should().HaveCount(3)
            .And.Contain(q => q.Id == otherQuestionId && q.HandoutUrl == sharedFile.Url);
    }

    [SkippableTheory]
    [InlineData(PackageStatus.Published, "published")]
    [InlineData(PackageStatus.Archived, "archived")]
    public async Task PublishedOrArchived_IsRefusedWith409_AndNothingIsDeleted(PackageStatus status, string name)
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id, status);
        using var client = await Client(factory, editor.Id);
        var file = Handout("kept");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            (await db.Questions.FirstAsync(q => q.Tour.PackageId == package.Id)).HandoutUrl = file.Url;
            await db.SaveChangesAsync();
        }

        using var response = await client.DeleteAsync(Route(package.Id, await Version(client, package.Id)));

        await Error(response, HttpStatusCode.Conflict, NotDraftError(name));
        (await Exists(factory, package.Id)).Should().BeTrue();
        (await Questions(factory, package.Id)).Should().HaveCount(3);
        File.Exists(file.Path).Should().BeTrue();
    }

    [SkippableFact]
    public async Task Refusals_ReadOnlyIs403_AndOutsideTheRightsIs404WithoutRevealingTheStatus()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var other = await TestBrowser.CreateUser(factory, "Editor");
        var own = await TestData.CreatePackage(factory, editor.Id);
        var sibling = await TestData.CreatePackage(factory, editor.Id);
        var foreignDraft = await TestData.CreatePackage(factory, other.Id);
        var foreignPublished = await TestData.CreatePackage(factory, other.Id, PackageStatus.Published);
        using var writer = await Client(factory, editor.Id);
        using var reader = await Client(factory, editor.Id, TokenScope.Read);
        using var restricted = await Client(factory, editor.Id, packages: [own.Id]);

        using (var anonymousClient = factory.CreateClient())
        using (var anonymous = await anonymousClient.DeleteAsync(Route(own.Id)))
            anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using (var readOnly = await reader.DeleteAsync(Route(own.Id)))
            await Error(readOnly, HttpStatusCode.Forbidden);
        using (var foreign = await writer.DeleteAsync(Route(foreignDraft.Id)))
            await Error(foreign, HttpStatusCode.NotFound, "Package not found.");
        // Rights come before the status: another user's published package is 404, not "only drafts".
        using (var foreignNotDraft = await writer.DeleteAsync(Route(foreignPublished.Id)))
            await Error(foreignNotDraft, HttpStatusCode.NotFound, "Package not found.");
        using (var missing = await writer.DeleteAsync(Route(int.MaxValue)))
            await Error(missing, HttpStatusCode.NotFound, "Package not found.");
        using (var outsideAllowlist = await restricted.DeleteAsync(Route(sibling.Id)))
            await Error(outsideAllowlist, HttpStatusCode.NotFound, "Package not found.");

        foreach (var id in new[] { own.Id, sibling.Id, foreignDraft.Id, foreignPublished.Id })
            (await Exists(factory, id)).Should().BeTrue();

        // An admin may delete anyone's draft (no expectedVersion: unconditional).
        using var admin = await Client(factory, (await TestBrowser.CreateUser(factory, "Admin")).Id);
        using (var deleted = await admin.DeleteAsync(Route(foreignDraft.Id)))
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
        (await Exists(factory, foreignDraft.Id)).Should().BeFalse();
        (await Query(factory, db => db.Tours.CountAsync(t => t.PackageId == foreignDraft.Id))).Should().Be(0);
    }

    [SkippableFact]
    public async Task ExpectedVersion_StaleOrEmptyIs409_TheCurrentOneDeletes()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        var version = await Version(client, draft.Id);

        using (var stale = await client.DeleteAsync(Route(draft.Id, new string('0', 64))))
            await Error(stale, HttpStatusCode.Conflict,
                "The package changed since 'expectedVersion'. Re-read it (GET /api/v1/manage/packages/{id}) and make sure it is still the draft to delete.");
        // Sent but empty: never a match (model binding alone would have read it as "no check").
        using (var empty = await client.DeleteAsync($"/api/v1/manage/packages/{draft.Id}?expectedVersion="))
            await Error(empty, HttpStatusCode.Conflict);
        (await Exists(factory, draft.Id)).Should().BeTrue();

        using (var deleted = await client.DeleteAsync(Route(draft.Id, version)))
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
        (await Exists(factory, draft.Id)).Should().BeFalse();
    }

    [SkippableFact]
    public async Task WriteBudget_RefusedCallsCountToo_ThenItIs429()
    {
        await using var factory = Factory(writePerMinute: 1);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        var published = await TestData.CreatePackage(factory, editor.Id, PackageStatus.Published);
        using var client = await Client(factory, editor.Id);

        using (var refused = await client.DeleteAsync(Route(published.Id)))
            await Error(refused, HttpStatusCode.Conflict);
        using var limited = await client.DeleteAsync(Route(draft.Id));

        await Error(limited, HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(60));
        (await Exists(factory, draft.Id)).Should().BeTrue();
    }

    [SkippableFact]
    public async Task WhileAnotherChangeHoldsThePackage_ItIs503()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);

        // The app runs in this process: holding the package's write lock is what a running changeset does.
        using (await PackageWriteLocks.Acquire(draft.Id))
        {
            using var busy = await client.DeleteAsync(Route(draft.Id));
            await Error(busy, HttpStatusCode.ServiceUnavailable, "Another change is being applied to this package. Retry shortly.");
            busy.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(5));
        }

        (await Exists(factory, draft.Id)).Should().BeTrue();
    }

    /// <summary>Sets a question's handout of <paramref name="packageId"/> to <paramref name="url"/>.</summary>
    private static async Task SetHandout(QuestionsHubAppFactory factory, int packageId, string url)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        (await db.Questions.FirstAsync(q => q.Tour.PackageId == packageId)).HandoutUrl = url;
        await db.SaveChangesAsync();
    }

    [SkippableFact]
    public async Task PublishedByTheEditorAfterTheChecks_IsNotDeleted_TheRetryRefusesWith409()
    {
        var publish = new BeforePackageDelete();
        await using var factory = Factory(interceptor: publish);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        var file = Handout("published");
        await SetHandout(factory, draft.Id, file.Url);

        // The editor publishes without the package lock: here, on its own connection, after the agent's checks passed
        // and just before its delete is saved.
        publish.PackageId = draft.Id;
        publish.Action = async () =>
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""UPDATE "Packages" SET "Status" = @status WHERE "Id" = @id""", connection);
            command.Parameters.AddWithValue("status", (int)PackageStatus.Published);
            command.Parameters.AddWithValue("id", draft.Id);
            (await command.ExecuteNonQueryAsync()).Should().Be(1);
        };

        using var response = await client.DeleteAsync(Route(draft.Id));

        publish.Fired.Should().Be(1, "the delete reached its save");
        await Error(response, HttpStatusCode.Conflict, NotDraftError("published"));
        (await Query(factory, db => db.Packages.AsNoTracking().SingleAsync(p => p.Id == draft.Id))).Status.Should().Be(PackageStatus.Published);
        (await Questions(factory, draft.Id)).Should().HaveCount(3);
        File.Exists(file.Path).Should().BeTrue();
    }

    [SkippableFact]
    public async Task ClientGoneAfterTheChecks_TheDeleteStillCommits_AndCleansUp()
    {
        var disconnect = new BeforePackageDelete();
        await using var factory = Factory(interceptor: disconnect);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        var file = Handout("gone");
        await SetHandout(factory, draft.Id, file.Url);
        var raw = await TestData.CreateToken(factory, editor.Id);
        using var scope = factory.Services.CreateScope();
        var validated = await scope.ServiceProvider.GetRequiredService<PersonalAccessTokenService>().Validate(raw);
        var agent = PersonalAccessTokenAuthenticationHandler.CreatePrincipal(validated!);

        // The client goes away once every check has passed, as the delete is being saved.
        using var aborted = new CancellationTokenSource();
        disconnect.PackageId = draft.Id;
        disconnect.Action = () =>
        {
            aborted.Cancel();
            return Task.CompletedTask;
        };

        var deleted = await scope.ServiceProvider.GetRequiredService<AgentPackageDeleter>()
            .DeleteDraft(agent, draft.Id, expectedVersion: null, aborted.Token);

        disconnect.Fired.Should().Be(1);
        aborted.IsCancellationRequested.Should().BeTrue();
        deleted.DeletedMediaFiles.Should().Be(1);
        (await Exists(factory, draft.Id)).Should().BeFalse();
        File.Exists(file.Path).Should().BeFalse("the cleanup after the commit ran");
    }

    /// <summary>
    /// Runs <see cref="Action"/> once, when a save is about to delete package <see cref="PackageId"/> — that is, after
    /// every check of the deletion passed, inside its transaction.
    /// </summary>
    private sealed class BeforePackageDelete : SaveChangesInterceptor
    {
        public int PackageId { get; set; }
        public Func<Task>? Action { get; set; }
        public int Fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Action != null
                && eventData.Context!.ChangeTracker.Entries<Package>().Any(e => e.State == EntityState.Deleted && e.Entity.Id == PackageId)
                && Interlocked.Exchange(ref Fired, 1) == 0)
                await Action();
            return result;
        }
    }
}
