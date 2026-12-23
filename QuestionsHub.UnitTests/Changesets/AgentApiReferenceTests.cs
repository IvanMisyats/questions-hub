using System.Text.Json;
using FluentAssertions;
using QuestionsHub.Blazor.Controllers.Api.Manage;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Mcp;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Infrastructure.Telegram;
using Xunit;

namespace QuestionsHub.UnitTests.Changesets;

/// <summary>The MCP server documents itself: reference, instructions and tool description cover every operation.</summary>
public class AgentApiReferenceTests
{
    public static TheoryData<string> Operations()
    {
        var data = new TheoryData<string>();
        foreach (var op in ChangesetParser.OperationNames)
            data.Add(op);
        return data;
    }

    private static ChangesetValidationException Failure(string json)
    {
        using var document = JsonDocument.Parse(json);
        var element = document.RootElement.Clone();
        var act = () => ChangesetParser.Parse(element);
        return act.Should().Throw<ChangesetValidationException>().Which;
    }

    [Fact]
    public void Reference_IsTheAgentApiSectionOfTheDocs()
    {
        var text = AgentApiReference.Text;

        text.Should().StartWith("## Agent API");
        text.Should().Contain("#### Package model").And.Contain("### MCP").And.Contain("`get_api_reference`");
        text.Should().NotContain("Agent API implementation", "implementation notes are for developers, not agents");
        text.Should().NotContain("agent-reference");
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public void EveryOperation_IsDocumented_InTheReferenceAndTheToolDescription(string op)
    {
        AgentApiReference.Text.Should().Contain($"`{op}`");
        AgentMcpTools.ApplyChangesetDescription.Should().Contain($"{op}:");
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public void EveryListedOperation_IsKnownToTheParser(string op)
    {
        Failure($$"""[ { "op": "{{op}}", "unexpected": 1 } ]""").Message.Should().NotContain("Unknown operation");
    }

    [Fact]
    public void Instructions_PointToTheReference()
    {
        AgentApiReference.Instructions.Should().Contain("get_api_reference").And.Contain(AgentApiReference.ResourceUri)
            .And.Contain("dryRun").And.Contain("expectedVersion").And.Contain("requestId");
    }

    [Fact]
    public void Instructions_AreShortEnoughForTheClients_AndStartWithThePointerToTheReference()
    {
        // The longer line endings: a build on Windows has them
        AgentApiReference.Instructions.ReplaceLineEndings("\r\n").Length.Should().BeLessThanOrEqualTo(AgentApiReference.MaxInstructionsLength);
        AgentApiReference.Instructions.ReplaceLineEndings("\n").Split('\n')[0].Should().Contain("get_api_reference");
    }

    [Fact]
    public void UnknownOperation_ListsTheOperations()
    {
        var error = Failure("""[ { "op": "renameQuestion", "questionId": 1 } ]""");

        error.Message.Should().Contain("Unknown operation 'renameQuestion'").And.Contain("updateQuestion").And.Contain("setTourType");
    }

    [Fact]
    public void UnknownProperty_ListsWhatTheOperationTakes()
    {
        var error = Failure("""[ { "op": "moveQuestion", "questionId": 1, "tourId": 2, "index": 0 } ]""");

        error.Message.Should().Contain("Unknown property(ies): index").And.Contain("questionId, tourId, blockId, position");
    }

    [Fact]
    public void UnknownProperty_InANewTourQuestion_NamesTheEntry()
    {
        var error = Failure("""[ { "op": "addTour", "questions": [ { "set": { "text": "T" } }, { "text": "T" } ] } ]""");

        error.Message.Should().Contain("Unknown property(ies) in 'questions[1]': text. It takes: set, authors.");
    }

    [Fact]
    public void ListReplacement_IsExplained_WhereAgentsLook()
    {
        AgentApiReference.Instructions.Should().Contain("replaced as a whole");
        AgentMcpTools.ApplyChangesetDescription.Should().Contain("REPLACE the whole list");
        AgentApiReference.Text.Should().Contain("**replace the whole list**");
    }

    [Fact]
    public void MediaFields_AreExplained_WhereAgentsLook()
    {
        foreach (var text in new[] { AgentApiReference.Instructions, AgentMcpTools.ApplyChangesetDescription, AgentApiReference.Text })
        {
            text.Should().Contain("handoutUrl").And.Contain("commentAttachmentUrl")
                .And.Contain("already used in this package").And.NotContain("cannot be changed");
        }

        AgentApiReference.Text.Should().Contain("#### Media fields")
            .And.Contain("PUT /api/v1/manage/packages/{id}/questions/{questionId}/media/handout");
    }

    [Fact]
    public void MediaUpload_IsDocumented_AndImagesNoLongerNeedAReimport()
    {
        AgentApiReference.Instructions.Should().Contain("PUT /api/v1/manage/packages/{id}/questions/{questionId}/media/handout")
            .And.NotContain("cannot add images");
        AgentApiReference.Text.Should().Contain("### Media upload")
            .And.Contain("`PUT /api/v1/manage/packages/{id}/questions/{questionId}/media/{target}`")
            .And.Contain("-F \"file=@table.png\"")
            .And.NotContain("cannot create media");
    }

    [Fact]
    public void Blocks_AreEditedWithChangesets_NotByAReimport()
    {
        AgentApiReference.Instructions.Should().Contain("addBlock").And.Contain("questions, tours and blocks")
            .And.NotContain("cannot add blocks");
        AgentApiReference.Text.Should().NotContain("cannot create blocks")
            .And.Contain("`created` lists new questions, tours and blocks")
            .And.Contain("a block's is `{ id, tourId, orderIndex, name, preamble, editors, questionIds }`")
            .And.Contain("`moveTour`, `setTourType`, `addBlock`, `deleteBlock`, `moveBlock`) are rejected");
    }

    [Fact]
    public void UploadedResults_EveryField_IsDocumented_WhereAgentsLook()
    {
        AgentApiReference.Text.Should().Contain("### Uploading results")
            .And.Contain("`POST /api/v1/manage/packages/{id}/results/upload`")
            .And.Contain("`PUT /api/v1/manage/packages/{id}/results/{sourceId}/upload`");
        AgentApiReference.Instructions.Should().Contain("upload_results").And.Contain("replace_uploaded_results").And.Contain("Uploading results");
        AgentMcpTools.UploadDescription.Should().Contain(UploadedResultsParser.Format).And.Contain("get_api_reference");
        foreach (var field in UploadedResultsParser.RootFields)
        {
            AgentApiReference.Text.Should().Contain($"| `{field}` |");
            AgentMcpTools.UploadDescription.Should().Contain(field);
        }

        foreach (var field in UploadedResultsParser.TeamFields)
        {
            AgentApiReference.Text.Should().Contain($"| `teams[].{field}` |");
            AgentMcpTools.UploadDescription.Should().Contain(field);
        }
    }

    [Fact]
    public void Publishing_IsDocumented_WhereAgentsLook()
    {
        AgentApiReference.Instructions.Should().Contain("publish_package only for a package the user asked to publish").And.Contain("'notify' has no default");

        var section = AgentApiReference.Text[AgentApiReference.Text.IndexOf("### Publishing a draft", StringComparison.Ordinal)..];
        section = section[..section.IndexOf("### Tournament results", StringComparison.Ordinal)];
        section.Should().Contain("`POST /api/v1/manage/packages/{id}/publish`").And.Contain("MCP: `publish_package`");
        foreach (var field in new[] { "notify", "expectedVersion", "ignoreWarnings" })
            section.Should().Contain($"| `{field}` |");
        foreach (var outcome in Enum.GetValues<TelegramOutcome>().Cast<TelegramOutcome?>().Append(null))
        {
            section.Should().Contain($"| `{AgentApiNames.Of(outcome)}` |");
            AgentMcpTools.PublishDescription.Should().Contain(AgentApiNames.Of(outcome));
        }

        // The request of the example is accepted, and the response has the fields that the endpoint returns
        using var request = JsonDocument.Parse(Between(section, "-d '", "'"));
        PublishPackageRequest.Parse(request.RootElement).Notify.Should().BeFalse();
        using var response = JsonDocument.Parse(Between(section, "```json", "```"));
        response.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal(
            typeof(ManagePublishResponse).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)));
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal) + start.Length;
        return text[from..text.IndexOf(end, from, StringComparison.Ordinal)];
    }

    [Fact]
    public void QhubFormat_IsTheFormatDocWithItsSchema()
    {
        var text = QhubFormatReference.Text;

        text.Should().StartWith("# Package Interchange Format (`.qhub`)");
        text.Should().Contain("formatVersion").And.Contain("## JSON Schema of `package.json`");
        var schemaStart = text.LastIndexOf("```json", StringComparison.Ordinal) + "```json".Length;
        var schema = text[schemaStart..text.LastIndexOf("```", StringComparison.Ordinal)];
        using var document = JsonDocument.Parse(schema);
        document.RootElement.TryGetProperty("$schema", out _).Should().BeTrue();
    }

    [Fact]
    public void Extract_RequiresTheMarkers()
    {
        AgentApiReference.Extract("a\n<!-- agent-reference:start x -->\n## Agent API\nbody\n<!-- agent-reference:end -->\nrest")
            .Should().Be("## Agent API\nbody");

        var act = () => AgentApiReference.Extract("## Agent API without markers");
        act.Should().Throw<InvalidOperationException>();
    }
}
