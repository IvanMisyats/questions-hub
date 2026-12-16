using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure.Training;

/// <summary>A training's score over its scored questions (unscored warm-up and shoot-out never count).</summary>
/// <param name="Total">Scored questions the training offers.</param>
/// <param name="Played">Scored questions already locked.</param>
/// <param name="Taken">Scored questions with the verdict «зараховано» (Своя гра: the pluses).</param>
/// <param name="PlusPoints">Своя гра: the sum of the taken questions' values.</param>
/// <param name="Minuses">Своя гра: wrong answers.</param>
/// <param name="MinusPoints">Своя гра: the sum of the wrong answers' values.</param>
public sealed record TrainingScore(int Total, int Played, int Taken, int PlusPoints, int Minuses, int MinusPoints)
{
    /// <summary>
    /// Every scored question is played. Skipping the unscored warm-up or shoot-out doesn't keep a run open; a package
    /// with nothing to score is never finished.
    /// </summary>
    public bool Finished => Total > 0 && Played >= Total;

    /// <summary>Своя гра: pluses and minuses summed.</summary>
    public int Points => PlusPoints - MinusPoints;

    /// <param name="outcomes">QuestionId → <see cref="TrainingAnswer.Outcome"/> of the locked questions.</param>
    public static TrainingScore Compute(IEnumerable<TrainingQuestion> order, IReadOnlyDictionary<int, int> outcomes)
    {
        int total = 0, played = 0, taken = 0, plusPoints = 0, minuses = 0, minusPoints = 0;
        foreach (var question in order.Where(q => q.Scored))
        {
            total++;
            if (!outcomes.TryGetValue(question.QuestionId, out var outcome))
                continue;

            played++;
            if (outcome == TrainingAnswer.Correct)
            {
                taken++;
                plusPoints += question.Value ?? 0;
            }
            else if (outcome == TrainingAnswer.Wrong)
            {
                minuses++;
                minusPoints += question.Value ?? 0;
            }
        }

        return new TrainingScore(total, played, taken, plusPoints, minuses, minusPoints);
    }
}
