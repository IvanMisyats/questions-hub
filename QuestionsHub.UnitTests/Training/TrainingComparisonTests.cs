using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Infrastructure.Training;
using Xunit;

namespace QuestionsHub.UnitTests.Training;

public class TrainingComparisonTests
{
    // Two regular tours: questions 1–3 and 4–6; a shoot-out with question 7
    private static readonly IReadOnlyList<Tour> Tours =
    [
        Tour("1", 1, 2, 3),
        Tour("2", 4, 5, 6)
    ];

    private static readonly IReadOnlyList<Tour> Shootout = [Tour("П", 7)];

    private static Tour Tour(string number, params int[] questionIds) => new()
    {
        Number = number,
        Questions = questionIds.Select(id => new Question { Id = id, Number = id.ToString(CultureInfo.InvariantCulture), Text = "", Answer = "" }).ToList()
    };

    private static TeamResult Team(string name, decimal points, Dictionary<int, int>? byQuestion) => new()
    {
        Name = name,
        Points = points,
        ResultsByQuestionJson = byQuestion == null ? null : JsonSerializer.Serialize(byQuestion)
    };

    private static Dictionary<int, int> All(params int[] taken) =>
        Enumerable.Range(1, 6).ToDictionary(q => q, q => taken.Contains(q) ? 1 : 0);

    private static TrainingComparisonResult? Compare(IReadOnlyList<TeamResult> teams, Dictionary<int, int> played, bool finished) =>
        TrainingComparison.Build(Tours, teams, StandingsBuilder.Build(Tours, Shootout, teams), played, finished);

    #region Unfinished: re-scored over the played questions

    [Fact]
    public void Partial_TeamsReScoredOverThePlayedQuestionsOnly()
    {
        var teams = new[]
        {
            Team("Альфа", 6, All(1, 2, 3, 4, 5, 6)),
            Team("Бета", 3, All(4, 5, 6)),          // strong in tour 2, nothing in tour 1
            Team("Гамма", 2, All(1, 4))
        };
        var played = new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 0 }; // tour 1 only

        var result = Compare(teams, played, finished: false)!;

        result.Partial.Should().BeTrue();
        result.QuestionCount.Should().Be(3);
        result.Rows.Select(r => (r.Name, r.Points)).Should().Equal(
            ("Альфа", 3m), (TrainingComparison.TraineeName, 2m), ("Гамма", 1m), ("Бета", 0m));
        result.Trainee.Place.Should().Be("2");
        result.Trainee.TourCells.Should().Equal(2, null);
        result.Rows.Single(r => r.Name == "Альфа").TourCells.Should().Equal(3, null);
        result.Rows.Should().OnlyContain(r => r.ShootoutCell == null);
    }

    [Fact]
    public void Ties_ShareAPlace_TraineeFirstAmongThem()
    {
        var teams = new[] { Team("Альфа", 2, All(1, 2)), Team("Бета", 2, All(1, 3)) };
        var played = new Dictionary<int, int> { [1] = 1, [2] = 0, [3] = 1 };

        var result = Compare(teams, played, finished: false)!;

        result.Rows[0].IsTrainee.Should().BeTrue();
        result.Rows.Should().OnlyContain(r => r.Place == "1–3");
    }

    [Fact]
    public void QuestionNoTeamHasDataFor_CountsForNobody()
    {
        // Question 2 was removed at the tournament (Rating «X»): no team row holds it
        var withoutQ2 = new Dictionary<int, int> { [1] = 1, [3] = 0, [4] = 0, [5] = 0, [6] = 0 };
        var teams = new[] { Team("Альфа", 1, withoutQ2) };
        var played = new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 0 };

        var result = Compare(teams, played, finished: false)!;

        result.QuestionCount.Should().Be(2);
        result.Trainee.Points.Should().Be(1, "the removed question doesn't count for the trainee either");
        result.Trainee.Place.Should().Be("1–2");
    }

    [Fact]
    public void Partial_ATeamWithoutAQuestion_IsNotChargedForIt()
    {
        // Two tournaments: question 2 removed at the first (its rows lack key 2), played at the second
        var removedHere = new Dictionary<int, int> { [1] = 1, [3] = 1, [4] = 0, [5] = 0, [6] = 0 };
        var teams = new[] { Team("Рейтинг", 2, removedHere), Team("ОпенКвіз", 2, All(1, 2)) };
        var played = new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 1 };

        var result = Compare(teams, played, finished: false)!;

        result.QuestionCount.Should().Be(3);
        var rating = result.Rows.Single(r => r.Name == "Рейтинг");
        rating.Points.Should().Be(2, "it couldn't take the question removed at its tournament");
        rating.TourCells.Should().Equal(2, null);
        result.Trainee.Points.Should().Be(3);
    }

    [Fact]
    public void Partial_ATeamHoldingNoneOfThePlayedQuestions_LeftOutForNow()
    {
        // A second source mapped only tour 2; the trainee has played tour 1 only
        var tour2Only = new Dictionary<int, int> { [4] = 1, [5] = 1, [6] = 1 };
        var teams = new[] { Team("Альфа", 1, All(1)), Team("Друге джерело", 3, tour2Only) };

        var result = Compare(teams, new Dictionary<int, int> { [1] = 0 }, finished: false)!;

        result.Rows.Select(r => r.Name).Should().BeEquivalentTo(["Альфа", TrainingComparison.TraineeName]);
    }

    [Fact]
    public void Partial_StandingsOnlyTeams_LeftOut()
    {
        var teams = new[] { Team("Альфа", 6, All(1, 2, 3, 4, 5, 6)), Team("Без даних", 5, null) };
        var played = new Dictionary<int, int> { [1] = 1 };

        var result = Compare(teams, played, finished: false)!;

        result.Rows.Select(r => r.Name).Should().BeEquivalentTo(["Альфа", TrainingComparison.TraineeName]);
    }

    [Fact]
    public void ARowWithNoRegularQuestion_IsStandingsOnly()
    {
        // "{}" or only the shoot-out: no per-question data to re-score
        var teams = new[]
        {
            Team("Альфа", 1, All(1)),
            Team("Порожній", 25, new Dictionary<int, int>()),
            Team("Лише перестрілка", 20, new Dictionary<int, int> { [7] = 1 })
        };
        var played = new Dictionary<int, int> { [1] = 1 };

        Compare(teams, played, finished: false)!.Rows.Select(r => r.Name)
            .Should().BeEquivalentTo(["Альфа", TrainingComparison.TraineeName]);

        var finished = Compare(teams, All(1, 2, 3), finished: true)!;
        finished.Rows.Single(r => r.Name == "Порожній").Points.Should().Be(25, "it joins a finished run by its total");
    }

    #endregion

    #region Finished: the ordinary standings with the trainee's row

    [Fact]
    public void Finished_OrdinaryStandings_TeamsKeepTheirTotalsAndShootout()
    {
        var teams = new[]
        {
            // Totals differ from the per-question sum (OpenQuiz partial credit, appeals): they are kept as they are
            Team("Альфа", 5.5m, All(1, 2, 3, 4, 5, 6)),
            Team("Бета", 4, new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 1, [4] = 1, [5] = 0, [6] = 0, [7] = 1 }),
            Team("Без даних", 3, null)
        };

        var result = Compare(teams, All(1, 2, 3, 4), finished: true)!;

        result.Partial.Should().BeFalse();
        result.Rows.Select(r => (r.Name, r.Points)).Should().Equal(
            ("Альфа", 5.5m), (TrainingComparison.TraineeName, 4m), ("Бета", 4m), ("Без даних", 3m));
        result.Trainee.Place.Should().Be("2–3");
        result.Rows.Single(r => r.Name == "Бета").ShootoutCell.Should().Be(1);
        result.Rows.Single(r => r.Name == "Без даних").TourCells.Should().Equal(new int?[] { null, null });
        result.Trainee.TourCells.Should().Equal(3, 1);
        result.Trainee.ShootoutCell.Should().BeNull();
    }

    [Fact]
    public void Finished_AnUploadedTablesOwnRanking_GivesWayToPoints()
    {
        // The table's own order puts «Бета» first; next to a trainee, who has no place and no tie-break, points decide
        TeamResult[] teams =
        [
            new() { Name = "Альфа", Points = 4, Position = 2, Tiebreak = 10, ResultsByTourJson = "[3,1]" },
            new() { Name = "Бета", Points = 4, Position = 1, Tiebreak = 20, ResultsByTourJson = "[1,3]" },
            new() { Name = "Гамма", Points = 1, Position = 3, Tiebreak = 30, ResultsByTourJson = "[0,1]" }
        ];
        var standings = StandingsBuilder.Build(Tours, Shootout, teams, sourceRanking: true);
        standings.Select(r => r.Name).Should().Equal("Бета", "Альфа", "Гамма");

        var result = TrainingComparison.Build(Tours, teams, standings, All(1, 2), finished: true)!;

        result.Rows.Select(r => (r.Name, r.Place)).Should().Equal(
            ("Альфа", "1–2"), ("Бета", "1–2"), (TrainingComparison.TraineeName, "3"), ("Гамма", "4"));
        result.Rows.Should().OnlyContain(r => r.Tiebreak == null);
        result.Rows[0].TourCells.Should().Equal(3, 1);
    }

    [Fact]
    public void Finished_OnlyStandingsOnlyTeams_TraineeScoredOverEveryPlayedQuestion()
    {
        var teams = new[] { Team("Без даних", 5, null) };

        var result = Compare(teams, All(1, 2, 3), finished: true)!;

        result.QuestionCount.Should().Be(6);
        result.Trainee.Points.Should().Be(3);
        result.Trainee.Place.Should().Be("2");
    }

    #endregion

    [Fact]
    public void WarmupAndShootoutAnswers_NeverCount()
    {
        // Question 99 belongs to no regular tour (a warm-up), 7 is the shoot-out
        var teams = new[] { Team("Альфа", 1, new Dictionary<int, int> { [1] = 1, [7] = 1, [99] = 1 }) };
        var played = new Dictionary<int, int> { [1] = 0, [7] = 1, [99] = 1 };

        var result = Compare(teams, played, finished: false)!;

        result.QuestionCount.Should().Be(1);
        result.Trainee.Points.Should().Be(0);
    }

    [Fact]
    public void NothingToCompare_Null()
    {
        var teams = new[] { Team("Альфа", 1, All(1)) };

        Compare(teams, new Dictionary<int, int>(), finished: false).Should().BeNull();
        Compare([], All(1), finished: true).Should().BeNull();
        Compare([Team("Без даних", 5, null)], All(1), finished: false)
            .Should().BeNull("standings-only teams wait for a finished run");
    }
}
