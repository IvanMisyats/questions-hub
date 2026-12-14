using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Results;
using Xunit;

namespace QuestionsHub.UnitTests.Results;

public class ShvagerBoardModelTests
{
    private static (string, IReadOnlyList<(int, string)>) Theme(string title, int firstId) =>
        (title, [(firstId, "10"), (firstId + 1, "20"), (firstId + 2, "30"), (firstId + 3, "40"), (firstId + 4, "50")]);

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
    public void Build_AMissingOrMergedValue_LeavesAnEmptyCell()
    {
        var aggregates = new Dictionary<int, ShvagerQuestionAggregate> { [1] = new(1, 2, 0), [2] = new(1, 2, 0) };

        var model = ShvagerBoardModel.Build([("Т", [(1, "10"), (2, "20-30")])], aggregates);

        model.Rows.Single().Cells.Select(c => c?.QuestionId).Should().Equal(1, null, null, null, null);
    }
}
