using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using Xunit;

namespace QuestionsHub.UnitTests.Changesets;

/// <summary>Block operations: addBlock, deleteBlock, moveBlock.</summary>
public class ChangesetEngineBlockTests : ChangesetTestBase
{
    private static async Task<ChangesetValidationException> Rejects(Session session, string json)
    {
        var act = () => Apply(session, json);
        return (await act.Should().ThrowAsync<ChangesetValidationException>()).Which;
    }

    /// <summary>ids of a ЩДК package with tour A (four root questions «1»–«4») and tour B (one root question «5»).</summary>
    private sealed record FourIds(int PackageId, int TourA, int TourB, int Q1, int Q2, int Q3, int Q4, int Q5, int PetroId);

    private async Task<FourIds> SeedFour()
    {
        using var context = DbFactory.CreateDbContext();
        var petro = new Author { FirstName = "Петро", LastName = "Блоковий" };
        var questions = Enumerable.Range(1, 4)
            .Select(i => new Question { OrderIndex = i - 1, Number = $"{i}", Text = $"Q{i}", Answer = "А" })
            .ToList();
        var q5 = new Question { OrderIndex = 0, Number = "5", Text = "Q5", Answer = "А" };
        var tourA = new Tour { OrderIndex = 0, Number = "1", Questions = questions };
        var tourB = new Tour { OrderIndex = 1, Number = "2", Questions = [q5] };
        context.Authors.Add(petro);
        context.Packages.Add(new Package
        {
            Title = "Блоки", Type = PackageType.Www, NumberingMode = QuestionNumberingMode.Global,
            TotalQuestions = 5, Tours = [tourA, tourB]
        });
        await context.SaveChangesAsync();
        return new FourIds(tourA.PackageId, tourA.Id, tourB.Id,
            questions[0].Id, questions[1].Id, questions[2].Id, questions[3].Id, q5.Id, petro.Id);
    }

    /// <summary>A tour's blocks in order, each as (name, its questions' texts in order).</summary>
    private async Task<List<(string? Name, List<string> Texts)>> Blocks(int packageId, int tourId)
    {
        var tour = (await LoadPackage(packageId)).Tours.Single(t => t.Id == tourId);
        return tour.Blocks.OrderBy(b => b.OrderIndex)
            .Select(b => (b.Name, tour.Questions.Where(q => q.BlockId == b.Id).OrderBy(q => q.OrderIndex).Select(q => q.Text).ToList()))
            .ToList();
    }

    /// <summary>Every question of the package as (text, number), in tour and display order.</summary>
    private async Task<List<(string Text, string Number)>> Numbers(int packageId)
    {
        var package = await LoadPackage(packageId);
        return package.Tours.OrderBy(t => t.OrderIndex)
            .SelectMany(t => t.Questions
                .OrderBy(q => q.BlockId == null ? int.MaxValue : t.Blocks.Single(b => b.Id == q.BlockId).OrderIndex)
                .ThenBy(q => q.OrderIndex)
                .Select(q => (q.Text, q.Number)))
            .ToList();
    }

    private static readonly (string, string)[] UnchangedNumbers = [("Q1", "1"), ("Q2", "2"), ("Q3", "3"), ("Q4", "4"), ("Q5", "5")];

    #region addBlock

    [Fact]
    public async Task AddBlock_TourWithoutBlocks_TakesAllItsQuestions_NumbersUnchanged()
    {
        var ids = await SeedWww();

        var changes = await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.Tour1}}, "set": { "name": " Перший ", "preamble": "Вступ" },
                "editors": [ { "id": {{ids.PetroId}} } ] } ]
            """);

        var package = await LoadPackage(ids.PackageId);
        var tour = package.Tours.Single(t => t.Id == ids.Tour1);
        var block = tour.Blocks.Should().ContainSingle().Subject;
        block.Name.Should().Be("Перший");
        block.Preamble.Should().Be("Вступ");
        block.OrderIndex.Should().Be(0);
        block.Editors.Select(a => a.Id).Should().Equal(ids.PetroId);
        tour.Questions.Should().OnlyContain(q => q.BlockId == block.Id);
        tour.Questions.OrderBy(q => q.OrderIndex).Select(q => (q.Text, q.Number)).Should().Equal(("Перше", "1"), ("Друге", "2"));
        (await LoadQuestion(ids.Q1)).Authors.Select(a => a.Id).Should().Equal([ids.AnnaId], "question authors are not changed");
        (await LoadQuestion(ids.Q2)).Authors.Should().BeEmpty();

        var added = changes.Single(c => c.Kind == "added");
        added.Entity.Should().Be("block");
        added.OperationIndex.Should().Be(0);
        added.Id.Should().Be(block.Id);
        added.Label.Should().Be("Тур 1, блок «Перший»");
        added.Snapshot!["id"]!.GetValue<int>().Should().Be(block.Id);
        added.Snapshot["tourId"]!.GetValue<int>().Should().Be(ids.Tour1);
        added.Snapshot["name"]!.GetValue<string>().Should().Be("Перший");
        added.Snapshot["editors"]!.AsArray().Single()!["id"]!.GetValue<int>().Should().Be(ids.PetroId);
        added.Snapshot["questionIds"]!.AsArray().Select(n => n!.GetValue<int>()).Should().Equal(ids.Q1, ids.Q2);

        var locations = changes.Where(c => c.Field == "location").ToList();
        locations.Select(c => c.Id).Should().Equal(ids.Q1, ids.Q2);
        locations.Should().OnlyContain(c => c.OperationIndex == 0
            && c.Before!["blockId"] == null && c.After!["blockId"]!.GetValue<int>() == block.Id
            && c.After["tourId"]!.GetValue<int>() == ids.Tour1);
        locations.Select(c => c.After!["position"]!.GetValue<int>()).Should().Equal(0, 1);
        changes.Should().NotContain(c => c.Field == "number", "the numbers do not change");
        changes.Should().NotContain(c => c.Field == "name" || c.Field == "editors", "a new block's fields are in its snapshot");
    }

    [Fact]
    public async Task AddBlock_Twice_SplitsATourIntoTwoBlocks_InOneChangeset()
    {
        var ids = await SeedFour();

        var changes = await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "Перший" } },
              { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "Другий" }, "questionIds": [ {{ids.Q4}}, {{ids.Q3}} ] } ]
            """);

        (await Blocks(ids.PackageId, ids.TourA)).Should().BeEquivalentTo(
            new[] { ("Перший", new List<string> { "Q1", "Q2" }), ("Другий", new List<string> { "Q3", "Q4" }) },
            o => o.WithStrictOrdering(), "the listed questions keep their order in the tour");
        (await Numbers(ids.PackageId)).Should().Equal(UnchangedNumbers);

        var added = changes.Where(c => c.Kind == "added").ToList();
        added.Select(c => (c.OperationIndex, c.Entity)).Should().Equal((0, "block"), (1, "block"));
        added.Should().OnlyContain(c => c.Id > 0);
        added[0].Snapshot!["questionIds"]!.AsArray().Select(n => n!.GetValue<int>()).Should().Equal(ids.Q1, ids.Q2);
        added[1].Snapshot!["questionIds"]!.AsArray().Select(n => n!.GetValue<int>()).Should().Equal(ids.Q3, ids.Q4);

        var q3Moves = changes.Where(c => c.Field == "location" && c.Id == ids.Q3).ToList();
        q3Moves.Select(c => c.OperationIndex).Should().Equal(0, 1);
        q3Moves[1].Before!["blockId"]!.GetValue<int>().Should().Be(added[0].Id!.Value, "it was in the block the first operation added");
        q3Moves[1].After!["blockId"]!.GetValue<int>().Should().Be(added[1].Id!.Value);
        q3Moves[1].After!["position"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task AddBlock_AtAPosition_GoesBeforeExistingBlocks_AndRenumbers()
    {
        var ids = await SeedFour();
        await ApplyAndSave(ids.PackageId, $$"""[ { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "Старий" } } ]""");
        var existing = (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.TourA).Blocks.Single().Id;

        var changes = await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.TourA}}, "position": 0, "set": { "name": "Новий" }, "questionIds": [ {{ids.Q3}}, {{ids.Q4}} ] } ]
            """);

        (await Blocks(ids.PackageId, ids.TourA)).Select(b => b.Name).Should().Equal("Новий", "Старий");
        (await Numbers(ids.PackageId)).Should().Equal(("Q3", "1"), ("Q4", "2"), ("Q1", "3"), ("Q2", "4"), ("Q5", "5"));
        changes.Should().Contain(c => c.Entity == "block" && c.Id == existing && c.Field == "orderIndex" && c.OperationIndex == 0
            && c.Before!.GetValue<int>() == 0 && c.After!.GetValue<int>() == 1);
        changes.Should().Contain(c => c.Id == ids.Q3 && c.Field == "number" && c.OperationIndex == null);
    }

    [Fact]
    public async Task AddBlock_WithoutQuestionIds_InATourWithBlocks_IsEmpty_AndPositionsBeyondTheEndAppend()
    {
        var ids = await SeedWww();

        await ApplyAndSave(ids.PackageId, $$"""[ { "op": "addBlock", "tourId": {{ids.Tour2}}, "position": 99 } ]""");

        var tour = (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.Tour2);
        tour.Blocks.OrderBy(b => b.OrderIndex).Select(b => b.Id == ids.Block).Should().Equal(true, false);
        tour.Questions.Single().BlockId.Should().Be(ids.Block);
    }

    [Fact]
    public async Task AddBlock_QuestionIds_AreValidated()
    {
        var ids = await SeedWww();
        using var session = await Open(ids.PackageId);

        (await Rejects(session, $$"""[ { "op": "addBlock", "tourId": {{ids.Tour1}}, "questionIds": [ {{ids.Q1}} ] } ]"""))
            .Message.Should().Contain("omit 'questionIds'");
        (await Rejects(session, $$"""[ { "op": "addBlock", "tourId": {{ids.Tour1}}, "questionIds": [] } ]"""))
            .Message.Should().Contain("omit 'questionIds'", "[] counts as given");
        (await Rejects(session, $$"""[ { "op": "addBlock", "tourId": {{ids.Tour2}}, "questionIds": [ {{ids.Q1}} ] } ]"""))
            .Message.Should().Contain($"Question {ids.Q1} is not in tour {ids.Tour2}");
        (await Rejects(session, $$"""[ { "op": "addBlock", "tourId": {{ids.Tour2}}, "questionIds": [ 999999 ] } ]"""))
            .Message.Should().Contain("Question 999999 not found");
        (await Rejects(session, $$"""[ { "op": "addBlock", "tourId": 999999 } ]""")).Message.Should().Contain("Tour 999999 not found");
    }

    [Fact]
    public async Task AddBlock_CannotTakeAQuestionAddedInTheSameChangeset_ById()
    {
        var ids = await SeedWww();
        int nextQuestionId;
        using (var context = DbFactory.CreateDbContext())
            nextQuestionId = await context.Questions.MaxAsync(q => q.Id) + 1;
        using var session = await Open(ids.PackageId);

        (await Rejects(session, $$"""
            [ { "op": "addQuestion", "tourId": {{ids.Tour2}}, "blockId": {{ids.Block}} },
              { "op": "addBlock", "tourId": {{ids.Tour2}}, "questionIds": [ {{nextQuestionId}} ] } ]
            """)).OperationIndex.Should().Be(1);
    }

    [Fact]
    public async Task AddBlock_OnATourWithoutBlocks_AlsoTakesQuestionsAddedEarlier()
    {
        var ids = await SeedWww();

        var changes = await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addQuestion", "tourId": {{ids.Tour1}}, "set": { "text": "Нове", "answer": "Н" } },
              { "op": "addBlock", "tourId": {{ids.Tour1}} } ]
            """);

        var tour = (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.Tour1);
        var block = tour.Blocks.Single();
        tour.Questions.Should().HaveCount(3).And.OnlyContain(q => q.BlockId == block.Id);
        changes.Single(c => c.Entity == "block").Snapshot!["questionIds"]!.AsArray().Should().HaveCount(3)
            .And.OnlyContain(n => n != null && n.GetValue<int>() > 0);
    }

    #endregion

    /// <summary>Tour A split into saved blocks «А» (Q1, Q2) and «Б» (Q3, Q4); returns their ids.</summary>
    private async Task<(int A, int B)> SplitTourA(FourIds ids)
    {
        await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "А" } },
              { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "Б" }, "questionIds": [ {{ids.Q3}}, {{ids.Q4}} ] } ]
            """);
        var blocks = (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.TourA).Blocks;
        return (blocks.Single(b => b.Name == "А").Id, blocks.Single(b => b.Name == "Б").Id);
    }

    [Fact]
    public async Task QuestionMovedToAnotherSavedBlock_ThenTakenByANewBlock_EndsInTheNewBlock()
    {
        // moveQuestion changes the foreign key; the new block is set by navigation only. The change tracker
        // must not let the earlier foreign key change pull the question back into block «Б».
        var ids = await SeedFour();
        var (_, b) = await SplitTourA(ids);
        const string operations = """
            [ { "op": "moveQuestion", "questionId": {Q1}, "tourId": {T}, "blockId": {B} },
              { "op": "addBlock", "tourId": {T}, "set": { "name": "Новий" }, "questionIds": [ {Q1} ] } ]
            """;
        var json = operations.Replace("{Q1}", $"{ids.Q1}").Replace("{T}", $"{ids.TourA}").Replace("{B}", $"{b}");

        using (var session = await Open(ids.PackageId))
        {
            await Apply(session, json);
            var preview = ChangeFormatter.ToDtos(session.Engine.Changes, session.Package, session.Context);
            preview.Single(c => c.Kind == "added").Snapshot!["questionIds"]!.AsArray().Select(n => n!.GetValue<int>())
                .Should().Equal(ids.Q1);
            session.Package.Tours.Single(t => t.Id == ids.TourA).Questions.Single(q => q.Id == ids.Q1).Block!.Name.Should().Be("Новий");
        }

        var changes = await ApplyAndSave(ids.PackageId, json);

        var added = changes.Single(c => c.Kind == "added");
        added.Snapshot!["questionIds"]!.AsArray().Select(n => n!.GetValue<int>()).Should().Equal(ids.Q1);
        changes.Where(c => c.Field == "location" && c.Id == ids.Q1).Last().After!["blockId"]!.GetValue<int>().Should().Be(added.Id!.Value);
        (await LoadQuestion(ids.Q1)).BlockId.Should().Be(added.Id!.Value);
        (await Blocks(ids.PackageId, ids.TourA)).Select(x => (x.Name, x.Texts.Count)).Should().Equal(("А", 1), ("Б", 2), ("Новий", 1));
    }

    [Fact]
    public async Task QuestionTakenByANewBlock_ThenMovedToASavedBlockOrAnotherTour_EndsThere()
    {
        var ids = await SeedFour();
        var (a, _) = await SplitTourA(ids);

        await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "Новий" }, "questionIds": [ {{ids.Q3}}, {{ids.Q4}} ] },
              { "op": "moveQuestion", "questionId": {{ids.Q3}}, "tourId": {{ids.TourA}}, "blockId": {{a}} },
              { "op": "moveQuestion", "questionId": {{ids.Q4}}, "tourId": {{ids.TourB}} } ]
            """);

        var q3 = await LoadQuestion(ids.Q3);
        q3.BlockId.Should().Be(a);
        var q4 = await LoadQuestion(ids.Q4);
        (q4.TourId, q4.BlockId).Should().Be((ids.TourB, (int?)null));
        (await Blocks(ids.PackageId, ids.TourA)).Single(x => x.Name == "Новий").Texts.Should().BeEmpty();
    }

    #region deleteBlock

    [Fact]
    public async Task DeleteBlock_TheToursOnlyBlock_ReturnsItsQuestionsToTheTour()
    {
        var ids = await SeedWww();

        var changes = await ApplyAndSave(ids.PackageId, $$"""[ { "op": "deleteBlock", "blockId": {{ids.Block}} } ]""");

        using (var check = DbFactory.CreateDbContext())
            (await check.Blocks.AnyAsync(b => b.Id == ids.Block)).Should().BeFalse();
        var moved = await LoadQuestion(ids.Q3);
        moved.BlockId.Should().BeNull();
        moved.Number.Should().Be("3");
        moved.Authors.Select(a => a.Id).Should().Equal(ids.PetroId);

        var deleted = changes.Single(c => c.Kind == "deleted");
        deleted.Entity.Should().Be("block");
        deleted.Id.Should().Be(ids.Block);
        deleted.Label.Should().Be("Тур 2, блок «Блок»");
        deleted.Snapshot!["name"]!.GetValue<string>().Should().Be("Блок");
        deleted.Snapshot["tourId"]!.GetValue<int>().Should().Be(ids.Tour2);
        deleted.Snapshot["editors"]!.AsArray().Single()!["id"]!.GetValue<int>().Should().Be(ids.PetroId);
        deleted.Snapshot["questionIds"]!.AsArray().Select(n => n!.GetValue<int>()).Should().Equal(ids.Q3);

        var location = changes.Single(c => c.Field == "location");
        location.Id.Should().Be(ids.Q3);
        location.Before!["blockId"]!.GetValue<int>().Should().Be(ids.Block);
        location.After!["blockId"].Should().BeNull();
        location.After["tourId"]!.GetValue<int>().Should().Be(ids.Tour2);
    }

    [Fact]
    public async Task DeleteBlock_NotEmpty_AndNotTheOnlyBlock_IsRejected()
    {
        var ids = await SeedFour();
        await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.TourA}} }, { "op": "addBlock", "tourId": {{ids.TourA}}, "questionIds": [ {{ids.Q4}} ] } ]
            """);
        var first = (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.TourA).Blocks.Single(b => b.OrderIndex == 0).Id;
        using var session = await Open(ids.PackageId);

        var error = await Rejects(session, $$"""[ { "op": "deleteBlock", "blockId": {{first}} } ]""");

        error.Message.Should().Contain("3 question(s)").And.Contain("moveQuestion").And.Contain("deleteQuestion");
    }

    [Fact]
    public async Task DeleteBlock_Empty_ReindexesTheOtherBlocks()
    {
        var ids = await SeedFour();
        await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "Повний" } },
              { "op": "addBlock", "tourId": {{ids.TourA}}, "position": 0, "set": { "name": "Порожній" }, "questionIds": [] } ]
            """);
        var blocks = (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.TourA).Blocks;
        var empty = blocks.Single(b => b.Name == "Порожній").Id;
        var full = blocks.Single(b => b.Name == "Повний");
        full.OrderIndex.Should().Be(1);

        var changes = await ApplyAndSave(ids.PackageId, $$"""[ { "op": "deleteBlock", "blockId": {{empty}} } ]""");

        (await Blocks(ids.PackageId, ids.TourA)).Should().ContainSingle().Which.Name.Should().Be("Повний");
        (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.TourA).Blocks.Single().OrderIndex.Should().Be(0);
        changes.Should().Contain(c => c.Entity == "block" && c.Id == full.Id && c.Field == "orderIndex"
            && c.Before!.GetValue<int>() == 1 && c.After!.GetValue<int>() == 0);
        changes.Single(c => c.Kind == "deleted").Snapshot!["questionIds"]!.AsArray().Should().BeEmpty();
        (await Numbers(ids.PackageId)).Should().Equal(UnchangedNumbers);
    }

    [Fact]
    public async Task QuestionsMovedIntoANewBlock_StayThere_WhenTheirOldBlockIsDeleted()
    {
        // Deleting a block cascades (SET NULL) to its questions; the ones just moved to the new block
        // (still listed in the old block's Questions collection) must not be caught by it.
        var ids = await SeedFour();
        await ApplyAndSave(ids.PackageId, $$"""[ { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "Старий" } } ]""");
        var old = (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.TourA).Blocks.Single().Id;

        await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "Новий" },
                "questionIds": [ {{ids.Q1}}, {{ids.Q2}}, {{ids.Q3}}, {{ids.Q4}} ] },
              { "op": "deleteBlock", "blockId": {{old}} } ]
            """);

        var tour = (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.TourA);
        var block = tour.Blocks.Should().ContainSingle().Subject;
        block.Name.Should().Be("Новий");
        block.OrderIndex.Should().Be(0);
        tour.Questions.Should().OnlyContain(q => q.BlockId == block.Id);
        (await Numbers(ids.PackageId)).Should().Equal(UnchangedNumbers);
    }

    [Fact]
    public async Task QuestionMovedOutOfABlockIntoAnotherTour_KeepsItsNewBlock_WhenTheOldTourIsDeleted()
    {
        var ids = await SeedWww();
        int tour1Block;
        using (var context = DbFactory.CreateDbContext())
        {
            var block = new Block { TourId = ids.Tour1, OrderIndex = 0, Name = "Блок туру 1" };
            context.Blocks.Add(block);
            await context.SaveChangesAsync();
            foreach (var question in context.Questions.Where(q => q.TourId == ids.Tour1))
                question.BlockId = block.Id;
            await context.SaveChangesAsync();
            tour1Block = block.Id;
        }

        await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "moveQuestion", "questionId": {{ids.Q3}}, "tourId": {{ids.Tour1}}, "blockId": {{tour1Block}} },
              { "op": "deleteTour", "tourId": {{ids.Tour2}} } ]
            """);

        var moved = await LoadQuestion(ids.Q3);
        moved.TourId.Should().Be(ids.Tour1);
        moved.BlockId.Should().Be(tour1Block);
    }

    #endregion

    #region moveBlock

    [Fact]
    public async Task MoveBlock_Reorders_AndQuestionNumbersFollow()
    {
        var ids = await SeedFour();
        await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "А" } },
              { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "Б" }, "questionIds": [ {{ids.Q3}}, {{ids.Q4}} ] } ]
            """);
        var blocks = (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.TourA).Blocks;
        var a = blocks.Single(b => b.Name == "А").Id;
        var b = blocks.Single(b => b.Name == "Б").Id;

        var changes = await ApplyAndSave(ids.PackageId, $$"""[ { "op": "moveBlock", "blockId": {{b}}, "position": 0 } ]""");

        (await Blocks(ids.PackageId, ids.TourA)).Select(x => x.Name).Should().Equal("Б", "А");
        (await Numbers(ids.PackageId)).Should().Equal(("Q3", "1"), ("Q4", "2"), ("Q1", "3"), ("Q2", "4"), ("Q5", "5"));
        changes.Where(c => c.Entity == "block").Select(c => (c.Id, c.Field, c.OperationIndex, c.Before!.GetValue<int>(), c.After!.GetValue<int>()))
            .Should().BeEquivalentTo(new[] { ((int?)b, "orderIndex", (int?)0, 1, 0), ((int?)a, "orderIndex", (int?)0, 0, 1) });
        changes.Single(c => c.Id == b && c.Entity == "block").Label.Should().Be("Тур 1, блок «Б»");
    }

    [Fact]
    public async Task MoveBlock_ToItsOwnPosition_ChangesNothing()
    {
        var ids = await SeedWww();
        using var session = await Open(ids.PackageId);

        await Apply(session, $$"""[ { "op": "moveBlock", "blockId": {{ids.Block}}, "position": 5 } ]""");

        session.Engine.Changes.Should().BeEmpty();
    }

    #endregion

    #region Guards and identity

    [Fact]
    public async Task BlockOperations_AreRejected_InSvoyaGra()
    {
        var ids = await SeedShvager();

        foreach (var json in new[]
        {
            $$"""[ { "op": "addBlock", "tourId": {{ids.Theme1}} } ]""",
            """[ { "op": "deleteBlock", "blockId": 1 } ]""",
            """[ { "op": "moveBlock", "blockId": 1, "position": 0 } ]""",
        })
        {
            using var session = await Open(ids.PackageId);
            (await Rejects(session, json)).Message.Should().Be("Своя гра packages have no blocks.", json);
        }
    }

    [Fact]
    public async Task BlockOperations_AreRejected_WhenResultsAreAttached()
    {
        var ids = await SeedWww();

        foreach (var json in new[]
        {
            $$"""[ { "op": "addBlock", "tourId": {{ids.Tour1}} } ]""",
            $$"""[ { "op": "deleteBlock", "blockId": {{ids.Block}} } ]""",
            $$"""[ { "op": "moveBlock", "blockId": {{ids.Block}}, "position": 0 } ]""",
        })
        {
            using var session = await Open(ids.PackageId, hasResults: true);
            (await Rejects(session, json)).Message.Should().Contain("results").And.Contain("blocks", json);
        }
    }

    [Fact]
    public async Task NewBlocks_CannotBeAddressedById_LaterInTheChangeset()
    {
        var ids = await SeedWww();
        int nextBlockId;
        using (var context = DbFactory.CreateDbContext())
            nextBlockId = await context.Blocks.MaxAsync(b => b.Id) + 1;

        foreach (var (json, message) in new[]
        {
            ($$"""[ { "op": "addBlock", "tourId": {{ids.Tour1}} }, { "op": "updateBlock", "blockId": {{nextBlockId}}, "set": { "name": "x" } } ]""",
                $"Block {nextBlockId} not found"),
            ($$"""[ { "op": "addBlock", "tourId": {{ids.Tour1}} }, { "op": "deleteBlock", "blockId": {{nextBlockId}} } ]""",
                $"Block {nextBlockId} not found"),
            ($$"""[ { "op": "addBlock", "tourId": {{ids.Tour1}} }, { "op": "moveQuestion", "questionId": {{ids.Q3}}, "tourId": {{ids.Tour1}}, "blockId": {{nextBlockId}} } ]""",
                "does not belong"),
            ($$"""[ { "op": "addBlock", "tourId": {{ids.Tour1}} }, { "op": "addQuestion", "tourId": {{ids.Tour1}} } ]""",
                "cannot be referenced until it is applied"),
        })
        {
            using var session = await Open(ids.PackageId);
            var error = await Rejects(session, json);
            error.OperationIndex.Should().Be(1, json);
            error.Message.Should().Contain(message);
        }
    }

    [Fact]
    public async Task AddedBlock_DroppedWithItsTour_LeavesNoTrace()
    {
        var ids = await SeedWww();

        var changes = await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.Tour1}}, "set": { "name": "Тимчасовий" } },
              { "op": "deleteTour", "tourId": {{ids.Tour1}} } ]
            """);

        changes.Should().NotContain(c => c.Kind == "added");
        changes.Should().NotContain(c => c.Field == "location", "the moves into a block that was never saved did not happen");
        var snapshot = changes.Single(c => c.Kind == "deleted").Snapshot!;
        snapshot["blocks"]!.AsArray().Should().BeEmpty();
        snapshot["questions"]!.AsArray().Should().HaveCount(2).And.OnlyContain(q => q!["blockId"] == null);
        using var check = DbFactory.CreateDbContext();
        (await check.Blocks.AnyAsync(b => b.Name == "Тимчасовий")).Should().BeFalse();
        (await check.Questions.AnyAsync(q => q.Id == ids.Q1)).Should().BeFalse();
    }

    [Fact]
    public async Task AddedBlock_DroppedWithATourThatHadBlocks_SnapshotShowsTheQuestionsInTheirSavedBlock()
    {
        var ids = await SeedWww();

        var changes = await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.Tour2}}, "set": { "name": "Тимчасовий" }, "questionIds": [ {{ids.Q3}} ] },
              { "op": "deleteTour", "tourId": {{ids.Tour2}} } ]
            """);

        changes.Should().NotContain(c => c.Kind == "added").And.NotContain(c => c.Field == "location");
        var snapshot = changes.Single(c => c.Kind == "deleted").Snapshot!;
        snapshot["blocks"]!.AsArray().Select(b => b!["id"]!.GetValue<int>()).Should().Equal(ids.Block);
        snapshot["questions"]!.AsArray().Single()!["blockId"]!.GetValue<int>().Should().Be(ids.Block);
    }

    [Fact]
    public async Task QuestionMovedOutOfADroppedBlock_KeepsOneMoveRecord_FromWhereItWas()
    {
        var ids = await SeedWww();

        var changes = await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.Tour2}}, "set": { "name": "Тимчасовий" }, "questionIds": [ {{ids.Q3}} ] },
              { "op": "moveQuestion", "questionId": {{ids.Q3}}, "tourId": {{ids.Tour1}}, "position": 0 },
              { "op": "deleteTour", "tourId": {{ids.Tour2}} } ]
            """);

        var moved = await LoadQuestion(ids.Q3);
        (moved.TourId, moved.BlockId).Should().Be((ids.Tour1, (int?)null));
        var location = changes.Should().ContainSingle(c => c.Field == "location").Subject;
        location.OperationIndex.Should().Be(1);
        location.Id.Should().Be(ids.Q3);
        (location.Before!["tourId"]!.GetValue<int>(), location.Before["blockId"]!.GetValue<int>()).Should().Be((ids.Tour2, ids.Block));
        location.After!["tourId"]!.GetValue<int>().Should().Be(ids.Tour1);
        location.After["blockId"].Should().BeNull();
        location.After["position"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task DeletedQuestion_FromANewBlock_HasThatBlocksIdInItsSnapshot()
    {
        var ids = await SeedFour();

        var changes = await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.TourA}} }, { "op": "deleteQuestion", "questionId": {{ids.Q2}} } ]
            """);

        var block = changes.Single(c => c.Kind == "added");
        changes.Single(c => c.Kind == "deleted").Snapshot!["blockId"]!.GetValue<int>().Should().Be(block.Id!.Value);
    }

    [Fact]
    public async Task DryRun_OfEveryBlockOperation_WritesNothing_AndReportsNewBlocksWithoutIds()
    {
        var ids = await SeedFour();
        await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "А" } },
              { "op": "addBlock", "tourId": {{ids.TourA}}, "set": { "name": "Б" }, "questionIds": [ {{ids.Q4}} ] } ]
            """);
        var before = await LoadPackage(ids.PackageId);
        var a = before.Tours.Single(t => t.Id == ids.TourA).Blocks.Single(b => b.Name == "А").Id;
        var b = before.Tours.Single(t => t.Id == ids.TourA).Blocks.Single(b => b.Name == "Б").Id;
        var blocksBefore = await Blocks(ids.PackageId, ids.TourA);

        using (var session = await Open(ids.PackageId))
        {
            await Apply(session, $$"""
                [ { "op": "addBlock", "tourId": {{ids.TourB}}, "set": { "name": "В" } },
                  { "op": "addBlock", "tourId": {{ids.TourA}}, "position": 0, "questionIds": [ {{ids.Q1}}, {{ids.Q4}} ] },
                  { "op": "deleteBlock", "blockId": {{b}} },
                  { "op": "moveBlock", "blockId": {{a}}, "position": 0 } ]
                """);

            var preview = ChangeFormatter.ToDtos(session.Engine.Changes, session.Package, session.Context);
            preview.Where(c => c.Kind == "added").Should().HaveCount(2)
                .And.OnlyContain(c => c.Id == null && c.Snapshot!["id"] == null);
            preview.Single(c => c.Kind == "deleted").Id.Should().Be(b);
            preview.Where(c => c.Field == "location" && c.OperationIndex == 1)
                .Should().OnlyContain(c => c.After!["blockId"] == null, "a new block has no id in a dry run");
        }

        (await Blocks(ids.PackageId, ids.TourA)).Should().BeEquivalentTo(blocksBefore, o => o.WithStrictOrdering());
        (await LoadPackage(ids.PackageId)).Tours.Single(t => t.Id == ids.TourB).Blocks.Should().BeEmpty();
        (await Numbers(ids.PackageId)).Should().Equal(UnchangedNumbers);
    }

    [Fact]
    public async Task BlockFields_FollowUpdateBlocksRules()
    {
        var ids = await SeedWww();
        using var session = await Open(ids.PackageId);

        (await Rejects(session, $$"""[ { "op": "addBlock", "tourId": {{ids.Tour1}}, "set": { "title": "x" } } ]"""))
            .Message.Should().Contain("Unknown field(s) in 'set': title");
        (await Rejects(session, $$"""[ { "op": "addBlock", "tourId": {{ids.Tour1}}, "set": { "name": "{{new string('x', 201)}}" } } ]"""))
            .Message.Should().Contain("'name' is longer than 200");
    }

    #endregion
}
