using System.Text.RegularExpressions;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure.Training;

/// <summary>Timer presets of training mode: what each one offers and which one a question starts with.</summary>
public static partial class TrainingTimers
{
    /// <summary>How far into the text the preset word is looked for («Дуплет.», «Увага, бліц!»).</summary>
    private const int DetectionWindow = 60;

    /// <summary>
    /// The preset's phases in seconds, as in an official game. ЩДК: discussion (one phase per duplet/blitz question),
    /// then 10 s to write — once, at the end. Своя гра: 7 s to press «Відповідаю», then 10 s to type.
    /// The training page hands these to <c>training.js</c>, so they are defined only here.
    /// </summary>
    public static IReadOnlyList<int> PhaseSeconds(TrainingTimer timer) => timer switch
    {
        TrainingTimer.Duplet => [30, 30, 10],
        TrainingTimer.Blitz => [20, 20, 20, 10],
        TrainingTimer.Shvager => [7, 10],
        _ => [60, 10]
    };

    /// <summary>Answer fields the preset offers: a part per duplet/blitz question.</summary>
    public static int PartCount(TrainingTimer timer) => timer switch
    {
        TrainingTimer.Duplet => 2,
        TrainingTimer.Blitz => 3,
        _ => 1
    };

    /// <summary>The presets a game type offers; the first is the default.</summary>
    public static IReadOnlyList<TrainingTimer> For(PackageType type) => type == PackageType.Shvager
        ? [TrainingTimer.Shvager]
        : [TrainingTimer.Regular, TrainingTimer.Duplet, TrainingTimer.Blitz];

    /// <summary>
    /// The preset a question starts with. Duplets and blitzes are not marked in the data — only in the text — so a
    /// ЩДК question whose opening says «Дуплет» or «Бліц» (Russian «Блиц») as a word gets that preset; the user can
    /// switch before «Старт». Inflected forms («у бліці»), «тетрабліц» (four parts, no preset), hyphenated words
    /// («Бліц-криг») and later mentions don't count.
    /// </summary>
    public static TrainingTimer Detect(PackageType type, string? text)
    {
        if (type == PackageType.Shvager)
            return TrainingTimer.Shvager;

        if (string.IsNullOrEmpty(text))
            return TrainingTimer.Regular;

        // Matched on the whole text, so a word running past the window («…дуплетом») is seen whole
        var match = PresetWordRegex().Match(text);
        if (!match.Success || match.Index >= DetectionWindow)
            return TrainingTimer.Regular;

        return match.Value.StartsWith("дуплет", StringComparison.OrdinalIgnoreCase)
            ? TrainingTimer.Duplet
            : TrainingTimer.Blitz;
    }

    /// <summary>The preset to store: the requested one when the game type offers it, otherwise its default.</summary>
    public static TrainingTimer Sanitize(PackageType type, TrainingTimer requested)
    {
        var offered = For(type);
        return offered.Contains(requested) ? requested : offered[0];
    }

    /// <summary>The word on its own: not inflected («у бліці»), not part of another («тетрабліц»), not hyphenated («Бліц-криг»).</summary>
    [GeneratedRegex(@"\b(дуплет|бліц|блиц)\b(?!-)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PresetWordRegex();
}
