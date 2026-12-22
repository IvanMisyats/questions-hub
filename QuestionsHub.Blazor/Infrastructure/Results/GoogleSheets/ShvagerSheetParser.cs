using System.Globalization;
using System.Text.RegularExpressions;

namespace QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;

/// <summary>
/// Reads one results tab: a grid with a row per question and a column per player, players grouped into battles.
/// Where everything stands comes from <see cref="ShvagerSheetLayout"/>. In the «Швагер-ліга» template («Аналіз
/// кількості взятих», unchanged since 2021) row 1 has a battle label at the first column of every battle (from F) and
/// row 2 the players' names; then per theme a header row (title in B — column A is leftover template text) and five
/// question rows (A = value, B = the full question text, then one cell per player: 1 correct, -1 wrong, blank).
/// Other tournaments' grids differ in columns, battle width and headings.
/// The sheet's own counts and formula rows are ignored except as a cross-check.
/// Throws <see cref="ResultsLoadException"/> (uk-UA) when the tab can't be used.
/// </summary>
public static partial class ShvagerSheetParser
{
    private const int TemplateStride = 5; // «Швагер-ліга»: 4 player columns + a spacer per battle, in every tab since 2021
    // Battles have 2–4 players: when the fullest one is outside this range, the borders weren't found. One more than four
    // is let through with a warning: a heading in a spacer column looks like a fifth player.
    private const int MinPlayersPerBattle = 2;
    private const int UsualPlayersPerBattle = 4;
    private const int MaxPlayersPerBattle = 5;
    private const string TotalsLabel = "Ʃ всего"; // «Ʃ всего» — the last such row holds the players' totals

    /// <summary>Name given to a column that has marks but no player name.</summary>
    public const string UnnamedPlayer = "(без імені)";

    /// <summary>Label of a battle that has no label of its own.</summary>
    public const string UnlabelledBattle = "(без назви)";

    private static readonly int[] Values = [10, 20, 30, 40, 50];

    [GeneratedRegex(@"^\s*([0-9]{2})\s*[.)]")]
    private static partial Regex QuestionPrefix();

    [GeneratedRegex(@"^\s*Тема\s*[0-9]+\s*[.:]\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ThemePrefix();

    [GeneratedRegex(@"^\s*Тема(?!\p{L})", RegexOptions.IgnoreCase)]
    private static partial Regex ThemeHeader();

    // The card of a question ends with its answer: a card without a «NN.» prefix is still a question.
    // Spaces of the same line, not \s: with Multiline, \s* would rescan every following line break from every line (quadratic)
    [GeneratedRegex(@"^[^\S\r\n]*Відповідь[^\S\r\n]*:", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex AnswerLine();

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
        if (rows.Count < 3)
        {
            throw new ResultsLoadException("Вкладка порожня або має інший формат: на ній менше трьох рядків.");
        }

        var layout = ShvagerSheetLayout.Detect(rows);
        var width = rows.Max(r => r.Count);
        var warnings = new List<string>();
        var spans = layout.IsLeagueTemplate
            ? ReadTemplateBattleSpans(rows[0], width, warnings)
            : ReadDetectedBattleSpans(rows, layout, width, warnings);
        if (spans.Count == 0)
        {
            throw new ResultsLoadException("На вкладці не знайдено жодного бою (назви боїв — у першому рядку, починаючи зі стовпця F).");
        }

        // Every column of every battle is a candidate player column: a player is a column with a name in the names row
        // or with marks (a forgotten name must not lose that player's answers)
        var columns = spans
            .SelectMany((s, battle) => Enumerable.Range(s.Start, s.End - s.Start).Select(c => (Column: c, Battle: battle)))
            .ToList();

        var themes = new List<(string Title, List<(int Row, int Value, string Text, ShvagerMark[] Marks)> Questions)>();
        List<(int Row, int Value, string Text, ShvagerMark[] Marks)>? current = null;
        int blankValueRows = 0, positionalValueRows = 0, skippedRows = 0, valueConflicts = 0, textMarks = 0, noTextRows = 0;
        int headersWithMarks = 0, orphanMarkRows = 0;
        var oddValues = new SortedSet<decimal>();

        for (var r = layout.NamesRow + 1; r < rows.Count; r++)
        {
            var row = rows[r];
            var a = layout.ValueColumn is { } valueColumn ? Cell(row, valueColumn).Trim() : "";
            var b = Cell(row, layout.TextColumn);
            if (Cell(row, 0).Trim().StartsWith('Ʃ'))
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

                    if (hasMarks && !layout.IsLeagueTemplate)
                    {
                        orphanMarkRows++;
                    }

                    continue;
                }

                noTextRows++;
            }

            var bValue = QuestionValue(b);

            // Without a value, the sheet's plus/minus count formulas (numeric on every question row) tell a question
            // from a theme header or a summary line. Marks alone don't: a header can carry a stray mark.
            var isQuestion = aValue != null || bValue != null || HasCounts(row, layout);
            if (!layout.IsLeagueTemplate)
            {
                isQuestion = !ThemeHeader().IsMatch(b) && (isQuestion || AnswerLine().IsMatch(b));
            }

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
                blankValueRows += layout.ValueColumn != null ? 1 : 0;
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

            // A theme without a header starts after a full one, or when the values start over
            if (current == null || (!layout.IsLeagueTemplate && current.Count > 0
                    && (current.Count >= Values.Length || value <= (themes[^1].Title.Length > 0 ? Values[0] : current[^1].Value))))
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
            var name = Whitespace().Replace(Cell(rows[layout.NamesRow], columns[i].Column), " ").Trim();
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

        var crowded = battleList.Count > 0 ? battleList.Max(b => b.PlayerIndexes.Count) : 0;
        if (!layout.IsLeagueTemplate && (crowded is < MinPlayersPerBattle or > MaxPlayersPerBattle))
        {
            throw new ResultsLoadException(
                $"Не вдалося визначити межі боїв: в одному бою вийшло гравців — {crowded}. Над першим гравцем кожного бою має стояти його назва («Бій 1»).");
        }

        if (!layout.IsLeagueTemplate)
        {
            var fivePlayers = battleList.Count(b => b.PlayerIndexes.Count > UsualPlayersPerBattle);
            if (fivePlayers > 0)
            {
                warnings.Add($"Боїв, де гравців більше ніж {UsualPlayersPerBattle}: {fivePlayers} — можливо, за гравця прийнято зайвий стовпець, перевірте вкладку.");
            }

            var oddThemes = themeList.Count(t => t.Questions.Count != Values.Length);
            if (oddThemes > 0)
            {
                warnings.Add($"Тем, у яких запитань не {Values.Length}: {oddThemes} — перевірте вкладку.");
            }
        }

        if (blankValueRows > 0)
        {
            warnings.Add($"Номінал {blankValueRows} запит. узято з тексту — у стовпці A порожньо.");
        }

        if (positionalValueRows > 0)
        {
            warnings.Add($"Номінал {positionalValueRows} запит. визначено за порядком у темі — у таблиці його не вказано.");
        }

        if (skippedRows > 0)
        {
            warnings.Add($"Пропущено рядків, схожих на запитання, але без номіналу й поза темою: {skippedRows}.");
        }

        if (headersWithMarks > 0)
        {
            warnings.Add($"Позначки в рядках назв тем пропущено (рядків: {headersWithMarks}).");
        }

        if (orphanMarkRows > 0)
        {
            warnings.Add($"Рядків із позначками, але без тексту запитання: {orphanMarkRows} — їх пропущено.");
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

        if (layout.IsLeagueTemplate)
        {
            AddTotalsCheck(rows, players.Select(p => p.Column).ToList(), playerList, battleList, questions, warnings);
        }
        else
        {
            AddCountsCheck(rows, layout, questions, warnings);
        }

        return new ShvagerSheet
        {
            IsLeagueTemplate = layout.IsLeagueTemplate,
            Themes = themeList,
            Battles = battleList,
            Players = playerList,
            Warnings = warnings
        };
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

    /// <summary>The value from a card's «NN.» prefix; null when there is none or it isn't 10, 20, 30, 40 or 50.</summary>
    internal static int? QuestionValue(string text)
    {
        var prefix = QuestionPrefix().Match(text);
        return prefix.Success && int.Parse(prefix.Groups[1].Value, CultureInfo.InvariantCulture) is var value && Values.Contains(value)
            ? value
            : null;
    }

    private static bool HasCounts(List<string> row, ShvagerSheetLayout layout) =>
        layout is { PlusColumn: { } plus, MinusColumn: { } minus }
        && TryParseNumber(Cell(row, plus).Trim(), out _) && TryParseNumber(Cell(row, minus).Trim(), out _);

    /// <summary>
    /// Battles of the template's label row: each label starts a battle that runs to the next label (or the last column).
    /// Labels sit on a fixed grid (every 5 columns in every tab since 2021); a cell off that grid is a note such as
    /// «не грав» above one player — it belongs to the battle on its left and must not split it.
    /// </summary>
    private static List<(string Label, int Start, int End)> ReadTemplateBattleSpans(List<string> labelRow, int width, List<string> warnings)
    {
        var cells = NonEmptyCells(labelRow, ShvagerSheetLayout.LeagueTemplate.FirstBattleColumn);
        // The grid is the most common gap between labels — when at least two gaps agree. With fewer labels (a final:
        // one or two battles) a single gap is no evidence (a note next to a label would set it), so the template's own
        // 5-column grid applies.
        var (gap, times) = CommonGap(cells);
        var stride = times >= 2 ? gap : TemplateStride;
        var starts = cells.Where(c => (c - cells[0]) % stride == 0).ToList();
        AddNotesWarning(cells.Count - starts.Count, warnings);
        return BuildSpans(starts, stride, width, c => Whitespace().Replace(Cell(labelRow, c), " ").Trim(), warnings);
    }

    /// <summary>
    /// Battles of a detected layout, from the cells of the label row that are battle labels (when none is, from all of
    /// them). One label, or no label row: a single battle (a final) over all the named columns.
    /// </summary>
    private static List<(string Label, int Start, int End)> ReadDetectedBattleSpans(
        List<List<string>> rows, ShvagerSheetLayout layout, int width, List<string> warnings)
    {
        var named = NonEmptyCells(rows[layout.NamesRow], layout.FirstBattleColumn)
            .Where(c => ShvagerSheetLayout.IsName(Cell(rows[layout.NamesRow], c)))
            .ToList();
        if (named.Count == 0)
        {
            throw new ResultsLoadException("Вкладка має інший формат: над запитаннями не знайдено рядка з іменами гравців.");
        }

        var labelRow = layout.LabelRow is { } index ? rows[index] : [];
        // Never the cell itself: where a label is expected there may be a name
        string Label(int column) => ShvagerSheetLayout.BattleLabel(Cell(labelRow, column)) ?? UnlabelledBattle;

        var cells = NonEmptyCells(labelRow, layout.FirstBattleColumn);
        // Every battle label starts a battle, whatever its width. When none of the cells is one, they are trusted only
        // as a regular grid.
        var labels = cells.Where(c => ShvagerSheetLayout.BattleLabel(Cell(labelRow, c)) != null).ToList();
        var grid = labels.Count > 0 ? labels : cells;
        if (grid.Count <= 1)
        {
            AddNotesWarning(cells.Count - grid.Count, warnings);
            return [(grid.Count == 1 ? Label(grid[0]) : UnlabelledBattle, Math.Min(named[0], grid.Count == 1 ? grid[0] : named[0]), named[^1] + 1)];
        }

        var stride = CommonGap(grid).Gap;
        var starts = labels.Count > 0 ? labels : grid.Where(c => (c - grid[0]) % stride == 0).ToList();
        AddNotesWarning(cells.Count - starts.Count, warnings);
        var spans = BuildSpans(starts, stride, width, Label, warnings);
        var outside = named.Count(c => !spans.Any(s => c >= s.Start && c < s.End));
        if (outside * 2 > named.Count)
        {
            throw new ResultsLoadException(
                "Не вдалося визначити межі боїв: більшість гравців опинилася поза ними. Над першим гравцем кожного бою має стояти його назва («Бій 1»).");
        }

        if (outside > 0)
        {
            warnings.Add($"Стовпців із підписами поза боями: {outside} — їх пропущено.");
        }

        return spans;
    }

    private static List<int> NonEmptyCells(List<string> row, int from) =>
        Enumerable.Range(from, Math.Max(0, row.Count - from)).Where(c => Cell(row, c).Trim().Length > 0).ToList();

    /// <summary>The most common gap between neighbouring labels (the smaller of equally common ones) and how often it occurs.</summary>
    private static (int Gap, int Times) CommonGap(List<int> columns) => columns
        .Zip(columns.Skip(1), (a, b) => b - a)
        .GroupBy(gap => gap)
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
        .Select(g => (g.Key, g.Count()))
        .FirstOrDefault();

    // Counted, not quoted: a note above a player may be a name
    private static void AddNotesWarning(int notes, List<string> warnings)
    {
        if (notes > 0)
        {
            warnings.Add($"Приміток у рядку назв боїв: {notes} — їх пропущено.");
        }
    }

    /// <summary>
    /// Spans of the battles that start at <paramref name="starts"/>, usually <paramref name="stride"/> columns apart. The last
    /// battle has that width too and doesn't run to the sheet's edge: helper columns to the right are not players. A gap
    /// of several whole steps between labels is an unlabelled battle slot, not one wide battle.
    /// </summary>
    private static List<(string Label, int Start, int End)> BuildSpans(
        List<int> starts, int stride, int width, Func<int, string> labelOf, List<string> warnings)
    {
        var spans = new List<(string Label, int Start, int End)>();
        var unlabelled = 0;
        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1] : Math.Min(width, starts[i] + stride);
            var label = labelOf(starts[i]);
            var step = (end - starts[i]) % stride == 0 ? stride : end - starts[i];
            for (var start = starts[i]; start < end; start += step)
            {
                if (start > starts[i])
                {
                    unlabelled++;
                }

                spans.Add((start == starts[i] ? label : UnlabelledBattle, start, Math.Min(end, start + step)));
            }
        }

        if (unlabelled > 0)
        {
            warnings.Add($"Боїв без назви: {unlabelled} — їх названо «{UnlabelledBattle}».");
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

    /// <summary>
    /// Tripwire of a detected layout: every question's marks against the sheet's own «Плюс»/«Мінус» counts. Many
    /// differences mean that the columns were misread.
    /// </summary>
    private static void AddCountsCheck(
        List<List<string>> rows, ShvagerSheetLayout layout, List<ShvagerSheetQuestion> questions, List<string> warnings)
    {
        if (layout is not { PlusColumn: { } plusColumn, MinusColumn: { } minusColumn })
        {
            return;
        }

        int compared = 0, mismatches = 0;
        foreach (var question in questions)
        {
            var row = rows[question.Row - 1];
            if (!TryParseNumber(Cell(row, plusColumn).Trim(), out var plus) || !TryParseNumber(Cell(row, minusColumn).Trim(), out var minus))
            {
                continue;
            }

            compared++;
            if (plus != question.Marks.Count(m => m == ShvagerMark.Correct) || minus != question.Marks.Count(m => m == ShvagerMark.Wrong))
            {
                mismatches++;
            }
        }

        if (mismatches > 0)
        {
            warnings.Add(mismatches * 2 > compared
                ? $"Кількість плюсів і мінусів у {mismatches} з {compared} запит. не збігається зі стовпцями «Плюс» і «Мінус» таблиці — можливо, стовпці прочитано неправильно, перевірте вкладку."
                : $"Кількість плюсів і мінусів у {mismatches} з {compared} запит. не збігається зі стовпцями «Плюс» і «Мінус» таблиці.");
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

    internal static bool TryParseNumber(string cell, out decimal number)
    {
        return decimal.TryParse(cell.Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out number);
    }

    internal static string Cell(List<string> row, int index) => index < row.Count ? row[index] : "";
}
