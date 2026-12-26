using System.Globalization;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure.Import;

/// <summary>
/// Tour and block structure detection methods.
/// </summary>
public partial class PackageParser
{
    /// <summary>
    /// Attempts to parse and handle a tour start line (including warmup and shootout tours).
    /// Also handles bold warmup question labels (e.g., "Розминочне питання") that create implicit warmup tours.
    /// </summary>
    private bool TryProcessTourStart(string line, ParserContext ctx)
    {
        var tourType = TourType.Regular;
        string tourNumber;
        string? preamble = null;
        string? missingNumberWarning = null;

        // Check for warmup tour first
        if (TryParseWarmupTourStart(line))
        {
            tourType = TourType.Warmup;
            tourNumber = "0";
        }
        // Check for bold warmup question label (only above the first tour)
        else if (TryParseWarmupQuestionLabel(line, ctx))
        {
            tourType = TourType.Warmup;
            tourNumber = "0";
        }
        // Check for shootout tour
        else if (TryParseShootoutTourStart(line))
        {
            tourType = TourType.Shootout;
            tourNumber = "П";
        }
        else if (TryParseTourStartInWords(line, ctx, out var ordinalNumber))
        {
            tourNumber = ordinalNumber ?? NextTourNumber(ctx.Result);
            if (ordinalNumber == null)
            {
                preamble = TextNormalizer.NormalizeApostrophes(line);
                missingNumberWarning =
                    $"Тур {tourNumber}: у заголовку «{ImportDiagnostics.Label(preamble)}» немає номера — номер дано за порядком, перевірте місце і тип туру";
            }
        }
        else if (!TryParseTourStart(line, out tourNumber, out preamble))
        {
            return false;
        }

        // "Тур 0. Бліц-криг" matches TourStartWithPreamble as a regular tour with number "0".
        // Treat any tour numbered "0" as warmup so its numbering doesn't interfere with main tours.
        if (tourNumber == "0" && tourType == TourType.Regular)
        {
            tourType = TourType.Warmup;
        }

        // This heading comes before any question, so those without a number above it are lines of the package header
        if (ctx.MayStillBePackageHeader && missingNumberWarning == null)
        {
            ctx.WasHeaderReadAsTour = true;
            return true;
        }

        // "Тур 2" and "Другий тур." right under it, in either order, are one heading
        if (ctx.IsRightUnderTourHeading && tourNumber == ctx.CurrentTour!.Number)
        {
            // "Фінальний тур" above "Тур 2" has its number after all
            if (ctx.MissingNumberWarning != null)
                ctx.Result.Warnings.Remove(ctx.MissingNumberWarning);

            AddHeadingText(ctx.CurrentTour, preamble ?? TextNormalizer.NormalizeApostrophes(line)!);
            return true;
        }

        ctx.MissingNumberWarning = missingNumberWarning;
        if (missingNumberWarning != null)
        {
            ctx.Result.Warnings.Add(missingNumberWarning);
            ctx.MayStillBePackageHeader |= !ctx.HasCurrentTour;
        }

        SaveCurrentQuestion(ctx);
        SaveCurrentBlock(ctx);
        CheckCurrentTourHasQuestions(ctx);
        EnsurePackageHeaderParsed(ctx);

        // Warmup/shootout tours have independent numbering.
        // Save current numbering state so the next regular tour can resume from where it left off.
        if (tourType is TourType.Warmup or TourType.Shootout)
        {
            ctx.SavedNumberingState ??= (ctx.Mode, ctx.ExpectedNextQuestionGlobal);
            ctx.Mode = NumberingMode.Unknown;
            ctx.ExpectedNextQuestionGlobal = null;
        }
        else if (ctx.SavedNumberingState is { } saved)
        {
            ctx.Mode = saved.Mode;
            ctx.ExpectedNextQuestionGlobal = saved.ExpectedGlobal;
            ctx.SavedNumberingState = null;
        }

        var orderIndex = ctx.Result.Tours.Count;
        ctx.CurrentTour = new TourDto
        {
            Number = tourNumber,
            OrderIndex = orderIndex,
            Type = tourType
        };
        ctx.Result.Tours.Add(ctx.CurrentTour);

        if (preamble != null)
            AddHeadingText(ctx.CurrentTour, preamble);
        ctx.CurrentBlockDto = null;
        ctx.CurrentQuestion = null;
        ctx.CurrentSection = ParserSection.TourHeader;
        ctx.ExpectedNextQuestionInTour = null;
        ctx.Format = QuestionFormat.Unknown; // Allow each tour to use its own format

        _logger.LogDebug("Found tour: {TourNumber}, Type: {TourType}", tourNumber, tourType);
        return true;
    }

    /// <summary>
    /// Adds the text of a tour heading to the tour: its editors ("Тур 1. Редактор – Name") or its preamble ("Тур 1. Фізики").
    /// </summary>
    private static void AddHeadingText(TourDto tour, string text)
    {
        var editorsMatch = ParserPatterns.EditorsLabel().Match(text);
        if (editorsMatch.Success)
            tour.Editors.AddRange(ParseAuthorList(editorsMatch.Groups[1].Value));
        else
            tour.Preamble = AppendText(tour.Preamble, text);
    }

    /// <summary>
    /// Attempts to parse and handle a block start line (e.g., "Блок 1", "Блок").
    /// Also handles named blocks like "Блок Станіслава Мерляна" where the author name
    /// is in genitive case and gets converted to nominative for the block editor.
    /// Blocks are optional subdivisions within a tour.
    /// </summary>
    private bool TryProcessBlockStart(string line, ParserContext ctx)
    {
        string? blockName = null;
        string? editorNameGenitive = null;

        // Try numbered/unnamed block first: "Блок 1", "Блок"
        var match = ParserPatterns.BlockStart().Match(line);
        if (match.Success)
        {
            blockName = null;
        }
        else
        {
            // Try named block: "Блок Станіслава Мерляна", "Блок Сергія Реви."
            var namedMatch = ParserPatterns.BlockStartWithName().Match(line);
            if (!namedMatch.Success)
                return false;

            editorNameGenitive = namedMatch.Groups[1].Value.Trim();
        }

        // Blocks only make sense within a tour
        if (!ctx.HasCurrentTour)
            return false;

        SaveCurrentQuestion(ctx);
        SaveCurrentBlock(ctx);

        var orderIndex = ctx.CurrentTour!.Blocks.Count;

        ctx.CurrentBlockDto = new BlockDto
        {
            Name = blockName,
            OrderIndex = orderIndex
        };

        // For named blocks, convert the genitive author name to nominative and set as editor
        if (editorNameGenitive != null)
        {
            var nominativeName = UkrainianNameHelper.ConvertFullNameToNominative(editorNameGenitive);
            ctx.CurrentBlockDto.Editors.Add(TextNormalizer.RemoveAccents(TextNormalizer.NormalizeApostrophes(nominativeName)!));
        }

        ctx.CurrentTour.Blocks.Add(ctx.CurrentBlockDto);
        ctx.CurrentQuestion = null;
        ctx.CurrentSection = ParserSection.BlockHeader;

        _logger.LogDebug("Found block: {BlockName} (editor: {Editor}) in tour {TourNumber}",
            blockName ?? editorNameGenitive ?? "(unnamed)",
            editorNameGenitive != null ? UkrainianNameHelper.ConvertFullNameToNominative(editorNameGenitive) : "(none)",
            ctx.CurrentTour.Number);
        return true;
    }

    /// <summary>
    /// Saves the current block to the current tour if it exists and has questions.
    /// </summary>
    private static void SaveCurrentBlock(ParserContext ctx)
    {
        // Block is already added to the tour when created, so nothing to do here
        // This method exists for symmetry and potential future cleanup
    }

    private static bool TryParseTourStart(string text, out string tourNumber, out string? preamble)
    {
        tourNumber = "";
        preamble = null;

        // Try numeric patterns first (without preamble)
        if (TryMatchFirst(text, out var match, ParserPatterns.TourStart(), ParserPatterns.TourStartWithColon(), ParserPatterns.TourStartDashed(), ParserPatterns.NumberTourStart(), ParserPatterns.TourNumberSignStart()))
        {
            tourNumber = match.Groups[1].Value;
            return true;
        }

        // Try pattern with preamble: "Тур 2. Лірики", "Тур 3: Фізлірики"
        var preambleMatch = ParserPatterns.TourStartWithPreamble().Match(text);
        if (preambleMatch.Success)
        {
            tourNumber = preambleMatch.Groups[1].Value;
            preamble = preambleMatch.Groups[2].Value.Trim();
            return true;
        }

        // Try № sign with preamble: "Тур №1 — Автор", "ТУР №2. Назва"
        var numberSignPreambleMatch = ParserPatterns.TourNumberSignStartWithPreamble().Match(text);
        if (numberSignPreambleMatch.Success)
        {
            tourNumber = numberSignPreambleMatch.Groups[1].Value;
            preamble = numberSignPreambleMatch.Groups[2].Value.Trim();
            return true;
        }

        // Try Roman numeral patterns: "ТУР III", "Тур ІІ", "ТУР ІІІ"
        var romanMatch = ParserPatterns.TourRomanStart().Match(text);
        if (romanMatch.Success)
        {
            var romanNumber = RomanToNumber(romanMatch.Groups[1].Value);
            if (romanNumber != null)
            {
                tourNumber = romanNumber;
                return true;
            }
        }

        // Try Roman numeral with preamble: "ТУР III. Назва"
        var romanPreambleMatch = ParserPatterns.TourRomanStartWithPreamble().Match(text);
        if (romanPreambleMatch.Success)
        {
            var romanNumber = RomanToNumber(romanPreambleMatch.Groups[1].Value);
            if (romanNumber != null)
            {
                tourNumber = romanNumber;
                preamble = romanPreambleMatch.Groups[2].Value.Trim();
                return true;
            }
        }

        // Try reversed Roman numeral patterns: "ІІ тур", "III Тур"
        var reversedRomanMatch = ParserPatterns.RomanTourStart().Match(text);
        if (reversedRomanMatch.Success)
        {
            var romanNumber = RomanToNumber(reversedRomanMatch.Groups[1].Value);
            if (romanNumber != null)
            {
                tourNumber = romanNumber;
                return true;
            }
        }

        // Try reversed Roman numeral with preamble: "ІІ тур. Лірики"
        var reversedRomanPreambleMatch = ParserPatterns.RomanTourStartWithPreamble().Match(text);
        if (reversedRomanPreambleMatch.Success)
        {
            var romanNumber = RomanToNumber(reversedRomanPreambleMatch.Groups[1].Value);
            if (romanNumber != null)
            {
                tourNumber = romanNumber;
                preamble = reversedRomanPreambleMatch.Groups[2].Value.Trim();
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks for a tour heading in words: "Перший тур", "Тур перший.", "Додатковий тур". Without an ordinal
    /// <paramref name="number"/> is null. The same line can be content: a line of a question, the name of the tour
    /// whose heading is right above it, or a line of the package header.
    /// </summary>
    private static bool TryParseTourStartInWords(string text, ParserContext ctx, out string? number)
    {
        number = null;
        if (!TryMatchTourWord(text, out var word, out var isPunctuated))
            return false;

        number = OrdinalToNumber(word);

        // The pattern takes these words only for the ordinals "одинадцятий", "четвёртый" and "сёмый"
        if (number == null && (word.StartsWith("один", StringComparison.OrdinalIgnoreCase) || word.Contains('ё', StringComparison.OrdinalIgnoreCase)))
            return false;

        if (number != null && !isPunctuated)
            return true;

        // An adjective ("Додатковий тур."), not a line of credits ("Тур підготували:")
        if (number == null && isPunctuated && word[^1] is not ('й' or 'Й'))
            return false;

        if (ctx.CurrentQuestion is { } question)
        {
            if (question.HasAnswer && (!isPunctuated || IsAfterQuestionText(ctx)))
                return true;

            // The question may just lack its answer or the blank line after it, and then the line was a heading
            ctx.Result.Warnings.Add(
                $"Питання {ImportDiagnostics.Label(question.Number)}: рядок «{ImportDiagnostics.Label(text)}» схожий на заголовок туру, але стоїть усередині питання — залишено в питанні");
            return false;
        }

        var isInHeaderOfRegularTour = ctx.CurrentTour is { Type: TourType.Regular } &&
            ctx.CurrentSection is ParserSection.TourHeader or ParserSection.BlockHeader;
        var isInPackageHeader = !ctx.HasCurrentTour && ctx.KeepsHeadingsWithoutNumberInHeader;
        return number != null || !(isInHeaderOfRegularTour || isInPackageHeader);
    }

    /// <summary>
    /// Whether the answer and the comment of the current question are over. Until then a line with a period is a sentence:
    /// "Третій тур." can close a comment.
    /// </summary>
    private static bool IsAfterQuestionText(ParserContext ctx) =>
        ctx.IsAfterBlankLine || ctx.CurrentSection is ParserSection.Source or ParserSection.Authors;

    /// <summary>Matches a heading of the word "тур" and one more word, in either order.</summary>
    private static bool TryMatchTourWord(string text, out string word, out bool isPunctuated)
    {
        var normalizedText = TextNormalizer.NormalizeApostrophes(text) ?? text;
        var success = TryMatchFirst(normalizedText, out var match, ParserPatterns.OrdinalTourStart(), ParserPatterns.TourOrdinalStart());
        word = match.Groups[1].Value;
        isPunctuated = match.Groups[2].Length > 0;
        return success;
    }

    /// <summary>
    /// The number for a tour whose heading has none. It follows the greatest number so far, because the import
    /// (<c>PackageDbImporter</c>) gives the tours their positions in the order of their numbers.
    /// </summary>
    private static string NextTourNumber(ParseResult result)
    {
        var last = result.Tours
            .Where(t => t.Type == TourType.Regular)
            .Select(t => int.TryParse(t.Number, out var number) ? number : 0)
            .DefaultIfEmpty()
            .Max();

        return (last + 1).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Converts a Roman numeral string to its decimal string representation.
    /// Handles Cyrillic lookalike characters: І (U+0456) → I, Х (U+0425/0445) → X.
    /// Returns null if the input is not a valid Roman numeral.
    /// </summary>
    private static string? RomanToNumber(string roman)
    {
        // Normalize Cyrillic lookalikes to Latin equivalents
        var normalized = roman
            .Replace('І', 'I')  // Cyrillic І (U+0406) → Latin I
            .Replace('і', 'I')  // Cyrillic і (U+0456) → Latin I
            .Replace('Х', 'X')  // Cyrillic Х (U+0425) → Latin X
            .Replace('х', 'X')  // Cyrillic х (U+0445) → Latin X
            .ToUpperInvariant();

        var values = new Dictionary<char, int>
        {
            ['I'] = 1, ['V'] = 5, ['X'] = 10,
            ['L'] = 50, ['C'] = 100, ['D'] = 500, ['M'] = 1000
        };

        var result = 0;
        var prevValue = 0;

        // Process right to left for subtractive notation (IV=4, IX=9, etc.)
        for (var i = normalized.Length - 1; i >= 0; i--)
        {
            if (!values.TryGetValue(normalized[i], out var value))
                return null; // Invalid character

            if (value < prevValue)
                result -= value;
            else
                result += value;

            prevValue = value;
        }

        // Sanity check: must be positive and within reasonable range
        if (result <= 0 || result > 50)
            return null;

        return result.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Stems of the ordinals 1-20, Ukrainian and Russian, as <see cref="OrdinalToNumber"/> normalizes them.
    /// The numbers above ten come first: "п'ятнадцятий" also begins with the stem of "п'ятий".
    /// </summary>
    private static readonly (string Stem, string Number)[] OrdinalStems =
    [
        ("одинадцат", "11"), ("одиннадцат", "11"),
        ("дванадцат", "12"), ("двенадцат", "12"),
        ("тринадцат", "13"),
        ("чотирнадцат", "14"), ("четырнадцат", "14"),
        ("пятнадцат", "15"),
        ("шістнадцат", "16"), ("шіснадцат", "16"), ("шестнадцат", "16"),
        ("сімнадцат", "17"), ("семнадцат", "17"),
        ("вісімнадцат", "18"), ("восемнадцат", "18"),
        ("девятнадцат", "19"),
        ("двадцат", "20"),
        ("перш", "1"), ("перв", "1"),
        ("друг", "2"), ("втор", "2"),
        ("трет", "3"),
        ("четверт", "4"), ("четвёрт", "4"),
        ("пят", "5"),
        ("шост", "6"), ("шест", "6"),
        ("сьом", "7"), ("сём", "7"), ("седьм", "7"),
        ("восьм", "8"),
        ("девят", "9"),
        ("десят", "10")
    ];

    /// <summary>
    /// Endings of the ordinals in every case and gender, Ukrainian and Russian. The soft sign of "третього" is left out.
    /// Any other rest after a stem makes another word: "п'ятниця", "другорядний".
    /// </summary>
    private static readonly HashSet<string> OrdinalEndings = new(StringComparer.Ordinal)
    {
        "ий", "ій", "ого", "ому", "им", "ім", "а", "я", "ої", "у", "ю", "ою", "е", "є", "і", "их", "іх", "ими", "іми",
        "ый", "ой", "его", "ему", "ым", "ом", "ем", "ая", "ую", "ей", "ое", "ые", "и", "ых", "ыми"
    };

    /// <summary>
    /// Converts an ordinal word in any case and gender to its number, or returns null when the word is not an ordinal from 1 to 20.
    /// </summary>
    private static string? OrdinalToNumber(string word)
    {
        // One form for the apostrophes and soft signs of "п'ятий", "пятий", "пьятий", "п'ятьнадцятий" and for the
        // Ukrainian "-надцят-" and the Russian "-надцат-", which also get mixed ("одиннадцятий")
        var normalized = TextNormalizer.NormalizeApostrophes(word)!
            .ToLowerInvariant()
            .Replace(TextNormalizer.UkrainianApostrophe.ToString(), "", StringComparison.Ordinal)
            .Replace("ья", "я", StringComparison.Ordinal)
            .Replace("ьнадц", "надц", StringComparison.Ordinal)
            .Replace("дцят", "дцат", StringComparison.Ordinal);

        foreach (var (stem, number) in OrdinalStems)
        {
            if (normalized.StartsWith(stem, StringComparison.Ordinal))
                return OrdinalEndings.Contains(normalized[stem.Length..].TrimStart('ь')) ? number : null;
        }

        return null;
    }

    private static bool TryParseWarmupTourStart(string text)
    {
        return ParserPatterns.WarmupTourStart().IsMatch(text) ||
               ParserPatterns.WarmupTourStartDashed().IsMatch(text) ||
               ParserPatterns.TourZeroStart().IsMatch(text);
    }

    private static bool TryParseShootoutTourStart(string text)
    {
        return ParserPatterns.ShootoutTourStart().IsMatch(text) ||
               ParserPatterns.ShootoutTourStartDashed().IsMatch(text);
    }

    /// <summary>
    /// Checks if the line is a bold warmup question label that creates an implicit warmup tour.
    /// Only matches when: text matches warmup label pattern, block is bold, and no tours exist yet, apart from headings
    /// without a number that may still be lines of the package header.
    /// </summary>
    private static bool TryParseWarmupQuestionLabel(string text, ParserContext ctx)
    {
        // Only valid above the first tour
        if (ctx.Result.Tours.Count > 0 && !ctx.MayStillBePackageHeader)
            return false;

        // Must be bold
        if (ctx.CurrentBlock is not { IsBold: true })
            return false;

        return ParserPatterns.WarmupQuestionLabel().IsMatch(text);
    }

    private static bool TryParseQuestionStart(string text, out string questionNumber, out string remainingText, out QuestionFormat format)
    {
        questionNumber = "";
        remainingText = "";
        format = QuestionFormat.Unknown;

        // Try named format with text first (Запитання N. text / Питання N: text)
        var namedWithTextMatch = ParserPatterns.QuestionStartNamedWithText().Match(text);
        if (namedWithTextMatch.Success)
        {
            questionNumber = namedWithTextMatch.Groups[1].Value;
            remainingText = namedWithTextMatch.Groups[2].Value.Trim();
            format = QuestionFormat.Named;
            return true;
        }

        // Try named format without text (Запитання N / Питання N)
        var namedMatch = ParserPatterns.QuestionStartNamed().Match(text);
        if (namedMatch.Success)
        {
            questionNumber = namedMatch.Groups[1].Value;
            format = QuestionFormat.Named;
            return true;
        }

        // Try numbered format with text (N. text)
        var withTextMatch = ParserPatterns.QuestionStartWithText().Match(text);
        if (withTextMatch.Success)
        {
            questionNumber = withTextMatch.Groups[1].Value;
            remainingText = withTextMatch.Groups[2].Value.Trim();
            format = QuestionFormat.Numbered;
            return true;
        }

        // Try numbered format without text (N.)
        var numberOnlyMatch = ParserPatterns.QuestionStartNumberOnly().Match(text);
        if (numberOnlyMatch.Success)
        {
            questionNumber = numberOnlyMatch.Groups[1].Value;
            format = QuestionFormat.Numbered;
            return true;
        }

        return false;
    }
}
