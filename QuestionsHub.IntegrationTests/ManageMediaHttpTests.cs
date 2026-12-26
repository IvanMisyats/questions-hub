using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Controllers.Api.Manage;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using QuestionsHub.Blazor.Infrastructure.Import;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// <c>PUT /api/v1/manage/packages/{id}/questions/{questionId}/media/{target}</c>: a file set on a question through a
/// one-operation changeset; refusals before the body is read; validation; no file left behind on failure.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class ManageMediaHttpTests(PostgresFixture database) : IDisposable
{
    private const string SiteUrl = "https://media.test";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private readonly string _files = Path.Combine(Path.GetTempPath(), "qh-media-http-" + Guid.NewGuid().ToString("N"));

    private string Handouts => Path.Combine(_files, "handouts");

    private QuestionsHubAppFactory Factory(int? writePerMinute = null)
    {
        database.SkipIfUnavailable();
        Directory.CreateDirectory(Handouts);
        var settings = new Dictionary<string, string?> { ["SiteUrl"] = SiteUrl };
        if (writePerMinute is { } limit)
            settings["RateLimits:AgentWritePerMinute"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new(database, settings, services => services.PostConfigure<MediaUploadOptions>(o => o.UploadsPath = _files));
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

    private static string Route(int packageId, int questionId, string target = "handout") =>
        $"/api/v1/manage/packages/{packageId}/questions/{questionId}/media/{target}";

    private static byte[] Png(int length = 64, byte fill = 0)
    {
        var bytes = Enumerable.Repeat(fill, length).ToArray();
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        return bytes;
    }

    private static byte[] Jpeg(int length = 64)
    {
        var bytes = new byte[length];
        new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(bytes, 0);
        return bytes;
    }

    private static MultipartFormDataContent Form(byte[]? bytes = null, string name = "table.png",
        string? expectedVersion = null, string? summary = null)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes ?? Png()), "file", name);
        if (expectedVersion != null) form.Add(new StringContent(expectedVersion), "expectedVersion");
        if (summary != null) form.Add(new StringContent(summary), "summary");
        return form;
    }

    /// <summary>A multipart body without a boundary: reading it fails with 400, so any other status proves it was not read.</summary>
    private static StringContent Unreadable() => new("broken", Encoding.UTF8, "multipart/form-data");

    private static async Task<JsonNode> Json(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    private static async Task Error(HttpResponseMessage response, HttpStatusCode status, string? message = null)
    {
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        json.GetProperty("error").GetString().Should().NotBeNullOrEmpty();
        if (message != null) json.GetProperty("error").GetString().Should().Be(message);
    }

    private static async Task<List<int>> QuestionIds(QuestionsHubAppFactory factory, int packageId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        return await db.Questions.Where(q => q.Tour.PackageId == packageId)
            .OrderBy(q => q.Tour.OrderIndex).ThenBy(q => q.OrderIndex).Select(q => q.Id).ToListAsync();
    }

    private static async Task<Question> Question(QuestionsHubAppFactory factory, int questionId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        return await db.Questions.AsNoTracking().SingleAsync(q => q.Id == questionId);
    }

    private static async Task<int> ChangesetCount(QuestionsHubAppFactory factory, int packageId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        return await db.PackageChangesets.CountAsync(c => c.PackageId == packageId);
    }

    private string[] StoredFiles() => Directory.GetFiles(Handouts);

    private string StoredPath(string relativeUrl) => Path.Combine(Handouts, relativeUrl["/media/".Length..]);

    [SkippableFact]
    public async Task Handout_IsSavedAndSetThroughAChangeset_AndReplacingDeletesTheOldFile()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id, packages: [package.Id]);
        var questionId = (await QuestionIds(factory, package.Id))[1];
        var version = (await client.GetFromJsonAsync<ManagePackageDto>($"/api/v1/manage/packages/{package.Id}"))!.Version;

        var first = Png(fill: 1);
        using var form = Form(first, expectedVersion: version);
        using var response = await client.PutAsync(Route(package.Id, questionId), form);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        var mediaUrl = body["mediaUrl"]!.GetValue<string>();
        mediaUrl.Should().MatchRegex($"^{Regex(SiteUrl)}/media/[0-9a-f]{{64}}\\.png$");
        var relative = mediaUrl[SiteUrl.Length..];
        var changeset = body["changeset"]!.Deserialize<ChangesetResponse>(WebJson)!;
        changeset.ChangesetId.Should().NotBeNull();
        changeset.DryRun.Should().BeFalse();
        changeset.Replayed.Should().BeFalse();
        changeset.VersionBefore.Should().Be(version);
        changeset.VersionAfter.Should().NotBe(version);
        var change = changeset.Changes.Should().ContainSingle().Which;
        change.Field.Should().Be("handoutUrl");
        change.Id.Should().Be(questionId);
        change.Before.Should().BeNull();
        change.After!.GetValue<string>().Should().Be(relative);

        StoredFiles().Should().ContainSingle();
        (await File.ReadAllBytesAsync(StoredPath(relative))).Should().Equal(first);
        var question = await Question(factory, questionId);
        question.HandoutUrl.Should().Be(relative);
        question.CommentAttachmentUrl.Should().BeNull();

        var history = await client.GetFromJsonAsync<ChangesetHistoryPage>($"/api/v1/manage/packages/{package.Id}/changesets");
        var entry = history!.Changesets.Should().ContainSingle().Which;
        entry.Summary.Should().Be("Роздатка: table.png");
        entry.OperationCount.Should().Be(1);
        entry.Id.Should().Be(changeset.ChangesetId);
        var tree = await client.GetFromJsonAsync<ManagePackageDto>($"/api/v1/manage/packages/{package.Id}");
        tree!.Version.Should().Be(changeset.VersionAfter);
        tree.Tours[0].Questions.Single(q => q.Id == questionId).HandoutUrl.Should().Be(mediaUrl);

        // Replace: the old file goes (released by the changeset), the new one stays.
        var second = Png(fill: 2);
        using var replaceForm = Form(second, "table-v2.png", summary: "Нова таблиця");
        using var replaced = await client.PutAsync(Route(package.Id, questionId), replaceForm);

        replaced.StatusCode.Should().Be(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync());
        var newRelative = (await Json(replaced))["mediaUrl"]!.GetValue<string>()[SiteUrl.Length..];
        newRelative.Should().NotBe(relative);
        File.Exists(StoredPath(relative)).Should().BeFalse();
        StoredFiles().Should().ContainSingle();
        (await File.ReadAllBytesAsync(StoredPath(newRelative))).Should().Equal(second);
        (await Question(factory, questionId)).HandoutUrl.Should().Be(newRelative);
        history = await client.GetFromJsonAsync<ChangesetHistoryPage>($"/api/v1/manage/packages/{package.Id}/changesets");
        history!.Changesets.Select(c => c.Summary).Should().Equal("Нова таблиця", "Роздатка: table.png");
    }

    private static string Regex(string text) => System.Text.RegularExpressions.Regex.Escape(text);

    [SkippableFact]
    public async Task Comment_TargetIsCaseInsensitive_AndSetsTheCommentAttachment()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        var blockQuestionId = (await QuestionIds(factory, package.Id))[2];

        using var form = Form(Jpeg(), "Мапа.JPG");
        using var response = await client.PutAsync(Route(package.Id, blockQuestionId, "Comment"), form);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        var mediaUrl = body["mediaUrl"]!.GetValue<string>();
        mediaUrl.Should().StartWith(SiteUrl + "/media/").And.EndWith(".jpg");
        var relative = mediaUrl[SiteUrl.Length..];
        body["changeset"]!["changes"]!.AsArray().Single()!["field"]!.GetValue<string>().Should().Be("commentAttachmentUrl");
        File.Exists(StoredPath(relative)).Should().BeTrue();
        var question = await Question(factory, blockQuestionId);
        question.CommentAttachmentUrl.Should().Be(relative);
        question.HandoutUrl.Should().BeNull();
        var history = await client.GetFromJsonAsync<ChangesetHistoryPage>($"/api/v1/manage/packages/{package.Id}/changesets");
        history!.Changesets.Should().ContainSingle().Which.Summary.Should().Be("Ілюстрація до коментаря: Мапа.JPG");
    }

    [SkippableFact]
    public async Task Refusals_HappenBeforeTheBodyIsRead_AndOnlyAnAdmittedUploadUsesTheWriteBudget_Once()
    {
        // Two writes a minute: the control request below and one upload. A refusal that used the budget, or a
        // changeset that charged it a second time, would turn the upload into a 429.
        await using var factory = Factory(writePerMinute: 2);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var other = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var sibling = await TestData.CreatePackage(factory, editor.Id);
        var foreign = await TestData.CreatePackage(factory, other.Id);
        var questionId = (await QuestionIds(factory, package.Id))[0];
        var siblingQuestionId = (await QuestionIds(factory, sibling.Id))[0];
        var foreignQuestionId = (await QuestionIds(factory, foreign.Id))[0];
        using var writer = await Client(factory, editor.Id);
        using var reader = await Client(factory, editor.Id, TokenScope.Read);
        using var restricted = await Client(factory, editor.Id, packages: [sibling.Id]);

        using (var anonymousClient = factory.CreateClient())
        using (var anonymous = await anonymousClient.PutAsync(Route(package.Id, questionId), Unreadable()))
            anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using (var readOnly = await reader.PutAsync(Route(package.Id, questionId), Unreadable()))
            await Error(readOnly, HttpStatusCode.Forbidden, "The token's scope does not allow changes (read-only token).");
        using (var outsideAllowlist = await restricted.PutAsync(Route(package.Id, questionId), Unreadable()))
            await Error(outsideAllowlist, HttpStatusCode.NotFound, "Package not found.");
        using (var foreignPackage = await writer.PutAsync(Route(foreign.Id, foreignQuestionId), Unreadable()))
            await Error(foreignPackage, HttpStatusCode.NotFound, "Package not found.");
        // The :int route constraint accepts surrounding whitespace; the controller must parse the ids the same way.
        using (var paddedIds = await writer.PutAsync(
            $"/api/v1/manage/packages/%20{foreign.Id}/questions/{foreignQuestionId}%20/media/handout", Unreadable()))
            await Error(paddedIds, HttpStatusCode.NotFound, "Package not found.");
        using (var otherPackagesQuestion = await writer.PutAsync(Route(package.Id, siblingQuestionId), Unreadable()))
            await Error(otherPackagesQuestion, HttpStatusCode.NotFound, "Question not found in this package.");
        using (var missingQuestion = await writer.PutAsync(Route(package.Id, int.MaxValue), Unreadable()))
            await Error(missingQuestion, HttpStatusCode.NotFound, "Question not found in this package.");
        using (var badTarget = await writer.PutAsync(Route(package.Id, questionId, "picture"), Unreadable()))
            await Error(badTarget, HttpStatusCode.BadRequest,
                "The media target must be 'handout' (Роздатка) or 'comment' (Ілюстрація до коментаря).");

        // Control: once admitted, this body is read — and refused as malformed.
        using (var control = await writer.PutAsync(Route(package.Id, questionId), Unreadable()))
            await Error(control, HttpStatusCode.BadRequest, "Malformed multipart form.");

        using (var form = Form())
        using (var upload = await writer.PutAsync(Route(package.Id, questionId), form))
            upload.StatusCode.Should().Be(HttpStatusCode.OK, await upload.Content.ReadAsStringAsync());

        using var limited = await writer.PutAsync(Route(package.Id, questionId), Unreadable());
        await Error(limited, HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(60));

        StoredFiles().Should().ContainSingle();
        (await ChangesetCount(factory, package.Id)).Should().Be(1);
    }

    [SkippableTheory]
    [InlineData("not-multipart", 400)]
    [InlineData("missing-file", 400)]
    [InlineData("file-under-another-name", 400)]
    [InlineData("file-without-file-name", 400)]
    [InlineData("two-files", 400)]
    [InlineData("extra-field", 400)]
    [InlineData("duplicate-expected-version", 400)]
    [InlineData("duplicate-summary", 400)]
    [InlineData("summary-too-long", 400)]
    [InlineData("huge-summary", 400)]
    [InlineData("huge-expected-version", 400)]
    [InlineData("request-too-large", 413)]
    [InlineData("extension", 422)]
    [InlineData("empty", 422)]
    [InlineData("image-too-large", 422)]
    [InlineData("jpeg-named-png", 422)]
    [InlineData("html-named-png", 422)]
    public async Task InvalidUploads_AreRefusedWithJson_AndLeaveNoFile(string kind, int status)
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        var questionId = (await QuestionIds(factory, package.Id))[0];

        using HttpContent body = kind switch
        {
            "not-multipart" => new StringContent("hello"),
            "missing-file" => new MultipartFormDataContent { { new StringContent("v"), "expectedVersion" } },
            "file-under-another-name" => new MultipartFormDataContent { { new ByteArrayContent(Png()), "upload", "table.png" } },
            "file-without-file-name" => new MultipartFormDataContent { { new ByteArrayContent(Png()), "file" } },
            "summary-too-long" => Form(summary: new string('я', 501)),
            "huge-summary" => Form(summary: new string('я', 1024 * 1024)),
            "huge-expected-version" => Form(expectedVersion: new string('0', 1024 * 1024)),
            "request-too-large" => Form(Png(55 * 1024 * 1024 + 1)),
            "extension" => Form(name: "table.txt"),
            "empty" => Form([]),
            "image-too-large" => Form(Png(10 * 1024 * 1024 + 1)),
            "jpeg-named-png" => Form(Jpeg()),
            "html-named-png" => Form(Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>")),
            _ => Form()
        };
        if (kind == "two-files") ((MultipartFormDataContent)body).Add(new ByteArrayContent(Png()), "file", "second.png");
        if (kind == "extra-field") ((MultipartFormDataContent)body).Add(new StringContent("www"), "gameType");
        if (kind == "duplicate-expected-version")
        {
            ((MultipartFormDataContent)body).Add(new StringContent("a"), "expectedVersion");
            ((MultipartFormDataContent)body).Add(new StringContent("b"), "expectedVersion");
        }
        if (kind == "duplicate-summary")
        {
            ((MultipartFormDataContent)body).Add(new StringContent("a"), "summary");
            ((MultipartFormDataContent)body).Add(new StringContent("b"), "summary");
        }

        using var response = await client.PutAsync(Route(package.Id, questionId), body);

        await Error(response, (HttpStatusCode)status);
        if (kind == "jpeg-named-png")
            (await Json(response))["error"]!.GetValue<string>().Should().Be("Вміст файлу не відповідає його розширенню (.png).");
        if (kind.StartsWith("huge-", StringComparison.Ordinal))
            (await Json(response))["error"]!.GetValue<string>().Should()
                .Be($"The 'expectedVersion' and 'summary' fields are limited to {ManageMediaController.MaxFieldLength} characters.");
        StoredFiles().Should().BeEmpty();
        (await Question(factory, questionId)).HandoutUrl.Should().BeNull();
        (await ChangesetCount(factory, package.Id)).Should().Be(0);
    }

    [SkippableFact]
    public async Task StaleExpectedVersion_Returns409_AndLeavesNoNewFile()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        var questionId = (await QuestionIds(factory, package.Id))[0];
        var version = (await client.GetFromJsonAsync<ManagePackageDto>($"/api/v1/manage/packages/{package.Id}"))!.Version;

        using (var form = Form(expectedVersion: new string('0', 64)))
        using (var stale = await client.PutAsync(Route(package.Id, questionId), form))
            await Error(stale, HttpStatusCode.Conflict);
        StoredFiles().Should().BeEmpty();
        (await Question(factory, questionId)).HandoutUrl.Should().BeNull();

        // A retry after a lost response, with the same expectedVersion, cannot apply the upload twice.
        using (var form = Form(expectedVersion: version))
        using (var applied = await client.PutAsync(Route(package.Id, questionId), form))
            applied.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = StoredFiles().Should().ContainSingle().Which;
        using (var form = Form(expectedVersion: version))
        using (var retry = await client.PutAsync(Route(package.Id, questionId), form))
            await Error(retry, HttpStatusCode.Conflict);
        StoredFiles().Should().Equal(stored);
        (await ChangesetCount(factory, package.Id)).Should().Be(1);
    }

    [SkippableFact]
    public async Task InterruptedAfterTheSave_TheChangesetThrows_AndTheNewFileIsRemoved()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var questionId = (await QuestionIds(factory, package.Id))[0];
        var agent = await Agent(factory, editor.Id);

        // The client goes away while the file is being saved (the second read of the content; the first is the
        // signature check): the changeset then fails with an exception, not a result.
        using var aborted = new CancellationTokenSource();
        var reads = 0;
        var content = Png();
        Stream OpenRead()
        {
            if (++reads == 2)
                aborted.Cancel();
            return new MemoryStream(content);
        }

        var upload = () => Direct(factory, agent, package.Id, questionId,
            _ => Task.FromResult(new AgentMediaUpload("table.png", content.Length, OpenRead, null, null)), aborted.Token);

        await upload.Should().ThrowAsync<OperationCanceledException>();
        reads.Should().Be(2, "the file was saved before the changeset ran");
        StoredFiles().Should().BeEmpty();
        (await Question(factory, questionId)).HandoutUrl.Should().BeNull();
        (await ChangesetCount(factory, package.Id)).Should().Be(0);
    }

    [SkippableFact]
    public async Task SlowBody_HitsTheDeadline_With408_AndFreesItsSlot()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var questionId = (await QuestionIds(factory, package.Id))[0];
        var agent = await Agent(factory, editor.Id);

        var options = factory.Services.GetRequiredService<IOptions<PackageImportOptions>>().Value;
        var previous = options.AgentUploadTimeout;
        options.AgentUploadTimeout = TimeSpan.FromMilliseconds(100);
        try
        {
            // More slow uploads in a row than the user may have in progress: each one gives its slot back.
            for (var i = 0; i <= AgentMediaService.MaxUploadsPerUser; i++)
            {
                var slow = () => Direct(factory, agent, package.Id, questionId, async ct =>
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    throw new InvalidOperationException("unreachable");
                });
                (await slow.Should().ThrowAsync<AgentApiException>()).Which.StatusCode.Should().Be(408);
            }
        }
        finally
        {
            options.AgentUploadTimeout = previous;
        }

        StoredFiles().Should().BeEmpty();
        (await ChangesetCount(factory, package.Id)).Should().Be(0);
        using var client = await Client(factory, editor.Id);
        using var form = Form();
        using var response = await client.PutAsync(Route(package.Id, questionId), form);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [SkippableFact]
    public async Task UploadsInProgress_AreCappedPerUserAndOverall_AndFreedAfterFailures()
    {
        await using var factory = Factory();
        var first = await TestBrowser.CreateUser(factory, "Editor");
        var second = await TestBrowser.CreateUser(factory, "Editor");
        var third = await TestBrowser.CreateUser(factory, "Editor");
        var firstPackage = await TestData.CreatePackage(factory, first.Id);
        var secondPackage = await TestData.CreatePackage(factory, second.Id);
        var thirdPackage = await TestData.CreatePackage(factory, third.Id);
        var firstQuestion = (await QuestionIds(factory, firstPackage.Id))[0];
        var secondQuestion = (await QuestionIds(factory, secondPackage.Id))[0];
        var thirdQuestion = (await QuestionIds(factory, thirdPackage.Id))[0];
        var firstAgent = await Agent(factory, first.Id);
        var secondAgent = await Agent(factory, second.Id);

        // Uploads held while "sending" their body, until the test lets them fail.
        using var entered = new SemaphoreSlim(0);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new List<Task<ManageMediaUploadResponse>>();
        async Task Hold(ClaimsPrincipal agent, int packageId, int questionId)
        {
            held.Add(Direct(factory, agent, packageId, questionId, async ct =>
            {
                entered.Release();
                await release.Task.WaitAsync(ct);
                throw new AgentApiException(400, "Stopped by the test.");
            }));
            (await entered.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("the held upload reached its body");
        }

        try
        {
            for (var i = 0; i < AgentMediaService.MaxUploadsPerUser; i++)
                await Hold(firstAgent, firstPackage.Id, firstQuestion);

            // One more for the same user — through another of the user's tokens — is refused before its body is read.
            using (var firstClient = await Client(factory, first.Id))
            using (var refused = await firstClient.PutAsync(Route(firstPackage.Id, firstQuestion), Unreadable()))
            {
                await Error(refused, HttpStatusCode.TooManyRequests, "Too many media uploads in progress for this user; retry shortly.");
                refused.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(5));
            }

            // Another user still gets through.
            using (var secondClient = await Client(factory, second.Id))
            using (var form = Form())
            using (var accepted = await secondClient.PutAsync(Route(secondPackage.Id, secondQuestion), form))
                accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());

            // The server-wide cap: two held uploads of each of two users fill it.
            for (var i = 0; i < AgentMediaService.MaxUploadsTotal - AgentMediaService.MaxUploadsPerUser; i++)
                await Hold(secondAgent, secondPackage.Id, secondQuestion);
            using (var thirdClient = await Client(factory, third.Id))
            using (var busy = await thirdClient.PutAsync(Route(thirdPackage.Id, thirdQuestion), Unreadable()))
            {
                await Error(busy, HttpStatusCode.ServiceUnavailable, "The server is busy with other media uploads; retry shortly.");
                busy.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(held.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
        }

        held.Should().HaveCount(AgentMediaService.MaxUploadsTotal)
            .And.OnlyContain(t => t.IsFaulted && ((AgentApiException)t.Exception!.InnerException!).StatusCode == 400);

        // The failed uploads gave their slots back.
        foreach (var (user, packageId, questionId) in new[] { (first, firstPackage.Id, firstQuestion), (third, thirdPackage.Id, thirdQuestion) })
        {
            using var client = await Client(factory, user.Id);
            using var form = Form();
            using var accepted = await client.PutAsync(Route(packageId, questionId), form);
            accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        }
        StoredFiles().Should().HaveCount(3);
    }

    /// <summary>A principal exactly as the token authentication handler builds it.</summary>
    private static async Task<ClaimsPrincipal> Agent(QuestionsHubAppFactory factory, string userId)
    {
        var raw = await TestData.CreateToken(factory, userId);
        using var scope = factory.Services.CreateScope();
        var validated = await scope.ServiceProvider.GetRequiredService<PersonalAccessTokenService>().Validate(raw);
        return PersonalAccessTokenAuthenticationHandler.CreatePrincipal(validated!);
    }

    /// <summary>The service call behind the endpoint, with a body reader under the test's control.</summary>
    private static async Task<ManageMediaUploadResponse> Direct(QuestionsHubAppFactory factory, ClaimsPrincipal agent,
        int packageId, int questionId, Func<CancellationToken, Task<AgentMediaUpload>> readUpload, CancellationToken ct = default)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AgentMediaService>()
            .Upload(agent, packageId, questionId, "handout", readUpload, ct);
    }
}
