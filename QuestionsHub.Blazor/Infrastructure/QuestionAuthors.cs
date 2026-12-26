using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// How the editors of a package, its tours and its blocks become authors of questions and the other way round. The package
/// editor and the agent API's changesets share these rules. They work on a loaded graph and compare authors by reference:
/// those a changeset creates have no ids yet.
/// </summary>
public static class QuestionAuthors
{
    /// <summary>
    /// The authors of a new question: the editors of the nearest level that has any. The package's editors count only when
    /// they are shared by all its tours.
    /// </summary>
    public static List<Author> Nearest(Package package, Tour tour, Block? block) =>
        block is { Editors.Count: > 0 } ? block.Editors.ToList()
        : tour.Editors.Count > 0 ? tour.Editors.ToList()
        : package.SharedEditors ? package.PackageEditors.ToList()
        : [];

    /// <summary>
    /// The questions that get the package editors as their authors when those are saved: the ones without an author, unless
    /// their theme or block has editors of its own. Only in a Своя гра package: usually one person writes all of it, and when
    /// the import didn't recognize the line with their name, entering it once has to be enough (the importer's own cascade:
    /// <c>ShvagerParser.FinalizeResult</c>).
    /// </summary>
    public static List<Question> FilledByPackageEditors(Package package) =>
        package.Type != PackageType.Shvager || package.PackageEditors.Count == 0
            ? []
            : package.Tours
                .Where(t => t.Editors.Count == 0)
                .SelectMany(t => t.Questions)
                .Where(q => q.Authors.Count == 0 && q.Block is not { Editors.Count: > 0 })
                .ToList();

    /// <summary>
    /// The editors of all tours, for a package that starts to share them; a tour with blocks has the editors of its blocks.
    /// </summary>
    public static List<Author> InUse(Package package) =>
        package.Tours
            .SelectMany(t => t.HasBlocks ? t.Blocks.SelectMany(b => b.Editors) : t.Editors)
            .Distinct()
            .ToList();
}
