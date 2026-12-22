using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Controllers.Api.Manage;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Mcp;
using QuestionsHub.Blazor.Infrastructure.Api;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

[Collection(IntegrationCollection.Name)]
public sealed class ManageResultsHttpTests(PostgresFixture database)
{
    [SkippableFact]
    public async Task ResultsRoutes_EnforceScopeAndAllowlist_AndReturnExpectedStatuses()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var other = await TestData.CreatePackage(factory, editor.Id);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await TestData.CreateToken(factory, editor.Id, packageIds: [package.Id]));
        var path = $"/api/v1/manage/packages/{package.Id}/results";

        using var outside = await client.GetAsync($"/api/v1/manage/packages/{other.Id}/results");
        outside.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var invalid = await client.PostAsJsonAsync(path, new { url = "invalid" });
        invalid.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var attached = await client.PostAsJsonAsync(path, new { url = "https://example.com/results" });
        attached.StatusCode.Should().Be(HttpStatusCode.Created);
        var source = (await attached.Content.ReadFromJsonAsync<ManageResultsSourceDto>())!;
        source.Platform.Should().Be("other");
        source.Warnings.Should().BeEmpty();
        var list = await client.GetFromJsonAsync<ManageResultsSourcesResponse>(path);
        list!.Sources.Should().ContainSingle();
        using var reload = await client.PostAsync($"{path}/{source.Id}/reload", null);
        reload.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await TestData.CreateToken(factory, editor.Id, TokenScope.Read));
        using var deniedAttach = await client.PostAsJsonAsync(path, new { url = "https://example.com/other" });
        using var deniedReload = await client.PostAsync($"{path}/{source.Id}/reload", null);
        using var deniedDelete = await client.DeleteAsync($"{path}/{source.Id}");
        deniedAttach.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        deniedReload.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        deniedDelete.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await TestData.CreateToken(factory, editor.Id));
        using var deleted = await client.DeleteAsync($"{path}/{source.Id}");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var missing = await client.DeleteAsync($"{path}/{source.Id}");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>The first JSON block of "Uploading results" in docs/API.md, as an agent reads it.</summary>
    private static string DocumentedExample()
    {
        var section = AgentApiReference.Text[AgentApiReference.Text.IndexOf("### Uploading results", StringComparison.Ordinal)..];
        var start = section.IndexOf("```json", StringComparison.Ordinal) + "```json".Length;
        return section[start..section.IndexOf("```", start, StringComparison.Ordinal)];
    }

    private static string Table(string title, string extra = "") =>
        $$"""{ "format": "qh-results/1", "title": "{{title}}", "teams": [{ "name": "Команда А", "points": 2 }]{{extra}} }""";

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<HttpClient> Client(QuestionsHubAppFactory factory, string userId, TokenScope scope = TokenScope.ReadWrite, int[]? packages = null)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await TestData.CreateToken(factory, userId, scope, packages));
        return client;
    }

    private static async Task<string> Error(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(status, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("error").GetString()!;
    }

    [SkippableFact]
    public async Task DocumentedExample_Uploads_WithoutSurprises_AndBlocksStructuralChanges()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id); // tours of 2 and 1 questions, like the example
        using var client = await Client(factory, editor.Id, packages: [package.Id]);
        var path = $"/api/v1/manage/packages/{package.Id}";

        using var uploaded = await client.PostAsync($"{path}/results/upload", Body(DocumentedExample()));

        uploaded.StatusCode.Should().Be(HttpStatusCode.Created, await uploaded.Content.ReadAsStringAsync());
        var source = (await uploaded.Content.ReadFromJsonAsync<ManageResultsSourceDto>())!;
        (source.Platform, source.TeamsCount, source.StatsMapped, source.LoadError).Should().Be(("upload", 3, true, null));
        source.Warnings.Should().Equal("У джерелі не вказано міста двох команд.");

        var read = JsonDocument.Parse(await client.GetStringAsync(path)).RootElement;
        read.GetProperty("hasResults").GetBoolean().Should().BeTrue();
        read.GetProperty("playedFrom").GetString().Should().Be("2004-01-17");
        var questionId = package.Tours[0].Questions[0].Id;
        using var structural = await client.PostAsync($"{path}/changesets",
            Body($$"""{ "dryRun": true, "operations": [{ "op": "deleteQuestion", "questionId": {{questionId}} }] }"""));
        (await Error(structural, HttpStatusCode.UnprocessableEntity)).Should().Contain("results");

        using var replaced = await client.PutAsync($"{path}/results/{source.Id}/upload", Body(Table("Інша назва")));
        replaced.StatusCode.Should().Be(HttpStatusCode.OK);
        (await replaced.Content.ReadFromJsonAsync<ManageResultsSourceDto>())!.Title.Should().Be("Інша назва");
        using var reloaded = await client.PostAsync($"{path}/results/{source.Id}/reload", null);
        (await reloaded.Content.ReadFromJsonAsync<ManageResultsSourceDto>())!.TeamsCount.Should().Be(1);
        using var deleted = await client.DeleteAsync($"{path}/results/{source.Id}");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var structuralAgain = await client.PostAsync($"{path}/changesets",
            Body($$"""{ "dryRun": true, "operations": [{ "op": "deleteQuestion", "questionId": {{questionId}} }] }"""));
        structuralAgain.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [SkippableFact]
    public async Task SimultaneousUploads_WithOneTitle_GiveOneSource()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        var path = $"/api/v1/manage/packages/{package.Id}/results";

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.PostAsync($"{path}/upload", Body(Table("Кубок")))));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity).Should().Be(7);
        (await client.GetFromJsonAsync<ManageResultsSourcesResponse>(path))!.Sources.Should().ContainSingle().Which.TeamsCount.Should().Be(1);
        foreach (var response in responses)
            response.Dispose();
    }

    [SkippableFact]
    public async Task Upload_Refusals_KeepTheErrorShape_AndStoreNothing()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var other = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id, packages: [package.Id]);
        using var reader = await Client(factory, editor.Id, TokenScope.Read);
        var path = $"/api/v1/manage/packages/{package.Id}/results";

        // Read as sent: nothing is dropped or merged on the way to the parser
        (string Json, HttpStatusCode Status, string Message)[] cases =
        [
            (Table("Кубок", ", \"captains\": []"), HttpStatusCode.UnprocessableEntity, "captains: unknown property*"),
            (Table("Кубок", ", \"title\": \"Кубок\""), HttpStatusCode.UnprocessableEntity, "title: is repeated"),
            (Table("Кубок", ", \"Notes\": []"), HttpStatusCode.UnprocessableEntity, "Notes: unknown property*"),
            ("null", HttpStatusCode.UnprocessableEntity, "results: must be a JSON object*"),
            ("[]", HttpStatusCode.UnprocessableEntity, "results: must be a JSON object*"),
            ("{ \"format\": ", HttpStatusCode.BadRequest, "Invalid request*"),
            ("", HttpStatusCode.BadRequest, "Invalid request*")
        ];
        foreach (var (json, status, message) in cases)
        {
            using var response = await client.PostAsync($"{path}/upload", Body(json));
            (await Error(response, status)).Should().Match(message);
        }

        using var outside = await client.PostAsync($"/api/v1/manage/packages/{other.Id}/results/upload", Body(Table("Кубок")));
        await Error(outside, HttpStatusCode.NotFound);
        using var denied = await reader.PostAsync($"{path}/upload", Body(Table("Кубок")));
        using var deniedReplace = await reader.PutAsync($"{path}/1/upload", Body(Table("Кубок")));
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        deniedReplace.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var missing = await client.PutAsync($"{path}/999999/upload", Body(Table("Кубок")));
        await Error(missing, HttpStatusCode.NotFound);

        (await client.GetFromJsonAsync<ManageResultsSourcesResponse>(path))!.Sources.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task UploadEndpoints_CapTheBody_LikeChangesets()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);

        // Kestrel enforces the limit (the in-memory test server doesn't); ApiErrorResponses turns it into a 413
        var limits = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.EndsWith("/upload", StringComparison.Ordinal) && e.RoutePattern.RawText.Contains("results"))
            .Select(e => e.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize)
            .ToList();

        limits.Should().HaveCount(2).And.OnlyContain(limit => limit == ApiErrorResponses.AgentMaxBodyBytes);
    }
}
