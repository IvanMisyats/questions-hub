using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Utils;

/// <summary>
/// What is worth checking before a package is published (Ukrainian texts). They don't block: the editor's dialog and the
/// agent API's <c>ignoreWarnings</c> let the user publish anyway.
/// </summary>
public static class PublishWarnings
{
    /// <param name="package">Loaded with its tours and their questions.</param>
    public static List<string> Of(Package package)
    {
        var tours = package.Tours.OrderBy(t => t.OrderIndex).ToList();
        return package.Type == PackageType.Shvager ? OfThemes(tours) : OfTours(tours);
    }

    /// <summary>ЩДК: a package without questions, or else each tour without questions.</summary>
    private static List<string> OfTours(List<Tour> tours)
    {
        if (tours.All(t => t.Questions.Count == 0))
            return ["У пакеті немає запитань"];

        return tours.Where(t => t.Questions.Count == 0)
            .Select(t => $"{PackageLabels.TourName(t, PackageType.Www)}: немає запитань")
            .ToList();
    }

    /// <summary>
    /// Своя гра: a package without themes, themes without a title, themes with a non-canonical question count (≠5), and stages
    /// that look unintended. Reserve themes are exempt from the count warning — they hold however many substitutes the editors
    /// printed (see <see cref="ShvagerValues.IsReserveTheme"/>).
    /// </summary>
    private static List<string> OfThemes(List<Tour> themes)
    {
        if (themes.Count == 0)
            return ["У пакеті немає тем"];

        var warnings = new List<string>();
        foreach (var theme in themes)
        {
            if (string.IsNullOrWhiteSpace(theme.Title))
                warnings.Add($"Тема {theme.Number} не має назви");

            if (theme.Questions.Count != 5 && !ShvagerValues.IsReserveTheme(theme.Questions.Select(q => q.Number)))
                warnings.Add($"{theme.ThemeDisplayName}: {theme.Questions.Count} запитань замість 5");
        }

        warnings.AddRange(ShvagerStages.Warnings(themes));
        return warnings;
    }
}
