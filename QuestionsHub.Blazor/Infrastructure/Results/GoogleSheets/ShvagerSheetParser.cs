using System.Globalization;
using System.Text.RegularExpressions;

namespace QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;

/// <summary>
/// Reads one tab of the «Швагер-ліга» results template («Аналіз кількості взятих», unchanged since 2021):
/// row 1 has «кільк. плюсів» in C and a battle label at the first column of every battle (from F); row 2 has the
/// players' names; then per theme a header row (title in B — column A is leftover template text) and five
/// question rows (A = value, B = the full question text, then one cell per player: 1 correct, -1 wrong, blank).
/// The sheet's own count columns (C/D) and formula rows are ignored except as a cross-check.
/// Throws <see cref="ResultsLoadException"/> (uk-UA) when the tab can't be used.
/// </summary>
public static partial class ShvagerSheetParser
{
    private const int FirstBattleColumn = 5; // F
    private const int TemplateStride = 5; // 4 player columns + a spacer per battle, in every tab since 2021
    private const string TotalsLabel = "Ʃ всего"; // «Ʃ всего» — the last such row holds the players' totals

    /// <summary>Name given to a column that has marks but no player name in row 2.</summary>
    public const string UnnamedPlayer = "(без імені)";

    /// <summary>Label of a battle slot on the label grid that has no label in row 1.</summary>
    public const string UnlabelledBattle = "(без назви)";

    private static readonly int[] Values = [10, 20, 30, 40, 50];

    [GeneratedRegex(@"^\s*([0-9]{2})\s*[.)]")]
    private static partial Regex QuestionPrefix();

    [GeneratedRegex(@"^\s*Тема\s*[0-9]+\s*[.:]\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ThemePrefix();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    // «Ліга А, червоний», «Ліга Б1, жовтий», «Ліга В2 помаранчевий» (no comma), 2021's «Ліга Г, …»
    [GeneratedRegex(@"^Ліга\s+([АБВГ])([0-9]?)(?=[\s,]|$)")]
    private static partial Regex LeagueLabel();

    // «Стиковоний бій 1» (sic), «Стиковий бій 2»
    [GeneratedRegex(@"^Сти\w*\s+бій", RegexOptions.IgnoreCase)]
    private static partial Regex PlayoffLabel();

    public static ShvagerSheet Parse(string csv) => Parse(CsvReader.Read(csv));

    public static ShvagerSheet Parse(List<List<string>> rows)
    {
        if (rows.Count < 3 || !Cell(rows[0], 2).Contains("плюс", StringComparison.OrdinalIgnoreCase))
        {
            throw new ResultsLoadException(
                "Вкладка має інший формат: очікується таблиця результатів Швагер-ліги («Аналіз кількості взятих», у клітинці C1 — «кільк. плюсів»).");
        }

        var width = rows.Max(r => r.Count);
        var warnings = new List<string>();
        var spans = ReadBattleSpans(rows[0], width, warnings);
        if (spans.Count == 0)
        {
            throw new ResultsLoadException("На вкладці не знайдено жодного бою (назви боїв — у першому рядку, починаючи зі стовпця F).");
        }

        // Every column of every battle is a candidate player column: a player is a column with a name in row 2
        // or with marks (a forgotten name must not lose that player's answers)
        var columns = spans
            .SelectMany((s, battle) => Enumerable.Range(s.Start, s.End - s.Start).Select(c => (Column: c, Battle: battle)))
            .ToList();

        var themes = new List<(string Title, List<(int Row, int Value, string Text, ShvagerMark[] Marks)> Questions)>();
        List<(int Row, int Value, string Text, ShvagerMark[] Marks)>? current = null;
        int blankValueRows = 0, positionalValueRows = 0, skippedRows = 0, valueConflicts = 0, textMarks = 0, noTextRows = 0;
        var headersWithMarks = 0;
        var oddValues = new SortedSet<decimal>();

        for (var r = 2; r < rows.Count; r++)
        {
            var row = rows[r];
            var a = Cell(row, 0).Trim();
            var b = Cell(row, 1);
            if (a.StartsWith('Ʃ'))
            {
                // «Ʃ за тему» / «Ʃ всего» close the theme: nothing below them (the summary lines under the last
                // theme) can extend it with a positional value
                current = null;
                continue;
            }

            var aValue = TryParseValue(a);
            var hasMarks = columns.Any(c => TryParseNumber(Cell(row, c.Column).Trim(), out var n) && n != 0);
            if (b.Trim().Length == 0)
            {
                // No text: a played question still has its value and marks. Anything else is not a question —
                // the empty rows of an unplayed final, or a line of battle places under the last theme. A row with
                // only leftover template text in A is a theme header without a title: it still ends the theme.
                if (aValue == null || !hasMarks)
                {
                    if (aValue == null && a.Length > 0 && !hasMarks)
                    {
                        current = null;
                    }

                    continue;
                }

                noTextRows++;
            }

            var prefix = QuestionPrefix().Match(b);
            int? bValue = prefix.Success && Values.Contains(int.Parse(prefix.Groups[1].Value, CultureInfo.InvariantCulture))
                ? int.Parse(prefix.Groups[1].Value, CultureInfo.InvariantCulture)
                : null;

            // Without a value, the sheet's plus/minus count formulas (C and D, numeric on every question row) tell a
            // question from a theme header or a summary line. Marks alone don't: a header can carry a stray mark.
            var isQuestion = aValue != null || bValue != null
                             || (TryParseNumber(Cell(row, 2).Trim(), out _) && TryParseNumber(Cell(row, 3).Trim(), out _));
            if (!isQuestion)
            {
                if (hasMarks)
                {
                    headersWithMarks++;
                }

                current = [];
                themes.Add((ThemePrefix().Replace(b.Trim(), ""), current));
                continue;
            }

            int value;
            if (aValue != null)
            {
                value = aValue.Value;
                if (bValue != null && bValue != aValue)
                {
                    valueConflicts++;
                }
            }
            else if (bValue != null)
            {
                value = bValue.Value;
                blankValueRows++;
            }
            else
            {
                // No value anywhere: the next one in the theme (10, 20, … 50)
                var next = current is { Count: > 0 } ? current[^1].Value + 10 : 10;
                if (current == null || current.Count >= Values.Length || !Values.Contains(next))
                {
                    skippedRows++;
                    continue;
                }

                value = next;
                positionalValueRows++;
            }

            if (current == null)
            {
                current = [];
                themes.Add(("", current));
            }

            var marks = new ShvagerMark[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                var raw = Cell(row, columns[i].Column).Trim();
                if (raw.Length == 0)
                {
                    continue;
                }

                if (!TryParseNumber(raw, out var number))
                {
                    textMarks++;
                    continue;
                }

                if (number != 0 && number != 1 && number != -1)
                {
                    oddValues.Add(number);
                }

                marks[i] = number > 0 ? ShvagerMark.Correct : number < 0 ? ShvagerMark.Wrong : ShvagerMark.None;
            }

            current.Add((r + 1, value, b, marks));
        }

        var rawQuestions = themes.SelectMany(t => t.Questions).ToList();
        if (rawQuestions.Count == 0)
        {
            throw new ResultsLoadException("На вкладці немає запитань — можливо, це порожня вкладка.");
        }

        // Players: named columns, plus unnamed columns that have marks
        var players = new List<(string Name, int Column, int Battle, int CandidateIndex)>();
        var unnamedWithMarks = 0;
        for (var i = 0; i < columns.Count; i++)
        {
            var name = Whitespace().Replace(Cell(rows[1], columns[i].Column), " ").Trim();
            if (name.Length == 0)
            {
                if (!rawQuestions.Any(q => q.Marks[i] != ShvagerMark.None))
                {
                    continue;
                }

                unnamedWithMarks++;
                name = UnnamedPlayer;
            }

            players.Add((name, columns[i].Column, columns[i].Battle, i));
        }

        var themeList = themes
            .Where(t => t.Questions.Count > 0)
            .Select(t => new ShvagerSheetTheme(t.Title, t.Questions
                .Select(q => new ShvagerSheetQuestion(q.Row, q.Value, q.Text, players.Select(p => q.Marks[p.CandidateIndex]).ToArray()))
                .ToList()))
            .ToList();
        var questions = themeList.SelectMany(t => t.Questions).ToList();

        var playerList = players.Select(p => new ShvagerSheetPlayer(p.Name, p.Battle)).ToList();
        var battleList = spans
            .Select((s, battle) =>
            {
                var indexes = Enumerable.Range(0, players.Count).Where(p => players[p].Battle == battle).ToList();
                return new ShvagerSheetBattle(battle + 1, s.Label, Division(s.Label),
                    indexes.Any(p => questions.Any(q => q.Marks[p] != ShvagerMark.None)), indexes);
            })
            .ToList();
        if (!battleList.Any(b => b.Played))
        {
            throw new ResultsLoadException("Результати на цій вкладці ще не заповнено — жоден гравець не має позначок «+» чи «−».");
        }

        if (blankValueRows > 0)
        {
            warnings.Add($"Номінал {blankValueRows} запит. узято з тексту — у стовпці A порожньо.");
        }

        if (positionalValueRows > 0)
        {
            warnings.Add($"Номінал {positionalValueRows} запит. визначено за порядком у темі — його немає ні в стовпці A, ні в тексті.");
        }

        if (skippedRows > 0)
        {
            warnings.Add($"Пропущено рядків, схожих на запитання, але без номіналу й поза темою: {skippedRows}.");
        }

        if (headersWithMarks > 0)
        {
            warnings.Add($"Позначки в рядках назв тем пропущено (рядків: {headersWithMarks}).");
        }

        if (noTextRows > 0)
        {
            warnings.Add($"Запитань без тексту в таблиці: {noTextRows} — їх зіставлено з пакетом лише за номіналом.");
        }

        if (unnamedWithMarks > 0)
        {
            warnings.Add($"Позначки є в {unnamedWithMarks} стовп. без імені гравця — їх зараховано як «{UnnamedPlayer}».");
        }

        if (valueConflicts > 0)
        {
            warnings.Add($"У {valueConflicts} запит. номінал у стовпці A не збігається з номером у тексті — використано стовпець A.");
        }

        if (oddValues.Count > 0)
        {
            warnings.Add($"Незвичні позначки ({string.Join(", ", oddValues.Select(v => v.ToString(CultureInfo.InvariantCulture)))}) зараховано як «+» або «−».");
        }

        if (textMarks > 0)
        {
            warnings.Add($"Пропущено клітинок з текстом замість позначки: {textMarks}.");
        }

        var collisions = questions.Sum(q => battleList.Count(b => b.PlayerIndexes.Count(p => q.Marks[p] == ShvagerMark.Correct) > 1));
        if (collisions > 0)
        {
            warnings.Add($"Двоє гравців одного бою отримали «+» за те саме запитання ({collisions} раз.) — такий бій зараховано один раз.");
        }

        AddTotalsCheck(rows, players.Select(p => p.Column).ToList(), playerList, battleList, questions, warnings);

        return new ShvagerSheet { Themes = themeList, Battles = battleList, Players = playerList, Warnings = warnings };
    }

    /// <summary>
    /// Normalized division of a battle label: «А», «Б1», «В3», 2021's «Г»; «Фінал»; «Плей-оф». Null when unknown
    /// (e.g. the cups' group labels «А1», «Є2»).
    /// </summary>
    public static string? Division(string label)
    {
        var league = LeagueLabel().Match(label);
        if (league.Success)
        {
            return league.Groups[1].Value + league.Groups[2].Value;
        }

        if (label.StartsWith("Фінал", StringComparison.OrdinalIgnoreCase))
        {
            return "Фінал";
        }

        return PlayoffLabel().IsMatch(label) ? "Плей-оф" : null;
    }

    /// <summary>
    /// Battles from the label row: each label starts a battle that runs to the next label (or the last column).
    /// Labels sit on a fixed grid (every 5 columns in every tab since 2021); a cell off that grid is a note such as
    /// «не грав» above one player — it belongs to the battle on its left and must not split it.
    /// </summary>
    private static List<(string Label, int Start, int End)> ReadBattleSpans(List<string> labelRow, int width, List<string> warnings)
    {
        var cells = Enumerable.Range(FirstBattleColumn, Math.Max(0, width - FirstBattleColumn))
            .Where(c => Cell(labelRow, c).Trim().Length > 0)
            .ToList();
        // The grid is the most common gap between labels — when at least two gaps agree. With fewer labels (a final:
        // one or two battles) a single gap is no evidence (a note next to a label would set it), so the template's own
        // 5-column grid applies.
        var commonGap = cells.Zip(cells.Skip(1), (a, b) => b - a)
            .GroupBy(gap => gap)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .FirstOrDefault();
        var stride = commonGap is { } g && g.Count() >= 2 ? g.Key : TemplateStride;
        var starts = cells.Count > 0 ? cells.Where(c => (c - cells[0]) % stride == 0).ToList() : cells;
        var notes = cells.Except(starts).Select(c => Whitespace().Replace(Cell(labelRow, c), " ").Trim()).ToList();
        if (notes.Count > 0)
        {
            warnings.Add($"Примітки в рядку назв боїв пропущено: {string.Join(", ", notes.Select(n => $"«{n}»"))}.");
        }

        // The last battle ends with the grid too, not at the sheet's edge: helper columns to the right are not players.
        // A gap of several grid steps between labels is an unlabelled battle slot, not one wide battle.
        var spans = new List<(string Label, int Start, int End)>();
        var unlabelled = 0;
        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1] : Math.Min(width, starts[i] + stride);
            var label = Whitespace().Replace(Cell(labelRow, starts[i]), " ").Trim();
            for (var start = starts[i]; start < end; start += stride)
            {
                if (start > starts[i])
                {
                    unlabelled++;
                }

                spans.Add((start == starts[i] ? label : UnlabelledBattle, start, Math.Min(end, start + stride)));
            }
        }

        if (unlabelled > 0)
        {
            warnings.Add($"Боїв без назви в першому рядку: {unlabelled} — їх названо «{UnlabelledBattle}».");
        }

        return spans;
    }

    /// <summary>
    /// Tripwire: every player's computed total against the sheet's last «Ʃ всего» row. A few differences are
    /// normal (the sheet's formulas skip a question without a value, or a battle added after the template);
    /// many mean the columns were misread.
    /// </summary>
    private static void AddTotalsCheck(
        List<List<string>> rows, List<int> playerColumns, List<ShvagerSheetPlayer> players,
        List<ShvagerSheetBattle> battles, List<ShvagerSheetQuestion> questions, List<string> warnings)
    {
        var totalsRow = rows.LastOrDefault(r => Cell(r, 0).Trim() == TotalsLabel);
        if (totalsRow == null)
        {
            return;
        }

        int compared = 0, mismatches = 0;
        for (var p = 0; p < players.Count; p++)
        {
            if (!battles[players[p].BattleIndex].Played)
            {
                continue;
            }

            compared++;
            var computed = questions.Sum(q => (int)q.Marks[p] * q.Value);
            var raw = Cell(totalsRow, playerColumns[p]).Trim();
            if (!TryParseNumber(raw.Length == 0 ? "0" : raw, out var sheetTotal) || sheetTotal != computed)
            {
                mismatches++;
            }
        }

        if (mismatches > 0)
        {
            warnings.Add(mismatches * 2 > compared
                ? $"Суми очок {mismatches} з {compared} гравців не збігаються з рядком «Ʃ всего» таблиці — можливо, стовпці прочитано неправильно, перевірте вкладку."
                : $"Суми очок {mismatches} з {compared} гравців не збігаються з рядком «Ʃ всего» таблиці (зазвичай через формули самої таблиці).");
        }
    }

    private static int? TryParseValue(string cell)
    {
        // Range check before the cast: a huge number would overflow int
        return TryParseNumber(cell, out var number) && number is >= 10 and <= 50 && number == decimal.Truncate(number)
               && Values.Contains((int)number)
            ? (int)number
            : null;
    }

    private static bool TryParseNumber(string cell, out decimal number)
    {
        return decimal.TryParse(cell.Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out number);
    }

    private static string Cell(List<string> row, int index) => index < row.Count ? row[index] : "";
}
