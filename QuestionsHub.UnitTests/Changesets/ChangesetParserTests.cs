using System.Text.Json;
using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using Xunit;

namespace QuestionsHub.UnitTests.Changesets;

public class ChangesetParserTests
{
    private static List<ChangesetOperation> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ChangesetParser.Parse(document.RootElement);
    }

    private static ChangesetValidationException Failure(string json)
    {
        var act = () => Parse(json);
        return act.Should().Throw<ChangesetValidationException>().Which;
    }

    [Fact]
    public void ParsesEveryFieldOperation_CaseInsensitively()
    {
        var ops = Parse("""
            [
              { "op": "updateQuestion", "questionId": 1, "set": { "text": "T", "comment": null } },
              { "OP": "SetQuestionAuthors", "QuestionId": 1, "authors": [ { "id": 3 }, { "firstName": "А", "lastName": "Б" } ] },
              { "op": "updateTour", "tourId": 2, "set": { "preamble": "P" } },
              { "op": "setTourEditors", "tourId": 2, "authors": [] },
              { "op": "updateBlock", "blockId": 4, "set": { "name": "N" } },
              { "op": "setBlockEditors", "blockId": 4, "authors": [ { "id": 1 } ] },
              { "op": "updatePackage", "set": { "title": "X", "playedFrom": "2025-11-15" } },
              { "op": "setPackageEditors", "authors": [] },
              { "op": "setSharedEditors", "value": true },
              { "op": "setNumberingMode", "mode": "manual" },
              { "op": "setTags", "tags": [ "2025" ] }
            ]
            """);

        ops.Select(o => o.GetType().Name).Should().Equal(
            "UpdateQuestionOp", "SetQuestionAuthorsOp", "UpdateTourOp", "SetTourEditorsOp", "UpdateBlockOp",
            "SetBlockEditorsOp", "UpdatePackageOp", "SetPackageEditorsOp", "SetSharedEditorsOp",
            "SetNumberingModeOp", "SetTagsOp");
        ops.Select(o => o.Index).Should().Equal(Enumerable.Range(0, 11));

        var authors = ((SetQuestionAuthorsOp)ops[1]).Authors;
        authors.Should().Equal(new AuthorRef(3, null, null), new AuthorRef(null, "А", "Б"));

        var set = ((UpdateQuestionOp)ops[0]).Set;
        set.Has("TEXT").Should().BeTrue();
        set.GetString("comment").Should().BeNull();
        set.Has("answer").Should().BeFalse();
    }

    [Theory]
    [InlineData("""{}""", null)]
    [InlineData("""[]""", null)]
    [InlineData("""[ { "op": "updateQuestion", "questionId": 1, "set": { "text": "x" } }, { "op": "explode" } ]""", 1)]
    [InlineData("""[ { "op": "updateQuestion", "questionID": 1, "questionId": 2, "set": { "text": "x" } } ]""", 0)]
    [InlineData("""[ { "op": "updateQuestion", "questionId": 1, "set": { "text": "x" }, "extra": 1 } ]""", 0)]
    [InlineData("""[ { "op": "updateQuestion", "questionId": "1", "set": { "text": "x" } } ]""", 0)]
    [InlineData("""[ { "op": "updateQuestion", "questionId": 1, "set": {} } ]""", 0)]
    [InlineData("""[ { "op": "updateQuestion", "questionId": 1 } ]""", 0)]
    [InlineData("""[ { "op": "setQuestionAuthors", "questionId": 1, "authors": [ { "id": 1, "firstName": "А" } ] } ]""", 0)]
    [InlineData("""[ { "op": "setQuestionAuthors", "questionId": 1, "authors": [ {} ] } ]""", 0)]
    [InlineData("""[ { "op": "setQuestionAuthors", "questionId": 1, "authors": [ { "id": 3, "ID": 17 } ] } ]""", 0)]
    [InlineData("""[ { "op": "setQuestionAuthors", "questionId": 1, "authors": [ { "firstName": "А", "FirstName": "Б", "lastName": "В" } ] } ]""", 0)]
    [InlineData("""[ { "op": "setQuestionAuthors", "questionId": 1, "authors": [ "Анна" ] } ]""", 0)]
    [InlineData("""[ { "op": "setSharedEditors", "value": "yes" } ]""", 0)]
    [InlineData("""[ { "op": "setTags", "tags": [ 5 ] } ]""", 0)]
    [InlineData("""[ { "op": "deleteQuestion", "questionId": 0 } ]""", 0)]
    [InlineData("""[ { "op": "addQuestion", "tourId": 1, "blockId": 0 } ]""", 0)]
    [InlineData("""[ { "op": "addQuestion", "tourId": 1, "position": -1 } ]""", 0)]
    [InlineData("""[ { "op": "moveTour", "tourId": 1 } ]""", 0)]
    [InlineData("""[ { "op": "addTour", "questions": [ { "text": "x" } ] } ]""", 0)]
    [InlineData("""[ { "op": "addTour", "questions": {} } ]""", 0)]
    public void RejectsMalformedRequests_WithTheOperationIndex(string json, int? expectedIndex)
    {
        Failure(json).OperationIndex.Should().Be(expectedIndex);
    }

    [Fact]
    public void RejectsTooManyOperations()
    {
        var ops = string.Join(",", Enumerable.Repeat("""{ "op": "setSharedEditors", "value": true }""", ChangesetParser.MaxOperations + 1));
        Failure($"[{ops}]").OperationIndex.Should().BeNull();
    }

    [Fact]
    public void RejectsTooManyAuthors()
    {
        var authors = string.Join(",", Enumerable.Range(1, ChangesetParser.MaxAuthorRefs + 1).Select(i => $$"""{ "id": {{i}} }"""));
        Failure($$"""[ { "op": "setPackageEditors", "authors": [{{authors}}] } ]""").OperationIndex.Should().Be(0);
    }

    [Fact]
    public void ParsesBlockOperations()
    {
        var ops = Parse("""
            [
              { "op": "addBlock", "tourId": 1 },
              { "op": "AddBlock", "tourId": 1, "position": 0, "set": { "name": "Н" }, "editors": [ { "id": 2 } ], "questionIds": [ 5, 3 ] },
              { "op": "addBlock", "tourId": 1, "questionIds": [] },
              { "op": "addBlock", "tourId": 1, "questionIds": null },
              { "op": "deleteBlock", "blockId": 7 },
              { "op": "moveBlock", "blockId": 7, "position": 2 }
            ]
            """);

        ops[0].Should().Be(new AddBlockOp(0, 1, null, null, null, null));
        var full = (AddBlockOp)ops[1];
        (full.TourId, full.Position).Should().Be((1, 0));
        full.Set!.GetString("name").Should().Be("Н");
        full.Editors.Should().Equal(new AuthorRef(2, null, null));
        full.QuestionIds.Should().Equal(5, 3);
        ((AddBlockOp)ops[2]).QuestionIds.Should().NotBeNull().And.BeEmpty("[] is given, unlike an omitted list");
        ((AddBlockOp)ops[3]).QuestionIds.Should().BeNull();
        ops[4].Should().Be(new DeleteBlockOp(4, 7));
        ops[5].Should().Be(new MoveBlockOp(5, 7, 2));
    }

    [Theory]
    [InlineData("""[ { "op": "addBlock" } ]""", "Missing required property 'tourId'")]
    [InlineData("""[ { "op": "addBlock", "tourId": 0 } ]""", "'tourId' must be a positive integer id")]
    [InlineData("""[ { "op": "addBlock", "tourId": 1, "position": -1 } ]""", "'position' must be a non-negative integer")]
    [InlineData("""[ { "op": "addBlock", "tourId": 1, "questionIds": 5 } ]""", "'questionIds' must be an array of positive integer ids")]
    [InlineData("""[ { "op": "addBlock", "tourId": 1, "questionIds": [ 1, 0 ] } ]""", "'questionIds' must be an array of positive integer ids")]
    [InlineData("""[ { "op": "addBlock", "tourId": 1, "questionIds": [ "1" ] } ]""", "'questionIds' must be an array of positive integer ids")]
    [InlineData("""[ { "op": "addBlock", "tourId": 1, "questionIds": [ 4, 9, 4 ] } ]""", "Id 4 is listed twice in 'questionIds'")]
    [InlineData("""[ { "op": "addBlock", "tourId": 1, "set": {} } ]""", "'set' must contain at least one field")]
    [InlineData("""[ { "op": "addBlock", "tourId": 1, "blockId": 2 } ]""", "Unknown property(ies): blockId. This operation takes: tourId, position, set, editors, questionIds")]
    [InlineData("""[ { "op": "deleteBlock" } ]""", "Missing required property 'blockId'")]
    [InlineData("""[ { "op": "deleteBlock", "blockId": 1, "position": 0 } ]""", "Unknown property(ies): position")]
    [InlineData("""[ { "op": "moveBlock", "blockId": 1 } ]""", "Missing required property 'position'")]
    [InlineData("""[ { "op": "moveBlock", "blockId": 1, "position": null } ]""", "Missing required property 'position'")]
    [InlineData("""[ { "op": "moveBlock", "blockId": 1, "position": 0, "tourId": 2 } ]""", "Unknown property(ies): tourId")]
    public void RejectsMalformedBlockOperations(string json, string message)
    {
        var error = Failure(json);

        error.OperationIndex.Should().Be(0);
        error.Message.Should().Contain(message);
    }

    [Fact]
    public void RejectsTooManyBlockQuestionIds()
    {
        var ids = string.Join(",", Enumerable.Range(1, ChangesetParser.MaxBlockQuestionIds + 1));
        Failure($$"""[ { "op": "addBlock", "tourId": 1, "questionIds": [{{ids}}] } ]""").Message.Should().Contain("At most 200");
    }

    [Fact]
    public void FieldSet_RejectsUnknownKeysAndWrongTypes()
    {
        var set = ((UpdateQuestionOp)Parse("""[ { "op": "updateQuestion", "questionId": 1, "set": { "txt": "x", "answer": 5 } } ]""")[0]).Set;

        var unknown = () => set.EnsureOnly("text", "answer");
        unknown.Should().Throw<ChangesetValidationException>().WithMessage("*txt*");

        var wrongType = () => set.GetString("answer");
        wrongType.Should().Throw<ChangesetValidationException>();
    }
}
