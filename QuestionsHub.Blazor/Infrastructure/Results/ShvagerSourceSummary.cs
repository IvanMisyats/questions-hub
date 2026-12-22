namespace QuestionsHub.Blazor.Infrastructure.Results;

/// <summary>
/// One Своя гра results source in numbers. The mean is per source: two sources may have played different questions at
/// different values, so one mean over them would say nothing.
/// </summary>
/// <param name="MeanScore">Mean of the players' points over everything the source played, at its own values.</param>
public sealed record ShvagerSourceSummary(string Title, int Battles, int Players, int MeanScore)
{
    /// <param name="players">The source's player rows: one player in one battle each.</param>
    public static ShvagerSourceSummary Of(string title, IReadOnlyCollection<(int? BattleNumber, decimal Points)> players) => new(
        title,
        // Same rule as the aggregator: a row without a battle number is a battle of its own
        players.Select((p, i) => p.BattleNumber ?? -1 - i).Distinct().Count(),
        players.Count,
        players.Count > 0 ? (int)Math.Round(players.Average(p => p.Points)) : 0);
}
