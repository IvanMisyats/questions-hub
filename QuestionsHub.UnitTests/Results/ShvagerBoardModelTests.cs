using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Results;
using Xunit;

namespace QuestionsHub.UnitTests.Results;

public class ShvagerBoardModelTests
{
    private static ShvagerBoardTheme Theme(string title, int firstId, string? stage = null) =>
        new(title, [(firstId, "10"), (firstId + 1, "20"), (firstId + 2, "30"), (firstId + 3, "40"), (firstId + 4, "50")], stage);

    [Fact]
    public void Build_StageHeading_IsOnTheFirstRowOfTheStage_EvenWhenItsFirstThemeHasNoStats()
    {
        var aggregates = new Dictionary<int, ShvagerQuestionAggregate> { [1] = new(1, 2, 0), [21] = new(1, 2, 0), [41] = new(1, 2, 0) };

        var model = ShvagerBoardModel.Build(
        [
            Theme("А", 1, "Етап 1"), Theme("Б", 11, "Етап 2"), Theme("В", 21), Theme("Г", 31, "Етап 3"), Theme("Ґ", 41, "Етап 4")
        ], aggregates);

        model.Rows.Select(r => (r.Theme, r.Stage)).Should().Equal(("А", "Етап 1"), ("В", "Етап 2"), ("Ґ", "Етап 4"));
    }

    [Fact]
    public void Build_PlacesCellsByValue_AndSkipsThemesWithoutStats()
    {
        var aggregates = new Dictionary<int, ShvagerQuestionAggregate>
        {
            [1] = new(25, 26, 4), [2] = new(24, 26, 1), [3] = new(9, 26, 7), [4] = new(12, 26, 2), [5] = new(3, 26, 4)
        };

        var model = ShvagerBoardModel.Build([Theme("Два імені", 1), Theme("ЗАПАС", 100)], aggregates);

        model.Rows.Should().ContainSingle();
        var row = model.Rows[0];
        row.Theme.Should().Be("Два імені");
        row.Cells.Select(c => c!.Value).Should().Equal(10, 20, 30, 40, 50);
        row.Cells[0]!.Should().BeEquivalentTo(new { QuestionId = 1, Taken = 25, Battles = 26, Wrong = 4, Percent = 96, Step = 3 });
        row.Taken.Should().Be(73);
        row.Played.Should().Be(130);
        row.Wrong.Should().Be(18);
        row.Percent.Should().Be(56);
        // 10·21/26 + 20·23/26 + 30·2/26 + 40·10/26 + 50·(−1)/26 = 1080/26 ≈ 41.5
        row.Balance.Should().Be(42);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]   // 4 %
    [InlineData(8, 1)]   // 31 %
    [InlineData(9, 2)]   // 35 %
    [InlineData(17, 2)]  // 65 %
    [InlineData(18, 3)]  // 69 %
    [InlineData(26, 3)]  // 100 %
    public void Cell_StepFollowsTheTakeRate(int taken, int step)
    {
        new ShvagerBoardCell(1, 10, taken, 26, 0).Step.Should().Be(step);
    }

    [Fact]
    public void Build_WithoutATraining_RowsCarryNoMarks()
    {
        var aggregates = new Dictionary<int, ShvagerQuestionAggregate> { [1] = new(1, 2, 0) };

        var row = ShvagerBoardModel.Build([Theme("Т", 1)], aggregates).Rows.Single();

        row.Mine.Should().BeNull();
        row.MinePoints.Should().BeNull();
        row.MineBalance.Should().BeNull();
    }

    [Fact]
    public void Build_TrainingMarks_PerColumn_PointsAndBalanceOverThePlayedQuestions()
    {
        // Theme 1: every question has stats over 10 battles; theme 2: the user played it, the battles have no stats
        var aggregates = new Dictionary<int, ShvagerQuestionAggregate>
        {
            [1] = new(8, 10, 1), [2] = new(6, 10, 2), [3] = new(5, 10, 5), [4] = new(2, 10, 0), [5] = new(1, 10, 3),
            [101] = new(1, 1, 0)
        };
        // 10 right, 20 pass, 40 wrong; 30 and 50 not played. Theme 2's 20 (no stats) played wrong.
        var outcomes = new Dictionary<int, int> { [1] = 1, [2] = 0, [4] = -1, [102] = -1 };

        var model = ShvagerBoardModel.Build([Theme("Перша", 1), Theme("Друга", 101)], aggregates, outcomes);

        var first = model.Rows[0];
        first.Mine.Should().Equal(1, 0, null, -1, null);
        first.QuestionCount.Should().Be(5);
        first.MinePlayed.Should().Be(3);
        first.MinePoints.Should().Be(10 + 0 - 40);
        // The battles over the same three questions: 10·7/10 + 20·4/10 + 40·2/10 = 7 + 8 + 8
        first.MineBalance.Should().Be(23);

        var second = model.Rows[1];
        second.Cells[1].Should().BeNull("theme 2's 20 has no stats");
        second.Mine.Should().Equal(null, -1, null, null, null);
        second.MinePoints.Should().Be(-20);
        second.MineBalance.Should().Be(0, "no stats on the played question");
    }

    [Fact]
    public void ShowsBattles_OnlyInCellsBelowTheFullestOne()
    {
        // Two editions of a round: 29 battles, 29 + 8 and 8. The question without stats doesn't matter
        var aggregates = new Dictionary<int, ShvagerQuestionAggregate>
        {
            [1] = new(9, 37, 0), [2] = new(9, 29, 0), [3] = new(5, 8, 0), [101] = new(0, 37, 0), [102] = new(1, 36, 0)
        };

        var model = ShvagerBoardModel.Build([Theme("Перша", 1), Theme("Друга", 101)], aggregates);

        model.MaxBattles.Should().Be(37);
        model.Rows.SelectMany(r => r.Cells).Where(c => c != null && model.ShowsBattles(c)).Select(c => c!.QuestionId).Should().Equal(2, 3, 102);
    }

    [Fact]
    public void ShowsBattles_NeverWhenEveryCellHasTheSameCount()
    {
        var aggregates = Enumerable.Range(1, 5).ToDictionary(id => id, id => new ShvagerQuestionAggregate(id, 26, 0));

        var model = ShvagerBoardModel.Build([Theme("Т", 1)], aggregates);

        model.Rows.Single().Cells.Should().NotContain(c => model.ShowsBattles(c!));
        ShvagerBoardModel.Build([Theme("Т", 1)], new Dictionary<int, ShvagerQuestionAggregate>()).MaxBattles.Should().Be(0);
    }

    [Fact]
    public void SourceSummary_CountsBattlesPlayersAndTheirMeanPoints()
    {
        // Battle 1 with two players, battle 2 with one, and a row without a battle number: a battle of its own
        var summary = ShvagerSourceSummary.Of("Ліга 1", [(1, 100), (1, -30), (2, 50), (null, 1)]);

        summary.Should().Be(new ShvagerSourceSummary("Ліга 1", Battles: 3, Players: 4, MeanScore: 30));
        ShvagerSourceSummary.Of("Порожнє", []).Should().Be(new ShvagerSourceSummary("Порожнє", 0, 0, 0));
    }

    [Fact]
    public void Build_AMissingOrMergedValue_LeavesAnEmptyCell()
    {
        var aggregates = new Dictionary<int, ShvagerQuestionAggregate> { [1] = new(1, 2, 0), [2] = new(1, 2, 0) };

        var model = ShvagerBoardModel.Build([new ShvagerBoardTheme("Т", [(1, "10"), (2, "20-30")])], aggregates);

        model.Rows.Single().Cells.Select(c => c?.QuestionId).Should().Equal(1, null, null, null, null);
    }
}
