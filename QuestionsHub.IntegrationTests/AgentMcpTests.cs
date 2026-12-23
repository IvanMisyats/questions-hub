using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>The MCP endpoint (/mcp) driven by the official MCP client, as an agent would use it.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class AgentMcpTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory(params (string Key, int Value)[] limits)
    {
        database.SkipIfUnavailable();
        var settings = limits.ToDictionary(
            l => $"RateLimits:{l.Key}",
            l => (string?)l.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new QuestionsHubAppFactory(database, settings);
    }

    private static async Task<McpClient> Connect(QuestionsHubAppFactory factory, string? token)
    {
        var http = factory.CreateClient();
        if (token != null)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            http, NullLoggerFactory.Instance, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    private static async Task<(bool IsError, JsonNode? Json, string Text)> Call(
        McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        JsonNode? json = null;
        if (result.IsError != true)
            json = JsonNode.Parse(text);
        return (result.IsError == true, json, text);
    }

    [SkippableFact]
    public async Task Tools_AreListed_WithTheirSafetyHints()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        await using var client = await Connect(factory, await TestData.CreateToken(factory, editor.Id));

        var tools = await client.ListToolsAsync();

        tools.Select(t => t.Name).Should().BeEquivalentTo(
            "whoami", "list_packages", "get_package", "search_authors", "search_tags",
            "apply_changeset", "list_changesets", "get_changeset", "get_api_reference",
            "list_results_sources", "attach_results_source", "reload_results_source", "delete_results_source",
            "upload_results", "replace_uploaded_results", "get_qhub_format", "list_imports", "get_import", "delete_package",
            "publish_package");
        tools.Single(t => t.Name == "apply_changeset").ProtocolTool.Annotations!.DestructiveHint.Should().BeTrue();
        tools.Single(t => t.Name == "get_package").ProtocolTool.Annotations!.ReadOnlyHint.Should().BeTrue();
        var delete = tools.Single(t => t.Name == "delete_package").ProtocolTool.Annotations!;
        delete.DestructiveHint.Should().BeTrue();
        delete.IdempotentHint.Should().BeFalse();
        delete.ReadOnlyHint.Should().BeFalse();
        var publish = tools.Single(t => t.Name == "publish_package");
        publish.ProtocolTool.Annotations!.DestructiveHint.Should().BeTrue();
        publish.ProtocolTool.Annotations.IdempotentHint.Should().BeTrue();
        publish.ProtocolTool.Annotations.ReadOnlyHint.Should().BeFalse();
        publish.JsonSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString())
            .Should().BeEquivalentTo(["packageId", "notify"], "the agent has to ask about the channel post");
    }

    [SkippableFact]
    public async Task PublishPackage_AnswersLikeRest_AndReportsTheWarningsAsAnError()
    {
        database.SkipIfUnavailable();
        var telegram = new TelegramStub();
        await using var factory = new QuestionsHubAppFactory(database, configureServices: telegram.Register);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var other = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id, title: "Клубна ліга");
        var archived = await TestData.CreatePackage(factory, editor.Id, PackageStatus.Archived);
        var foreign = await TestData.CreatePackage(factory, other.Id);
        var incomplete = new Package
        {
            Title = "Своя гра", Type = PackageType.Shvager, OwnerId = editor.Id,
            Tours = [new Tour { OrderIndex = 0, Number = "1", Questions = [new Question { OrderIndex = 0, Number = "10", Text = "Т", Answer = "В" }] }]
        };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Packages.Add(incomplete);
            await db.SaveChangesAsync();
        }
        await using var writer = await Connect(factory, await TestData.CreateToken(factory, editor.Id));
        await using var reader = await Connect(factory, await TestData.CreateToken(factory, editor.Id, TokenScope.Read));

        async Task<string> Refused(McpClient client, Dictionary<string, object?> arguments)
        {
            var (isError, _, text) = await Call(client, "publish_package", arguments);
            isError.Should().BeTrue(text);
            return text;
        }

        (await Refused(reader, new() { ["packageId"] = draft.Id, ["notify"] = false })).Should().Contain("read-only token");
        // A missing 'notify' is refused by the MCP library, with its own text: it must never be read as a choice
        await Refused(writer, new() { ["packageId"] = draft.Id });
        (await Call(writer, "get_package", new() { ["packageId"] = draft.Id })).Json!["status"]!.GetValue<string>().Should().Be("draft");
        (await Refused(writer, new() { ["packageId"] = foreign.Id, ["notify"] = false })).Should().EndWith("Package not found.");
        (await Refused(writer, new() { ["packageId"] = archived.Id, ["notify"] = false })).Should().Contain("this package is archived");
        foreach (var stale in new[] { "", new string('0', 64) })
        {
            (await Refused(writer, new() { ["packageId"] = draft.Id, ["notify"] = true, ["expectedVersion"] = stale }))
                .Should().Contain("changed since 'expectedVersion'");
        }
        (await Refused(writer, new() { ["packageId"] = incomplete.Id, ["notify"] = true })).Should()
            .Contain("Show them to the user").And.Contain("- Тема 1 не має назви\n- Тема 1: 1 запитань замість 5");
        telegram.Messages.Should().BeEmpty();

        var version = (await Call(writer, "get_package", new() { ["packageId"] = draft.Id })).Json!["version"]!.GetValue<string>();
        var published = await Call(writer, "publish_package",
            new() { ["packageId"] = draft.Id, ["notify"] = true, ["expectedVersion"] = version });
        published.IsError.Should().BeFalse(published.Text);
        published.Json!["title"]!.GetValue<string>().Should().Be("Клубна ліга");
        published.Json["changed"]!.GetValue<bool>().Should().BeTrue();
        published.Json["notification"]!.GetValue<string>().Should().Be("sent");
        telegram.Messages.Should().ContainSingle();

        var repeated = await Call(writer, "publish_package", new() { ["packageId"] = draft.Id, ["notify"] = true });
        repeated.Json!["changed"]!.GetValue<bool>().Should().BeFalse();
        var overridden = await Call(writer, "publish_package",
            new() { ["packageId"] = incomplete.Id, ["notify"] = false, ["ignoreWarnings"] = true });
        overridden.Json!["warnings"]!.AsArray().Should().HaveCount(2);
        telegram.Messages.Should().ContainSingle();
        (await Call(writer, "get_package", new() { ["packageId"] = draft.Id })).Json!["status"]!.GetValue<string>().Should().Be("published");
    }

    [SkippableFact]
    public async Task DeletePackage_DeletesADraft_AndRefusesPublishedPackagesStaleVersionsAndReadOnlyTokens()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var draft = await TestData.CreatePackage(factory, editor.Id, title: "Чернетка на видалення");
        var published = await TestData.CreatePackage(factory, editor.Id, PackageStatus.Published);
        await using var writer = await Connect(factory, await TestData.CreateToken(factory, editor.Id));
        await using var reader = await Connect(factory, await TestData.CreateToken(factory, editor.Id, TokenScope.Read));

        async Task<(bool IsError, string Text)> Delete(McpClient client, int packageId, string? expectedVersion = null)
        {
            var arguments = new Dictionary<string, object?> { ["packageId"] = packageId };
            if (expectedVersion != null)
                arguments["expectedVersion"] = expectedVersion;
            var result = await client.CallToolAsync("delete_package", arguments);
            return (result.IsError == true, string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        }

        var readOnly = await Delete(reader, draft.Id);
        readOnly.IsError.Should().BeTrue();
        readOnly.Text.Should().Contain("read-only token");

        var notDraft = await Delete(writer, published.Id);
        notDraft.IsError.Should().BeTrue();
        notDraft.Text.Should().Contain("Only drafts can be deleted through the API; this package is published");

        var stale = await Delete(writer, draft.Id, new string('0', 64));
        stale.IsError.Should().BeTrue();
        stale.Text.Should().Contain("changed since 'expectedVersion'");

        var version = (await Call(writer, "get_package", new() { ["packageId"] = draft.Id })).Json!["version"]!.GetValue<string>();
        var deleted = await Delete(writer, draft.Id, version);
        deleted.IsError.Should().BeFalse(deleted.Text);
        deleted.Text.Should().Contain($"Draft {draft.Id}").And.Contain("«Чернетка на видалення»").And.Contain("deleted");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            (await db.Packages.AnyAsync(p => p.Id == draft.Id)).Should().BeFalse();
            (await db.Packages.AnyAsync(p => p.Id == published.Id)).Should().BeTrue();
        }
        (await Call(writer, "get_package", new() { ["packageId"] = draft.Id })).IsError.Should().BeTrue();
        (await Delete(writer, draft.Id)).Text.Should().EndWith("Package not found.");
    }

    [SkippableFact]
    public async Task ImportTools_ShowOwnJobsOnly_AndNeedAnUnrestrictedToken()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var other = await TestBrowser.CreateUser(factory, "Editor");
        var own = new PackageImportJob
        {
            Id = Guid.NewGuid(), OwnerId = editor.Id, InputFileName = "Кубок.docx", InputFilePath = "jobs/x/input/Кубок.docx",
            Status = ImportJobStatus.Succeeded, PackageId = null, CreatedAt = DateTime.UtcNow, WarningsJson = "[\"Попередження\"]"
        };
        var foreign = new PackageImportJob
        {
            Id = Guid.NewGuid(), OwnerId = other.Id, InputFileName = "Чужий.docx", InputFilePath = "jobs/y/input/Чужий.docx",
            Status = ImportJobStatus.Queued, CreatedAt = DateTime.UtcNow
        };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.PackageImportJobs.AddRange(own, foreign);
            await db.SaveChangesAsync();
        }
        await using var client = await Connect(factory, await TestData.CreateToken(factory, editor.Id, TokenScope.Read));

        var list = await Call(client, "list_imports", new());
        list.IsError.Should().BeFalse(list.Text);
        list.Json!["imports"]!.AsArray().Select(j => j!["jobId"]!.GetValue<Guid>()).Should().Equal(own.Id);
        var job = await Call(client, "get_import", new() { ["jobId"] = own.Id.ToString() });
        job.Json!["status"]!.GetValue<string>().Should().Be("succeeded");
        job.Json["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).Should().Equal("Попередження");
        (await Call(client, "get_import", new() { ["jobId"] = foreign.Id.ToString() })).Text.Should().Contain("Import not found");
        (await Call(client, "get_import", new() { ["jobId"] = "not-a-guid" })).Text.Should().Contain("UUID");

        var package = await TestData.CreatePackage(factory, editor.Id);
        await using var restricted = await Connect(factory, await TestData.CreateToken(factory, editor.Id, packageIds: [package.Id]));
        var denied = await Call(restricted, "list_imports", new());
        denied.IsError.Should().BeTrue();
        denied.Text.Should().Contain("not limited to specific packages");
    }

    [SkippableFact]
    public async Task ListPackages_SearchesTitles_AndTheFormatIsServed()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var cup = await TestData.CreatePackage(factory, editor.Id, title: "Кубок Лося 2026");
        await TestData.CreatePackage(factory, editor.Id, title: "Інший пакет");
        await using var client = await Connect(factory, await TestData.CreateToken(factory, editor.Id, TokenScope.Read));

        var found = await Call(client, "list_packages", new() { ["search"] = "лося" });
        found.Json!["packages"]!.AsArray().Select(p => p!["id"]!.GetValue<int>()).Should().Equal(cup.Id);

        var format = await client.CallToolAsync("get_qhub_format", new Dictionary<string, object?>());
        string.Concat(format.Content.OfType<TextContentBlock>().Select(t => t.Text))
            .Should().Contain("formatVersion").And.Contain("JSON Schema");
    }

    [SkippableFact]
    public async Task ResultsTools_AttachListReloadDelete_AndRejectReadOnlyWrites()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        await using var client = await Connect(factory, await TestData.CreateToken(factory, editor.Id));
        var attached = await Call(client, "attach_results_source", new()
        {
            ["packageId"] = package.Id, ["url"] = "https://example.com/results"
        });
        attached.IsError.Should().BeFalse(attached.Text);
        attached.Json!["platform"]!.GetValue<string>().Should().Be("other");
        var sourceId = attached.Json["id"]!.GetValue<int>();
        var list = await Call(client, "list_results_sources", new() { ["packageId"] = package.Id });
        list.Json!["sources"]!.AsArray().Should().ContainSingle();
        var reload = await Call(client, "reload_results_source", new() { ["packageId"] = package.Id, ["sourceId"] = sourceId });
        reload.IsError.Should().BeTrue();
        reload.Text.Should().Contain("не завантажується автоматично");

        await using var readOnly = await Connect(factory, await TestData.CreateToken(factory, editor.Id, TokenScope.Read));
        foreach (var tool in new[] { "attach_results_source", "reload_results_source", "delete_results_source" })
        {
            var denied = await Call(readOnly, tool, new()
            {
                ["packageId"] = package.Id, ["sourceId"] = sourceId, ["url"] = "https://example.com/other"
            });
            denied.IsError.Should().BeTrue();
            denied.Text.Should().Contain("read-only token");
        }
        var deleted = await client.CallToolAsync("delete_results_source", new Dictionary<string, object?>
        {
            ["packageId"] = package.Id, ["sourceId"] = sourceId
        });
        deleted.IsError.Should().NotBe(true);
        list = await Call(client, "list_results_sources", new() { ["packageId"] = package.Id });
        list.Json!["sources"]!.AsArray().Should().BeEmpty();
    }

    [SkippableFact]
    public async Task UploadTools_CreateAndReplace_AndAnswerLikeRest()
    {
        await using var factory = CreateFactory(("AgentWritePerMinute", 200));
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var token = await TestData.CreateToken(factory, editor.Id);
        await using var client = await Connect(factory, token);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        static string Table(string title, string extra = "") =>
            $$"""{ "format": "qh-results/1", "title": "{{title}}", "teams": [{ "name": "Команда А", "points": 2 }]{{extra}} }""";
        static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

        var uploaded = await Call(client, "upload_results", new() { ["packageId"] = package.Id, ["results"] = Json(Table("Кубок")) });
        uploaded.IsError.Should().BeFalse(uploaded.Text);
        uploaded.Json!["platform"]!.GetValue<string>().Should().Be("upload");
        var sourceId = uploaded.Json["id"]!.GetValue<int>();
        var replaced = await Call(client, "replace_uploaded_results", new()
        {
            ["packageId"] = package.Id, ["sourceId"] = sourceId, ["results"] = Json(Table("Кубок", ", \"notes\": [\"Примітка\"]"))
        });
        replaced.IsError.Should().BeFalse(replaced.Text);
        replaced.Json!["id"]!.GetValue<int>().Should().Be(sourceId);
        replaced.Json["warnings"]!.AsArray().Single()!.GetValue<string>().Should().Be("Примітка");

        foreach (var refused in new[]
                 {
                     Table("Кубок"), Table("Чемпіонат", ", \"captains\": []"), Table("Чемпіонат", ", \"title\": \"Чемпіонат\""),
                     Table("Чемпіонат", ", \"played\": { \"from\": \"17.01.2004\" }"), "\"{}\"", "[]", "7", "null"
                 })
        {
            using var rest = await http.PostAsync($"/api/v1/manage/packages/{package.Id}/results/upload",
                new StringContent(refused, System.Text.Encoding.UTF8, "application/json"));
            rest.StatusCode.Should().Be(System.Net.HttpStatusCode.UnprocessableEntity);
            var message = JsonNode.Parse(await rest.Content.ReadAsStringAsync())!["error"]!.GetValue<string>();

            var mcp = await Call(client, "upload_results", new() { ["packageId"] = package.Id, ["results"] = Json(refused) });
            mcp.IsError.Should().BeTrue();
            mcp.Text.Should().EndWith(message);
        }

        var foreign = await Call(client, "replace_uploaded_results", new()
        {
            ["packageId"] = package.Id, ["sourceId"] = 999999, ["results"] = Json(Table("Кубок"))
        });
        foreign.IsError.Should().BeTrue();
        foreign.Text.Should().EndWith("Results source not found.");
    }

    [SkippableFact]
    public async Task UploadTools_DeclareTheResultsAsAnObject()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        await using var client = await Connect(factory, await TestData.CreateToken(factory, editor.Id));

        var tools = await client.ListToolsAsync();

        foreach (var name in new[] { "upload_results", "replace_uploaded_results" })
        {
            var tool = tools.Single(t => t.Name == name);
            var argument = tool.JsonSchema.GetProperty("properties").GetProperty("results");
            argument.GetProperty("type").GetString().Should().Be("object", "a client may send an untyped argument as a string");
            argument.GetProperty("description").GetString().Should().Contain("not a string");
            tool.JsonSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Should().Contain("results");
            tool.ProtocolTool.Annotations!.DestructiveHint.Should().Be(name == "replace_uploaded_results");
        }
    }

    [SkippableFact]
    public async Task Server_DescribesItself()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        await using var client = await Connect(factory, await TestData.CreateToken(factory, editor.Id));

        client.ServerInstructions.Should().Contain("get_api_reference").And.Contain("Залік acceptedAnswers");

        var reference = await client.CallToolAsync("get_api_reference", new Dictionary<string, object?>());
        var text = string.Concat(reference.Content.OfType<TextContentBlock>().Select(t => t.Text));
        reference.IsError.Should().NotBe(true);
        text.Should().StartWith("## Agent API").And.Contain("#### Operations").And.Contain("`setTourType`")
            .And.Contain("### Publishing a draft");

        var tools = await client.ListToolsAsync();
        var apply = tools.Single(t => t.Name == "apply_changeset");
        apply.Description.Should().Contain("updateQuestion: questionId, set {");
        var operations = apply.JsonSchema.GetProperty("properties").GetProperty("operations");
        operations.GetProperty("type").ToString().Should().Contain("array");
        operations.GetProperty("items").GetProperty("properties").TryGetProperty("op", out _).Should().BeTrue(operations.ToString());

        var resources = await client.ListResourcesAsync();
        resources.Select(r => r.Uri).Should().Contain("questions-hub://docs/agent-api");
        var resource = await client.ReadResourceAsync("questions-hub://docs/agent-api");
        resource.Contents.OfType<TextResourceContents>().Single().Text.Should().Be(text);
    }

    [SkippableFact]
    public async Task Operations_ReachTheParserAsSent_SoValidationAndReplayMatchRest()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var token = await TestData.CreateToken(factory, editor.Id, packageIds: [package.Id]);
        await using var client = await Connect(factory, token);

        var read = await Call(client, "get_package", new() { ["packageId"] = package.Id });
        var questionId = read.Json!["tours"]![0]!["questions"]![0]!["id"]!.GetValue<int>();

        // A duplicate key is rejected as over REST, not silently collapsed by the typed binding
        var duplicate = await Call(client, "apply_changeset", new()
        {
            ["packageId"] = package.Id,
            ["operations"] = JsonDocument.Parse($$"""[ { "op": "updateQuestion", "questionId": {{questionId}}, "questionId": {{questionId}}, "set": { "text": "X" } } ]""").RootElement
        });
        duplicate.IsError.Should().BeTrue();
        duplicate.Text.Should().Contain("Duplicate property 'questionId'");

        // Applied over REST with "OP", the very same request retried over MCP replays (same hash)
        var requestId = Guid.NewGuid().ToString();
        var operations = $$"""[ { "OP": "updateQuestion", "questionId": {{questionId}}, "set": { "text": "Через REST" } } ]""";
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var rest = await http.PostAsync($"/api/v1/manage/packages/{package.Id}/changesets", new StringContent(
            $$"""{ "requestId": "{{requestId}}", "dryRun": false, "operations": {{operations}} }""", System.Text.Encoding.UTF8, "application/json"));
        rest.IsSuccessStatusCode.Should().BeTrue(await rest.Content.ReadAsStringAsync());

        var retried = await Call(client, "apply_changeset", new()
        {
            ["packageId"] = package.Id, ["operations"] = JsonDocument.Parse(operations).RootElement,
            ["dryRun"] = false, ["requestId"] = requestId
        });
        retried.IsError.Should().BeFalse(retried.Text);
        retried.Json!["replayed"]!.GetValue<bool>().Should().BeTrue();
    }

    [SkippableFact]
    public async Task AgentWorkflow_OverMcp()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        await using var client = await Connect(factory, await TestData.CreateToken(factory, editor.Id, packageIds: [package.Id]));

        var me = await Call(client, "whoami", []);
        me.Json!["token"]!["scope"]!.GetValue<string>().Should().Be("readWrite");
        me.Text.Should().Contain("Олена", "Cyrillic is not escaped in tool results (token cost, readability)");
        me.Json["token"]!["packageIds"]!.AsArray().Single()!.GetValue<int>().Should().Be(package.Id);

        var list = await Call(client, "list_packages", []);
        list.Json!["packages"]!.AsArray().Single()!["id"]!.GetValue<int>().Should().Be(package.Id);

        var structured = await client.CallToolAsync("get_package", new Dictionary<string, object?> { ["packageId"] = package.Id });
        structured.StructuredContent.Should().NotBeNull("results are also returned as structured content");

        var read = await Call(client, "get_package", new() { ["packageId"] = package.Id });
        var version = read.Json!["version"]!.GetValue<string>();
        var questionId = read.Json["tours"]![0]!["questions"]![0]!["id"]!.GetValue<int>();
        var operations = JsonDocument.Parse($$"""
            [ { "op": "updateQuestion", "questionId": {{questionId}}, "set": { "text": "Виправлено через MCP" } } ]
            """).RootElement;

        // Default is a preview
        var preview = await Call(client, "apply_changeset", new()
        {
            ["packageId"] = package.Id, ["operations"] = operations, ["expectedVersion"] = version
        });
        preview.IsError.Should().BeFalse(preview.Text);
        preview.Json!["dryRun"]!.GetValue<bool>().Should().BeTrue();

        var applied = await Call(client, "apply_changeset", new()
        {
            ["packageId"] = package.Id, ["operations"] = operations, ["expectedVersion"] = version,
            ["dryRun"] = false, ["requestId"] = Guid.NewGuid().ToString(), ["summary"] = "MCP"
        });
        applied.IsError.Should().BeFalse(applied.Text);
        var changesetId = applied.Json!["changesetId"]!.GetValue<int>();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            (await db.Questions.AsNoTracking().FirstAsync(q => q.Id == questionId)).Text.Should().Be("Виправлено через MCP");
        }

        var history = await Call(client, "list_changesets", new() { ["packageId"] = package.Id });
        history.Json!["changesets"]!.AsArray().Single()!["summary"]!.GetValue<string>().Should().Be("MCP");
        var detail = await Call(client, "get_changeset", new() { ["packageId"] = package.Id, ["changesetId"] = changesetId });
        detail.Json!["changes"]!.AsArray().Should().ContainSingle();
    }

    [SkippableFact]
    public async Task Errors_AreToolErrors_AndRightsMatchTheRestApi()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var other = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var foreign = await TestData.CreatePackage(factory, other.Id);
        await using var reader = await Connect(factory, await TestData.CreateToken(factory, editor.Id, TokenScope.Read));
        await using var writer = await Connect(factory, await TestData.CreateToken(factory, editor.Id));
        var operations = JsonDocument.Parse("""[ { "op": "updatePackage", "set": { "description": "x" } } ]""").RootElement;

        var readOnly = await Call(reader, "apply_changeset", new() { ["packageId"] = package.Id, ["operations"] = operations });
        readOnly.IsError.Should().BeTrue();
        readOnly.Text.Should().Contain("read-only");

        (await Call(writer, "get_package", new() { ["packageId"] = foreign.Id })).IsError.Should().BeTrue();
        (await Call(writer, "apply_changeset", new() { ["packageId"] = foreign.Id, ["operations"] = operations })).Text
            .Should().Contain("not found");

        var invalid = await Call(writer, "apply_changeset", new()
        {
            ["packageId"] = package.Id,
            ["operations"] = JsonDocument.Parse("""[ { "op": "updatePackage", "set": { "title": "" } } ]""").RootElement
        });
        invalid.IsError.Should().BeTrue();
        invalid.Text.Should().Contain("Operation 0: 'title' cannot be empty.");

        var noRequestId = await Call(writer, "apply_changeset", new() { ["packageId"] = package.Id, ["operations"] = operations, ["dryRun"] = false });
        noRequestId.Text.Should().Contain("requestId");
    }

    [SkippableFact]
    public async Task WithoutAToken_TheEndpointRefuses()
    {
        await using var factory = CreateFactory();

        var act = () => Connect(factory, token: null);

        await act.Should().ThrowAsync<Exception>();
        using var http = factory.CreateClient();
        using var response = await http.PostAsync("/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("/Account/Profile", "the error says where tokens come from");
        response.Headers.WwwAuthenticate.ToString().Should().Be("Bearer");

        using var invalid = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
        invalid.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "qh_pat_00000000000000000000000000000000");
        using var rejected = await http.SendAsync(invalid);
        rejected.Headers.WwwAuthenticate.ToString().Should().Be("Bearer error=\"invalid_token\"");
    }

    [SkippableFact]
    public async Task RevokedToken_StopsWorking_BetweenCalls()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var raw = await TestData.CreateToken(factory, editor.Id);
        await using var client = await Connect(factory, raw);
        (await Call(client, "whoami", [])).IsError.Should().BeFalse();

        using (var scope = factory.Services.CreateScope())
        {
            var tokens = scope.ServiceProvider.GetRequiredService<QuestionsHub.Blazor.Infrastructure.AgentApi.PersonalAccessTokenService>();
            var token = (await tokens.GetForUser(editor.Id)).Single();
            (await tokens.Revoke(token.Id, editor.Id)).Should().BeTrue();
        }

        var act = () => client.CallToolAsync("whoami", new Dictionary<string, object?>()).AsTask();
        await act.Should().ThrowAsync<Exception>("every MCP request is authenticated again");
    }

    [SkippableFact]
    public async Task ReadBudget_IsSharedBetweenRestAndMcp()
    {
        await using var factory = CreateFactory(("AgentReadPerMinute", 2));
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var raw = await TestData.CreateToken(factory, editor.Id);
        using var rest = factory.CreateClient();
        rest.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", raw);

        (await rest.GetAsync("/api/v1/manage/me")).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        (await rest.GetAsync("/api/v1/manage/me")).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

        var connect = () => Connect(factory, raw);
        await connect.Should().ThrowAsync<Exception>("the token's budget is spent, whichever API spent it");
    }
}
