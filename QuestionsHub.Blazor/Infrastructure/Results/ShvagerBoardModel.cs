using System.Globalization;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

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
/// <param name="Mine">
/// The signed-in user's own training, per column: 1 right, −1 wrong, 0 pass, null not played or no such question.
/// Null for everyone else — another user's training never reaches the board.
/// </param>
/// <param name="QuestionCount">Columns the theme has a question for (with or without stats).</param>
/// <param name="Stage">The stage («Етап 1») whose first row this is: its heading is printed above the row.</param>
public sealed record ShvagerBoardRow(
    string Theme, IReadOnlyList<ShvagerBoardCell?> Cells, IReadOnlyList<int?>? Mine = null, int QuestionCount = 0,
    string? Stage = null)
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
    public int Balance => BalanceOf(Cells);

    /// <summary>Questions of the theme the user played in training.</summary>
    public int MinePlayed => Mine?.Count(m => m != null) ?? 0;

    /// <summary>The user's points on the theme: +value right, −value wrong, 0 pass; null when they played none of it.</summary>
    public int? MinePoints => MinePlayed == 0
        ? null
        : Mine!.Select((outcome, i) => Math.Sign(outcome ?? 0) * ShvagerBoardModel.Values[i]).Sum();

    /// <summary>
    /// <see cref="Balance"/> over only the questions the user played, so a partly played theme compares like with
    /// like; null when they played none of it.
    /// </summary>
    public int? MineBalance => MinePlayed == 0 ? null : BalanceOf(Cells.Where((_, i) => Mine![i] != null));

    private static int BalanceOf(IEnumerable<ShvagerBoardCell?> cells) => (int)Math.Round(cells
        .Where(c => c is { Battles: > 0 })
        .Sum(c => (double)c!.Value * (c.Taken - c.Wrong) / c.Battles));
}

/// <summary>A theme of the package as the board needs it.</summary>
/// <param name="Stage">The stage that starts at this theme (<see cref="Domain.Tour.Stage"/>).</param>
public sealed record ShvagerBoardTheme(string Title, IReadOnlyList<(int Id, string Number)> Questions, string? Stage = null);

/// <summary>
/// The Своя гра results board («табло»): a row per theme that has stats, columns 10…50 — the game board itself,
/// shaded by how often each question was taken. Built from the battle aggregates; never sees player names.
/// </summary>
public sealed class ShvagerBoardModel
{
    public static readonly int[] Values = [10, 20, 30, 40, 50];

    public required IReadOnlyList<ShvagerBoardRow> Rows { get; init; }

    /// <summary>Battles behind the fullest cell of the board.</summary>
    public int MaxBattles => _maxBattles ??= Rows.SelectMany(r => r.Cells).Max(c => c?.Battles) ?? 0;

    private int? _maxBattles;

    /// <summary>
    /// A cell that fewer battles played than the fullest one prints its battle count: with several sources, percentages
    /// of 8 and of 29 battles must not look alike. Compared with the fullest cell, not with the total number of battles:
    /// when every source played its own part of the package, each cell has only a part of the total.
    /// </summary>
    public bool ShowsBattles(ShvagerBoardCell cell) => cell.Battles < MaxBattles;

    /// <param name="themes">Themes in package order (by OrderIndex).</param>
    /// <param name="trainingOutcomes">
    /// The signed-in user's own training (QuestionId → 1 | −1 | 0), only on that user's own page; null for everyone else.
    /// </param>
    public static ShvagerBoardModel Build(
        IEnumerable<ShvagerBoardTheme> themes,
        IReadOnlyDictionary<int, ShvagerQuestionAggregate> aggregates,
        IReadOnlyDictionary<int, int>? trainingOutcomes = null)
    {
        var rows = new List<(string? Stage, ShvagerBoardRow? Row)>();
        foreach (var (title, questions, stage) in themes)
        {
            ShvagerBoardRow? row = null;
            var columns = Values
                .Select(value => questions.FirstOrDefault(q => q.Number.Trim() == value.ToString(CultureInfo.InvariantCulture)))
                .ToList();
            var cells = columns
                .Select((question, i) =>
                    question.Number != null && aggregates.TryGetValue(question.Id, out var a) && a.Battles > 0
                        ? new ShvagerBoardCell(question.Id, Values[i], a.Taken, a.Battles, a.Wrong)
                        : null)
                .ToList();
            if (cells.Any(c => c != null))
            {
                var mine = trainingOutcomes == null
                    ? null
                    : columns
                        .Select(q => q.Number != null && trainingOutcomes.TryGetValue(q.Id, out var outcome) ? (int?)outcome : null)
                        .ToList();
                row = new ShvagerBoardRow(title, cells, mine, columns.Count(q => q.Number != null));
            }

            rows.Add((stage, row));
        }

        // A stage whose first theme has no stats is still named, above its first row
        return new ShvagerBoardModel
        {
            Rows = ShvagerStages.WithHeadings(rows, r => r.Stage, r => r.Row != null)
                .Select(r => r.Theme.Row! with { Stage = r.Heading })
                .ToList()
        };
    }
}
