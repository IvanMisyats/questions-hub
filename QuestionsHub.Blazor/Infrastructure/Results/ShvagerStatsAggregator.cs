namespace QuestionsHub.Blazor.Infrastructure.Results;

/// <summary>
/// Своя гра outcome of one question over a set of battles: battles where it was taken (some player answered
/// correctly), battles that played it, and wrong answers («мінуси») in total.
/// </summary>
public readonly record struct ShvagerQuestionAggregate(int Taken, int Battles, int Wrong);

/// <summary>One stored player row as the aggregator needs it (no name — public pages never read names).</summary>
public readonly record struct ShvagerPlayerRow(int SourceId, int? BattleNumber, string? ResultsByQuestionJson);

/// <summary>
/// Aggregates per-question battle counts from Своя гра player rows (<c>ResultsByQuestionJson</c>: QuestionId → 1 | -1 | 0,
/// key present = the player's battle played that question). A battle is identified by (source, battle number); it
/// counts once per question however many of its players answered — a sheet that credits two players of one battle
/// still yields one taken battle. Shared by the persisted recompute and the results page's per-source view.
/// </summary>
public static class ShvagerStatsAggregator
{
    public static Dictionary<int, ShvagerQuestionAggregate> Aggregate(IEnumerable<ShvagerPlayerRow> players, ISet<int> validQuestionIds)
    {
        var battles = new Dictionary<(int Source, int Battle), Dictionary<int, (bool Taken, int Wrong)>>();
        var orphan = 0;
        foreach (var player in players)
        {
            var byQuestion = ResultsJson.ParseResultsByQuestion(player.ResultsByQuestionJson);
            if (byQuestion == null)
            {
                continue;
            }

            // A row without a battle number (never written for Своя гра) is its own battle rather than merged with others
            var key = (player.SourceId, player.BattleNumber ?? --orphan);
            if (!battles.TryGetValue(key, out var battle))
            {
                battles[key] = battle = [];
            }

            foreach (var (questionId, outcome) in byQuestion)
            {
                if (!validQuestionIds.Contains(questionId))
                {
                    continue;
                }

                var current = battle.GetValueOrDefault(questionId);
                battle[questionId] = (current.Taken || outcome > 0, current.Wrong + (outcome < 0 ? 1 : 0));
            }
        }

        var aggregates = new Dictionary<int, ShvagerQuestionAggregate>();
        foreach (var battle in battles.Values)
        {
            foreach (var (questionId, (taken, wrong)) in battle)
            {
                var current = aggregates.GetValueOrDefault(questionId);
                aggregates[questionId] = new ShvagerQuestionAggregate(
                    current.Taken + (taken ? 1 : 0), current.Battles + 1, current.Wrong + wrong);
            }
        }

        return aggregates;
    }
}
