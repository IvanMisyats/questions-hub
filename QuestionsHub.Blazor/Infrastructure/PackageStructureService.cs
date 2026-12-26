using System.Data;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>The answer to a structural change made in the package editor.</summary>
/// <param name="Refusal">Why nothing was changed, in Ukrainian for the user; null when the change was made.</param>
/// <param name="Created">The ids of the tour, question or blocks that were added.</param>
public sealed record StructureResult(string? Refusal, IReadOnlyList<int> Created)
{
    public bool Success => Refusal == null;
}

/// <summary>
/// The structural changes a user makes in the package editor: adding, deleting and moving tours, blocks and questions, tour
/// types, and the numbering mode, which renumbers everything too.
/// <para>
/// The page a change comes from may be older than the database, and its ids come from the browser. So each method takes the
/// package the user may edit, looks every id up in it, and does what the user did ("put this one after that one", "add at the
/// end") to the structure the package has now: what the page doesn't know about stays where it is. When that isn't possible
/// (something is gone), nothing changes and the user is told why; the page then reads the package again.
/// </para>
/// <para>
/// A change is one transaction, renumbering included, under the package's write lock, which agents' changesets and results
/// loads hold too. A package with tournament results keeps its structure: its statistics are mapped to questions by position.
/// </para>
/// </summary>
public sealed class PackageStructureService(
    IDbContextFactory<QuestionsHubDbContext> dbContextFactory,
    PackageRenumberingService renumbering,
    PackageListService packageLists,
    ILogger<PackageStructureService> logger)
{
    private const string Busy =
        "Пакет зараз змінює інша вкладка, агент або завантаження результатів, тому нічого не змінено. Спробуйте ще раз за кілька секунд.";
    private const string HasResults =
        "До пакета додано результати турнірів, тому його структуру змінити не можна. Спершу видаліть усі джерела в розділі «Результати».";
    private const string NoBlocks = "У «Своїй грі» немає блоків.";
    private const string Failed = "Не вдалося зберегти зміну. Спробуйте ще раз.";

    /// <summary>How long a change waits while somebody else changes the package.</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(10);

    #region Tours

    /// <summary>Adds an empty tour (theme): a regular one goes last but before the shootout, a warmup first.</summary>
    public Task<StructureResult> AddTour(int packageId, TourType type = TourType.Regular) => Change(packageId, (package, structure, created) =>
    {
        if (RefuseType(package, type) is { } refusal)
            return refusal;
        if (type != TourType.Regular && package.Tours.Any(t => t.Type == type))
            return type == TourType.Warmup ? "У пакеті вже є розминка." : "У пакеті вже є перестрілка.";

        var tour = new Tour { Number = "", Type = type };
        structure.AddTour(tour);
        created(() => tour.Id);
        return null;
    });

    /// <summary>Deletes a tour with its blocks and questions.</summary>
    /// <param name="shownQuestionIds">The questions the user saw in the tour: any other one keeps the tour from being deleted.</param>
    public Task<StructureResult> DeleteTour(int packageId, int tourId, IReadOnlyCollection<int> shownQuestionIds) => Change(packageId, (package, structure, _) =>
    {
        if (Tour(package, tourId) is not { } tour)
            return EditRefusals.TourGone(package.Type);
        if (tour.Questions.Any(q => !shownQuestionIds.Contains(q.Id)))
        {
            return package.Type == PackageType.Shvager
                ? "У темі є запитання, яких на цій сторінці ще не було. Перевірте тему, перш ніж видаляти її."
                : "У турі є запитання, яких на цій сторінці ще не було. Перевірте тур, перш ніж видаляти його.";
        }

        structure.DeleteTour(tour);
        return null;
    });

    /// <summary>Moves a tour right after another one; null = to the front. Stage names of a Своя гра package stay in their places.</summary>
    public Task<StructureResult> MoveTour(int packageId, int tourId, int? afterTourId) => Change(packageId, (package, structure, _) =>
    {
        if (Tour(package, tourId) is not { } tour)
            return EditRefusals.TourGone(package.Type);
        if (PositionAfter(TourOrdering.InOrder(package.Tours).Where(t => t != tour).Select(t => t.Id), afterTourId) is not { } position)
        {
            return package.Type == PackageType.Shvager
                ? "Тему, після якої ви поставили цю, вже видалено. Перетягніть ще раз."
                : "Тур, після якого ви поставили цей, уже видалено. Перетягніть ще раз.";
        }

        structure.MoveTour(tour, position);
        return null;
    });

    /// <summary>Sets the type of a tour; another tour that is the warmup (the shootout) becomes a regular one.</summary>
    public Task<StructureResult> SetTourType(int packageId, int tourId, TourType type) => Change(packageId, (package, structure, _) =>
    {
        if (RefuseType(package, type) is { } refusal)
            return refusal;
        if (Tour(package, tourId) is not { } tour)
            return EditRefusals.TourGone(package.Type);

        structure.SetTourType(tour, type);
        return null;
    });

    private static string? RefuseType(Package package, TourType type) =>
        package.Type == PackageType.Shvager && type != TourType.Regular ? "У «Своїй грі» немає розминок і перестрілок." : null;

    #endregion

    #region Questions

    /// <summary>
    /// Adds an empty question at the end of a block, whatever tour the block is in now, or (null) of the tour, outside its blocks.
    /// Its authors are the nearest editors (<see cref="QuestionAuthors.Nearest"/>).
    /// </summary>
    public Task<StructureResult> AddQuestion(int packageId, int tourId, int? blockId) => Change(packageId, (package, structure, created) =>
    {
        if (Place(package, tourId, blockId) is not var (tour, block))
            return blockId != null ? EditRefusals.BlockGone : EditRefusals.TourGone(package.Type);

        var question = new Question
        {
            Number = "0",
            Text = "",
            Answer = "",
            Authors = QuestionAuthors.Nearest(package, tour, block)
        };
        structure.AddQuestion(question, tour, block);
        created(() => question.Id);
        return null;
    });

    public Task<StructureResult> DeleteQuestion(int packageId, int questionId) => Change(packageId, (package, structure, _) =>
    {
        if (Question(package, questionId) is not { } question)
            return EditRefusals.QuestionGone;

        structure.DeleteQuestion(question);
        return null;
    });

    /// <summary>Moves a question right after another one; null = to the front of the block or of the questions outside blocks.</summary>
    /// <param name="toBlockId">The block, whatever tour it is in now; null = <paramref name="toTourId"/>, outside its blocks.</param>
    /// <param name="afterQuestionId">Has to be in that place: elsewhere it no longer says where the user put the question.</param>
    public Task<StructureResult> MoveQuestion(int packageId, int questionId, int toTourId, int? toBlockId, int? afterQuestionId) => Change(packageId, (package, structure, _) =>
    {
        if (Question(package, questionId) is not { } question)
            return EditRefusals.QuestionGone;
        if (Place(package, toTourId, toBlockId) is not var (tour, block))
            return toBlockId != null ? "Блок, до якого ви перетягнули запитання, вже видалено." : EditRefusals.TourGone(package.Type);

        var others = PackageStructure.Container(tour, block).Where(q => q != question).ToList();
        if (PositionAfter(others.Select(q => q.Id), afterQuestionId) is not { } position)
            return "Запитання, після якого ви поставили це, вже видалено або переміщено. Перетягніть ще раз.";
        // The page shows the questions outside blocks only while there are some, so it showed the tour before it got blocks
        if (block == null && tour.HasBlocks && PackageStructure.Container(tour, null).Count == 0)
            return "Тур уже поділено на блоки. Перетягніть запитання до одного з них.";

        structure.MoveQuestion(question, tour, block, position);
        return null;
    });

    #endregion

    #region Blocks

    /// <summary>Adds a block after the others. The first block of a tour takes all its questions.</summary>
    public Task<StructureResult> AddBlock(int packageId, int tourId) => Change(packageId, (package, structure, created) =>
    {
        if (package.Type == PackageType.Shvager)
            return NoBlocks;
        if (Tour(package, tourId) is not { } tour)
            return EditRefusals.TourGone(package.Type);

        var questions = tour.HasBlocks ? [] : TourOrdering.QuestionsInOrder(tour);
        var block = new Block();
        structure.AddBlock(block, tour);
        structure.FillBlock(block, questions);
        created(() => block.Id);
        return null;
    });

    /// <summary>Deletes a block. Its questions stay in the tour, after the other blocks and before those already outside.</summary>
    public Task<StructureResult> DeleteBlock(int packageId, int blockId) => Change(packageId, (package, structure, _) =>
    {
        if (Block(package, blockId) is not { } block)
            return EditRefusals.BlockGone;

        structure.DeleteBlock(block);
        return null;
    });

    /// <summary>Moves a block with its questions into a tour, right after another block; null = to the front.</summary>
    public Task<StructureResult> MoveBlock(int packageId, int blockId, int toTourId, int? afterBlockId) => Change(packageId, (package, structure, _) =>
    {
        if (package.Type == PackageType.Shvager)
            return NoBlocks;
        if (Block(package, blockId) is not { } block)
            return EditRefusals.BlockGone;
        if (Tour(package, toTourId) is not { } tour)
            return "Тур, до якого ви перетягнули блок, уже видалено.";
        if (PositionAfter(tour.Blocks.Where(b => b != block).OrderBy(b => b.OrderIndex).Select(b => b.Id), afterBlockId) is not { } position)
            return "Блок, після якого ви поставили цей, уже видалено або переміщено. Перетягніть ще раз.";

        structure.MoveBlock(block, tour, position);
        return null;
    });

    /// <summary>
    /// Splits a tour without blocks into two: the first gets half of the questions, and the odd one. The questions keep their
    /// order and numbers.
    /// </summary>
    public Task<StructureResult> SplitTourIntoBlocks(int packageId, int tourId) => Change(packageId, (package, structure, created) =>
    {
        if (package.Type == PackageType.Shvager)
            return NoBlocks;
        if (Tour(package, tourId) is not { } tour)
            return EditRefusals.TourGone(package.Type);
        if (tour.HasBlocks)
            return "Тур уже поділено на блоки.";

        var questions = TourOrdering.QuestionsInOrder(tour);
        var half = (questions.Count + 1) / 2;
        foreach (var part in (List<Question>[])[questions[..half], questions[half..]])
        {
            var block = new Block();
            structure.AddBlock(block, tour);
            structure.FillBlock(block, part);
            created(() => block.Id);
        }
        return null;
    });

    #endregion

    /// <summary>
    /// Sets how the questions of a ЩДК package are numbered and renumbers them, also when the mode stays the same. Allowed with
    /// results: they are mapped by position, not by number.
    /// </summary>
    public Task<StructureResult> SetNumberingMode(int packageId, QuestionNumberingMode mode) => Change(packageId, (package, _, _) =>
    {
        if (package.Type == PackageType.Shvager)
            return "У «Своїй грі» вартість запитань залежить від їхнього місця в темі.";

        package.NumberingMode = mode;
        return null;
    }, allowedWithResults: true);

    /// <summary>
    /// Runs a change as described at the class. Under Repeatable Read a form saved meanwhile (it takes no lock) makes the save
    /// fail with a serialization error, and the execution strategy starts again from what the database has then.
    /// </summary>
    /// <param name="change">
    /// Changes the graph in memory. Returns why it can't, before changing anything, or null; reports the ids of what it added
    /// to its last argument, to be read once they exist.
    /// </param>
    private async Task<StructureResult> Change(
        int packageId, Func<Package, PackageStructure, Action<Func<int>>, string?> change, bool allowedWithResults = false)
    {
        try
        {
            using var writeLock = await PackageWriteLocks.TryAcquire(packageId, LockTimeout);
            if (writeLock == null)
                return new StructureResult(Busy, []);

            await using var context = await dbContextFactory.CreateDbContextAsync();
            return await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                context.ChangeTracker.Clear();
                await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);

                var package = await context.Packages.WithEditableGraph().FirstOrDefaultAsync(p => p.Id == packageId);
                if (package == null)
                    return new StructureResult(EditRefusals.PackageGone, []);
                // As the changeset engine is told (PackageChangesetService): any attached source, loaded or not
                if (!allowedWithResults && await context.ResultsSources.AnyAsync(s => s.PackageId == packageId))
                    return new StructureResult(HasResults, []);

                var created = new List<Func<int>>();
                if (change(package, new PackageStructure(context, package), created.Add) is { } refusal)
                    return new StructureResult(refusal, []);

                renumbering.RenumberPackageInMemory(package);
                package.TotalQuestions = package.Tours.Sum(t => t.Questions.Count);
                await PackageGraph.Save(context, CancellationToken.None);
                await transaction.CommitAsync();
                packageLists.InvalidateCache(); // The editors of a deleted tour or block

                return new StructureResult(null, [.. created.Select(id => id())]);
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A structural change of package {PackageId} from the editor failed", packageId);
            return new StructureResult(Failed, []);
        }
    }

    private static Tour? Tour(Package package, int id) => package.Tours.FirstOrDefault(t => t.Id == id);

    private static Block? Block(Package package, int id) => package.Tours.SelectMany(t => t.Blocks).FirstOrDefault(b => b.Id == id);

    private static Question? Question(Package package, int id) => package.Tours.SelectMany(t => t.Questions).FirstOrDefault(q => q.Id == id);

    /// <summary>A block, with the tour it is in now, or a tour outside its blocks; null when it is gone.</summary>
    private static (Tour Tour, Block? Block)? Place(Package package, int tourId, int? blockId)
    {
        if (blockId is not { } id)
            return Tour(package, tourId) is { } tour ? (tour, null) : null;

        return Block(package, id) is { } block ? (package.Tours.First(t => t.Blocks.Contains(block)), block) : null;
    }

    /// <summary>The position right after an item, 0 for none; null when the item isn't there.</summary>
    private static int? PositionAfter(IEnumerable<int> ids, int? after)
    {
        if (after == null)
            return 0;

        var index = ids.ToList().IndexOf(after.Value);
        return index >= 0 ? index + 1 : null;
    }
}
