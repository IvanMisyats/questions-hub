using System.Globalization;
using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results;
using Xunit;

namespace QuestionsHub.UnitTests.Results;

public class StandingsBuilderTests
{
    #region Helpers

    private static Tour BuildTour(TourType type, string number, params int[] questionIds)
    {
        var tour = new Tour { Number = number, Type = type };
        foreach (var (id, index) in questionIds.Select((id, i) => (id, i)))
        {
            tour.Questions.Add(new Question
            {
                Id = id,
                OrderIndex = index,
                Number = (index + 1).ToString(CultureInfo.InvariantCulture),
                Text = "т",
                Answer = "в"
            });
        }

        return tour;
    }

    private static TeamResult Team(string name, decimal points, string? resultsJson = null, string? town = null)
    {
        return new TeamResult { Name = name, Points = points, Town = town, ResultsByQuestionJson = resultsJson };
    }

    #endregion

    [Fact]
    public void Build_RanksByPointsWithSharedPlaces()
    {
        var rows = StandingsBuilder.Build([], [],
        [
            Team("Четверта", 5),
            Team("Перша", 10),
            Team("Друга", 8),
            Team("Третя", 8)
        ]);

        rows.Select(r => r.Name).Should().Equal("Перша", "Друга", "Третя", "Четверта");
        rows.Select(r => r.Place).Should().Equal("1", "2–3", "2–3", "4");
    }

    [Fact]
    public void Build_ComputesPerTourCells()
    {
        var tours = new[] { BuildTour(TourType.Regular, "1", 1, 2), BuildTour(TourType.Regular, "2", 3, 4) };
        var rows = StandingsBuilder.Build(tours, [],
        [
            Team("А", 3, """{"1":1,"2":0,"3":1,"4":1}""")
        ]);

        rows[0].TourCells.Should().Equal(1, 2);
        rows[0].ShootoutCell.Should().BeNull();
    }

    [Fact]
    public void Build_StandingsOnlyTeam_HasEmptyCells()
    {
        var tours = new[] { BuildTour(TourType.Regular, "1", 1, 2) };
        var rows = StandingsBuilder.Build(tours, [],
        [
            Team("Без статистики", 7, town: "Київ")
        ]);

        rows[0].TourCells.Should().Equal(new int?[] { null });
        rows[0].Points.Should().Be(7);
        rows[0].Town.Should().Be("Київ");
    }

    [Fact]
    public void Build_ShootoutCell_OnlyForParticipants()
    {
        var regular = new[] { BuildTour(TourType.Regular, "1", 1, 2) };
        var shootout = new[] { BuildTour(TourType.Shootout, "П", 5, 6) };
        var rows = StandingsBuilder.Build(regular, shootout,
        [
            Team("Грала", 3, """{"1":1,"2":1,"5":1,"6":0}"""),
            Team("Не грала", 2, """{"1":1,"2":1}""")
        ]);

        rows.Single(r => r.Name == "Грала").ShootoutCell.Should().Be(1);
        rows.Single(r => r.Name == "Не грала").ShootoutCell.Should().BeNull();
    }

    [Fact]
    public void Build_TeamWithOnlyShootoutData_TourCellsStayNull()
    {
        // Regular mapping degraded but shoot-out mapped: tour cells must show «—», not 0
        var regular = new[] { BuildTour(TourType.Regular, "1", 1, 2) };
        var shootout = new[] { BuildTour(TourType.Shootout, "П", 5) };
        var rows = StandingsBuilder.Build(regular, shootout,
        [
            Team("А", 9, """{"5":1}""")
        ]);

        rows[0].TourCells.Should().Equal(new int?[] { null });
        rows[0].ShootoutCell.Should().Be(1);
    }

    [Fact]
    public void Build_CorruptResultsJson_TreatedAsStandingsOnly()
    {
        var tours = new[] { BuildTour(TourType.Regular, "1", 1) };
        var rows = StandingsBuilder.Build(tours, [],
        [
            Team("А", 3, "not valid json")
        ]);

        rows[0].TourCells.Should().Equal(new int?[] { null });
    }
    #region An uploaded table: its own ranking and tour sums

    private static TeamResult Uploaded(string name, decimal points, decimal? position = null, decimal? tiebreak = null, string? tourSums = null) =>
        new() { Name = name, Points = points, Position = position, Tiebreak = tiebreak, ResultsByTourJson = tourSums };

    [Fact]
    public void SourceRanking_PlacesOfTheSource_WinOverPointsAndTiebreak()
    {
        // The organizers settled the first place by a shoot-out that the table doesn't hold
        var teams = new[]
        {
            Uploaded("Вища за балами", 9, 2, 900),
            Uploaded("Переможець", 8, 1, 100),
            Uploaded("Ще одна третя", 5, 3.5m, 5),
            Uploaded("Третя", 7, 3.5m, 7)
        };

        var rows = StandingsBuilder.Build([], [], teams, sourceRanking: true);

        rows.Select(r => (r.Name, r.Place, r.Tiebreak)).Should().Equal(
            ("Переможець", "1", 100m), ("Вища за балами", "2", 900m), ("Третя", "3–4", 7m), ("Ще одна третя", "3–4", 5m));
    }

    [Fact]
    public void SourceRanking_WithoutAPlaceForEveryTeam_ByPointsThenTiebreak()
    {
        var teams = new[]
        {
            Uploaded("Слабша", 8, 1, -2.5m),
            Uploaded("Сильніша", 8, 2, 10),
            Uploaded("Остання", 3, null, 999),
            Uploaded("Б", 5, 4, 1.10m),
            Uploaded("А", 5, 5, 1.1m)
        };

        var rows = StandingsBuilder.Build([], [], teams, sourceRanking: true);

        rows.Select(r => (r.Name, r.Place)).Should().Equal(
            ("Сильніша", "1"), ("Слабша", "2"), ("А", "3–4"), ("Б", "3–4"), ("Остання", "5"));
        StandingsBuilder.HasOwnRanking(teams).Should().BeTrue();
    }

    [Fact]
    public void SourceRanking_PlacesAndTiebreaksOfSomeTeamsOnly_RankNobody()
    {
        var teams = new[] { Uploaded("Б", 8, 1, 5), Uploaded("А", 8, null, 1), Uploaded("В", 9, 3) };

        var rows = StandingsBuilder.Build([], [], teams, sourceRanking: true);

        rows.Select(r => (r.Name, r.Place)).Should().Equal(("В", "1"), ("А", "2–3"), ("Б", "2–3"));
        rows.Select(r => r.Tiebreak).Should().Equal(null, 1m, 5m);
        StandingsBuilder.HasOwnRanking(teams).Should().BeFalse();
    }

    [Fact]
    public void WithoutSourceRanking_PlacesAndTiebreaksAreIgnored()
    {
        // Rating rows have places too, and those pages are ranked by points
        var rows = StandingsBuilder.Build([], [], [Uploaded("Б", 8, 3, 1), Uploaded("А", 8, 2, 5), Uploaded("В", 9, 4, 0)]);

        rows.Select(r => (r.Name, r.Place)).Should().Equal(("В", "1"), ("А", "2–3"), ("Б", "2–3"));
        rows.Should().OnlyContain(r => r.Tiebreak == null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NoTeams_NoRows(bool sourceRanking)
    {
        StandingsBuilder.Build([], [], [], sourceRanking).Should().BeEmpty();
        StandingsBuilder.HasOwnRanking([]).Should().BeFalse();
    }

    [Theory]
    [InlineData("[2,0]", 2, 0)]
    [InlineData("[2]", null, null)]
    [InlineData("[2,0,1]", null, null)]
    [InlineData("oops", null, null)]
    [InlineData(null, null, null)]
    public void TourSums_FillTheCells_WhenTheyFitTheTours(string? sums, int? first, int? second)
    {
        var tours = new[] { BuildTour(TourType.Regular, "1", 1, 2), BuildTour(TourType.Regular, "2", 3, 4) };

        var rows = StandingsBuilder.Build(tours, [], [Uploaded("А", 2, tourSums: sums)]);

        rows[0].TourCells.Should().Equal(first, second);
    }

    [Fact]
    public void TourSums_GiveWayToMappedAnswers_ButNotToAShootout()
    {
        var regular = new[] { BuildTour(TourType.Regular, "1", 1, 2), BuildTour(TourType.Regular, "2", 3, 4) };
        var shootout = new[] { BuildTour(TourType.Shootout, "П", 5) };
        var answers = Uploaded("А", 3, tourSums: "[2,2]");
        answers.ResultsByQuestionJson = """{"1":1,"2":0,"3":1}""";
        var onlyShootout = Uploaded("Б", 2, tourSums: "[2,0]");
        onlyShootout.ResultsByQuestionJson = """{"5":1}""";

        var rows = StandingsBuilder.Build(regular, shootout, [answers, onlyShootout]);

        rows[0].TourCells.Should().Equal(1, 1);
        rows[1].TourCells.Should().Equal(2, 0);
        rows[1].ShootoutCell.Should().Be(1);
    }

    #endregion
}
