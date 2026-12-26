using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// The fields of a block that its form in the editor saves together, trimmed. Like <see cref="PackageCard"/>, only the
/// difference from what the page loaded is written. The position and the tour are not here: only moving the block changes them.
/// </summary>
/// <param name="EditorIds">In ascending order. Lists have no value equality: compare them with <c>SequenceEqual</c>.</param>
public sealed record BlockForm(string? Name, string? Preamble, IReadOnlyList<int> EditorIds)
{
    public static BlockForm Of(Block block) => new(
        block.Name?.Trim(),
        block.Preamble?.Trim(),
        [.. block.Editors.Select(a => a.Id).Order()]);

    /// <summary>Sets on <paramref name="block"/> the texts in which this form differs from <paramref name="loaded"/>.</summary>
    public void CopyEdits(BlockForm loaded, Block block)
    {
        if (Name != loaded.Name)
            block.Name = Name;
        if (Preamble != loaded.Preamble)
            block.Preamble = Preamble;
    }
}
