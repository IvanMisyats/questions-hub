using System.Text.RegularExpressions;

namespace QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;

/// <summary>
/// Which rows and columns of a results tab hold what (0-based). The «Швагер-ліга» template is recognized by its header
/// and has a fixed layout. Any other tab is read by its content, as long as it is the same kind of grid: a row per
/// question with the whole question card in one cell, a column per player, players grouped into battles.
/// Found that way (docs/SHVAGER_RESULTS.md): question cards in A or B, count columns «Плюс»/«Мінус» or none, a row of battle
/// labels above the names or none.
/// </summary>
public sealed partial record ShvagerSheetLayout
{
    private const int TextColumnCandidates = 4;
    private const int MinQuestions = 5;
    private const int MinNames = 2;
    private const int CountColumnReach = 3;

    /// <summary>The «Швагер-ліга» template («Аналіз кількості взятих»), the same in every season since 2021.</summary>
    public static readonly ShvagerSheetLayout LeagueTemplate = new()
    {
        IsLeagueTemplate = true,
        LabelRow = 0,
        NamesRow = 1,
        TextColumn = 1,
        ValueColumn = 0,
        PlusColumn = 2,
        MinusColumn = 3,
        FirstBattleColumn = 5
    };

    public required bool IsLeagueTemplate { get; init; }

    /// <summary>The row of battle labels; null when the names are in the first row.</summary>
    public required int? LabelRow { get; init; }

    public required int NamesRow { get; init; }

    public required int TextColumn { get; init; }

    /// <summary>The column with the bare value (10…50); null when the value is only in the question's text.</summary>
    public required int? ValueColumn { get; init; }

    public required int? PlusColumn { get; init; }

    public required int? MinusColumn { get; init; }

    /// <summary>The first column that can belong to a battle.</summary>
    public required int FirstBattleColumn { get; init; }

    // Whole words only: «Плюснін» is a player
    [GeneratedRegex(@"^\s*(?:кільк\w*\.?\s+)?плюс(?:и|ів)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PlusHeader();

    [GeneratedRegex(@"^\s*(?:кільк\w*\.?\s+)?мінус(?:и|ів)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex MinusHeader();

    // «Бій 22 (35)», «Фінал - Б29 (34)», «Малий фінал», «Б31 (32)», «Ліга 2», «Група А»: a battle word, its number or
    // letter, the number of another numbering, a number in brackets. Whatever follows (it may be a name) is not matched.
    [GeneratedRegex(
        @"^(?:малий\s+фінал|фінал|півфінал|чвертьфінал|стик\w*\s+бій|бій|ліга|група|матч|гра|б(?=\s*[0-9]))(?!\p{L})" +
        @"(?:\s*№?\s*(?:[0-9]+|\p{L}[0-9]*(?!\p{L})))?(?:\s*[-–]\s*б\s*[0-9]+)?(?:\s*\([0-9]+\))?",
        RegexOptions.IgnoreCase)]
    private static partial Regex BattleLabelPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>
    /// The part of a cell that names a battle, or null when the cell isn't a battle label. In some finals the players'
    /// names stand where other tabs have the labels, so nothing else from that row may be stored or shown.
    /// </summary>
    public static string? BattleLabel(string cell)
    {
        var match = BattleLabelPattern().Match(Normalize(cell));
        return match.Success ? match.Value.Trim() : null;
    }

    private static string Normalize(string cell) => Whitespace().Replace(cell, " ").Trim();

    /// <summary>Throws <see cref="ResultsLoadException"/> (uk-UA) when the tab isn't a grid this reader knows.</summary>
    public static ShvagerSheetLayout Detect(List<List<string>> rows)
    {
        var corner = rows.Count > 0 ? Cell(rows[0], 2) : "";
        if (corner.Contains("кільк", StringComparison.OrdinalIgnoreCase) && corner.Contains("плюс", StringComparison.OrdinalIgnoreCase))
        {
            return LeagueTemplate;
        }

        var text = Enumerable.Range(0, TextColumnCandidates)
            .Select(c => (Column: c, Questions: rows.Count(r => ShvagerSheetParser.QuestionValue(Cell(r, c)) != null)))
            .MaxBy(x => x.Questions);
        if (text.Questions < MinQuestions)
        {
            throw new ResultsLoadException(
                "Вкладка має інший формат: не знайдено запитань «10. …» – «50. …». Очікується таблиця, де кожне запитання — рядок із повним текстом, а кожен гравець — стовпець.");
        }

        var firstQuestion = rows.FindIndex(r => ShvagerSheetParser.QuestionValue(Cell(r, text.Column)) != null);
        var namesRow = firstQuestion - 1;
        while (namesRow >= 0 && rows[namesRow].Skip(text.Column + 1).Count(IsName) < MinNames)
        {
            namesRow--;
        }

        if (namesRow < 0)
        {
            throw new ResultsLoadException("Вкладка має інший формат: над запитаннями не знайдено рядка з іменами гравців.");
        }

        int? CountColumn(Regex header) => Enumerable.Range(text.Column + 1, CountColumnReach)
            .Where(c => header.IsMatch(Cell(rows[namesRow], c)) || (namesRow > 0 && header.IsMatch(Cell(rows[namesRow - 1], c))))
            .Select(c => (int?)c)
            .FirstOrDefault();

        var plus = CountColumn(PlusHeader());
        var minus = CountColumn(MinusHeader());
        return new ShvagerSheetLayout
        {
            IsLeagueTemplate = false,
            LabelRow = namesRow > 0 ? namesRow - 1 : null,
            NamesRow = namesRow,
            TextColumn = text.Column,
            // «8.30» (theme 8, value 30) in the column left of the text is no value, and Sheets turns some into dates
            ValueColumn = null,
            PlusColumn = plus,
            MinusColumn = minus,
            FirstBattleColumn = Math.Max(text.Column, Math.Max(plus ?? 0, minus ?? 0)) + 1
        };
    }

    /// <summary>
    /// A cell of the names row that can be a player's name. Only a cell that is a battle label as a whole isn't:
    /// «Бій» and «Гра» are surnames too.
    /// </summary>
    public static bool IsName(string cell) =>
        !string.IsNullOrWhiteSpace(cell) && !ShvagerSheetParser.TryParseNumber(cell.Trim(), out _)
        && !PlusHeader().IsMatch(cell) && !MinusHeader().IsMatch(cell) && BattleLabel(cell) != Normalize(cell);

    private static string Cell(List<string> row, int index) => ShvagerSheetParser.Cell(row, index);
}
