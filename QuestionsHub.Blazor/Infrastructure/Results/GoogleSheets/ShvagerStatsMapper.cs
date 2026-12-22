using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;

/// <summary>Sheet questions (in <see cref="ShvagerSheet.Questions"/> order) mapped to package question ids.</summary>
public sealed class ShvagerMapping
{
    /// <summary>Package question id per sheet question, aligned with <see cref="ShvagerSheet.Questions"/>; null = unmapped.</summary>
    public required IReadOnlyList<int?> QuestionIds { get; init; }

    /// <summary>User-facing warnings (uk-UA).</summary>
    public required List<string> Warnings { get; init; }

    public int MappedCount => QuestionIds.Count(id => id != null);
}

/// <summary>
/// Maps a parsed results tab onto a Своя гра package by text: first the themes, then the questions inside each paired
/// theme. The sheet may have another theme order, other values for the same questions, questions the package doesn't
/// have, or only a part of the package. A question whose text isn't found gets no stats — stats are never attached to
/// the wrong question. Only in the «Швагер-ліга» template, where the sheet and the package are the same edition, does
/// the value help: it supports a weak match, and a rewritten question is attached by it (with a warning).
/// Calibrated on real tabs (docs/SHVAGER_SHEETS_PLAN.md): the weakest right pair of another tournament's sheet scores 0.52,
/// and no foreign theme shares two questions ≥ 0.5; in the template right pairs start at 0.34, at the same value.
/// </summary>
public static partial class ShvagerStatsMapper
{
    /// <summary>Minimum word-set Dice similarity for two texts to be the same question.</summary>
    public const double MatchThreshold = 0.5;

    /// <summary>The same for a question at the same value of its theme in the «Швагер-ліга» template.</summary>
    public const double TemplateMatchThreshold = 0.3;

    /// <summary>Questions two themes must share to be the same theme.</summary>
    private const int MinSharedQuestions = 2;

    /// <summary>Words of one text that are compared: far more than a real question has, a bound for hostile cells.</summary>
    private const int MaxWords = 300;

    /// <summary>Themes, and questions of one theme, named in one warning; the rest is only counted.</summary>
    private const int MaxListed = 12;

    [GeneratedRegex(@"^\s*[0-9]{2}\s*[.)]")]
    private static partial Regex QuestionPrefix();

    // The sheet's cell holds the whole question card; the package's Text is the question only.
    // Spaces of the same line, not \s: with Multiline, \s* would rescan every following line break from every line (quadratic)
    [GeneratedRegex(@"^[^\S\r\n]*(відповідь|залік|незалік|форма|коментар|джерело|джерела|автор|автори)[^\S\r\n]*:",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex AnswerPart();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonWord();

    private sealed record SheetQuestion(int Index, int Value, HashSet<string> Words);

    private sealed record PackageQuestion(int Id, string Number, HashSet<string> Words)
    {
        public bool HasValue(int value) => Number == value.ToString(CultureInfo.InvariantCulture);
    }

    private readonly record struct QuestionPair(SheetQuestion Sheet, PackageQuestion Package, double Score);

    /// <summary>Throws <see cref="ResultsLoadException"/> when fewer than half of the sheet's themes are in the package.</summary>
    public static ShvagerMapping Map(Package package, ShvagerSheet sheet)
    {
        var tours = package.Tours
            .OrderBy(t => t.OrderIndex)
            .Select(t => t.Questions
                .OrderBy(q => q.OrderIndex)
                .Select(q => new PackageQuestion(q.Id, q.Number.Trim(), Words(q.Text)))
                .ToList())
            .ToList();
        var index = 0;
        var themes = sheet.Themes
            .Select(t => t.Questions.Select(q => new SheetQuestion(index++, q.Value, Words(q.Text))).ToList())
            .ToList();

        var tourOfTheme = PairThemes(themes, tours);
        if (tourOfTheme.Count * 2 < themes.Count)
        {
            throw new ResultsLoadException(
                $"Вкладка не відповідає пакету: у пакеті знайдено лише {tourOfTheme.Count} з {themes.Count} тем таблиці. Перевірте, що посилання веде на вкладку саме цього пакета.");
        }

        var ids = new int?[index];
        var otherValue = 0;
        var byValue = new List<(int Theme, int Value)>();
        var missing = new List<(int Theme, int Value)>();
        for (var t = 0; t < themes.Count; t++)
        {
            if (!tourOfTheme.TryGetValue(t, out var tourIndex))
            {
                continue;
            }

            var tour = tours[tourIndex];
            var pairs = PairQuestions(themes[t], tour, (q, p, score) =>
                score >= MatchThreshold || (sheet.IsLeagueTemplate && score >= TemplateMatchThreshold && p.HasValue(q.Value)));
            foreach (var pair in pairs)
            {
                ids[pair.Sheet.Index] = pair.Package.Id;
                otherValue += pair.Package.HasValue(pair.Sheet.Value) ? 0 : 1;
            }

            var valuesAreReliable = sheet.IsLeagueTemplate
                                    && pairs.Count * 2 > themes[t].Count(q => q.Words.Count > 0)
                                    && pairs.All(p => p.Package.HasValue(p.Sheet.Value));
            var free = tour.Except(pairs.Select(p => p.Package)).ToList();
            foreach (var question in themes[t].Where(q => ids[q.Index] == null))
            {
                var partner = valuesAreReliable ? free.FirstOrDefault(p => p.HasValue(question.Value)) : null;
                // A text that matches another question of the theme is that question at a wrong value, not a rewritten one
                if (partner == null || tour.Any(p => p != partner && Dice(question.Words, p.Words) >= TemplateMatchThreshold))
                {
                    missing.Add((t, question.Value));
                    continue;
                }

                ids[question.Index] = partner.Id;
                free.Remove(partner);
                if (question.Words.Count > 0)
                {
                    // A row without text: the parser already warned
                    byValue.Add((t, question.Value));
                }
            }
        }

        var warnings = new List<string>();
        var unpaired = Enumerable.Range(0, themes.Count).Where(t => !tourOfTheme.ContainsKey(t)).ToList();
        if (unpaired.Count > 0)
        {
            warnings.Add($"Тем таблиці, яких немає в пакеті: {unpaired.Count} (за порядком у таблиці: {List(unpaired.Select(t => t + 1), ", ")}) — їхню статистику не завантажено.");
        }

        if (missing.Count > 0)
        {
            warnings.Add($"Запитань таблиці, яких немає в пакеті: {missing.Count} ({ListByTheme(missing)}) — їхню статистику не завантажено.");
        }

        if (byValue.Count > 0)
        {
            warnings.Add($"Запитань, текст яких відрізняється від пакета: {byValue.Count} ({ListByTheme(byValue)}) — статистику прив'язано за номіналом.");
        }

        if (otherValue > 0)
        {
            warnings.Add($"Запитань з іншим номіналом, ніж у пакеті: {otherValue} — статистику показано за номіналом пакета.");
        }

        return new ShvagerMapping { QuestionIds = ids, Warnings = warnings };
    }

    /// <summary>
    /// Sheet theme → tour, one-to-one: themes that share enough questions, the best total first. Equal totals prefer the
    /// same position, then the order, so that the result never depends on anything else.
    /// </summary>
    private static Dictionary<int, int> PairThemes(List<List<SheetQuestion>> themes, List<List<PackageQuestion>> tours)
    {
        var candidates = new List<(int Theme, int Tour, double Total)>();
        for (var theme = 0; theme < themes.Count; theme++)
        {
            for (var tour = 0; tour < tours.Count; tour++)
            {
                var pairs = PairQuestions(themes[theme], tours[tour], (_, _, score) => score >= MatchThreshold);
                // A theme with a single question that has a text can't share two
                var possible = Math.Min(themes[theme].Count(q => q.Words.Count > 0), tours[tour].Count(q => q.Words.Count > 0));
                if (pairs.Count > 0 && pairs.Count >= Math.Min(MinSharedQuestions, possible))
                {
                    candidates.Add((theme, tour, pairs.Sum(p => p.Score)));
                }
            }
        }

        var tourOfTheme = new Dictionary<int, int>();
        var usedTours = new HashSet<int>();
        foreach (var (theme, tour, _) in candidates
                     .OrderByDescending(c => c.Total).ThenBy(c => c.Theme == c.Tour ? 0 : 1).ThenBy(c => c.Theme).ThenBy(c => c.Tour))
        {
            if (!tourOfTheme.ContainsKey(theme) && usedTours.Add(tour))
            {
                tourOfTheme[theme] = tour;
            }
        }

        return tourOfTheme;
    }

    /// <summary>One-to-one pairs of a theme's and a tour's questions that <paramref name="matches"/> accepts, the best score first.</summary>
    private static List<QuestionPair> PairQuestions(
        List<SheetQuestion> theme, List<PackageQuestion> tour, Func<SheetQuestion, PackageQuestion, double, bool> matches)
    {
        var pairs = new List<QuestionPair>();
        var usedSheet = new HashSet<SheetQuestion>();
        var usedPackage = new HashSet<PackageQuestion>();
        foreach (var candidate in theme
                     .SelectMany(q => tour.Select(p => new QuestionPair(q, p, Dice(q.Words, p.Words))))
                     .Where(c => matches(c.Sheet, c.Package, c.Score))
                     .OrderByDescending(c => c.Score).ThenBy(c => c.Package.HasValue(c.Sheet.Value) ? 0 : 1))
        {
            if (!usedSheet.Contains(candidate.Sheet) && usedPackage.Add(candidate.Package))
            {
                usedSheet.Add(candidate.Sheet);
                pairs.Add(candidate);
            }
        }

        return pairs;
    }

    /// <summary>
    /// Words (3+ letters) of a question's text, normalized: stress marks removed, the «NN.» prefix and everything from
    /// the first «Відповідь:/Залік:/Форма:/…» line dropped, bracketed notes dropped, lowercase.
    /// </summary>
    public static HashSet<string> Words(string? text)
    {
        // Decompose and drop every combining mark: stress (о́) goes, and й/ї become и/і on both sides alike
        // instead of the mark splitting the word
        var decomposed = (text ?? "").Normalize(NormalizationForm.FormD);
        var t = string.Concat(decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
        t = QuestionPrefix().Replace(t, "", 1);
        var answer = AnswerPart().Match(t);
        if (answer.Success)
        {
            t = t[..answer.Index];
        }

        t = Brackets().Replace(t, " ").ToLowerInvariant();
        return NonWord().Split(t).Where(w => w.Length >= 3).Distinct().Take(MaxWords).ToHashSet();
    }

    /// <summary>Dice coefficient of two word sets (0 when either is empty).</summary>
    public static double Dice(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }

        var common = a.Count < b.Count ? a.Count(b.Contains) : b.Count(a.Contains);
        return 2.0 * common / (a.Count + b.Count);
    }

    /// <summary>«тема 1: 10, 50; тема 3: 40»</summary>
    private static string ListByTheme(List<(int Theme, int Value)> questions) => List(questions
        .GroupBy(q => q.Theme)
        .Select(g => $"тема {g.Key + 1}: {List(g.Select(q => q.Value), ", ")}"), "; ");

    private static string List<T>(IEnumerable<T> items, string separator)
    {
        var all = items.ToList();
        return string.Join(separator, all.Take(MaxListed)) + (all.Count > MaxListed ? separator + "…" : "");
    }
}
