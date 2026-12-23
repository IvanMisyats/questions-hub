using System.Text.RegularExpressions;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Utils;

/// <summary>
/// Stages («Етап 1», «Фінал») of a Своя гра package. A stage is a divider stored on the theme it starts at
/// (<see cref="Tour.Stage"/>) and lasts until the next theme that starts one, or the end of the package. Everything
/// that interprets the field goes through these pure functions. A stage is identified by its first theme, never by its
/// name: two stages may share one.
/// </summary>
public static partial class ShvagerStages
{
    /// <summary>The longest stage name.</summary>
    public const int MaxLength = 100;

    /// <summary>The stage name as stored: normalized like other titles, on one line, null when empty.</summary>
    public static string? Normalize(string? name)
    {
        var normalized = WhitespaceRegex().Replace(TextNormalizer.Normalize(name) ?? "", " ").Trim();
        return normalized.Length == 0 ? null : normalized;
    }

    /// <summary>
    /// The shown themes in order, each with the stage name to print before it (null for most). When a stage's first theme
    /// isn't shown (no statistics, no playable questions), its name goes to the stage's first shown theme; a stage with no
    /// shown theme has no heading.
    /// </summary>
    public static IEnumerable<(T Theme, string? Heading)> WithHeadings<T>(
        IEnumerable<T> themesInOrder, Func<T, string?> stage, Func<T, bool>? isShown = null)
    {
        string? pending = null;
        foreach (var theme in themesInOrder)
        {
            pending = stage(theme) ?? pending;
            if (isShown != null && !isShown(theme))
                continue;

            yield return (theme, pending);
            pending = null;
        }
    }

    /// <inheritdoc cref="WithHeadings{T}"/>
    public static IEnumerable<(Tour Theme, string? Heading)> WithHeadings(
        IEnumerable<Tour> themesInOrder, Func<Tour, bool>? isShown = null) =>
        WithHeadings(themesInOrder, t => t.Stage, isShown);

    /// <summary>The name of the stage the theme is in; null before the first stage and in a package without stages.</summary>
    public static string? StageOf(IEnumerable<Tour> themesInOrder, int themeId)
    {
        string? current = null;
        foreach (var theme in themesInOrder)
        {
            current = theme.Stage ?? current;
            if (theme.Id == themeId)
                return current;
        }

        return null;
    }

    /// <summary>
    /// The theme that takes the stage name over when <paramref name="theme"/> leaves its place: the next one of the same
    /// stage. Null when the theme starts no stage or is the only one in it.
    /// </summary>
    public static Tour? Heir(IReadOnlyList<Tour> themesInOrder, Tour theme)
    {
        if (theme.Stage == null)
            return null;

        var next = themesInOrder.SkipWhile(t => t != theme).Skip(1).FirstOrDefault();
        return next is { Stage: null } ? next : null;
    }

    /// <summary>
    /// The stage values that change when one theme is moved from its place in <paramref name="before"/> to its place in
    /// <paramref name="after"/>, or is added (then it isn't in <paramref name="before"/>). Names stay where they are:
    /// <list type="bullet">
    /// <item>a theme that starts a stage leaves the name to its <see cref="Heir"/>; with no heir it keeps the name;</item>
    /// <item>a theme without a name put before the package's first theme takes over the stage that starts there.</item>
    /// </list>
    /// A theme put right before a stage's first theme joins the previous stage.
    /// </summary>
    public static List<(Tour Theme, string? Stage)> AfterMove(IReadOnlyList<Tour> before, IReadOnlyList<Tour> after, Tour moved)
    {
        var changes = new List<(Tour, string?)>();
        if (before.SequenceEqual(after))
            return changes;

        var movedStage = moved.Stage;
        if (Heir(before, moved) is { } heir)
        {
            changes.Add((heir, movedStage));
            changes.Add((moved, null));
            movedStage = null;
        }

        // The heir can't be the second theme here: moving a stage's first theme to the very front means that another
        // stage or unnamed themes were before it, and they are second now.
        if (movedStage == null && after.Count > 1 && after[0] == moved && after[1].Stage is { } first)
        {
            changes.RemoveAll(c => c.Item1 == moved);
            changes.Add((after[1], null));
            changes.Add((moved, first));
        }

        return changes;
    }

    /// <summary>What an editor probably didn't mean (Ukrainian texts); empty when the package has no stages.</summary>
    public static List<string> Warnings(IEnumerable<Tour> themesInOrder)
    {
        var warnings = new List<string>();
        var themes = themesInOrder.ToList();
        var starts = themes.Where(t => t.Stage != null).ToList();
        if (starts.Count == 0)
            return warnings;

        var unnamed = themes.TakeWhile(t => t.Stage == null).ToList();
        if (unnamed.Count == 1)
            warnings.Add($"Тема {unnamed[0].Number} не належить до жодного етапу");
        else if (unnamed.Count > 1)
            warnings.Add($"Теми {unnamed[0].Number}–{unnamed[^1].Number} не належать до жодного етапу");

        warnings.AddRange(starts
            .GroupBy(t => t.Stage!, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => $"Кілька етапів мають назву «{g.Key}» (починаються з тем {string.Join(", ", g.Select(t => t.Number))})"));
        return warnings;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
