using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// The fields that the editor's package card saves, texts trimmed. The page keeps the card as it was loaded or last saved, and
/// the difference from it is what was edited there. Only that is written, so a page opened long ago doesn't undo what an
/// agent, a results load or another tab has changed since.
/// </summary>
public sealed record PackageCard(
    string Title,
    string? Description,
    string? Preamble,
    PackageAccessLevel AccessLevel,
    DateOnly? PlayedFrom,
    DateOnly? PlayedTo)
{
    public static PackageCard Of(Package package) => new(
        package.Title.Trim(),
        package.Description?.Trim(),
        package.Preamble?.Trim(),
        package.AccessLevel,
        package.PlayedFrom,
        package.PlayedTo);

    /// <summary>Sets on <paramref name="package"/> the fields in which this card differs from <paramref name="loaded"/>.</summary>
    public void CopyEdits(PackageCard loaded, Package package)
    {
        if (Title != loaded.Title)
            package.Title = Title;
        if (Description != loaded.Description)
            package.Description = Description;
        if (Preamble != loaded.Preamble)
            package.Preamble = Preamble;
        if (AccessLevel != loaded.AccessLevel)
            package.AccessLevel = AccessLevel;
        if (PlayedFrom != loaded.PlayedFrom)
            package.PlayedFrom = PlayedFrom;
        if (PlayedTo != loaded.PlayedTo)
            package.PlayedTo = PlayedTo;
    }

    /// <summary>
    /// Moves the edits that aren't saved yet to the package read again from the database. Returns its card as it was read: what
    /// counts as loaded from now on, so that the moved edits still count as edits.
    /// </summary>
    /// <param name="page">The package as the page has it.</param>
    /// <param name="loaded">The card as the page loaded or last saved it.</param>
    public static PackageCard MoveEdits(Package page, PackageCard loaded, Package readAgain)
    {
        var read = Of(readAgain);
        Of(page).CopyEdits(loaded, readAgain);
        return read;
    }
}
