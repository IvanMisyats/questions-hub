using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results;

namespace QuestionsHub.Blazor.Infrastructure.Training;

/// <summary>A training compared with the tournament teams (ЩДК).</summary>
/// <param name="Rows">The standings with the trainee's row among the teams, ranked by points; ties share a place.</param>
/// <param name="Trainee">The trainee's row (also in <paramref name="Rows"/>).</param>
/// <param name="QuestionCount">The questions the trainee is scored over (see <see cref="TrainingComparison"/>).</param>
/// <param name="Partial">The run is unfinished: the table counts only the questions played so far.</param>
public sealed record TrainingComparisonResult(
    IReadOnlyList<StandingsRow> Rows,
    StandingsRow Trainee,
    int QuestionCount,
    bool Partial);

/// <summary>
/// Places a training among the teams of the tournament(s).
/// <list type="bullet">
/// <item>The trainee is scored over the regular questions they played that the tournament had data for — a question
/// removed or pending everywhere (Rating <c>X</c>/<c>?</c>, absent from every team row) counts for nobody, even if
/// the trainee took it. Warm-up and shoot-out never count.</item>
/// <item>A finished run joins the ordinary standings: the teams keep their totals, places and shoot-out cells, and the
/// trainee's row is placed among them by points. Not re-scored: the table must read like the public one, and a
/// platform total can differ from the per-question sum for good reasons (OpenQuiz partial credit, appeals). A total
/// already leaves out a question removed at its tournament, as the trainee's set does. Only an uploaded table ranked by
/// its own places changes its order: here it is ranked by points too.</item>
/// <item>An unfinished run is compared fairly: every team with per-question data is re-scored over the same played
/// questions — each over the ones its own row holds, as at its tournament; a team holding none of them is left out
/// for now. Teams without per-question data (standings-only sources, or a row holding no regular question) can't be
/// re-scored and wait for a finished run.</item>
/// </list>
/// </summary>
public static class TrainingComparison
{
    public const string TraineeName = "Мої результати (тренування)";

    /// <param name="regularTours">The package's regular tours in display order, with their questions (ids).</param>
    /// <param name="teams">The selected sources' team rows.</param>
    /// <param name="standings">The ordinary standings of those teams (<see cref="StandingsBuilder"/>).</param>
    /// <param name="outcomes">The trainee's verdicts by QuestionId (<see cref="TrainingAnswer.Outcome"/>).</param>
    /// <param name="finished">Every regular question is played (<see cref="TrainingScore.Finished"/>).</param>
    /// <returns>Null when there is nothing to compare: no team, or (unfinished) no played question with team data.</returns>
    public static TrainingComparisonResult? Build(
        IReadOnlyList<Tour> regularTours,
        IReadOnlyList<TeamResult> teams,
        IReadOnlyList<StandingsRow> standings,
        IReadOnlyDictionary<int, int> outcomes,
        bool finished)
    {
        var tourOf = new Dictionary<int, int>();
        for (var i = 0; i < regularTours.Count; i++)
        {
            foreach (var question in regularTours[i].Questions)
                tourOf[question.Id] = i;
        }

        // A team "has data" when its row holds at least one regular question
        var dataTeams = teams
            .Select(t => (Team: t, ByQuestion: ResultsJson.ParseResultsByQuestion(t.ResultsByQuestionJson)))
            .Where(p => p.ByQuestion != null && p.ByQuestion.Keys.Any(tourOf.ContainsKey))
            .Select(p => (p.Team, ByQuestion: p.ByQuestion!))
            .ToList();
        var withData = dataTeams.SelectMany(p => p.ByQuestion.Keys).Where(tourOf.ContainsKey).ToHashSet();

        // No team has per-question data (standings only): nothing to narrow by, so every played regular question
        var played = outcomes.Keys.Where(tourOf.ContainsKey);
        var questionSet = (withData.Count > 0 ? played.Where(withData.Contains) : played).ToHashSet();

        var traineePoints = Score(questionSet, q => outcomes.TryGetValue(q, out var o) ? o == TrainingAnswer.Correct : null,
            out var traineeCells);
        var trainee = new Entry(TraineeName, traineePoints, traineeCells, null, IsTrainee: true);

        List<Entry> entries;
        if (finished)
        {
            entries = standings.Select(r => new Entry(r.Name, r.Points, r.TourCells, r.ShootoutCell, IsTrainee: false)).ToList();
        }
        else
        {
            if (questionSet.Count == 0)
                return null;

            // A team whose row holds none of the played questions (another source mapped other tours) has nothing to
            // compare yet: it would show as all «—» with 0 points below the trainee
            entries = dataTeams
                .Select(p =>
                {
                    var points = Score(questionSet, q => p.ByQuestion.TryGetValue(q, out var o) ? o > 0 : null, out var cells);
                    return new Entry(p.Team.Name, points, cells, null, IsTrainee: false);
                })
                .Where(e => e.Cells.Any(c => c != null))
                .ToList();
        }

        if (entries.Count == 0)
            return null;

        entries.Add(trainee);
        var rows = Rank(entries);
        return new TrainingComparisonResult(rows, rows.Single(r => r.IsTrainee), questionSet.Count, Partial: !finished);

        // Correct answers over the set, in total and per tour. A question the row doesn't hold (null) is skipped,
        // and a tour with nothing counted stays null («—»).
        decimal Score(HashSet<int> set, Func<int, bool?> correct, out IReadOnlyList<int?> perTour)
        {
            var cells = new int?[regularTours.Count];
            var total = 0;
            foreach (var questionId in set)
            {
                if (correct(questionId) is not { } isCorrect)
                    continue;

                var point = isCorrect ? 1 : 0;
                var tour = tourOf[questionId];
                cells[tour] = (cells[tour] ?? 0) + point;
                total += point;
            }

            perTour = cells;
            return total;
        }
    }

    private sealed record Entry(string Name, decimal Points, IReadOnlyList<int?> Cells, int? ShootoutCell, bool IsTrainee);

    /// <summary>
    /// By points; tied rows share a place range («3–4»), the trainee first among them so the row is easy to find.
    /// The same tie rule as <see cref="StandingsBuilder"/> without a source's own ranking, so a finished run moves only
    /// the teams below the trainee. An uploaded table's places and tie-breaks don't apply here: the trainee has neither.
    /// </summary>
    private static List<StandingsRow> Rank(List<Entry> entries)
    {
        var ordered = entries
            .OrderByDescending(e => e.Points)
            .ThenByDescending(e => e.IsTrainee)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var rows = new List<StandingsRow>(ordered.Count);
        var position = 1;
        foreach (var tie in ordered.GroupBy(e => e.Points))
        {
            var count = tie.Count();
            foreach (var entry in tie)
            {
                rows.Add(new StandingsRow(position, position + count - 1, entry.Name, null, entry.Points, entry.Cells, entry.ShootoutCell)
                {
                    IsTrainee = entry.IsTrainee
                });
            }

            position += count;
        }

        return rows;
    }
}
