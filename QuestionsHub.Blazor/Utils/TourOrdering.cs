using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Utils;

/// <summary>
/// The order of a package's tours and questions. It comes from the positions (<c>OrderIndex</c>), never from the numbers,
/// which are labels. Results are attached to questions by their place in this order, so the package page, the results page,
/// the stats mapper and the training all take it from here: a divergent copy would silently misattach statistics.
/// </summary>
/// <remarks>
/// Whoever writes positions keeps them 0..n-1 and in the order of display (<see cref="Infrastructure.PackageRenumberingService"/>).
/// No database constraint guards that, so equal positions are told apart by id: the order is the same on every page.
/// </remarks>
public static class TourOrdering
{
    /// <summary>The tours (Своя гра: themes) by position.</summary>
    public static List<Tour> InOrder(IEnumerable<Tour> tours) =>
        tours.OrderBy(t => t.OrderIndex).ThenBy(t => t.Id).ToList();

    /// <summary>Where the tours of a type go in a ЩДК package: the warmup first, the shootout last.</summary>
    public static int TypeRank(TourType type) => type switch
    {
        TourType.Warmup => 0,
        TourType.Shootout => 2,
        _ => 1
    };

    /// <summary>
    /// The questions of a tour as its page shows them: block after block, then those outside a block. Positions run through
    /// the whole tour in the same order. Load the tour's blocks (Id, OrderIndex) with it.
    /// </summary>
    public static List<Question> QuestionsInOrder(Tour tour)
    {
        if (tour.Blocks.Count == 0)
            return tour.Questions.OrderBy(q => q.OrderIndex).ThenBy(q => q.Id).ToList();

        // By id, for questions whose Block navigation isn't set. Blocks not saved yet all have id 0 (the agent API's
        // changeset engine adds several to one tour): they are found by reference instead.
        var positionById = new Dictionary<int, int>();
        foreach (var block in tour.Blocks.Where(b => b.Id != 0))
            positionById.TryAdd(block.Id, block.OrderIndex);

        int BlockPosition(Question question)
        {
            if (question.Block != null && tour.Blocks.Contains(question.Block))
                return question.Block.OrderIndex;
            return question.BlockId is { } id ? positionById.GetValueOrDefault(id, int.MaxValue) : int.MaxValue;
        }

        return tour.Questions
            .OrderBy(BlockPosition)
            .ThenBy(q => q.OrderIndex)
            .ThenBy(q => q.Id)
            .ToList();
    }
}
