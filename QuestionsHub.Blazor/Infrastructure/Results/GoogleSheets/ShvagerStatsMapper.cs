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
/// Maps a parsed results tab onto a Своя гра package: sheet theme <i>i</i> ↔ tour <i>i</i> (by OrderIndex), question by
/// value, each pair confirmed by text. A theme is mapped when most of its pairs are confirmed; inside a mapped theme an
/// unconfirmed pair is still mapped by position (with a warning) unless its text confirms against another question of
/// the tour. A theme with most pairs unconfirmed gets no stats — stats are never attached to the wrong question.
/// Extra package tours (reserve themes «Запас», final tie-breaks) are simply not paired.
/// Calibrated on all 70 real tabs (docs/SHVAGER_RESULTS_PLAN.md): right pairs score ≥ 0.34, wrong ones ≤ 0.47
/// against the best other question of the same package, 99th percentile 0.31.
/// </summary>
public static partial class ShvagerStatsMapper
{
    /// <summary>Minimum word-set Dice similarity for a pair to count as confirmed.</summary>
    public const double ConfirmThreshold = 0.3;

    [GeneratedRegex(@"^\s*[0-9]{2}\s*[.)]")]
    private static partial Regex QuestionPrefix();

    // The sheet's cell holds the whole question card; the package's Text is the question only
    [GeneratedRegex(@"^\s*(відповідь|залік|незалік|форма|коментар|джерело|джерела|автор|автори)\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex AnswerPart();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonWord();

    /// <summary>Throws <see cref="ResultsLoadException"/> when fewer than half of the sheet's questions can be mapped.</summary>
    public static ShvagerMapping Map(Package package, ShvagerSheet sheet)
    {
        var tours = package.Tours
            .OrderBy(t => t.OrderIndex)
            .Select(t => t.Questions.OrderBy(q => q.OrderIndex).Select(q => (Question: q, Words: Words(q.Text))).ToList())
            .ToList();
        var questions = sheet.Questions.ToList();
        var ids = new int?[questions.Count];
        var used = new HashSet<int>();
        var warnings = new List<string>();
        var index = 0;

        for (var t = 0; t < sheet.Themes.Count; t++)
        {
            var theme = sheet.Themes[t];
            var tour = t < tours.Count ? tours[t] : [];
            var pairs = theme.Questions
                .Select(q =>
                {
                    var words = Words(q.Text);
                    var partner = tour.FirstOrDefault(p => p.Question.Number.Trim() == q.Value.ToString(CultureInfo.InvariantCulture));
                    return (Sheet: q, Words: words, Partner: partner.Question, Score: partner.Question == null ? 0 : Dice(words, partner.Words));
                })
                .ToList();
            // A row without text (the parser already warned) can't vote on whether the theme matches
            var paired = pairs.Count(p => p.Partner != null && p.Words.Count > 0);
            var confirmed = pairs.Count(p => p.Partner != null && p.Words.Count > 0 && p.Score >= ConfirmThreshold);
            var name = ThemeName(t, theme);

            if (paired == 0 || confirmed * 2 <= paired)
            {
                warnings.Add(t < tours.Count
                    ? $"{name}: запитання не збігаються з туром {t + 1} пакета — статистику теми не завантажено."
                    : $"{name}: у пакеті немає туру {t + 1} — статистику теми не завантажено.");
                index += theme.Questions.Count;
                continue;
            }

            foreach (var pair in pairs)
            {
                var at = index++;
                if (pair.Partner == null)
                {
                    warnings.Add($"{name}, {pair.Sheet.Value}: у турі {t + 1} немає запитання з таким номіналом.");
                }
                else if (!used.Add(pair.Partner.Id))
                {
                    warnings.Add($"{name}, {pair.Sheet.Value}: запитання пакета вже зіставлено з іншим рядком таблиці.");
                }
                else if (pair.Score >= ConfirmThreshold || pair.Words.Count == 0)
                {
                    // Confirmed — or a row without text in a confirmed theme: by value only, as the parser warned
                    ids[at] = pair.Partner.Id;
                }
                else if (tour.Any(p => p.Question != pair.Partner && Dice(pair.Words, p.Words) >= ConfirmThreshold))
                {
                    used.Remove(pair.Partner.Id);
                    warnings.Add($"{name}, {pair.Sheet.Value}: текст збігається з іншим запитанням теми — статистику не завантажено.");
                }
                else
                {
                    ids[at] = pair.Partner.Id;
                    warnings.Add($"{name}, {pair.Sheet.Value}: текст відрізняється від запитання в пакеті — статистику прив'язано за номіналом.");
                }
            }
        }

        var mapped = ids.Count(id => id != null);
        if (mapped * 2 < questions.Count)
        {
            throw new ResultsLoadException(
                $"Вкладка не відповідає пакету: зіставлено лише {mapped} з {questions.Count} запитань. Перевірте, що посилання веде на вкладку саме цього кола.");
        }

        return new ShvagerMapping { QuestionIds = ids, Warnings = warnings };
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
        return NonWord().Split(t).Where(w => w.Length >= 3).ToHashSet();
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

    private static string ThemeName(int index, ShvagerSheetTheme theme) =>
        string.IsNullOrWhiteSpace(theme.Title) ? $"Тема {index + 1}" : $"Тема {index + 1} («{Truncate(theme.Title.Trim(), 60)}»)";

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}
