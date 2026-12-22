using System.Text.Json;

namespace QuestionsHub.Blazor.Infrastructure.Results;

/// <summary>
/// Single owner of the TeamResult JSON schemas.
/// <list type="bullet">
/// <item><c>ResultsByQuestionJson</c>: dict QuestionId → outcome, key present = in the denominator. ЩДК: 0|1 (read by
/// QuestionStatsAggregator/StandingsBuilder). Своя гра: 1 | -1 (wrong) | 0 (no answer), read only by
/// ShvagerStatsAggregator — the ЩДК readers would count -1 wrongly.</item>
/// <item><c>ResultsByTourJson</c>: array of correct answers per regular tour, in tour order (uploads only).</item>
/// </list>
/// All readers share one failure policy: a corrupt row degrades to «no per-question data»
/// instead of crashing the reader.
/// </summary>
public static class ResultsJson
{
    public static Dictionary<int, int>? ParseResultsByQuestion(string? resultsByQuestionJson) =>
        Parse<Dictionary<int, int>>(resultsByQuestionJson);

    public static int[]? ParseResultsByTour(string? resultsByTourJson) => Parse<int[]>(resultsByTourJson);

    private static T? Parse<T>(string? json) where T : class
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
