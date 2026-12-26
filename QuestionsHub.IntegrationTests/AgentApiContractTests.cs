using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using QuestionsHub.Blazor.Infrastructure.Import;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The refusals of the agent API to the byte, as clients in the field see them: over REST the status, the raw body, its type and
/// <c>Retry-After</c>; over MCP the whole text and <c>Retry-After</c>. Then what decides which refusal wins, what the write budget is
/// charged for, the log lines of the writes, and the shape of the tools. The expected values are raw HTTP and JSON: a change of
/// the code's types must not need a change of one.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class AgentApiContractTests(PostgresFixture database) : IDisposable
{
    private const string ReadOnlyByPolicy = "The token's scope does not allow this operation.";
    private const string ReadOnlyByService = "The token's scope does not allow changes (read-only token).";
    private const string PackageNotFound = "Package not found.";
    private const string SourceNotFound = "Results source not found.";
    private const string PackageBusy = "Another change is being applied to this package. Retry shortly.";
    private const string ReadsBusy = "The server is busy reading other packages. Retry shortly.";
    private const string EngineBusy = "The server is busy applying other changesets. Retry shortly.";

    private static readonly string NoVersion = new('0', 64);
    private readonly string _files = Path.Combine(Path.GetTempPath(), "qh-contract-" + Guid.NewGuid().ToString("N"));
    private readonly AgentLog _log = new();

    private string Handouts => Path.Combine(_files, "handouts");

    public void Dispose()
    {
        _log.Dispose();
        if (Directory.Exists(_files)) Directory.Delete(_files, true);
    }

    private QuestionsHubAppFactory Factory(int writePerMinute = 1000, int importPerHour = 1000, IInterceptor? interceptor = null)
    {
        database.SkipIfUnavailable();
        Directory.CreateDirectory(Handouts);
        var settings = new Dictionary<string, string?>
        {
            ["RateLimits:IpManagePerMinute"] = "10000",
            ["RateLimits:AgentReadPerMinute"] = "10000",
            ["RateLimits:AgentWritePerMinute"] = writePerMinute.ToString(CultureInfo.InvariantCulture),
            ["RateLimits:AgentImportPerHour"] = importPerHour.ToString(CultureInfo.InvariantCulture),
            ["SiteUrl"] = "https://contract.test"
        };
        return new(database, settings, services =>
        {
            services.AddSingleton<ILoggerProvider>(_log);
            services.PostConfigure<MediaUploadOptions>(o => o.UploadsPath = _files);
            if (interceptor != null)
                services.ConfigureDbContext<QuestionsHubDbContext>(options => options.AddInterceptors(interceptor));
            // Uploaded jobs stay queued: nothing here waits for an import
            foreach (var worker in services.Where(d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType == typeof(PackageImportBackgroundService)).ToArray())
                services.Remove(worker);
        });
    }

    private static async Task<HttpClient> Client(QuestionsHubAppFactory factory, string userId,
        TokenScope scope = TokenScope.ReadWrite, params int[] packages)
    {
        // Following redirects would buffer the body before sending it
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        client.Timeout = TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.Authorization = new("Bearer",
            await TestData.CreateToken(factory, userId, scope, packages.Length == 0 ? null : packages));
        return client;
    }

    // ---- REST ----

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, HttpContent? body = null) =>
        client.SendAsync(new HttpRequestMessage(method, "/api/v1/manage/" + path) { Content = body });

    private static Task<HttpResponseMessage> Get(HttpClient client, string path) => Send(client, HttpMethod.Get, path);
    private static Task<HttpResponseMessage> Delete(HttpClient client, string path) => Send(client, HttpMethod.Delete, path);
    private static Task<HttpResponseMessage> Post(HttpClient client, string path, string? json = null) => Send(client, HttpMethod.Post, path, Body(json));
    private static Task<HttpResponseMessage> Put(HttpClient client, string path, string json) => Send(client, HttpMethod.Put, path, Body(json));

    private static StringContent? Body(string? json) => json == null ? null : new StringContent(json, Encoding.UTF8, "application/json");

    /// <summary>A multipart body without a boundary: reading it is a 400, so any other answer came before the body.</summary>
    private static StringContent Unreadable() => new("broken", Encoding.UTF8, "multipart/form-data");

    private static MultipartFormDataContent Form(string fileName, byte[] bytes, params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", fileName } };
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value), name);
        return form;
    }

    private static byte[] Png() => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

    /// <summary>How the JSON of a controller's answer is written: camelCase, Ukrainian text and quotes not escaped.</summary>
    private static readonly JsonSerializerOptions ControllerJson =
        new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static Task Refused(Task<HttpResponseMessage> call, int status, string error, int? retryAfter = null) =>
        Answered(call, status, JsonSerializer.Serialize(new { error }, ControllerJson), "application/json; charset=utf-8", retryAfter);

    private static async Task Answered(Task<HttpResponseMessage> call, int status, string body, string contentType, int? retryAfter = null)
    {
        using var response = await call;
        var request = $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery}";
        (request, (int)response.StatusCode, await response.Content.ReadAsStringAsync()).Should().Be((request, status, body));
        response.Content.Headers.ContentType?.ToString().Should().Be(contentType, request);
        RetryAfter(response).Should().Be(retryAfter?.ToString(CultureInfo.InvariantCulture), request);
    }

    private static string? RetryAfter(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Retry-After", out var values) ? string.Join(",", values) : null;

    private static Task RefusedByPolicy(Task<HttpResponseMessage> call) =>
        Answered(call, 403, $$"""{"error":"{{ReadOnlyByPolicy}}"}""", "application/json");

    private static async Task Succeeds(Task<HttpResponseMessage> call, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var response = await call;
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync());
    }

    // ---- MCP ----

    private sealed record ToolAnswer(bool IsError, string Text, string? RetryAfter);

    /// <summary>The revision that current clients speak; its requests carry what older ones had agreed on in a handshake.</summary>
    private const string CurrentProtocol = "2026-07-28";

    /// <param name="protocol">Null for a client that names no revision: its answer starts before the tool runs.</param>
    private static async Task<JsonElement> Rpc(
        HttpClient client, string method, string parameters, Action<HttpResponseMessage>? inspect = null, string? protocol = CurrentProtocol)
    {
        var body = JsonNode.Parse(parameters)!;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (protocol != null)
        {
            request.Headers.Add("MCP-Protocol-Version", protocol);
            request.Headers.Add("Mcp-Method", method);
            if (body["name"] is { } name)
                request.Headers.Add("Mcp-Name", name.GetValue<string>());
            body["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = protocol,
                ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "contract", ["version"] = "1" },
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject()
            };
        }
        request.Content = Body($$"""{ "jsonrpc": "2.0", "id": 1, "method": "{{method}}", "params": {{body.ToJsonString()}} }""");
        using var response = await client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        inspect?.Invoke(response);
        var data = raw.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];
        return JsonDocument.Parse(data).RootElement.GetProperty("result").Clone();
    }

    private static async Task<ToolAnswer> Tool(HttpClient client, string tool, string arguments, string? protocol = CurrentProtocol)
    {
        string? retryAfter = null;
        var result = await Rpc(client, "tools/call", $$"""{ "name": "{{tool}}", "arguments": {{arguments}} }""", r => retryAfter = RetryAfter(r), protocol);
        return new(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(),
            result.GetProperty("content").EnumerateArray().Single().GetProperty("text").GetString()!, retryAfter);
    }

    private static async Task ToolRefused(
        HttpClient client, string tool, string arguments, string error, int? retryAfter = null, string? protocol = CurrentProtocol) =>
        (tool, await Tool(client, tool, arguments, protocol)).Should().Be((tool, new ToolAnswer(true,
            $"An error occurred invoking '{tool}': {error}", retryAfter?.ToString(CultureInfo.InvariantCulture))));

    private static async Task ToolSucceeds(HttpClient client, string tool, string arguments)
    {
        var answer = await Tool(client, tool, arguments);
        answer.IsError.Should().BeFalse(answer.Text);
    }

    // ---- Data ----

    private static async Task<T> Query<T>(QuestionsHubAppFactory factory, Func<QuestionsHubDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>());
    }

    private static Task<string> Version(QuestionsHubAppFactory factory, int packageId) => Query(factory, async db =>
        PackageGraph.Fingerprint(await db.Packages.AsNoTracking().WithEditableGraph().FirstAsync(p => p.Id == packageId)));

    /// <summary>A theme with one question and no title: two publish warnings.</summary>
    private static Task<int> CreateIncomplete(QuestionsHubAppFactory factory, string ownerId) => Query(factory, async db =>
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

    private static Task SeedUnfinishedImports(QuestionsHubAppFactory factory, string ownerId, int count) => Query(factory, async db =>
    {
        for (var i = 0; i < count; i++)
        {
            db.PackageImportJobs.Add(new PackageImportJob
            {
                Id = Guid.NewGuid(), OwnerId = ownerId, InputFileName = "seed.qhub", InputFilePath = "unused",
                CreatedAt = DateTime.UtcNow, Status = ImportJobStatus.Queued
            });
        }
        return await db.SaveChangesAsync();
    });

    private static string Table(string title, string extra = "") =>
        $$"""{ "format": "qh-results/1", "title": "{{title}}", "teams": [{ "name": "Команда А", "points": 2 }]{{extra}} }""";

    private static string Describe(string text) => $$"""[ { "op": "updatePackage", "set": { "description": "{{text}}" } } ]""";

    private static string Apply(string operations, Guid? requestId = null, string? expectedVersion = null) =>
        $$"""{ "requestId": "{{requestId ?? Guid.NewGuid()}}", "expectedVersion": {{(expectedVersion == null ? "null" : $"\"{expectedVersion}\"")}}, "operations": {{operations}} }""";

    // ---- Which refusal wins ----

    [SkippableFact]
    public async Task TheScope_IsCheckedFirst_AndCostsNoBudget()
    {
        await using var factory = Factory(writePerMinute: 1, importPerHour: 1);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var other = await TestBrowser.CreateUser(factory, "Editor");
        var own = await TestData.CreatePackage(factory, editor.Id);
        var foreign = await TestData.CreatePackage(factory, other.Id, PackageStatus.Archived);
        using var reader = await Client(factory, editor.Id, TokenScope.Read);
        var package = $"packages/{foreign.Id}";
        const string broken = "[";

        // Everything else is wrong too: the package is someone else's and archived, the body is broken
        await RefusedByPolicy(Post(reader, $"{package}/changesets", broken));
        await RefusedByPolicy(Post(reader, $"{package}/publish", broken));
        await RefusedByPolicy(Delete(reader, $"{package}?expectedVersion=stale"));
        await RefusedByPolicy(Post(reader, $"{package}/results", broken));
        await RefusedByPolicy(Post(reader, $"{package}/results/upload", broken));
        await RefusedByPolicy(Put(reader, $"{package}/results/1/upload", broken));
        await RefusedByPolicy(Post(reader, $"{package}/results/1/reload"));
        await RefusedByPolicy(Delete(reader, $"{package}/results/1"));

        // These two check the scope themselves, in their own words, before they read the body
        await Refused(Send(reader, HttpMethod.Put, $"{package}/questions/1/media/handout", Unreadable()), 403, ReadOnlyByService);
        await Refused(Send(reader, HttpMethod.Put, $"{package}/questions/1/media/picture", Unreadable()), 400,
            "The media target must be 'handout' (Роздатка) or 'comment' (Ілюстрація до коментаря).");
        await Refused(Send(reader, HttpMethod.Post, "imports", Unreadable()), 403, ReadOnlyByService);
        using (var restrictedReader = await Client(factory, editor.Id, TokenScope.Read, own.Id))
            await Refused(Send(restrictedReader, HttpMethod.Post, "imports", Unreadable()), 403, "Imports need a token that is not limited to specific packages.");

        var id = $"\"packageId\": {foreign.Id}";
        foreach (var (tool, arguments) in new[]
                 {
                     ("apply_changeset", $$"""{ {{id}}, "operations": [], "requestId": "not a uuid", "dryRun": false }"""),
                     ("publish_package", $$"""{ {{id}}, "notify": true, "expectedVersion": "stale" }"""),
                     ("delete_package", $$"""{ {{id}}, "expectedVersion": "stale" }"""),
                     ("attach_results_source", $$"""{ {{id}}, "url": "invalid" }"""),
                     ("upload_results", $$"""{ {{id}}, "results": {} }"""),
                     ("replace_uploaded_results", $$"""{ {{id}}, "sourceId": 1, "results": {} }"""),
                     ("reload_results_source", $$"""{ {{id}}, "sourceId": 1 }"""),
                     ("delete_results_source", $$"""{ {{id}}, "sourceId": 1 }""")
                 })
            await ToolRefused(reader, tool, arguments, ReadOnlyByService);

        // The import budget is the user's: the refused uploads took nothing from it
        using var writer = await Client(factory, editor.Id);
        await Succeeds(Send(writer, HttpMethod.Post, "imports", Form("a.qhub", [1], ("gameType", "www"))), HttpStatusCode.Accepted);
    }

    [SkippableFact]
    public async Task OutsideTheRights_EverythingIsNotFound()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var other = await TestBrowser.CreateUser(factory, "Editor");
        var own = await TestData.CreatePackage(factory, editor.Id);
        var sibling = await TestData.CreatePackage(factory, editor.Id);
        var foreign = await TestData.CreatePackage(factory, other.Id, PackageStatus.Published);
        using var writer = await Client(factory, editor.Id);
        using var restricted = await Client(factory, editor.Id, TokenScope.ReadWrite, own.Id);

        foreach (var (client, packageId) in new[] { (writer, foreign.Id), (writer, int.MaxValue), (restricted, sibling.Id) })
        {
            var package = $"packages/{packageId}";
            await Refused(Get(client, package), 404, PackageNotFound);
            await Refused(Get(client, $"{package}/export"), 404, PackageNotFound);
            await Refused(Get(client, $"{package}/changesets"), 404, PackageNotFound);
            await Refused(Get(client, $"{package}/changesets/1"), 404, PackageNotFound);
            await Refused(Post(client, $"{package}/changesets", Apply(Describe("x"), expectedVersion: NoVersion)), 404, PackageNotFound);
            await Refused(Post(client, $"{package}/publish", $$"""{ "notify": false, "expectedVersion": "{{NoVersion}}" }"""), 404, PackageNotFound);
            await Refused(Delete(client, $"{package}?expectedVersion={NoVersion}"), 404, PackageNotFound);
            await Refused(Get(client, $"{package}/results"), 404, PackageNotFound);
            await Refused(Post(client, $"{package}/results", """{ "url": "invalid" }"""), 404, PackageNotFound);
            await Refused(Post(client, $"{package}/results/upload", "{}"), 404, PackageNotFound);
            await Refused(Put(client, $"{package}/results/1/upload", "{}"), 404, PackageNotFound);
            await Refused(Post(client, $"{package}/results/1/reload"), 404, PackageNotFound);
            await Refused(Delete(client, $"{package}/results/1"), 404, PackageNotFound);
            await Refused(Send(client, HttpMethod.Put, $"{package}/questions/{own.Tours[0].Questions[0].Id}/media/handout", Unreadable()), 404, PackageNotFound);

            var id = $"\"packageId\": {packageId}";
            await ToolRefused(client, "get_package", $$"""{ {{id}} }""", PackageNotFound);
            await ToolRefused(client, "list_changesets", $$"""{ {{id}} }""", PackageNotFound);
            await ToolRefused(client, "get_changeset", $$"""{ {{id}}, "changesetId": 1 }""", PackageNotFound);
            await ToolRefused(client, "apply_changeset", $$"""{ {{id}}, "operations": {{Describe("x")}}, "expectedVersion": "stale" }""", PackageNotFound);
            await ToolRefused(client, "publish_package", $$"""{ {{id}}, "notify": false, "expectedVersion": "stale" }""", PackageNotFound);
            await ToolRefused(client, "delete_package", $$"""{ {{id}}, "expectedVersion": "stale" }""", PackageNotFound);
            await ToolRefused(client, "list_results_sources", $$"""{ {{id}} }""", PackageNotFound);
            await ToolRefused(client, "attach_results_source", $$"""{ {{id}}, "url": "invalid" }""", PackageNotFound);
            await ToolRefused(client, "upload_results", $$"""{ {{id}}, "results": {} }""", PackageNotFound);
            await ToolRefused(client, "replace_uploaded_results", $$"""{ {{id}}, "sourceId": 1, "results": {} }""", PackageNotFound);
            await ToolRefused(client, "reload_results_source", $$"""{ {{id}}, "sourceId": 1 }""", PackageNotFound);
            await ToolRefused(client, "delete_results_source", $$"""{ {{id}}, "sourceId": 1 }""", PackageNotFound);
        }
    }

    // ---- The refusals of each operation ----

    [SkippableFact]
    public async Task Reads()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id, TokenScope.Read);
        const string status = "Invalid 'status'. Allowed: draft, published, archived.";

        await Refused(Get(client, "packages?status=deleted"), 400, status);
        await Refused(Get(client, "authors?search=%20"), 400, "Query parameter 'search' is required.");
        await Refused(Get(client, "tags"), 400, "Query parameter 'search' is required.");
        await Refused(Get(client, $"packages/{package.Id}/changesets/999999"), 404, "Changeset not found.");

        await ToolRefused(client, "list_packages", """{ "status": "deleted" }""", status);
        await ToolRefused(client, "search_authors", """{ "search": " " }""", "'search' is required.");
        await ToolRefused(client, "search_tags", """{ "search": "" }""", "'search' is required.");
        await ToolRefused(client, "get_changeset", $$"""{ "packageId": {{package.Id}}, "changesetId": 999999 }""", "Changeset not found.");
    }

    [SkippableFact]
    public async Task Changesets()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        var path = $"packages/{package.Id}/changesets";
        var questionId = package.Tours[0].Questions[0].Id;
        var used = Guid.NewGuid();
        await Succeeds(Post(client, path, Apply(Describe("Опис"), used)));

        const string needsRequestId = "'requestId' is required to apply a changeset: generate a UUID and reuse it if you retry the same request.";
        const string longSummary = "'summary' is longer than 500 characters.";
        const string noOperations = "'operations' must contain at least one operation.";
        const string stale = "The package changed since 'expectedVersion'. Re-read it (GET /api/v1/manage/packages/{id}) and rebuild the changeset.";
        const string reused = "This 'requestId' was already used for a different changeset. Generate a new one for a new request.";
        var summary = new string('я', 501);
        var secondInvalid = $$"""[ {{Describe("ок")[1..^1]}}, { "op": "updateQuestion", "questionId": {{questionId}}, "set": { "text": null } } ]""";
        const string secondError = "'text' cannot be null (use \"\" to empty it).";
        const string unparsable = """[ { "op": "updatePackage", "set": { "title": "Т" }, "set": {} } ]""";
        const string parserError = "Duplicate property 'set'.";

        // The request, then the operations, then the state of the package
        await Refused(Post(client, path, $$"""{ "summary": "{{summary}}", "operations": [] }"""), 400, longSummary);
        await Refused(Post(client, path, """{ "operations": [] }"""), 400, needsRequestId);
        await Refused(Post(client, path, Apply("[]", expectedVersion: NoVersion)), 400, noOperations);
        await Refused(Post(client, path, Apply(secondInvalid, used, NoVersion)), 409, reused);
        await Refused(Post(client, path, Apply(secondInvalid, expectedVersion: NoVersion)), 409, stale);
        await Answered(Post(client, path, Apply(unparsable, expectedVersion: NoVersion)), 422,
            $$"""{"error":"{{parserError}}","operationIndex":0}""", "application/json; charset=utf-8");
        await Answered(Post(client, path, Apply(secondInvalid)), 422,
            """{"error":"'text' cannot be null (use \"\" to empty it).","operationIndex":1}""", "application/json; charset=utf-8");

        // The model binding names the type of the body: moving or renaming that record changes the answer
        const string notABody = "The JSON value could not be converted to QuestionsHub.Blazor.Controllers.Api.Manage.ChangesetRequestBody. Path: $ | LineNumber: 0 | BytePositionInLine: 1.";
        await Answered(Post(client, path, "[]"), 400, JsonSerializer.Serialize(new
        {
            error = $"Invalid request — $: {notABody}; body: The body field is required.",
            details = new Dictionary<string, string[]> { ["$"] = [notABody], ["body"] = ["The body field is required."] }
        }, ControllerJson), "application/json; charset=utf-8");

        string Tool(string operations, string extra = "") => $$"""{ "packageId": {{package.Id}}, "operations": {{operations}}{{extra}} }""";
        await ToolRefused(client, "apply_changeset", Tool("[]", ", \"requestId\": \"7\", \"dryRun\": false"), "'requestId' must be a UUID.");
        await ToolRefused(client, "apply_changeset", Tool("[]", $", \"summary\": \"{summary}\""), longSummary);
        await ToolRefused(client, "apply_changeset", Tool("[]", ", \"dryRun\": false"), needsRequestId);
        await ToolRefused(client, "apply_changeset", Tool("[]"), noOperations);
        await ToolRefused(client, "apply_changeset", Tool(secondInvalid, $", \"requestId\": \"{used}\", \"dryRun\": false"), reused);
        await ToolRefused(client, "apply_changeset", Tool(secondInvalid, $", \"expectedVersion\": \"{NoVersion}\""), stale);
        await ToolRefused(client, "apply_changeset", Tool(unparsable), $"Operation 0: {parserError}");
        await ToolRefused(client, "apply_changeset", Tool(secondInvalid), $"Operation 1: {secondError}");
    }

    /// <summary>
    /// A body without a value: empty, or <c>null</c> where the body is a record. The model binding reports it for a record twice,
    /// under "" and under the parameter's name, and both stand under <c>body</c>.
    /// </summary>
    [SkippableFact]
    public async Task ABodyWithoutAValue_IsRefusedByEveryEndpointThatTakesJson()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        const string json = "application/json; charset=utf-8";

        foreach (var path in new[] { "changesets", "results" })
        foreach (var body in new[] { "", "null" })
        {
            await Answered(Post(client, $"packages/{package.Id}/{path}", body), 400,
                """{"error":"Invalid request — body: A non-empty request body is required.","details":{"body":["A non-empty request body is required.","The body field is required."]}}""", json);
        }

        const string once =
            """{"error":"Invalid request — body: A non-empty request body is required.","details":{"body":["A non-empty request body is required."]}}""";
        await Answered(Post(client, $"packages/{package.Id}/publish", ""), 400, once, json);
        await Answered(Post(client, $"packages/{package.Id}/results/upload", ""), 400, once, json);
        await Answered(Put(client, $"packages/{package.Id}/results/1/upload", ""), 400, once, json);
    }

    [SkippableFact]
    public async Task Publishing()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        var archived = await TestData.CreatePackage(factory, editor.Id, PackageStatus.Archived);
        var incomplete = await CreateIncomplete(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        const string isArchived = "Only drafts can be published through the API; this package is archived — ask its owner to publish it in the editor.";
        const string stale = "The package changed since 'expectedVersion'; nothing was published. Re-read it (GET /api/v1/manage/packages/{id}) and make sure it is still ready.";
        const string hasWarnings = "The package has publish warnings; nothing was published. Show them to the user and repeat the call with ignoreWarnings: true only if they agree.";

        // The body comes before the package
        foreach (var (body, reason) in new[]
                 {
                     ("[]", "the body must be a JSON object"),
                     ("{}", "'notify' is required: true posts to the site's Telegram channel, false publishes silently"),
                     ("""{ "notify": 1 }""", "'notify' must be true or false"),
                     ("""{ "notify": false, "notify": false }""", "'notify' is given twice"),
                     ("""{ "notify": false, "ignoreWarnings": "yes" }""", "'ignoreWarnings' must be true or false"),
                     ("""{ "notify": false, "expectedVersion": 5 }""", "'expectedVersion' must be a string"),
                     ("""{ "notify": false, "force": true }""", "unknown property 'force' (allowed: notify, expectedVersion, ignoreWarnings)")
                 })
            await Refused(Post(client, "packages/2147483647/publish", body), 400, $"Invalid request — {reason}.");
        await Refused(Post(client, $"packages/{archived.Id}/publish", """{ "notify": false, "expectedVersion": "stale" }"""), 409, isArchived);
        await Refused(Post(client, $"packages/{draft.Id}/publish", """{ "notify": false, "expectedVersion": "" }"""), 409, stale);
        await Refused(Post(client, $"packages/{incomplete}/publish", """{ "notify": false, "expectedVersion": "stale" }"""), 409, stale);
        await Answered(Post(client, $"packages/{incomplete}/publish", """{ "notify": false }"""), 422,
            $$"""{"error":"{{hasWarnings}}","warnings":["Тема 1 не має назви","Тема 1: 1 запитань замість 5"]}""", "application/json; charset=utf-8");

        await ToolRefused(client, "publish_package", $$"""{ "packageId": {{archived.Id}}, "notify": false }""", isArchived);
        await ToolRefused(client, "publish_package", $$"""{ "packageId": {{draft.Id}}, "notify": false, "expectedVersion": "stale" }""", stale);
        await ToolRefused(client, "publish_package", $$"""{ "packageId": {{incomplete}}, "notify": false }""",
            hasWarnings + "\nWarnings:\n- Тема 1 не має назви\n- Тема 1: 1 запитань замість 5");
    }

    [SkippableFact]
    public async Task Deleting()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id);
        var published = await TestData.CreatePackage(factory, editor.Id, PackageStatus.Published);
        using var client = await Client(factory, editor.Id);
        const string notADraft = "Only drafts can be deleted through the API; this package is published — ask its owner to delete it in the editor.";
        const string stale = "The package changed since 'expectedVersion'. Re-read it (GET /api/v1/manage/packages/{id}) and make sure it is still the draft to delete.";

        await Refused(Delete(client, $"packages/{published.Id}?expectedVersion=stale"), 409, notADraft);
        await Refused(Delete(client, $"packages/{draft.Id}?expectedVersion="), 409, stale);
        await ToolRefused(client, "delete_package", $$"""{ "packageId": {{published.Id}}, "expectedVersion": "stale" }""", notADraft);
        await ToolRefused(client, "delete_package", $$"""{ "packageId": {{draft.Id}}, "expectedVersion": "" }""", stale);
    }

    [SkippableFact]
    public async Task Results()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var shvager = await CreateIncomplete(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        var path = $"packages/{package.Id}/results";
        await Succeeds(Post(client, path, """{ "url": "https://example.com/results" }"""), HttpStatusCode.Created);
        await Succeeds(Post(client, $"{path}/upload", Table("Кубок")), HttpStatusCode.Created);
        var (linkId, uploadId) = await Query(factory, async db => (
            await db.ResultsSources.Where(s => s.PackageId == package.Id && s.Platform == ResultsPlatform.Other).Select(s => s.Id).SingleAsync(),
            await db.ResultsSources.Where(s => s.PackageId == package.Id && s.Platform == ResultsPlatform.Upload).Select(s => s.Id).SingleAsync()));
        var invalidLink = await ErrorOf(Post(client, path, """{ "url": "invalid" }"""), 422);
        var notLoadable = await ErrorOf(Post(client, $"{path}/{linkId}/reload"), 422);
        const string sameTitle = "Результати з такою назвою вже завантажено — замініть їх.";

        await Refused(Post(client, path, "{}"), 422, "Посилання не може бути порожнім.");
        await Refused(Post(client, $"{path}/upload", Table("Кубок")), 422, sameTitle);
        await Refused(Put(client, $"{path}/{linkId}/upload", Table("Кубок", ", \"captains\": []")), 404, SourceNotFound);
        await Refused(Post(client, $"{path}/999999/reload"), 404, SourceNotFound);
        await Refused(Delete(client, $"{path}/999999"), 404, SourceNotFound);
        await Refused(Delete(client, $"packages/{shvager}/results/{uploadId}"), 404, SourceNotFound);

        var id = $"\"packageId\": {package.Id}";
        await ToolRefused(client, "attach_results_source", $$"""{ {{id}}, "url": "invalid" }""", invalidLink);
        await ToolRefused(client, "upload_results", $$"""{ {{id}}, "results": {{Table("Кубок")}} }""", sameTitle);
        await ToolRefused(client, "replace_uploaded_results", $$"""{ {{id}}, "sourceId": {{linkId}}, "results": {} }""", SourceNotFound);
        await ToolRefused(client, "reload_results_source", $$"""{ {{id}}, "sourceId": {{linkId}} }""", notLoadable);
        await ToolRefused(client, "reload_results_source", $$"""{ {{id}}, "sourceId": 999999 }""", SourceNotFound);
        await ToolRefused(client, "delete_results_source", $$"""{ {{id}}, "sourceId": 999999 }""", SourceNotFound);

        // The parser's own refusals, for the upload and its replacement
        foreach (var (call, tool, extra) in new (Func<string, Task<HttpResponseMessage>>, string, string)[]
                 {
                     (json => Post(client, $"{path}/upload", json), "upload_results", ""),
                     (json => Put(client, $"{path}/{uploadId}/upload", json), "replace_uploaded_results", $", \"sourceId\": {uploadId}")
                 })
        {
            var unknown = Table("Інша", ", \"captains\": []");
            var error = await ErrorOf(call(unknown), 422);
            error.Should().StartWith("captains: unknown property");
            await Refused(call(unknown), 422, error);
            await ToolRefused(client, tool, $$"""{ {{id}}{{extra}}, "results": {{unknown}} }""", error);
        }
    }

    private static async Task<string> ErrorOf(Task<HttpResponseMessage> call, int status)
    {
        using var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).Should().Be(status, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("error").GetString()!;
    }

    [SkippableFact]
    public async Task Imports()
    {
        await using var factory = Factory(importPerHour: 9);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        using var restricted = await Client(factory, editor.Id, TokenScope.ReadWrite, package.Id);
        const string restrictedToken = "Imports need a token that is not limited to specific packages.";
        const string malformed = "Malformed multipart form.";
        const string shape = "Provide exactly one file and one gameType field.";
        Task<HttpResponseMessage> Import(HttpContent body) => Send(client, HttpMethod.Post, "imports", body);

        await Refused(Get(restricted, "imports"), 403, restrictedToken);
        await Refused(Get(restricted, $"imports/{Guid.NewGuid()}"), 403, restrictedToken);
        await Refused(Send(restricted, HttpMethod.Post, "imports", Unreadable()), 403, restrictedToken);
        await Refused(Get(client, $"imports/{Guid.NewGuid()}"), 404, "Import not found.");
        await ToolRefused(restricted, "list_imports", "{}", restrictedToken);
        await ToolRefused(restricted, "get_import", $$"""{ "jobId": "{{Guid.NewGuid()}}" }""", restrictedToken);
        await ToolRefused(client, "get_import", $$"""{ "jobId": "{{Guid.NewGuid()}}" }""", "Import not found.");
        await ToolRefused(restricted, "get_import", """{ "jobId": "7" }""", "'jobId' must be a UUID.");

        // Too many unfinished jobs: before the budget and the body
        await SeedUnfinishedImports(factory, editor.Id, 3);
        await Refused(Import(Unreadable()), 429, "Too many unfinished imports. Please retry later.", retryAfter: 60);
        await Query(factory, db => db.PackageImportJobs.Where(j => j.OwnerId == editor.Id).ExecuteDeleteAsync());

        // Nine admitted uploads, refused by their body: each has used the budget
        await Refused(Import(Body("{}")!), 400, "Expected multipart/form-data.");
        await Refused(Import(Unreadable()), 400, malformed);
        await Refused(Import(Form("a.qhub", [1])), 400, shape);
        await Refused(Import(Form("a.qhub", [1], ("gameType", "chess"))), 400, "gameType must be www or shvager.");
        await Refused(Import(Form("a.txt", [1], ("gameType", "www"))), 422, "Непідтримуваний формат файлу. Дозволені: .docx, .qhub");
        await Refused(Import(Form("a.qhub", [], ("gameType", "www"))), 422, "Файл порожній");
        await Refused(Import(Form("a.qhub", new byte[50 * 1024 * 1024 + 1], ("gameType", "www"))), 422, "Файл занадто великий. Максимальний розмір: 50 МБ");
        await Refused(Import(Form("a.qhub", new byte[55 * 1024 * 1024 + 1], ("gameType", "www"))), 413, "Request body is too large.");
        factory.Services.GetRequiredService<IOptions<PackageImportOptions>>().Value.AgentUploadTimeout = TimeSpan.FromMilliseconds(200);
        await Refused(Import(new SlowForm()), 408, "The upload took too long.");
        await Refused(Import(Unreadable()), 429, "Import rate limit exceeded. Please retry later.", retryAfter: 3600);
    }

    [SkippableFact]
    public async Task MediaUploads()
    {
        var checkedQuestion = new AfterQuestionCheck();
        await using var factory = Factory(interceptor: checkedQuestion);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var sibling = await TestData.CreatePackage(factory, editor.Id);
        using var client = await Client(factory, editor.Id);
        var questionId = package.Tours[0].Questions[0].Id;
        const string shape = "Provide exactly one file part named 'file', and optionally one 'expectedVersion' and one 'summary' field.";
        Task<HttpResponseMessage> Upload(HttpContent body, int? question = null) =>
            Send(client, HttpMethod.Put, $"packages/{package.Id}/questions/{question ?? questionId}/media/handout", body);

        await Refused(Upload(Unreadable(), sibling.Tours[0].Questions[0].Id), 404, "Question not found in this package.");
        await Refused(Upload(Body("{}")!), 400, "Expected multipart/form-data.");
        await Refused(Upload(Unreadable()), 400, "Malformed multipart form.");
        await Refused(Upload(Form("a.png", Png(), ("gameType", "www"))), 400, shape);
        await Refused(Upload(new MultipartFormDataContent { { new StringContent("v"), "expectedVersion" } }), 400, shape);
        await Refused(Upload(Form("a.png", Png(), ("summary", new string('я', 5000)))), 400,
            "The 'expectedVersion' and 'summary' fields are limited to 4096 characters.");
        await Refused(Upload(Form("a.png", Png(), ("summary", new string('я', 501)))), 400, "'summary' is longer than 500 characters.");
        await Refused(Upload(Form("a.png", new byte[55 * 1024 * 1024 + 1])), 413, "Request body is too large.");
        await Refused(Upload(Form("a.png", [])), 422, "Файл порожній");
        await Refused(Upload(Form("a.png", [1, 2, 3])), 422, "Вміст файлу не відповідає його розширенню (.png).");
        await Refused(Upload(Form("a.png", Png(), ("expectedVersion", NoVersion))), 409,
            "The package changed since 'expectedVersion'. Re-read it (GET /api/v1/manage/packages/{id}) and rebuild the changeset.");

        var options = factory.Services.GetRequiredService<IOptions<PackageImportOptions>>().Value;
        var previous = options.AgentUploadTimeout;
        options.AgentUploadTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            await Refused(Upload(new SlowForm()), 408, "The upload took too long.");
        }
        finally
        {
            options.AgentUploadTimeout = previous;
        }

        // The question is deleted between the check and the changeset: the changeset's own refusal, with its index
        var lost = package.Tours[0].Questions[1].Id;
        checkedQuestion.Action = async () =>
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""DELETE FROM "Questions" WHERE "Id" = @id""", connection);
            command.Parameters.AddWithValue("id", lost);
            (await command.ExecuteNonQueryAsync()).Should().Be(1);
        };
        await Answered(Upload(Form("a.png", Png()), lost), 422,
            $$"""{"error":"Question {{lost}} not found in this package.","operationIndex":0}""", "application/json; charset=utf-8");
        checkedQuestion.Fired.Should().Be(1);
        Directory.GetFiles(Handouts).Should().BeEmpty("a refused upload leaves no file");

        // The file cannot be written: its folder goes after the service has checked it
        checkedQuestion.Action = () =>
        {
            Directory.Delete(Handouts);
            return Task.CompletedTask;
        };
        checkedQuestion.Fired = 0;
        await Refused(Upload(Form("a.png", Png())), 500, "The file could not be saved. Retry later.");
    }

    // ---- The budget ----

    /// <summary>For each kind of write: refusals that are free, then one call — refused too — that takes the only permit.</summary>
    [SkippableFact]
    public async Task TheWriteBudget_IsChargedAtTheSameMoment_AndRefusesInTheSameWords()
    {
        await using var factory = Factory(writePerMinute: 1);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var archived = await TestData.CreatePackage(factory, editor.Id, PackageStatus.Archived);
        await Query(factory, async db =>
        {
            db.ResultsSources.Add(new ResultsSource { PackageId = package.Id, Url = "https://example.com/results", CreatedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        var sourceId = await Query(factory, db => db.ResultsSources.Where(s => s.PackageId == package.Id).Select(s => s.Id).SingleAsync());
        const string write = "Write rate limit exceeded. Please retry later.";
        const string results = "Results rate limit exceeded. Please retry later.";
        const string changeset = "Changeset rate limit exceeded. Please retry later.";
        const string minute = " (retry in a minute)";
        var id = $"\"packageId\": {package.Id}";
        var missing = "\"packageId\": 2147483647";
        var user = 0;

        // A budget is a token's: every case has its own; a user may have ten of them
        async Task<HttpClient> Fresh()
        {
            if (++user % 9 != 0)
                return await Client(factory, editor.Id);
            await Query(factory, db => db.PersonalAccessTokens.Where(t => t.UserId == editor.Id)
                .ExecuteUpdateAsync(t => t.SetProperty(x => x.RevokedAt, DateTime.UtcNow)));
            return await Client(factory, editor.Id);
        }

        // Changesets: a request that isn't one is free; a package that isn't there is not
        using (var client = await Fresh())
        {
            var path = $"packages/{package.Id}/changesets";
            await Refused(Post(client, path, """{ "operations": [] }"""), 400,
                "'requestId' is required to apply a changeset: generate a UUID and reuse it if you retry the same request.");
            await Answered(Post(client, path, Apply("[ 1 ]")), 422, """{"error":"Each operation must be a JSON object.","operationIndex":0}""", "application/json; charset=utf-8");
            await Refused(Post(client, "packages/2147483647/changesets", Apply(Describe("x"))), 404, PackageNotFound);
            await Refused(Post(client, path, Apply(Describe("x"))), 429, changeset, retryAfter: 60);
            await ToolRefused(client, "apply_changeset", $$"""{ {{missing}}, "operations": {{Describe("x")}} }""", changeset + minute);
            // The one budget of the token, in the words of each operation
            await Refused(Post(client, $"packages/{package.Id}/publish", """{ "notify": false }"""), 429, write, retryAfter: 60);
            await Refused(Delete(client, $"packages/{package.Id}"), 429, write, retryAfter: 60);
            await Refused(Post(client, $"packages/{package.Id}/results", """{ "url": "invalid" }"""), 429, results, retryAfter: 60);
            await Refused(Send(client, HttpMethod.Put, $"packages/{package.Id}/questions/{package.Tours[0].Questions[0].Id}/media/handout", Unreadable()),
                429, write, retryAfter: 60);
        }

        // Publishing and deleting: from the first look at the package on
        using (var client = await Fresh())
        {
            await Refused(Post(client, $"packages/{archived.Id}/publish", "{}"), 400,
                "Invalid request — 'notify' is required: true posts to the site's Telegram channel, false publishes silently.");
            await Refused(Post(client, "packages/2147483647/publish", """{ "notify": false }"""), 404, PackageNotFound);
            await Refused(Post(client, "packages/2147483647/publish", """{ "notify": false }"""), 429, write, retryAfter: 60);
            await ToolRefused(client, "publish_package", $$"""{ {{missing}}, "notify": false }""", write + minute);
        }
        using (var client = await Fresh())
        {
            await Refused(Delete(client, "packages/2147483647"), 404, PackageNotFound);
            await Refused(Delete(client, "packages/2147483647"), 429, write, retryAfter: 60);
            await ToolRefused(client, "delete_package", $$"""{ {{missing}} }""", write + minute);
        }

        // Results: only once the package and the source are found; over MCP the header says when to retry, if it can still be set
        foreach (var (free, charged) in new (Func<HttpClient, Task>, Func<HttpClient, Task>)[]
                 {
                     (c => Refused(Post(c, "packages/2147483647/results", "{}"), 404, PackageNotFound),
                         async c => await ErrorOf(Post(c, $"packages/{package.Id}/results", "{}"), 422)),
                     (c => Refused(Post(c, $"packages/{package.Id}/results/999999/reload"), 404, SourceNotFound),
                         async c => await ErrorOf(Post(c, $"packages/{package.Id}/results/{sourceId}/reload"), 422)),
                     (c => Refused(Put(c, $"packages/{package.Id}/results/{sourceId}/upload", "{}"), 404, SourceNotFound),
                         async c => await ErrorOf(Post(c, $"packages/{package.Id}/results/upload", "{}"), 422))
                 })
        {
            using var client = await Fresh();
            await free(client);
            await charged(client);
            await Refused(Post(client, $"packages/{package.Id}/results", "{}"), 429, results, retryAfter: 60);
            await Refused(Post(client, $"packages/{package.Id}/results/upload", "{}"), 429, results, retryAfter: 60);
            await Refused(Post(client, $"packages/{package.Id}/results/{sourceId}/reload"), 429, results, retryAfter: 60);
            await Refused(Delete(client, $"packages/{package.Id}/results/{sourceId}"), 429, results, retryAfter: 60);
            await Refused(Delete(client, $"packages/{package.Id}/results/999999"), 404, SourceNotFound);
            await ToolRefused(client, "attach_results_source", $$"""{ {{id}}, "url": "invalid" }""", results, retryAfter: 60);
            await ToolRefused(client, "upload_results", $$"""{ {{id}}, "results": {} }""", results, retryAfter: 60);
            await ToolRefused(client, "reload_results_source", $$"""{ {{id}}, "sourceId": {{sourceId}} }""", results, retryAfter: 60);
            await ToolRefused(client, "delete_results_source", $$"""{ {{id}}, "sourceId": {{sourceId}} }""", results, retryAfter: 60);
            await ToolRefused(client, "delete_results_source", $$"""{ {{id}}, "sourceId": {{sourceId}} }""", results, protocol: null);
            await ToolRefused(client, "delete_results_source", $$"""{ {{id}}, "sourceId": 999999 }""", SourceNotFound);
            await ToolSucceeds(client, "list_results_sources", $$"""{ {{id}} }""");
        }

        // A media upload: once admitted, before its body; its changeset charges nothing more
        using (var client = await Fresh())
        {
            var path = $"packages/{package.Id}/questions/{package.Tours[0].Questions[0].Id}/media/handout";
            await Refused(Send(client, HttpMethod.Put, $"packages/{package.Id}/questions/2147483647/media/handout", Unreadable()), 404, "Question not found in this package.");
            await Succeeds(Send(client, HttpMethod.Put, path, Form("a.png", Png())));
            await Refused(Send(client, HttpMethod.Put, path, Unreadable()), 429, write, retryAfter: 60);
        }
    }

    // ---- Busy ----

    [SkippableFact]
    public async Task WhenBusy_TheAnswerSaysSo_AndWhenToRetry()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var locked = await TestData.CreatePackage(factory, editor.Id);
        var free = new List<int>();
        for (var i = 0; i < 4; i++)
            free.Add((await TestData.CreatePackage(factory, editor.Id)).Id);
        using var client = await Client(factory, editor.Id);
        const string seconds = " (retry in a few seconds)";
        const string lockedForPublishing = "Another change is being applied to this package; nothing was published. Retry shortly.";
        const string readsForPublishing = "The server is busy reading other packages; nothing was published. Retry shortly.";
        var questionPath = $"packages/{locked.Id}/questions/{locked.Tours[0].Questions[0].Id}/media/handout";

        // What a running change of the package and four running reads hold. Each call waits its ten seconds: all at once.
        const int graphReads = 4;
        using (await PackageWriteLocks.Acquire(locked.Id))
        {
            for (var i = 0; i < graphReads; i++)
                await AgentPackageReader.EnterGraphRead(CancellationToken.None);
            try
            {
                await Task.WhenAll(
                    Refused(Post(client, $"packages/{locked.Id}/changesets", Apply(Describe("x"))), 503, PackageBusy, retryAfter: 5),
                    ToolRefused(client, "apply_changeset", $$"""{ "packageId": {{locked.Id}}, "operations": {{Describe("x")}} }""", PackageBusy + seconds),
                    Refused(Post(client, $"packages/{locked.Id}/publish", """{ "notify": false }"""), 503, lockedForPublishing, retryAfter: 5),
                    ToolRefused(client, "publish_package", $$"""{ "packageId": {{locked.Id}}, "notify": false }""", lockedForPublishing + seconds),
                    Refused(Delete(client, $"packages/{locked.Id}"), 503, PackageBusy, retryAfter: 5),
                    ToolRefused(client, "delete_package", $$"""{ "packageId": {{locked.Id}} }""", PackageBusy + seconds),

                    Refused(Get(client, $"packages/{free[0]}"), 503, ReadsBusy, retryAfter: 5),
                    ToolRefused(client, "get_package", $$"""{ "packageId": {{free[0]}} }""", ReadsBusy),
                    Refused(Get(client, $"packages/{free[0]}/export"), 503, ReadsBusy, retryAfter: 5),
                    Refused(Post(client, $"packages/{free[0]}/publish", """{ "notify": false, "expectedVersion": "v" }"""), 503, readsForPublishing, retryAfter: 5),
                    ToolRefused(client, "publish_package", $$"""{ "packageId": {{free[1]}}, "notify": false, "expectedVersion": "v" }""", readsForPublishing + seconds),
                    Refused(Delete(client, $"packages/{free[2]}?expectedVersion=v"), 503, ReadsBusy, retryAfter: 5),
                    ToolRefused(client, "delete_package", $$"""{ "packageId": {{free[3]}}, "expectedVersion": "v" }""", ReadsBusy + seconds));
            }
            finally
            {
                for (var i = 0; i < graphReads; i++)
                    AgentPackageReader.ExitGraphRead();
            }
        }

        // Two changesets of other packages at work
        var engine = (SemaphoreSlim)typeof(PackageChangesetService).GetField("EngineSlots", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        await engine.WaitAsync();
        await engine.WaitAsync();
        try
        {
            await Task.WhenAll(
                Refused(Post(client, $"packages/{locked.Id}/changesets", Apply(Describe("x"))), 503, EngineBusy, retryAfter: 5),
                ToolRefused(client, "apply_changeset", $$"""{ "packageId": {{locked.Id}}, "operations": {{Describe("x")}} }""", EngineBusy + seconds),
                Refused(Send(client, HttpMethod.Put, questionPath, Form("a.png", Png())), 503, EngineBusy, retryAfter: 5));
        }
        finally
        {
            engine.Release(2);
        }
        Directory.GetFiles(Handouts).Should().BeEmpty();

        // Two exports still being downloaded; an unchanged package needs no archive
        var open = new List<HttpResponseMessage>();
        try
        {
            foreach (var id in free.Take(2))
            {
                open.Add(await OpenArchive(factory, id, editor.Id));
            }
            await Refused(Get(client, $"packages/{free[2]}/export"), 503, ReadsBusy, retryAfter: 5);
        }
        finally
        {
            open.ForEach(response => response.Dispose());
        }
        await Succeeds(Get(client, $"packages/{free[2]}/export"));
    }

    /// <summary>An export whose archive nobody has read yet: it holds its slot until the response is disposed.</summary>
    private static async Task<HttpResponseMessage> OpenArchive(QuestionsHubAppFactory factory, int packageId, string userId)
    {
        using var scope = factory.Services.CreateScope();
        var raw = await TestData.CreateToken(factory, userId, TokenScope.Read);
        var validated = await scope.ServiceProvider.GetRequiredService<PersonalAccessTokenService>().Validate(raw);
        var archive = (AgentExportResult.Archive)await scope.ServiceProvider.GetRequiredService<AgentPackageExporter>()
            .Export(PersonalAccessTokenAuthenticationHandler.CreatePrincipal(validated!), packageId, []);
        return new HttpResponseMessage { Content = new StreamContent(archive.Content) };
    }

    // ---- Who did what ----

    [SkippableFact]
    public async Task EveryWrite_LeavesItsLogLine()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id, title: "Кубок");
        var questionId = package.Tours[0].Questions[0].Id;
        using var client = await Client(factory, editor.Id);
        var tokenId = await Query(factory, db => db.PersonalAccessTokens.Where(t => t.UserId == editor.Id).Select(t => t.Id).SingleAsync());
        var path = $"packages/{package.Id}";

        async Task<JsonElement> Done(Task<HttpResponseMessage> call)
        {
            using var response = await call;
            var body = await response.Content.ReadAsStringAsync();
            response.IsSuccessStatusCode.Should().BeTrue(body);
            return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
        }

        var job = await Done(Send(client, HttpMethod.Post, "imports", Form("a.qhub", [1], ("gameType", "www"))));
        var link = (await Done(Post(client, $"{path}/results", """{ "url": "https://example.com/results" }"""))).GetProperty("id").GetInt32();
        var upload = (await Done(Post(client, $"{path}/results/upload", Table("Кубок")))).GetProperty("id").GetInt32();
        await Done(Put(client, $"{path}/results/{upload}/upload", Table("Кубок")));
        await Done(Post(client, $"{path}/results/{upload}/reload"));
        await Done(Delete(client, $"{path}/results/{link}"));
        await Done(Delete(client, $"{path}/results/{upload}"));
        await Done(Post(client, $"{path}/changesets", Apply(Describe("Опис"))));
        var media = await Done(Send(client, HttpMethod.Put, $"{path}/questions/{questionId}/media/comment", Form("a.png", Png())));
        var url = new Uri(media.GetProperty("mediaUrl").GetString()!).AbsolutePath;
        using (var archive = await Get(client, $"{path}/export"))
            archive.StatusCode.Should().Be(HttpStatusCode.OK);
        await Done(Delete(client, path));
        var final = await TestData.CreatePackage(factory, editor.Id, title: "Фінал");
        await Done(Post(client, $"packages/{final.Id}/publish", """{ "notify": false, "ignoreWarnings": true }"""));

        var token = $"Agent token {tokenId}";
        var export = _log.Lines.SingleOrDefault(l => l.Contains(" exported package ", StringComparison.Ordinal));
        export.Should().MatchRegex($@"^AgentPackageExporter: {token} exported package {package.Id} \(\d+ bytes, 0 missing media files\)$");
        _log.Lines.Where(l => l != export).Should().Equal(
            $"AgentImportService: {token} enqueued import {job.GetProperty("jobId").GetGuid()}",
            $"AgentResultsService: {token} attached results source {link} to package {package.Id}",
            $"AgentResultsService: {token} uploaded results source {upload} to package {package.Id}",
            $"AgentResultsService: {token} replaced uploaded results source {upload} in package {package.Id}",
            $"AgentResultsService: {token} reloaded results source {upload} in package {package.Id}",
            $"AgentResultsService: {token} deleted results source {link} from package {package.Id}",
            $"AgentResultsService: {token} deleted results source {upload} from package {package.Id}",
            $"AgentMediaService: {token} uploaded commentAttachmentUrl {url} to question {questionId} of package {package.Id}",
            $"AgentPackageDeleter: {token} of user {editor.Id} deleted draft {package.Id} «Кубок» with 1 media files",
            $"AgentPackagePublisher: {token} of user {editor.Id} published package {final.Id} «Фінал» (notify: False, notification: off)");
    }

    // ---- The tools ----

    /// <summary>Every tool as "name(arguments) → answer"; "?" marks an optional argument, "|null" a value that may be null.</summary>
    [SkippableFact]
    public async Task TheTools_KeepTheirNamesArgumentsAndAnswers()
    {
        await using var factory = Factory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        using var client = await Client(factory, editor.Id, TokenScope.Read);

        (await Tools(CurrentProtocol)).Should().Be(ToolShapes.ReplaceLineEndings("\n"));
        // An older client gets an answer that is a list wrapped into an object
        (await Tools(null)).Should().Be(
            Regex.Replace(ToolShapes.ReplaceLineEndings("\n"), @"→ (\[.*\])$", "→ { result: $1 }", RegexOptions.Multiline));

        async Task<string> Tools(string? protocol)
        {
            var result = await Rpc(client, "tools/list", "{}", protocol: protocol);

            result.GetRawText().Should().NotContain("QuestionsHub.", "a schema names no .NET type").And.NotContain("Dto").And.NotContain("$defs");
            return string.Join('\n', result.GetProperty("tools").EnumerateArray()
                .Select(t => t.GetProperty("name").GetString() + Shape(t.GetProperty("inputSchema"), arguments: true)
                    + (t.TryGetProperty("outputSchema", out var output) ? " → " + Shape(output) : ""))
                .Order(StringComparer.Ordinal));
        }
    }

    private static string Shape(JsonElement schema, bool arguments = false)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return "any";
        if (schema.TryGetProperty("$ref", out var reference))
            return reference.GetString()!;

        string type;
        if (!schema.TryGetProperty("type", out var types))
            type = "any";
        else if (types.ValueKind == JsonValueKind.Array)
            type = string.Join('|', types.EnumerateArray().Select(t => t.GetString()));
        else
            type = types.GetString()!;

        if (schema.TryGetProperty("properties", out var properties))
        {
            var required = schema.TryGetProperty("required", out var names) ? names.EnumerateArray().Select(n => n.GetString()).ToHashSet() : [];
            var members = string.Join(", ", properties.EnumerateObject()
                .Select(p => $"{p.Name}{(arguments && !required.Contains(p.Name) ? "?" : "")}: {Shape(p.Value)}"));
            type = type.Replace("object", arguments ? $"({members})" : $"{{ {members} }}", StringComparison.Ordinal);
        }
        return schema.TryGetProperty("items", out var items) ? type.Replace("array", $"[{Shape(items)}]", StringComparison.Ordinal) : type;
    }

    private const string ToolShapes = """
        apply_changeset(packageId: integer, operations: [{ op: string|null }], dryRun?: boolean, requestId?: string|null, expectedVersion?: string|null, summary?: string|null) → { changesetId: integer|null, dryRun: boolean, replayed: boolean, versionBefore: string, versionAfter: string|null, changes: [{ operationIndex: integer|null, entity: string, id: integer|null, label: string, field: string|null, before: any, after: any, kind: string|null, snapshot: any }], created: [{ operationIndex: integer|null, entity: string, id: integer|null }], warnings: [string], totalQuestions: integer }
        attach_results_source(packageId: integer, url: string) → { id: integer, platform: string, url: string, displayUrl: string|null, title: string|null, loadedAt: string|null, teamsCount: integer|null, statsMapped: boolean, warnings: [string], loadError: string|null, resultsAvailableAfter: string|null, battlesCount: integer|null, playDatesFilled: boolean }
        delete_package(packageId: integer, expectedVersion?: string|null)
        delete_results_source(packageId: integer, sourceId: integer)
        get_api_reference()
        get_changeset(packageId: integer, changesetId: integer) → { changeset: { id: integer, createdAt: string, userDisplayName: string, tokenName: string|null, summary: string|null, operationCount: integer, versionBefore: string, versionAfter: string }, operations: any, changes: [{ operationIndex: integer|null, entity: string, id: integer|null, label: string, field: string|null, before: any, after: any, kind: string|null, snapshot: any }], warnings: [string], totalQuestionsAfter: integer }
        get_import(jobId: string) → { jobId: string, fileName: string, requestedGameType: string, status: string, currentStep: string|null, progress: integer, createdAt: string, startedAt: string|null, finishedAt: string|null, nextRetryAt: string|null, packageId: integer|null, errorMessage: string|null, warnings: [string] }
        get_package(packageId: integer) → { id: integer, title: string, gameType: string, status: string, accessLevel: string, numberingMode: string, sharedEditors: boolean, description: string|null, preamble: string|null, playedFrom: string|null, playedTo: string|null, publicationDate: string|null, totalQuestions: integer, hasResults: boolean, version: string, editors: [{ id: integer, firstName: string, lastName: string }], tags: [{ id: integer, name: string }], tours: [{ id: integer, orderIndex: integer, number: string, type: string, title: string|null, stage: string|null, preamble: string|null, comment: string|null, editors: [#/properties/editors/items], blocks: [{ id: integer, orderIndex: integer, name: string|null, preamble: string|null, editors: [#/properties/editors/items], questions: [{ id: integer, orderIndex: integer, blockId: integer|null, number: string, hostInstructions: string|null, text: string, handoutText: string|null, handoutUrl: string|null, answer: string, acceptedAnswers: string|null, rejectedAnswers: string|null, answerForm: string|null, comment: string|null, commentAttachmentUrl: string|null, source: string|null, authors: [#/properties/editors/items] }] }], questions: [#/properties/tours/items/properties/blocks/items/properties/questions/items] }] }
        get_qhub_format()
        list_changesets(packageId: integer, page?: integer, pageSize?: integer) → { changesets: [{ id: integer, createdAt: string, userDisplayName: string, tokenName: string|null, summary: string|null, operationCount: integer, versionBefore: string, versionAfter: string }], totalCount: integer, page: integer, pageSize: integer }
        list_imports() → { imports: [{ jobId: string, fileName: string, requestedGameType: string, status: string, currentStep: string|null, progress: integer, createdAt: string, startedAt: string|null, finishedAt: string|null, nextRetryAt: string|null, packageId: integer|null, errorMessage: string|null, warnings: [string] }] }
        list_packages(status?: string|null, search?: string|null, page?: integer, pageSize?: integer) → { packages: [{ id: integer, title: string, gameType: string, status: string, accessLevel: string, totalQuestions: integer, toursCount: integer, playedFrom: string|null, playedTo: string|null, publicationDate: string|null, ownerName: string|null, hasResults: boolean }], totalCount: integer, page: integer, pageSize: integer }
        list_results_sources(packageId: integer) → { sources: [{ id: integer, platform: string, url: string, displayUrl: string|null, title: string|null, loadedAt: string|null, teamsCount: integer|null, statsMapped: boolean, warnings: [string], loadError: string|null, resultsAvailableAfter: string|null, battlesCount: integer|null, playDatesFilled: boolean }] }
        publish_package(packageId: integer, notify: boolean, expectedVersion?: string|null, ignoreWarnings?: boolean) → { id: integer, title: string, status: string, accessLevel: string, publicationDate: string|null, changed: boolean, notification: string, warnings: [string] }
        reload_results_source(packageId: integer, sourceId: integer) → { id: integer, platform: string, url: string, displayUrl: string|null, title: string|null, loadedAt: string|null, teamsCount: integer|null, statsMapped: boolean, warnings: [string], loadError: string|null, resultsAvailableAfter: string|null, battlesCount: integer|null, playDatesFilled: boolean }
        replace_uploaded_results(packageId: integer, sourceId: integer, results: object) → { id: integer, platform: string, url: string, displayUrl: string|null, title: string|null, loadedAt: string|null, teamsCount: integer|null, statsMapped: boolean, warnings: [string], loadError: string|null, resultsAvailableAfter: string|null, battlesCount: integer|null, playDatesFilled: boolean }
        search_authors(search: string) → [{ id: integer, firstName: string, lastName: string }]
        search_tags(search: string) → [{ id: integer, name: string }]
        upload_results(packageId: integer, results: object) → { id: integer, platform: string, url: string, displayUrl: string|null, title: string|null, loadedAt: string|null, teamsCount: integer|null, statsMapped: boolean, warnings: [string], loadError: string|null, resultsAvailableAfter: string|null, battlesCount: integer|null, playDatesFilled: boolean }
        whoami() → { user: { id: string, name: string, roles: [string] }, token: { id: integer, name: string, scope: string, expiresAt: string, packageIds: [integer]|null } }
        """;

    // ---- Helpers ----

    /// <summary>
    /// A multipart body that takes longer than the deadline the test has set. It does end: the test server hands out the answer
    /// only when the whole body has been sent.
    /// </summary>
    private sealed class SlowForm : HttpContent
    {
        public SlowForm() => Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=b");

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync("--b"u8.ToArray());
            await stream.FlushAsync();
            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>Runs <see cref="Action"/> once, right after a query has asked whether a question exists.</summary>
    private sealed class AfterQuestionCheck : DbCommandInterceptor
    {
        public Func<Task>? Action { get; set; }
        public int Fired;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Action != null && command.CommandText.StartsWith("SELECT EXISTS", StringComparison.Ordinal)
                && command.CommandText.Contains("\"Questions\"", StringComparison.Ordinal) && Interlocked.Exchange(ref Fired, 1) == 0)
                await Action();
            return result;
        }
    }

    /// <summary>The information lines of the agent services, each with the short name of its category.</summary>
    private sealed class AgentLog : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyList<string> Lines => [.. _lines];

        public ILogger CreateLogger(string categoryName) =>
            categoryName.StartsWith("QuestionsHub.Blazor.Infrastructure.AgentApi.", StringComparison.Ordinal)
                ? new Category(categoryName[(categoryName.LastIndexOf('.') + 1)..], _lines)
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Dispose() { }

        private sealed class Category(string name, ConcurrentQueue<string> lines) : ILogger
        {
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{name}: {formatter(state, exception)}");

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        }
    }
}
