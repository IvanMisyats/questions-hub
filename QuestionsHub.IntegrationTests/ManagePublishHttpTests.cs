using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.Telegram;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// <c>POST /api/v1/manage/packages/{id}/publish</c>: the body, the order of the refusals, the response, the channel post and
/// the log line. The transaction itself is covered by <see cref="PackagePublisherPostgresTests"/>.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class ManagePublishHttpTests(PostgresFixture database) : IDisposable
{
    private const string Silently = """{ "notify": false }""";
    private const string Loudly = """{ "notify": true }""";

    private readonly TelegramStub _telegram = new();
    private readonly PublicationLog _log = new();

    public void Dispose()
    {
        _telegram.Dispose();
        _log.Dispose();
    }

    private QuestionsHubAppFactory Factory(int? writePerMinute = null, Action<IServiceCollection>? services = null)
    {
        database.SkipIfUnavailable();
        var settings = new Dictionary<string, string?>();
        if (writePerMinute is { } limit)
            settings["RateLimits:AgentWritePerMinute"] = limit.ToString(CultureInfo.InvariantCulture);
        return new(database, settings, s =>
        {
            _telegram.Register(s);
            s.AddSingleton<ILoggerProvider>(_log);
            services?.Invoke(s);
        });
    }

    private static async Task<HttpClient> Client(QuestionsHubAppFactory factory, string user,
        TokenScope scope = TokenScope.ReadWrite, int[]? packages = null)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", await TestData.CreateToken(factory, user, scope, packages));
        return client;
    }

    private static Task<HttpResponseMessage> Publish(HttpClient client, int packageId, string body, CancellationToken ct = default) =>
        client.PostAsync($"/api/v1/manage/packages/{packageId}/publish", new StringContent(body, Encoding.UTF8, "application/json"), ct);

    private static async Task<ManagePublishResponse> Published(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ManagePublishResponse>())!;
    }

    private static async Task<JsonElement> Error(HttpResponseMessage response, HttpStatusCode status, string message)
    {
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        json.GetProperty("error").GetString().Should().Contain(message);
        return json;
    }

    private static async Task<T> Query<T>(QuestionsHubAppFactory factory, Func<QuestionsHubDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>());
    }

    private static Task<PackageStatus> Status(QuestionsHubAppFactory factory, int packageId) =>
        Query(factory, db => db.Packages.Where(p => p.Id == packageId).Select(p => p.Status).SingleAsync());

    private static async Task<string> Version(HttpClient client, int packageId) =>
        (await client.GetFromJsonAsync<ManagePackageDto>($"/api/v1/manage/packages/{packageId}"))!.Version;

    private static Task<int> CreateIncompleteShvager(QuestionsHubAppFactory factory, string ownerId) => Query(factory, async db =>
    {
        var package = new Package
        {
            Title = "Своя гра", Type = PackageType.Shvager, OwnerId = ownerId,
            Tours = [new Tour { OrderIndex = 0, Number = "1", Questions = [new Question { OrderIndex = 0, Number = "10", Text = "Т", Answer = "В" }] }]
        };
        db.Packages.Add(package);
        await db.SaveChangesAsync();
        return package.Id;
    });

    [SkippableFact]
    public async Task Silently_ThenAgainWithAPost_PublishesOnce_AndPostsNothing()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id, title: "Клубна ліга");
        using var client = await Client(factory, editor.Id);

        using var first = await Publish(client, draft.Id, Silently);

        // The documented shape, as a client reads it
        var json = await first.Content.ReadFromJsonAsync<JsonElement>();
        first.StatusCode.Should().Be(HttpStatusCode.OK, json.ToString());
        json.EnumerateObject().Select(p => p.Name).Should().Equal(
            "id", "title", "status", "accessLevel", "publicationDate", "changed", "notification", "warnings");
        json.GetProperty("id").GetInt32().Should().Be(draft.Id);
        json.GetProperty("title").GetString().Should().Be("Клубна ліга");
        json.GetProperty("status").GetString().Should().Be("published");
        json.GetProperty("accessLevel").GetString().Should().Be("all");
        json.GetProperty("publicationDate").GetString().Should().EndWith("Z");
        json.GetProperty("changed").GetBoolean().Should().BeTrue();
        json.GetProperty("notification").GetString().Should().Be("off");
        json.GetProperty("warnings").GetArrayLength().Should().Be(0);

        // A repeat changes nothing, whatever it asks for; it comes before the version check
        using var second = await Publish(client, draft.Id, """{ "notify": true, "expectedVersion": "stale", "ignoreWarnings": true }""");
        var repeated = await Published(second);
        repeated.Changed.Should().BeFalse();
        repeated.Notification.Should().Be("off");
        repeated.PublicationDate.Should().Be(json.GetProperty("publicationDate").GetDateTime());

        _telegram.Messages.Should().BeEmpty();
        _log.Lines.Should().ContainSingle("a repeat isn't a publication").Which.Should()
            .MatchRegex($@"^Agent token \d+ of user {editor.Id} published package {draft.Id} «Клубна ліга» \(notify: False, notification: off\)$");
    }

    [SkippableFact]
    public async Task WithNotify_PostsOneMessage_AndReportsIt()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        await Query(factory, db => db.Packages.Where(p => p.Id == draft.Id)
            .ExecuteUpdateAsync(p => p.SetProperty(x => x.AccessLevel, PackageAccessLevel.EditorsOnly)));
        using var client = await Client(factory, editor.Id);

        using var response = await Publish(client, draft.Id, Loudly);

        var published = await Published(response);
        published.Notification.Should().Be("sent");
        published.AccessLevel.Should().Be("editorsOnly");
        _telegram.Messages.Should().ContainSingle().Which.Should().Contain($"/package/{draft.Id}\"");
        _log.Lines.Should().ContainSingle().Which.Should().Contain("(notify: True, notification: sent)");
    }

    [SkippableTheory]
    [InlineData("{}", "'notify' is required")]
    [InlineData("""{ "notify": null }""", "'notify' must be true or false")]
    [InlineData("""{ "notify": "false" }""", "'notify' must be true or false")]
    [InlineData("""{ "notify": 0 }""", "'notify' must be true or false")]
    [InlineData("""{ "notfy": false }""", "unknown property 'notfy'")]
    [InlineData("""{ "notify": false, "ignoreWarning": true }""", "unknown property 'ignoreWarning'")]
    [InlineData("""{ "notify": false, "notify": true }""", "'notify' is given twice")]
    [InlineData("""{ "notify": false, "ignoreWarnings": null }""", "'ignoreWarnings' must be true or false")]
    [InlineData("""{ "notify": false, "expectedVersion": 5 }""", "'expectedVersion' must be a string")]
    [InlineData("[]", "must be a JSON object")]
    [InlineData("null", "must be a JSON object")]
    [InlineData("""{ "notify": """, "Invalid request")]
    [InlineData("", "Invalid request")]
    public async Task AnInvalidBody_Is400_AndCostsNoWriteBudget(string body, string error)
    {
        await using var factory = Factory(writePerMinute: 1);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);

        using (var refused = await Publish(client, draft.Id, body))
            await Error(refused, HttpStatusCode.BadRequest, error);

        (await Status(factory, draft.Id)).Should().Be(PackageStatus.Draft);
        using var valid = await Publish(client, draft.Id, """{ "notify": false, "expectedVersion": null }""");
        (await Published(valid)).Changed.Should().BeTrue("null skips the version check");
        _telegram.Messages.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Refusals_ReadOnlyIs403_AndOutsideTheRightsIs404WithoutRevealingTheStatus()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var other = await TestBrowser.CreateUser(factory, "Editor");
        var own = await TestData.CreatePackage(factory, editor.Id);
        var sibling = await TestData.CreatePackage(factory, editor.Id);
        using var writer = await Client(factory, editor.Id);
        using var reader = await Client(factory, editor.Id, TokenScope.Read);
        using var restricted = await Client(factory, editor.Id, packages: [own.Id]);

        using (var anonymousClient = factory.CreateClient())
        using (var anonymous = await Publish(anonymousClient, own.Id, Loudly))
            anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // The scope comes before the body
        using (var readOnly = await Publish(reader, own.Id, "{}"))
            readOnly.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using (var outsideAllowlist = await Publish(restricted, sibling.Id, Loudly))
            await Error(outsideAllowlist, HttpStatusCode.NotFound, "Package not found.");
        using (var missing = await Publish(writer, int.MaxValue, Loudly))
            await Error(missing, HttpStatusCode.NotFound, "Package not found.");
        foreach (var status in Enum.GetValues<PackageStatus>())
        {
            var foreign = await TestData.CreatePackage(factory, other.Id, status);
            using var refused = await Publish(writer, foreign.Id, Loudly);
            await Error(refused, HttpStatusCode.NotFound, "Package not found.");
            (await Status(factory, foreign.Id)).Should().Be(status);
        }

        (await Status(factory, own.Id)).Should().Be(PackageStatus.Draft);
        (await Status(factory, sibling.Id)).Should().Be(PackageStatus.Draft);
        _telegram.Messages.Should().BeEmpty();
        _log.Lines.Should().BeEmpty();

        // Within the list, and an admin: anyone's draft
        using (var allowed = await Publish(restricted, own.Id, Silently))
            (await Published(allowed)).Changed.Should().BeTrue();
        using var admin = await Client(factory, (await TestBrowser.CreateUser(factory, "Admin")).Id);
        using (var byAdmin = await Publish(admin, sibling.Id, Silently))
            (await Published(byAdmin)).Changed.Should().BeTrue();
    }

    [SkippableFact]
    public async Task AnArchivedPackage_AndAStaleVersion_Are409()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var archived = await TestData.CreatePackage(factory, editor.Id, PackageStatus.Archived);
        var draft = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);

        using (var refused = await Publish(client, archived.Id, Loudly))
            await Error(refused, HttpStatusCode.Conflict, "this package is archived");
        (await Status(factory, archived.Id)).Should().Be(PackageStatus.Archived);

        foreach (var stale in new[] { "", new string('0', 64) })
        {
            using var refused = await Publish(client, draft.Id, $$"""{ "notify": true, "expectedVersion": "{{stale}}" }""");
            await Error(refused, HttpStatusCode.Conflict, "changed since 'expectedVersion'; nothing was published");
        }
        (await Status(factory, draft.Id)).Should().Be(PackageStatus.Draft);
        _telegram.Messages.Should().BeEmpty();

        using var current = await Publish(client, draft.Id,
            $$"""{ "notify": false, "expectedVersion": "{{await Version(client, draft.Id)}}" }""");
        (await Published(current)).Changed.Should().BeTrue();
    }

    [SkippableFact]
    public async Task PublishWarnings_Are422WithTheList_UntilIgnored()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await CreateIncompleteShvager(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        string[] warnings = ["Тема 1 не має назви", "Тема 1: 1 запитань замість 5"];

        using (var refused = await Publish(client, draft, Loudly))
        {
            var json = await Error(refused, HttpStatusCode.UnprocessableEntity, "nothing was published");
            json.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().Equal(warnings);
        }
        (await Status(factory, draft)).Should().Be(PackageStatus.Draft);
        _telegram.Messages.Should().BeEmpty();

        using var response = await Publish(client, draft, """{ "notify": false, "ignoreWarnings": true }""");
        var published = await Published(response);
        published.Changed.Should().BeTrue();
        published.Warnings.Should().Equal(warnings);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmptyTour_IsAPublishWarningInAnyPackage_WithAndWithoutAVersion(bool withVersion)
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        await Query(factory, async db =>
        {
            db.Tours.Add(new Tour { PackageId = draft.Id, OrderIndex = 9, Number = "9" });
            return await db.SaveChangesAsync();
        });
        using var client = await Client(factory, editor.Id);
        var version = withVersion ? '"' + await Version(client, draft.Id) + '"' : "null";

        using var refused = await Publish(client, draft.Id, $$"""{ "notify": false, "expectedVersion": {{version}} }""");

        var json = await Error(refused, HttpStatusCode.UnprocessableEntity, "nothing was published");
        json.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().Equal("Тур 9: немає запитань");
        (await Status(factory, draft.Id)).Should().Be(PackageStatus.Draft);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTelegramRefusesOrHangs_ThePackageIsPublished_AndTheCallEnds(bool hangs)
    {
        await using var factory = Factory(services: s => s.AddScoped(sp =>
        {
            var telegram = ActivatorUtilities.CreateInstance<TelegramNotificationService>(sp);
            telegram.Timeout = TimeSpan.FromSeconds(2);
            return telegram;
        }));
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        _telegram.Answer = async ct =>
        {
            if (hangs) await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        };

        using var response = await Publish(client, draft.Id, Loudly).WaitAsync(TimeSpan.FromSeconds(30));

        var published = await Published(response);
        published.Changed.Should().BeTrue();
        published.Notification.Should().Be("failed");
        (await Status(factory, draft.Id)).Should().Be(PackageStatus.Published);
        _telegram.Messages.Should().ContainSingle();
    }

    [SkippableFact]
    public async Task WithoutABotToken_ItIsNotConfigured()
    {
        await using var factory = Factory(services: s => s.PostConfigure<TelegramSettings>(o => o.BotToken = ""));
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);

        using var response = await Publish(client, draft.Id, Loudly);

        (await Published(response)).Notification.Should().Be("notConfigured");
        _telegram.Messages.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task TheClientGoingAwayDuringThePost_DoesNotStopIt()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        using var caller = new CancellationTokenSource();
        _telegram.Answer = async ct =>
        {
            await caller.CancelAsync();
            await Task.Delay(300, ct); // cancelled here if the request's end reached the post
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        var publish = () => Publish(client, draft.Id, Loudly, caller.Token);

        await publish.Should().ThrowAsync<OperationCanceledException>();
        (await _log.First.WaitAsync(TimeSpan.FromSeconds(30))).Should().Contain("(notify: True, notification: sent)");
        (await Status(factory, draft.Id)).Should().Be(PackageStatus.Published);
        _telegram.Messages.Should().ContainSingle();
    }

    [SkippableFact]
    public async Task WriteBudget_RefusedCallsCountToo_ThenItIs429()
    {
        await using var factory = Factory(writePerMinute: 1);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        var archived = await TestData.CreatePackage(factory, editor.Id, PackageStatus.Archived);
        using var client = await Client(factory, editor.Id);

        using (var refused = await Publish(client, archived.Id, Silently))
            await Error(refused, HttpStatusCode.Conflict, "archived");
        using var limited = await Publish(client, draft.Id, Silently);

        await Error(limited, HttpStatusCode.TooManyRequests, "Write rate limit exceeded");
        limited.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(60));
        (await Status(factory, draft.Id)).Should().Be(PackageStatus.Draft);
    }

    [SkippableFact]
    public async Task WhileThePackageOrTheGraphReadsAreBusy_ItIs503()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var locked = await TestData.CreatePackage(factory, editor.Id);
        var free = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);

        // The app runs in this process: these are what a running changeset and four running exports hold.
        using (await PackageWriteLocks.Acquire(locked.Id))
        {
            const int graphReads = 4;
            for (var i = 0; i < graphReads; i++)
                await AgentPackageReader.EnterGraphRead(CancellationToken.None);
            try
            {
                var responses = await Task.WhenAll(
                    Publish(client, locked.Id, Silently),
                    Publish(client, free.Id, """{ "notify": false, "expectedVersion": "any" }"""));
                await Error(responses[0], HttpStatusCode.ServiceUnavailable, "Another change is being applied to this package; nothing was published");
                await Error(responses[1], HttpStatusCode.ServiceUnavailable, "busy reading other packages; nothing was published");
                foreach (var response in responses)
                {
                    response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(5));
                    response.Dispose();
                }

                // Without a version to check no graph is read
                using var unversioned = await Publish(client, free.Id, Silently);
                (await Published(unversioned)).Changed.Should().BeTrue();
            }
            finally
            {
                for (var i = 0; i < graphReads; i++)
                    AgentPackageReader.ExitGraphRead();
            }
        }

        (await Status(factory, locked.Id)).Should().Be(PackageStatus.Draft);
    }

    [SkippableFact]
    public async Task SimultaneousCalls_OneChanges_AndOneMessageIsPosted()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);

        var responses = await Task.WhenAll(Publish(client, draft.Id, Loudly), Publish(client, draft.Id, Loudly));
        var results = await Task.WhenAll(responses.Select(Published));

        results.Select(r => (r.Changed, r.Notification)).Should().BeEquivalentTo([(true, "sent"), (false, "off")]);
        results.Select(r => r.PublicationDate).Distinct().Should().ContainSingle();
        _telegram.Messages.Should().ContainSingle();
        _log.Lines.Should().ContainSingle();
    }

    [SkippableFact]
    public async Task AgainstTheDeletionOfTheDraft_OneOfThemWins()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        using var client = await Client(factory, editor.Id);

        for (var round = 0; round < 5; round++)
        {
            var draft = await TestData.CreatePackage(factory, editor.Id);

            var publishing = Publish(client, draft.Id, Silently);
            using var deleted = await client.DeleteAsync($"/api/v1/manage/packages/{draft.Id}");
            using var published = await publishing;

            (published.StatusCode, deleted.StatusCode).Should().BeOneOf(
                (HttpStatusCode.OK, HttpStatusCode.Conflict), (HttpStatusCode.NotFound, HttpStatusCode.NoContent));
            (await Query(factory, db => db.Packages.AnyAsync(p => p.Id == draft.Id))).Should().Be(published.StatusCode == HttpStatusCode.OK);
        }
    }

    [SkippableFact]
    public async Task TheHomePageAndItsFilters_ShowThePackageAtOnce()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var title = $"Архівний {Guid.NewGuid():N}";
        var tag = $"тег-{Guid.NewGuid():N}";
        var draft = await TestData.CreatePackage(factory, editor.Id, title: title);
        await Query(factory, async db =>
        {
            (await db.Packages.Include(p => p.Tags).SingleAsync(p => p.Id == draft.Id)).Tags.Add(new Tag { Name = tag });
            return await db.SaveChangesAsync();
        });
        using var client = await Client(factory, editor.Id);
        using var visitor = TestBrowser.Create(factory);

        async Task<(bool Page, bool Editor, bool Tag)> Shown()
        {
            using var scope = factory.Services.CreateScope();
            var editors = await scope.ServiceProvider.GetRequiredService<PackageListService>().GetEditorsForFilter(PackageAccessContext.Anonymous);
            var tags = await scope.ServiceProvider.GetRequiredService<TagService>().GetPopularPublished(PackageAccessContext.Anonymous, limit: int.MaxValue);
            return ((await TestBrowser.GetDecodedHtml(visitor, "/")).Contains(title, StringComparison.Ordinal),
                editors.Any(e => e.Id == draft.Tours[0].Editors[0].Id), tags.Any(t => t.Name == tag));
        }

        // The editors and the tags are cached from here on
        (await Shown()).Should().Be((false, false, false));

        using var response = await Publish(client, draft.Id, Silently);
        await Published(response);

        (await Shown()).Should().Be((true, true, true));
    }

    /// <summary>The information lines of <see cref="AgentPackagePublisher"/>.</summary>
    private sealed class PublicationLog : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();
        private readonly TaskCompletionSource<string> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Lines => [.. _lines];
        public Task<string> First => _first.Task;

        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(AgentPackagePublisher).FullName ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _lines.Enqueue(formatter(state, exception));
            _first.TrySetResult(formatter(state, exception));
        }

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }
    }
}
