using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace QuestionsHub.Blazor.Infrastructure.Training;

/// <summary>
/// The system's half of a training verdict: approves a typed answer only when it equals the answer or a Залік variant
/// after normalisation and is not a Незалік variant; anything else is «не зараховано» until the user overrides it.
///
/// Never fuzzy. A wrongly approved answer is the costly mistake (the user may not notice it); a missed one costs one
/// click. Hence: Залік splits on <c>;</c> and line breaks only, never on commas («дорога, вимощена жовтою цеглою» is
/// one variant, and a comma split would approve «дорога»); only [square brackets] are optional (round brackets usually
/// clarify: «Шапка (Мономаха)»); symbols that change the meaning (<c>C++</c>, <c>−40</c>) are kept; an empty answer
/// never matches; and a duplet or blitz is approved only when the answer splits cleanly into numbered parts that all
/// match.
/// </summary>
public static partial class AnswerMatcher
{
    private const char CombiningAcute = (char)0x0301;
    private const char CombiningGrave = (char)0x0300;
    private const char MinusSign = (char)0x2212;
    private const char EnDash = (char)0x2013;
    private const char EmDash = (char)0x2014;

    /// <summary>Apostrophe-like characters, dropped so «п'ять», «п’ять» and «пʼять» compare equal.</summary>
    private static readonly char[] Apostrophes = ['\'', '`', (char)0x2018, (char)0x2019, (char)0x02BC, (char)0x02C8];

    /// <summary>Symbols that change an answer's meaning: kept as part of the word («c++» ≠ «c»).</summary>
    private const string SignificantSymbols = "+#%№$€£°&";

    /// <summary>Whether every typed part matches the question's answer (or its Залік) for that part, and none is a Незалік.</summary>
    /// <param name="parts">The typed answer: one part, or the 2–3 parts of a duplet or blitz.</param>
    public static bool Matches(IReadOnlyList<string> parts, string answer, string? accepted, string? rejected = null)
    {
        if (parts.Count == 0)
            return false;

        var typed = parts.Select(Normalize).ToList();
        if (typed.Any(p => p.Length == 0))
            return false;

        if (parts.Count == 1)
        {
            return Variants(answer).Concat(SplitVariants(accepted).SelectMany(Variants)).Contains(typed[0])
                   && !SplitVariants(rejected).SelectMany(Variants).Contains(typed[0]);
        }

        var answerParts = SplitNumbered(answer, parts.Count);
        if (answerParts == null)
            return false;

        var acceptedParts = SplitNumberedLoosely(accepted, parts.Count);
        var rejectedParts = SplitNumberedLoosely(rejected, parts.Count);

        // A Незалік numbered by part but malformed (a repeated or out-of-range number) can't be read safely
        if (rejectedParts.Count == 0 && NumberedSegments(rejected) != null)
            return false;

        // A Незалік that doesn't say which part it is about is held against every part
        var rejectedAnywhere = rejectedParts.Count == 0 ? SplitVariants(rejected).SelectMany(Variants).ToHashSet() : [];

        for (var i = 0; i < parts.Count; i++)
        {
            var variants = Variants(answerParts[i]);
            if (acceptedParts.TryGetValue(i + 1, out var acceptedPart))
                variants = variants.Concat(SplitVariants(acceptedPart).SelectMany(Variants));

            if (!variants.Contains(typed[i]) || rejectedAnywhere.Contains(typed[i]))
                return false;

            if (rejectedParts.TryGetValue(i + 1, out var rejectedPart)
                && SplitVariants(rejectedPart).SelectMany(Variants).Contains(typed[i]))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Lower case without stress marks, ґ→г, ё→е, apostrophes dropped (п'ять = пять), a minus before a number and the
    /// <see cref="SignificantSymbols"/> kept, every other non-letter, non-digit (quotes, dashes, punctuation, brackets)
    /// a space, spaces collapsed.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        var decomposed = text.Normalize(NormalizationForm.FormD);
        var withoutStress = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            // Only stress marks: й and ї decompose into a letter + a mark too, and must survive
            if (c is CombiningAcute or CombiningGrave)
                continue;
            withoutStress.Append(c);
        }

        var lower = withoutStress.ToString().Normalize(NormalizationForm.FormC).ToLower(CultureInfo.InvariantCulture);
        var result = new StringBuilder(lower.Length);
        var pendingSpace = false;
        var afterSign = false;
        for (var i = 0; i < lower.Length; i++)
        {
            var c = lower[i];
            if (Array.IndexOf(Apostrophes, c) >= 0)
                continue;

            var isSign = IsNegativeSign(lower, i);
            char? kept = char.IsLetterOrDigit(c) ? c switch { 'ґ' => 'г', 'ё' => 'е', _ => c }
                : SignificantSymbols.Contains(c) ? c
                : isSign ? '-'
                : null;

            if (kept == null)
            {
                pendingSpace = true;
                continue;
            }

            // A sign is glued to its number: «− 40» and «−40» both become «-40»
            if (pendingSpace && result.Length > 0 && !afterSign)
                result.Append(' ');
            pendingSpace = false;
            afterSign = isSign;
            result.Append(kept.Value);
        }

        return result.ToString();
    }

    /// <summary>
    /// A minus or dash before a number that doesn't follow a number: «−40», «− 40», «від -5». Not a range
    /// («1941-1945», «40 – 50») and not a hyphen inside a word («Нью-Йорк»). When unsure it keeps the sign: a kept sign
    /// can only cost a missed approval, a dropped one can approve «40» for «−40».
    /// </summary>
    private static bool IsNegativeSign(string text, int index)
    {
        if (text[index] is not ('-' or MinusSign or EnDash or EmDash))
            return false;

        var next = index + 1;
        while (next < text.Length && char.IsWhiteSpace(text[next]))
            next++;
        var numberFollows = next < text.Length && char.IsDigit(text[next]);

        var previous = index - 1;
        while (previous >= 0 && char.IsWhiteSpace(text[previous]))
            previous--;
        var numberBefore = previous >= 0 && char.IsDigit(text[previous]);

        return numberFollows && !numberBefore;
    }

    /// <summary>
    /// The normalised forms of one answer variant: square brackets are optional parts («Олександр [Сергійович] Пушкін»
    /// matches with and without them). Round brackets are not: their content is part of the answer.
    /// </summary>
    private static IEnumerable<string> Variants(string? variant)
    {
        if (string.IsNullOrWhiteSpace(variant))
            yield break;

        var full = Normalize(variant);
        if (full.Length > 0)
            yield return full;

        var withoutOptional = Normalize(OptionalPartRegex().Replace(variant, " "));
        if (withoutOptional.Length > 0 && withoutOptional != full)
            yield return withoutOptional;
    }

    /// <summary>Залік/Незалік variants: split on <c>;</c> and line breaks, never on commas (see the class remarks).</summary>
    private static string[] SplitVariants(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split([';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// «1. Бурлеск. 2. Балаган. 3. Буфонада.» → the three parts, or null unless the text starts with «1.» and holds
    /// exactly the markers 1…<paramref name="count"/>, in order, and nothing else.
    /// </summary>
    private static List<string>? SplitNumbered(string? text, int count)
    {
        var segments = NumberedSegments(text);
        if (segments == null || segments.Count != count)
            return null;

        for (var i = 0; i < count; i++)
        {
            if (segments[i].Number != i + 1)
                return null;
        }

        return segments.Select(s => s.Text).ToList();
    }

    /// <summary>
    /// A duplet/blitz Залік or Незалік by part number («3. Буфонатто.» → part 3 only). Empty unless the text starts
    /// with a marker and its markers rise within 1…<paramref name="count"/>.
    /// </summary>
    private static Dictionary<int, string> SplitNumberedLoosely(string? text, int count)
    {
        var segments = NumberedSegments(text);
        var result = new Dictionary<int, string>();
        if (segments == null)
            return result;

        var previous = 0;
        foreach (var (number, segment) in segments)
        {
            if (number <= previous || number > count)
                return [];
            result[number] = segment;
            previous = number;
        }

        return result;
    }

    /// <summary>The text cut at its «N.» / «N)» markers; null when it doesn't start with one.</summary>
    private static List<(int Number, string Text)>? NumberedSegments(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        var markers = PartMarkerRegex().Matches(trimmed);
        if (markers.Count == 0 || markers[0].Index != 0)
            return null;

        var segments = new List<(int, string)>(markers.Count);
        for (var i = 0; i < markers.Count; i++)
        {
            var start = markers[i].Index + markers[i].Length;
            var end = i + 1 < markers.Count ? markers[i + 1].Index : trimmed.Length;
            var number = int.Parse(markers[i].Groups["n"].Value, CultureInfo.InvariantCulture);
            segments.Add((number, trimmed[start..end].Trim()));
        }

        return segments;
    }

    /// <summary>«1. », «2) » — a one- or two-digit number not glued to a preceding letter or digit (not «1990. »).</summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?<n>\d{1,2})[.)]\s")]
    private static partial Regex PartMarkerRegex();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex OptionalPartRegex();
}
