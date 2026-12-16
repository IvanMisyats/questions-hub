using QuestionsHub.Blazor.Infrastructure.Results;

namespace QuestionsHub.Blazor.Infrastructure.Training;

/// <summary>
/// The Своя гра comparison on the results page: statistics only. The trainee's total stands next to the mean player
/// score — never a place among the players, whose rows are people.
/// </summary>
public static class ShvagerTrainingComparison
{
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
