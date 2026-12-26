using System.Globalization;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure.Training;

/// <summary>A question the training offers, in order of play.</summary>
/// <param name="Scored">
/// Counts in the score and the comparison: ЩДК regular tours only (warm-up and shoot-out are played, not scored);
/// every offered Своя гра question.
/// </param>
/// <param name="Value">Своя гра: the question's value (10…50); null for ЩДК.</param>
public sealed record TrainingQuestion(int QuestionId, string Number, int TourId, bool Scored, int? Value);

/// <summary>The order of play of a training.</summary>
public static class TrainingOrder
{
    /// <summary>
    /// The package page's order (<see cref="TourOrdering"/>): tours by position (ЩДК: warm-up first, shoot-out last; Своя гра:
    /// only <see cref="IsPlayableTheme">playable themes</see>), then the questions of a tour, block by block.
    /// </summary>
    /// <param name="tours">The package's tours with their blocks (Id, OrderIndex) and questions (Id, Number, OrderIndex, BlockId).</param>
    public static List<TrainingQuestion> Build(PackageType type, IEnumerable<Tour> tours)
    {
        var result = new List<TrainingQuestion>();
        foreach (var tour in TourOrdering.InOrder(tours))
        {
            var questions = TourOrdering.QuestionsInOrder(tour);
            if (type == PackageType.Shvager)
            {
                if (!IsPlayableTheme(questions.Select(q => q.Number)))
                    continue;

                result.AddRange(questions.Select(q => new TrainingQuestion(q.Id, q.Number, tour.Id, Scored: true, Value(q.Number))));
            }
            else
            {
                result.AddRange(questions.Select(q => new TrainingQuestion(q.Id, q.Number, tour.Id, tour.Type == TourType.Regular, null)));
            }
        }

        return result;
    }

    /// <summary>
    /// A Своя гра theme training offers: every question has a positive whole value. Reserve themes («10-30») replace
    /// questions rather than being played, and a placeholder value («0», blank) marks an unfinished theme; neither can
    /// be scored. A theme short of five questions is still played.
    /// </summary>
    public static bool IsPlayableTheme(IEnumerable<string> questionValues)
    {
        var values = questionValues.ToList();
        return values.Count > 0 && !ShvagerValues.IsReserveTheme(values) && values.All(v => Value(v) > 0);
    }

    private static int Value(string number) =>
        int.TryParse(number.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : 0;
}
