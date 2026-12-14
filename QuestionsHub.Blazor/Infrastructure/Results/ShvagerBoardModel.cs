using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure.Results;

/// <summary>One cell of the Своя гра board: a question's battle stats.</summary>
public sealed record ShvagerBoardCell(int QuestionId, int Value, int Taken, int Battles, int Wrong)
{
    public int Percent => QuestionStat.CalcPercent(Taken, Battles);

    /// <summary>
    /// Shade step: 0 = nobody took it, then up to 33 %, 34–66 %, over 66 % → 1…3. Three bands, not more: the cell prints
    /// the exact percentage, and three soft tints keep the red «✗» readable on every step in both themes.
    /// </summary>
    public int Step => Taken == 0 ? 0 : Percent <= 33 ? 1 : Percent <= 66 ? 2 : 3;
}

/// <summary>A theme row: cells for 10…50 (null where the package has no such question or no stats) and its totals.</summary>
public sealed record ShvagerBoardRow(string Theme, IReadOnlyList<ShvagerBoardCell?> Cells)
{
    public int Taken => Cells.Sum(c => c?.Taken ?? 0);

    public int Played => Cells.Sum(c => c?.Battles ?? 0);

    public int Wrong => Cells.Sum(c => c?.Wrong ?? 0);

    public int Percent => QuestionStat.CalcPercent(Taken, Played);

    /// <summary>
    /// Average net points a battle's players together scored on the theme: Σ value · (taken − wrong) / battles.
    /// High = an easy theme that gave points, negative = a theme that took them. A battle counts one correct answer
    /// per question even when a sheet credits two players (only one can take it — the second plus is a data error).
    /// </summary>
    public int Balance => (int)Math.Round(Cells.Where(c => c is { Battles: > 0 })
        .Sum(c => (double)c!.Value * (c.Taken - c.Wrong) / c.Battles));
}

/// <summary>
/// The Своя гра results board («табло»): a row per theme that has stats, columns 10…50 — the game board itself,
/// shaded by how often each question was taken. Built from the battle aggregates; never sees player names.
/// </summary>
public sealed class ShvagerBoardModel
{
    public static readonly int[] Values = [10, 20, 30, 40, 50];

    public required IReadOnlyList<ShvagerBoardRow> Rows { get; init; }

    /// <param name="tours">Themes in package order (by OrderIndex): title and questions (id, number).</param>
    public static ShvagerBoardModel Build(
        IEnumerable<(string Title, IReadOnlyList<(int Id, string Number)> Questions)> tours,
        IReadOnlyDictionary<int, ShvagerQuestionAggregate> aggregates)
    {
        var rows = new List<ShvagerBoardRow>();
        foreach (var (title, questions) in tours)
        {
            var cells = Values
                .Select(value =>
                {
                    var question = questions.FirstOrDefault(q => q.Number.Trim() == value.ToString());
                    return question.Number != null && aggregates.TryGetValue(question.Id, out var a) && a.Battles > 0
                        ? new ShvagerBoardCell(question.Id, value, a.Taken, a.Battles, a.Wrong)
                        : null;
                })
                .ToList();
            if (cells.Any(c => c != null))
            {
                rows.Add(new ShvagerBoardRow(title, cells));
            }
        }

        return new ShvagerBoardModel { Rows = rows };
    }
}
