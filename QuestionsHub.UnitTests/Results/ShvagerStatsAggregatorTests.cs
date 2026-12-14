using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Results;
using Xunit;

namespace QuestionsHub.UnitTests.Results;

public class ShvagerStatsAggregatorTests
{
    private static ShvagerPlayerRow Row(int source, int? battle, string json) => new(source, battle, json);

    [Fact]
    public void Aggregate_CountsBattlesNotPlayers()
    {
        var rows = new[]
        {
            // battle 1: player A takes Q1, player B misses Q1 and Q2
            Row(1, 1, """{"1":1,"2":0}"""),
            Row(1, 1, """{"1":-1,"2":-1}"""),
            Row(1, 1, """{"1":0,"2":0}"""),
            // battle 2: nobody takes anything, one wrong answer on Q1
            Row(1, 2, """{"1":-1,"2":0}"""),
            Row(1, 2, """{"1":0,"2":0}""")
        };

        var result = ShvagerStatsAggregator.Aggregate(rows, new HashSet<int> { 1, 2 });

        result[1].Should().Be(new ShvagerQuestionAggregate(Taken: 1, Battles: 2, Wrong: 2));
        result[2].Should().Be(new ShvagerQuestionAggregate(Taken: 0, Battles: 2, Wrong: 1));
    }

    [Fact]
    public void Aggregate_TwoPlusesInOneBattle_CountOnce()
    {
        var rows = new[] { Row(1, 1, """{"1":1}"""), Row(1, 1, """{"1":1}""") };

        ShvagerStatsAggregator.Aggregate(rows, new HashSet<int> { 1 })[1]
            .Should().Be(new ShvagerQuestionAggregate(1, 1, 0));
    }

    [Fact]
    public void Aggregate_SameBattleNumberInTwoSources_AreDifferentBattles()
    {
        var rows = new[] { Row(1, 1, """{"1":1}"""), Row(2, 1, """{"1":0}""") };

        ShvagerStatsAggregator.Aggregate(rows, new HashSet<int> { 1 })[1]
            .Should().Be(new ShvagerQuestionAggregate(1, 2, 0));
    }

    [Fact]
    public void Aggregate_AQuestionMappedOnlyInOneSource_HasOnlyThatSourcesBattles()
    {
        var rows = new[] { Row(1, 1, """{"1":1,"2":1}"""), Row(2, 1, """{"1":0}""") };

        var result = ShvagerStatsAggregator.Aggregate(rows, new HashSet<int> { 1, 2 });

        result[1].Battles.Should().Be(2);
        result[2].Should().Be(new ShvagerQuestionAggregate(1, 1, 0));
    }

    [Fact]
    public void Aggregate_SkipsDeletedQuestions_CorruptRows_AndKeepsRowsWithoutABattleApart()
    {
        var rows = new[]
        {
            Row(1, 1, """{"1":1,"99":1}"""),
            Row(1, 1, "not json"),
            Row(1, null, """{"1":0}"""),
            Row(1, null, """{"1":0}""")
        };

        var result = ShvagerStatsAggregator.Aggregate(rows, new HashSet<int> { 1 });

        result.Keys.Should().Equal(1);
        result[1].Should().Be(new ShvagerQuestionAggregate(1, 3, 0));
    }
}
