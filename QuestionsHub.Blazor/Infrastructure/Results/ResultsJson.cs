using System.Text.Json;

namespace QuestionsHub.Blazor.Infrastructure.Results;

/// <summary>
/// Single owner of the TeamResult.ResultsByQuestionJson schema: dict QuestionId → outcome, key present = in the
/// denominator. ЩДК: 0|1 (read by QuestionStatsAggregator/StandingsBuilder). Своя гра: 1 | -1 (wrong) | 0 (no answer),
/// read only by ShvagerStatsAggregator — the ЩДК readers would count -1 wrongly.
/// All readers share one failure policy: a corrupt row degrades to «no per-question data»
/// instead of crashing the reader.
/// </summary>
public static class ResultsJson
{
    public static Dictionary<int, int>? ParseResultsByQuestion(string? resultsByQuestionJson)
    {
        if (string.IsNullOrEmpty(resultsByQuestionJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<int, int>>(resultsByQuestionJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
