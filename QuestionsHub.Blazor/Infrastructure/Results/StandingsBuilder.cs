using System.Globalization;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure.Results;

/// <summary>One row of the aggregated standings table.</summary>
public sealed record StandingsRow(
    int RankFrom,
    int RankTo,
    string Name,
    string? Town,
    decimal Points,
    IReadOnlyList<int?> TourCells,
    int? ShootoutCell)
{
    /// <summary>Place for display: «3» or «3–4» when tied.</summary>
    public string Place => RankFrom == RankTo ? RankFrom.ToString(CultureInfo.InvariantCulture) : $"{RankFrom}–{RankTo}";

    /// <summary>The signed-in user's training row (<c>TrainingComparison</c>), shown only to that user.</summary>
    public bool IsTrainee { get; init; }

    /// <summary>The source's tie-break value; only in a table ranked by the source itself.</summary>
    public decimal? Tiebreak { get; init; }
}

/// <summary>
/// Builds the aggregated standings: all teams from all loaded sources re-ranked by points
/// (ties share a place range), with per-tour correct-answer counts derived from the stored
/// per-question dictionaries, or taken from the source's own tour sums. A single uploaded table keeps its own ranking.
/// </summary>
public static class StandingsBuilder
{
    /// <summary>Sentinel tour index for shoot-out questions in the id→tour lookup.</summary>
    private const int ShootoutIndex = -1;

    /// <param name="sourceRanking">
    /// The teams are one uploaded table, so its own ranking applies (<see cref="HasOwnRanking"/>). False for several
    /// sources, whose places and tie-breaks can't be compared, and for the other platforms, which are ranked by points.
    /// </param>
    public static List<StandingsRow> Build(
        IReadOnlyList<Tour> regularTours,
        IReadOnlyList<Tour> shootoutTours,
        IReadOnlyList<TeamResult> teams,
        bool sourceRanking = false)
    {
        var questionTourIndex = new Dictionary<int, int>();
        for (var i = 0; i < regularTours.Count; i++)
        {
            foreach (var question in regularTours[i].Questions)
            {
                questionTourIndex[question.Id] = i;
            }
        }

        foreach (var question in shootoutTours.SelectMany(t => t.Questions))
        {
            questionTourIndex[question.Id] = ShootoutIndex;
        }

        var unranked = new List<(TeamResult Team, IReadOnlyList<int?> TourCells, int? ShootoutCell)>();
        foreach (var team in teams)
        {
            var byQuestion = ResultsJson.ParseResultsByQuestion(team.ResultsByQuestionJson);
            var tourCells = new int?[regularTours.Count];
            int? shootoutCell = null;

            if (byQuestion != null)
            {
                // Single pass; a tour the team has no data for stays null («—»), not 0
                foreach (var (questionId, outcome) in byQuestion)
                {
                    if (!questionTourIndex.TryGetValue(questionId, out var tourIndex))
                    {
                        continue;
                    }

                    var correct = outcome > 0 ? 1 : 0;
                    if (tourIndex == ShootoutIndex)
                    {
                        shootoutCell = (shootoutCell ?? 0) + correct;
                    }
                    else
                    {
                        tourCells[tourIndex] = (tourCells[tourIndex] ?? 0) + correct;
                    }
                }
            }

            // No regular answers mapped: the tour sums the source printed, unless they are of another tour layout
            if (tourCells.All(c => c == null)
                && ResultsJson.ParseResultsByTour(team.ResultsByTourJson) is { } sums && sums.Length == tourCells.Length)
            {
                tourCells = sums.Select(s => (int?)s).ToArray();
            }

            unranked.Add((team, tourCells, shootoutCell));
        }

        var rank = RankKey(teams, sourceRanking);
        var ordered = unranked
            .OrderByDescending(t => rank(t.Team))
            .ThenBy(t => t.Team.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var rows = new List<StandingsRow>(ordered.Count);
        var position = 1;
        foreach (var tieGroup in ordered.GroupBy(t => rank(t.Team)))
        {
            var count = tieGroup.Count();
            foreach (var (team, tourCells, shootoutCell) in tieGroup)
            {
                rows.Add(new StandingsRow(
                    position, position + count - 1,
                    team.Name, team.Town,
                    team.Points, tourCells, shootoutCell)
                {
                    Tiebreak = sourceRanking ? team.Tiebreak : null
                });
            }

            position += count;
        }

        return rows;
    }

    /// <summary>
    /// Whether an uploaded table can rank its teams itself: every team has a place, or every team has a tie-break value.
    /// </summary>
    public static bool HasOwnRanking(IReadOnlyList<TeamResult> teams) =>
        teams.Count > 0 && (teams.All(t => t.Position != null) || teams.All(t => t.Tiebreak != null));

    /// <summary>
    /// What the rows are ordered by, the greater the better; equal keys share a place. A value only some teams have
    /// ranks nobody.
    /// </summary>
    private static Func<TeamResult, (decimal, decimal)> RankKey(IReadOnlyList<TeamResult> teams, bool sourceRanking)
    {
        if (sourceRanking && teams.All(t => t.Position != null))
        {
            return t => (-t.Position!.Value, 0);
        }

        if (sourceRanking && teams.All(t => t.Tiebreak != null))
        {
            return t => (t.Points, t.Tiebreak!.Value);
        }

        return t => (t.Points, 0);
    }
}
