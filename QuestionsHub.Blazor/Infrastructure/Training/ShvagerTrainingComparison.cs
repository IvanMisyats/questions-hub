using QuestionsHub.Blazor.Infrastructure.Results;

namespace QuestionsHub.Blazor.Infrastructure.Training;

/// <summary>
/// The trainee next to one source's players, both scored on the questions they have in common at the package's values.
/// </summary>
/// <param name="CommonQuestions">Questions the trainee played that the source's battles played too.</param>
public sealed record ShvagerSourceComparison(int CommonQuestions, int MinePoints, int MeanPlayerScore);

/// <summary>
/// The Своя гра comparison on the results page: statistics only. The trainee's total stands next to the mean player
/// score — never a place among the players, whose rows are people.
/// </summary>
public static class ShvagerTrainingComparison
{
    /// <summary>Null when the source's players have none of the questions the trainee played.</summary>
    /// <param name="playerResults">The source's players' <c>ResultsByQuestionJson</c> (QuestionId → 1 | −1 | 0).</param>
    /// <param name="playedValues">QuestionId → value of the questions the trainee played, passes included.</param>
    /// <param name="outcomes">The trainee's QuestionId → 1 | −1 | 0.</param>
    public static ShvagerSourceComparison? WithSource(
        IReadOnlyCollection<string?> playerResults,
        IReadOnlyDictionary<int, int> playedValues,
        IReadOnlyDictionary<int, int> outcomes)
    {
        // Every row of a source holds the same questions: each mapped question counts as played in every played battle
        var inSource = playerResults.SelectMany(json => ResultsJson.ParseResultsByQuestion(json)?.Keys.ToArray() ?? []).ToHashSet();
        var common = playedValues.Where(q => inSource.Contains(q.Key)).ToDictionary(q => q.Key, q => q.Value);
        return MeanPlayerScore(playerResults, common) is { } mean
            ? new ShvagerSourceComparison(common.Count, common.Sum(q => Math.Sign(outcomes.GetValueOrDefault(q.Key)) * q.Value), (int)Math.Round(mean))
            : null;
    }

    /// <summary>
    /// The mean player score over the questions the trainee played: each player re-scored on those of them their row
    /// holds (+value taken, −value wrong, 0 silent), the way an unfinished ЩДК run re-scores the teams. Players whose
    /// battle played none of them are left out. Null when no player has any.
    /// </summary>
    /// <param name="playerResults">The players' <c>ResultsByQuestionJson</c> (QuestionId → 1 | −1 | 0).</param>
    /// <param name="playedValues">QuestionId → value of the questions the trainee played, passes included.</param>
    public static double? MeanPlayerScore(IEnumerable<string?> playerResults, IReadOnlyDictionary<int, int> playedValues)
    {
        var scores = new List<int>();
        foreach (var json in playerResults)
        {
            var byQuestion = ResultsJson.ParseResultsByQuestion(json);
            if (byQuestion == null)
                continue;

            var score = 0;
            var any = false;
            foreach (var (questionId, value) in playedValues)
            {
                if (!byQuestion.TryGetValue(questionId, out var outcome))
                    continue;

                any = true;
                score += Math.Sign(outcome) * value;
            }

            if (any)
                scores.Add(score);
        }

        return scores.Count > 0 ? scores.Average() : null;
    }
}
