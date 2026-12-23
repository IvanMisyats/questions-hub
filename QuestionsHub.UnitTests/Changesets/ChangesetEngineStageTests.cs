using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using Xunit;

namespace QuestionsHub.UnitTests.Changesets;

/// <summary>Stages («Етап 1») of a Своя гра package in changesets: <c>stage</c> on a theme.</summary>
public class ChangesetEngineStageTests : ChangesetTestBase
{
    private static async Task<ChangesetValidationException> Rejects(Session session, string json)
    {
        var act = () => Apply(session, json);
        return (await act.Should().ThrowAsync<ChangesetValidationException>()).Which;
    }

    /// <summary>Four themes А, Б, В, Г of one question each; А starts «Етап 1», В starts «Етап 2».</summary>
    private async Task<(int PackageId, int A, int B, int V, int H)> Seed()
    {
        using var context = DbFactory.CreateDbContext();
        var tours = new[] { ("А", "Етап 1"), ("Б", null), ("В", "Етап 2"), ("Г", null) }
            .Select(((string Title, string? Stage) t, int i) => new Tour
            {
                OrderIndex = i, Number = $"{i + 1}", Title = t.Title, Stage = t.Stage,
                Questions = [new Question { OrderIndex = 0, Number = "10", Text = t.Title, Answer = "В" }]
            })
            .ToList();
        var package = new Package { Title = "Своя гра", Type = PackageType.Shvager, TotalQuestions = 4, Tours = tours };
        context.Packages.Add(package);
        await context.SaveChangesAsync();
        return (package.Id, tours[0].Id, tours[1].Id, tours[2].Id, tours[3].Id);
    }

    private async Task<string> Layout(int packageId) =>
        string.Join(' ', (await LoadPackage(packageId)).Tours.OrderBy(t => t.OrderIndex)
            .Select(t => t.Stage == null ? t.Title : $"{t.Title}[{t.Stage}]"));

    [Fact]
    public async Task UpdateTour_SetsRenamesAndClears_NormalizedAndRecorded()
    {
        var ids = await Seed();

        var changes = await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "updateTour", "tourId": {{ids.A}}, "set": { "stage": "  Коло   1 " } },
              { "op": "updateTour", "tourId": {{ids.V}}, "set": { "stage": " " } },
              { "op": "updateTour", "tourId": {{ids.H}}, "set": { "stage": "Фінал" } } ]
            """);

        (await Layout(ids.PackageId)).Should().Be("А[Коло 1] Б В Г[Фінал]");
        changes.Should().OnlyContain(c => c.Field == "stage" && c.Entity == "tour").And.HaveCount(3);
        changes[0].Before!.GetValue<string>().Should().Be("Етап 1");
        changes[0].After!.GetValue<string>().Should().Be("Коло 1");
        changes[1].After.Should().BeNull();
        ChangeDisplay.FieldLabel(changes[0].Field).Should().Be("Етап");
    }

    [Fact]
    public async Task UpdateTour_WithResultsAttached_IsAllowed_MovingIsNot()
    {
        var ids = await Seed();

        using (var session = await Open(ids.PackageId, hasResults: true))
        {
            await Apply(session, $$"""[ { "op": "updateTour", "tourId": {{ids.B}}, "set": { "stage": "Етап 1,5" } } ]""");
            session.Engine.Changes.Should().ContainSingle();
        }

        using (var session = await Open(ids.PackageId, hasResults: true))
        {
            (await Rejects(session, $$"""[ { "op": "moveTour", "tourId": {{ids.A}}, "position": 1 } ]"""))
                .Message.Should().Contain("results");
        }
    }

    [Fact]
    public async Task Stage_IsRefusedInWww_AndOver100Characters_NamingTheOperation()
    {
        var ids = await Seed();
        var www = await SeedWww();

        using (var session = await Open(www.PackageId))
        {
            var error = await Rejects(session, $$"""
                [ { "op": "updateTour", "tourId": {{www.Tour1}}, "set": { "comment": "К" } },
                  { "op": "updateTour", "tourId": {{www.Tour1}}, "set": { "stage": "Етап 1" } } ]
                """);
            error.Message.Should().Contain("Своя гра");
            error.OperationIndex.Should().Be(1);
        }

        using (var session = await Open(www.PackageId))
        {
            (await Rejects(session, """[ { "op": "addTour", "set": { "stage": "Етап 1" } } ]""")).Message.Should().Contain("Своя гра");
        }

        using (var session = await Open(ids.PackageId))
        {
            (await Rejects(session, $$"""[ { "op": "updateTour", "tourId": {{ids.A}}, "set": { "stage": "{{new string('е', 101)}}" } } ]"""))
                .Message.Should().Contain("100");
            await Apply(session, $$"""[ { "op": "updateTour", "tourId": {{ids.A}}, "set": { "stage": "{{new string('е', 100)}}" } } ]""");
        }
    }

    [Fact]
    public async Task ClearingAnAbsentStage_InWww_ChangesNothing()
    {
        var www = await SeedWww();

        (await ApplyAndSave(www.PackageId, $$"""[ { "op": "updateTour", "tourId": {{www.Tour1}}, "set": { "stage": null } } ]"""))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteTour_HandsTheStageToTheNextTheme_InTheDiff()
    {
        var ids = await Seed();

        var changes = await ApplyAndSave(ids.PackageId, $$"""[ { "op": "deleteTour", "tourId": {{ids.V}} } ]""");

        (await Layout(ids.PackageId)).Should().Be("А[Етап 1] Б Г[Етап 2]");
        changes.Single(c => c.Kind == "deleted").Snapshot!["stage"]!.GetValue<string>().Should().Be("Етап 2");
        var handed = changes.Single(c => c.Field == "stage");
        handed.OperationIndex.Should().Be(0);
        handed.After!.GetValue<string>().Should().Be("Етап 2");
        handed.Label.Should().Contain("«Г»");
        ChangeDisplay.TourLines(changes.Single(c => c.Kind == "deleted").Snapshot).Should().Contain(("Етап", "Етап 2"));
    }

    [Fact]
    public async Task DeleteTour_TheOnlyThemeOfItsStage_TakesTheNameWithIt()
    {
        var ids = await Seed();

        await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "updateTour", "tourId": {{ids.H}}, "set": { "stage": "Фінал" } },
              { "op": "deleteTour", "tourId": {{ids.V}} } ]
            """);

        (await Layout(ids.PackageId)).Should().Be("А[Етап 1] Б Г[Фінал]");
    }

    [Fact]
    public async Task DeletingAWholeStage_ThemeByTheme_LeavesNoNameBehind()
    {
        var ids = await Seed();

        await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "deleteTour", "tourId": {{ids.A}} }, { "op": "deleteTour", "tourId": {{ids.B}} } ]
            """);

        (await Layout(ids.PackageId)).Should().Be("В[Етап 2] Г");
    }

    [Fact]
    public async Task MoveTour_LeavesTheStageInPlace_InTheDiff()
    {
        var ids = await Seed();

        var changes = await ApplyAndSave(ids.PackageId, $$"""[ { "op": "moveTour", "tourId": {{ids.V}}, "position": 1 } ]""");

        (await Layout(ids.PackageId)).Should().Be("А[Етап 1] В Б Г[Етап 2]");
        changes.Where(c => c.Field == "stage").Should().HaveCount(2).And.OnlyContain(c => c.OperationIndex == 0);
    }

    [Fact]
    public async Task MoveTour_AStagesFirstThemeToTheFront_RecordsEachThemeOnce()
    {
        var ids = await Seed();

        var changes = await ApplyAndSave(ids.PackageId, $$"""[ { "op": "moveTour", "tourId": {{ids.V}}, "position": 0 } ]""");

        (await Layout(ids.PackageId)).Should().Be("В[Етап 1] А Б Г[Етап 2]");
        var stages = changes.Where(c => c.Field == "stage").ToList();
        stages.Select(c => (c.Before?.GetValue<string>(), c.After?.GetValue<string>())).Should().BeEquivalentTo(
            new (string?, string?)[] { (null, "Етап 2"), ("Етап 1", null), ("Етап 2", "Етап 1") });
    }

    [Fact]
    public async Task AddTour_AtTheFront_TakesOverTheFirstStage_AnOwnStageWins()
    {
        var ids = await Seed();

        var changes = await ApplyAndSave(ids.PackageId, """[ { "op": "addTour", "position": 0, "set": { "title": "Нова" } } ]""");
        (await Layout(ids.PackageId)).Should().Be("Нова[Етап 1] А Б В[Етап 2] Г");
        changes.Single(c => c.Kind == "added").Snapshot!["stage"]!.GetValue<string>().Should().Be("Етап 1");
        changes.Single(c => c.Field == "stage").After.Should().BeNull();

        await ApplyAndSave(ids.PackageId, """[ { "op": "addTour", "position": 0, "set": { "title": "Нуль", "stage": "Етап 0" } } ]""");
        (await Layout(ids.PackageId)).Should().Be("Нуль[Етап 0] Нова[Етап 1] А Б В[Етап 2] Г");
    }

    [Fact]
    public async Task PackageWithoutStages_MoveAndDelete_RecordNoStage()
    {
        var ids = await SeedShvager();

        var changes = await ApplyAndSave(ids.PackageId, $$"""
            [ { "op": "moveTour", "tourId": {{ids.Theme2}}, "position": 0 }, { "op": "deleteTour", "tourId": {{ids.Theme1}} } ]
            """);

        changes.Should().NotContain(c => c.Field == "stage");
    }
}
