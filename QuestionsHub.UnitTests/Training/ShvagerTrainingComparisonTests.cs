using System.Text.Json;
using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Training;
using Xunit;

namespace QuestionsHub.UnitTests.Training;

public class ShvagerTrainingComparisonTests
{
    private static string Row(Dictionary<int, int> byQuestion) => JsonSerializer.Serialize(byQuestion);

    [Fact]
    public void MeanPlayerScore_RescoresEachPlayerOnThePlayedQuestionsOnly()
    {
        // The trainee played 1 (value 10), 2 (20, a pass counts as played) and 3 (30)
        var played = new Dictionary<int, int> { [1] = 10, [2] = 20, [3] = 30 };
        string[] players =
        [
            Row(new() { [1] = 1, [2] = -1, [3] = 1, [4] = 1 }), // 10 − 20 + 30 = 20; question 4 isn't counted
            Row(new() { [1] = 0, [2] = 1, [3] = 0, [4] = -1 }), // 20
            Row(new() { [1] = -1, [2] = 0, [3] = -1 })          // −40
        ];

        ShvagerTrainingComparison.MeanPlayerScore(players, played).Should().Be(0);
    }

    [Fact]
    public void MeanPlayerScore_PlayersWhoseBattleHadNoneOfThem_AreLeftOut()
    {
        var played = new Dictionary<int, int> { [1] = 10 };
        string?[] players =
        [
            Row(new() { [1] = 1 }),         // 10
            Row(new() { [5] = 1, [6] = 1 }), // another theme only: not a player of these questions
            null,                            // no per-question data
            Row(new() { [1] = 0 })           // silent: 0, but did play it
        ];

        ShvagerTrainingComparison.MeanPlayerScore(players, played).Should().Be(5);
    }

    [Fact]
    public void MeanPlayerScore_NoPlayerHasAnyPlayedQuestion_IsNull()
    {
        ShvagerTrainingComparison.MeanPlayerScore([Row(new() { [9] = 1 })], new Dictionary<int, int> { [1] = 10 })
            .Should().BeNull();
        ShvagerTrainingComparison.MeanPlayerScore([], new Dictionary<int, int> { [1] = 10 }).Should().BeNull();
    }
}
