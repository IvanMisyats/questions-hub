using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>Told of a value that <see cref="PackageStructure"/> changed: <paramref name="field"/> is its name in the agent API.</summary>
public delegate void StructureChangeListener(object entity, string field, object? before, object? after);

/// <summary>
/// The operations that change the structure of a package: adding, deleting and moving its tours, blocks and questions, and
/// the type of a tour. The package editor and the agent API's changesets both use them, on a graph <b>tracked</b> by
/// <paramref name="context"/>. They only do what they are told: who may change what, and in which state, is up to the caller.
/// </summary>
/// <remarks>
/// Between operations a question's position counts within its container, which is one block or the questions of a tour outside
/// blocks. Once all are done the caller renumbers the package (<see cref="PackageRenumberingService.RenumberPackageInMemory"/>),
/// so that positions run through the tour, sets <see cref="Package.TotalQuestions"/> and saves with <see cref="PackageGraph.Save"/>.
/// Blocks are told apart by reference: those that aren't saved yet have no ids.
/// </remarks>
/// <param name="changed">Gets every changed position, type and stage in the order of the changes.</param>
public sealed class PackageStructure(QuestionsHubDbContext context, Package package, StructureChangeListener? changed = null)
{
    /// <summary>The questions of one block, or those of the tour outside blocks (null), in order.</summary>
    public static List<Question> Container(Tour tour, Block? block) =>
        tour.Questions.Where(q => q.Block == block).OrderBy(q => q.OrderIndex).ThenBy(q => q.Id).ToList();

    public Tour TourOf(Question question) => package.Tours.First(t => t.Questions.Contains(question));

    public Tour TourOf(Block block) => package.Tours.First(t => t.Blocks.Contains(block));

    #region Tours

    /// <summary>Adds a new tour, which may already have its fields; null = last. Stage names stay in their places.</summary>
    public void AddTour(Tour tour, int? position = null)
    {
        var before = TourOrdering.InOrder(package.Tours);
        tour.Package = package;
        tour.PackageId = package.Id;
        package.Tours.Add(tour);
        context.Tours.Add(tour);

        PlaceTour(tour, before, before, position ?? before.Count);
    }

    /// <summary>Moves a tour to a position among the others. Stage names stay in their places.</summary>
    public void MoveTour(Tour tour, int position)
    {
        var before = TourOrdering.InOrder(package.Tours);
        PlaceTour(tour, before, before.Where(t => t != tour), position);
    }

    private void PlaceTour(Tour tour, List<Tour> before, IEnumerable<Tour> others, int position)
    {
        var after = others.ToList();
        after.Insert(Math.Min(position, after.Count), tour);
        Reindex(after);
        foreach (var (theme, stage) in ShvagerStages.AfterMove(before, after, tour))
            SetStage(theme, stage);
    }

    /// <summary>Deletes a tour with its blocks and questions. A stage that started at it starts at the next theme of the stage.</summary>
    public void DeleteTour(Tour tour)
    {
        var heir = ShvagerStages.Heir(TourOrdering.InOrder(package.Tours), tour);

        // The children too, so that the graph in memory is what the database will have
        context.Questions.RemoveRange(tour.Questions.ToList());
        context.Blocks.RemoveRange(tour.Blocks.ToList());
        package.Tours.Remove(tour);
        context.Tours.Remove(tour);

        Reindex(TourOrdering.InOrder(package.Tours));
        if (heir != null)
            SetStage(heir, tour.Stage);
    }

    /// <summary>
    /// Sets the type of a tour. A package has at most one warmup and one shootout: another tour of that type becomes regular.
    /// The renumbering then puts the warmup first and the shootout last.
    /// </summary>
    public void SetTourType(Tour tour, TourType type)
    {
        if (type != TourType.Regular)
        {
            foreach (var other in package.Tours.Where(t => t != tour && t.Type == type))
                Set(other, "type", other.Type, TourType.Regular, value => other.Type = value);
        }

        Set(tour, "type", tour.Type, type, value => tour.Type = value);
    }

    #endregion

    #region Questions

    /// <summary>Adds a new question, which may already have its fields, to a block or outside blocks; null = last there.</summary>
    public void AddQuestion(Question question, Tour tour, Block? block, int? position = null)
    {
        question.Tour = tour;
        question.TourId = tour.Id;
        question.Block = block;
        question.BlockId = block?.Id;
        tour.Questions.Add(question);
        context.Questions.Add(question);

        Insert(tour, block, question, position);
    }

    public void DeleteQuestion(Question question)
    {
        var tour = TourOf(question);
        var siblings = Container(tour, question.Block).Where(q => q != question).ToList();
        tour.Questions.Remove(question);
        context.Questions.Remove(question);
        Reindex(siblings);
    }

    /// <summary>Moves a question into a block of <paramref name="target"/> or outside its blocks; null = last there.</summary>
    public void MoveQuestion(Question question, Tour target, Block? block, int? position)
    {
        var source = TourOf(question);
        Reindex(Container(source, question.Block).Where(q => q != question));
        PutInTour(question, source, target);
        PutInBlock(question, block);
        Insert(target, block, question, position);
    }

    /// <summary>
    /// Puts a question into a block of its tour (null = outside blocks) through the change tracker: <c>Entry</c> first detects
    /// the question's pending changes, then setting the reference fixes up the foreign key (a temporary value for a new block)
    /// and both blocks' collections at once. Assigning <see cref="Question.Block"/> and <see cref="Question.BlockId"/> by hand
    /// is not safe: a foreign key changed earlier but not yet detected wins over a later navigation change and pulls the
    /// question back.
    /// </summary>
    public void PutInBlock(Question question, Block? block) =>
        context.Entry(question).Reference(q => q.Block).CurrentValue = block;

    private static void PutInTour(Question question, Tour source, Tour target)
    {
        if (source == target)
            return;

        source.Questions.Remove(question);
        target.Questions.Add(question);
        question.Tour = target;
        question.TourId = target.Id;
    }

    /// <summary>Puts a question at its position in the container it is in already.</summary>
    private void Insert(Tour tour, Block? block, Question question, int? position)
    {
        var siblings = Container(tour, block).Where(q => q != question).ToList();
        siblings.Insert(Math.Min(position ?? siblings.Count, siblings.Count), question);
        Reindex(siblings);
    }

    #endregion

    #region Blocks

    /// <summary>Adds a new, empty block, which may already have its fields; null = last. Fill it with <see cref="FillBlock"/>.</summary>
    public void AddBlock(Block block, Tour tour, int? position = null)
    {
        block.Tour = tour;
        block.TourId = tour.Id;
        var blocks = InOrder(tour.Blocks);
        tour.Blocks.Add(block);
        context.Blocks.Add(block);

        blocks.Insert(Math.Min(position ?? blocks.Count, blocks.Count), block);
        Reindex(blocks);
    }

    /// <summary>Gives an empty block these questions of its tour, in the given order.</summary>
    public void FillBlock(Block block, IReadOnlyList<Question> questions)
    {
        var tour = TourOf(block);
        // All at once, so that the containers they leave are reindexed once
        var sources = questions.Select(q => q.Block).Distinct().ToList();
        foreach (var question in questions)
            PutInBlock(question, block);
        foreach (var source in sources)
            Reindex(Container(tour, source));
        Reindex(questions);
    }

    /// <summary>Puts the questions of a block outside the blocks of its tour, before those that are there already.</summary>
    public void EmptyBlock(Block block)
    {
        var tour = TourOf(block);
        var questions = Container(tour, block);
        if (questions.Count == 0)
            return;

        var outside = questions.Concat(Container(tour, null)).ToList();
        foreach (var question in questions)
            PutInBlock(question, null);
        Reindex(outside);
    }

    /// <summary>Deletes a block. Its questions stay in the tour (<see cref="EmptyBlock"/>).</summary>
    public void DeleteBlock(Block block)
    {
        EmptyBlock(block);

        // EF re-detects the questions' navigations before cascading (SET NULL), so questions already moved
        // to another block are not caught by the stale Block.Questions of this one (regression-tested).
        var tour = TourOf(block);
        tour.Blocks.Remove(block);
        context.Blocks.Remove(block);
        Reindex(InOrder(tour.Blocks));
    }

    /// <summary>Moves a block with its questions to a position among the blocks of <paramref name="target"/>.</summary>
    public void MoveBlock(Block block, Tour target, int position)
    {
        var source = TourOf(block);
        if (source != target)
        {
            foreach (var question in Container(source, block))
                PutInTour(question, source, target);
            source.Blocks.Remove(block);
            target.Blocks.Add(block);
            block.Tour = target;
            block.TourId = target.Id;
            Reindex(InOrder(source.Blocks));
        }

        var blocks = InOrder(target.Blocks.Where(b => b != block));
        blocks.Insert(Math.Min(position, blocks.Count), block);
        Reindex(blocks);
    }

    #endregion

    private static List<Block> InOrder(IEnumerable<Block> blocks) => blocks.OrderBy(b => b.OrderIndex).ToList();

    private void SetStage(Tour theme, string? stage) => Set(theme, "stage", theme.Stage, stage, value => theme.Stage = value);

    private void Reindex(IEnumerable<Tour> ordered) => Reindex(ordered, t => t.OrderIndex, (t, position) => t.OrderIndex = position);

    private void Reindex(IEnumerable<Block> ordered) => Reindex(ordered, b => b.OrderIndex, (b, position) => b.OrderIndex = position);

    private void Reindex(IEnumerable<Question> ordered) => Reindex(ordered, q => q.OrderIndex, (q, position) => q.OrderIndex = position);

    /// <summary>Gives the entities the positions 0..n-1.</summary>
    private void Reindex<T>(IEnumerable<T> ordered, Func<T, int> get, Action<T, int> set) where T : class
    {
        foreach (var (position, entity) in ordered.ToList().Index())
            Set(entity, "orderIndex", get(entity), position, value => set(entity, value));
    }

    private void Set<T>(object entity, string field, T before, T after, Action<T> set)
    {
        if (EqualityComparer<T>.Default.Equals(before, after))
            return;

        set(after);
        changed?.Invoke(entity, field, before, after);
    }
}
