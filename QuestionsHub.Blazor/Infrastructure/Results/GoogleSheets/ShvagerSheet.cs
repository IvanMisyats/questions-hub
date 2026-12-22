namespace QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;

/// <summary>A player's mark on one question: 1 correct, -1 wrong, 0 did not answer.</summary>
public enum ShvagerMark : sbyte
{
    Wrong = -1,
    None = 0,
    Correct = 1
}

/// <summary>One question row of the sheet, with every player's mark (aligned with <see cref="ShvagerSheet.Players"/>).</summary>
public sealed record ShvagerSheetQuestion(int Row, int Value, string Text, IReadOnlyList<ShvagerMark> Marks);

/// <summary>A theme: its header title (may be empty) and its question rows in sheet order.</summary>
public sealed record ShvagerSheetTheme(string Title, IReadOnlyList<ShvagerSheetQuestion> Questions);

/// <summary>A player column: the name from the names row and the battle it belongs to (index into <see cref="ShvagerSheet.Battles"/>).</summary>
public sealed record ShvagerSheetPlayer(string Name, int BattleIndex);

/// <summary>
/// A battle (one game of 2–4 players). <see cref="Number"/> is 1-based in sheet order over every labelled battle,
/// <see cref="Played"/> is false when none of its players has any mark (an empty slot or a game not played).
/// </summary>
public sealed record ShvagerSheetBattle(int Number, string Label, string? Division, bool Played, IReadOnlyList<int> PlayerIndexes);

/// <summary>A parsed results tab.</summary>
public sealed class ShvagerSheet
{
    /// <summary>
    /// The «Швагер-ліга» template: the sheet and the package are the same edition, so its order and values are reliable.
    /// Another tournament's sheet may hold other values or other questions than the package.
    /// </summary>
    public required bool IsLeagueTemplate { get; init; }

    public required IReadOnlyList<ShvagerSheetTheme> Themes { get; init; }

    public required IReadOnlyList<ShvagerSheetBattle> Battles { get; init; }

    public required IReadOnlyList<ShvagerSheetPlayer> Players { get; init; }

    /// <summary>User-facing parse warnings (uk-UA).</summary>
    public required List<string> Warnings { get; init; }

    public IEnumerable<ShvagerSheetQuestion> Questions => Themes.SelectMany(t => t.Questions);
}
