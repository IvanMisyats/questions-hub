using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// The fields of a tour (theme) that its form in the editor saves together, as they are saved: trimmed and normalized. Like
/// <see cref="PackageCard"/>, only the difference from what the page loaded is written. The number, the position and the type
/// are not here: moving and renumbering change them, and this form must not put the old ones back.
/// </summary>
/// <param name="EditorIds">In ascending order. Lists have no value equality: compare them with <c>SequenceEqual</c>.</param>
public sealed record TourForm(string? Title, string? Preamble, IReadOnlyList<int> EditorIds)
{
    public static TourForm Of(Tour tour) => new(
        TextNormalizer.Normalize(tour.Title),
        tour.Preamble?.Trim(),
        [.. tour.Editors.Select(a => a.Id).Order()]);

    /// <summary>Sets on <paramref name="tour"/> the texts in which this form differs from <paramref name="loaded"/>.</summary>
    public void CopyEdits(TourForm loaded, Tour tour)
    {
        if (Title != loaded.Title)
            tour.Title = Title;
        if (Preamble != loaded.Preamble)
            tour.Preamble = Preamble;
    }
}
