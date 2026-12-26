using System.Text.Json.Nodes;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;

/// <summary>Kinds of entities a change can target (the <c>entity</c> value in diffs).</summary>
public static class ChangeEntities
{
    public const string Package = "package";
    public const string Tour = "tour";
    public const string Block = "block";
    public const string Question = "question";
}

/// <summary>
/// One entry of a changeset diff, holding a reference to the changed entity rather than its id:
/// entities created by the changeset only get their database id when it is saved, so the id is
/// read when the record is turned into a <see cref="ChangeDto"/> (null while unsaved, e.g. dry run).
/// </summary>
public sealed class ChangeRecord
{
    /// <summary>The operation that caused the change; null for side effects such as renumbering.</summary>
    public required int? OperationIndex { get; init; }

    public required string Entity { get; init; }

    /// <summary>The changed <see cref="Package"/>, <see cref="Tour"/>, <see cref="Block"/> or <see cref="Question"/>.</summary>
    public required object Target { get; init; }

    /// <summary>The changed field (camelCase API name); null for added/deleted entities.</summary>
    public string? Field { get; init; }

    /// <summary>
    /// Old value: a string, int, bool, date, a <see cref="QuestionLocation"/>, or a list of <see cref="Author"/>/<see cref="Tag"/>.
    /// </summary>
    public object? Before { get; init; }

    public object? After { get; init; }

    /// <summary>"added" or "deleted"; null for a field change.</summary>
    public string? Kind { get; init; }

    /// <summary>
    /// Label fixed when the target was deleted (set on every record of an entity that ends up deleted);
    /// otherwise computed from the final state.
    /// </summary>
    public string? FixedLabel { get; set; }

    /// <summary>
    /// Full content of a deleted entity (for recovery), frozen at deletion time but rendered at
    /// formatting time, so authors created by the same changeset get their real ids once saved.
    /// </summary>
    public Func<JsonNode>? Snapshot { get; init; }
}

/// <summary>
/// Where a question is (the value of a <c>location</c> change): its tour, its block (null = outside blocks) and its
/// position in that container. Holds the entities, not their ids: a block created by the changeset gets its id only
/// when saved, so the ids are read when the change is formatted (null while unsaved).
/// </summary>
public sealed record QuestionLocation(Tour Tour, Block? Block, int Position);

/// <summary>A diff entry as returned to the agent and stored in the audit log.</summary>
/// <param name="Id">Database id of the entity; null for entities created by an unsaved (dry-run) changeset.</param>
public record ChangeDto(
    int? OperationIndex,
    string Entity,
    int? Id,
    string Label,
    string? Field,
    JsonNode? Before,
    JsonNode? After,
    string? Kind,
    JsonNode? Snapshot);

/// <summary>Turns <see cref="ChangeRecord"/>s into <see cref="ChangeDto"/>s with human-readable labels.</summary>
public static class ChangeFormatter
{
    /// <summary>
    /// Builds the diff. An entity of a dry run, never saved, is reported without an id
    /// (<see cref="EntitySnapshots.SavedId"/>).
    /// </summary>
    public static List<ChangeDto> ToDtos(IEnumerable<ChangeRecord> records, Package package) =>
        FoldQuestionPositions(records.ToList()).Select(r => new ChangeDto(
                r.OperationIndex,
                r.Entity,
                IdOf(r.Target),
                r.FixedLabel ?? Label(r.Target, package),
                r.Field,
                ToNode(r.Before),
                ToNode(r.After),
                r.Kind,
                // Added entities: their final state (with ids once saved); deleted: as they were.
                r.Kind == "added" ? EntitySnapshots.Of(r.Target, package) : r.Snapshot?.Invoke()))
            .ToList();

    /// <summary>
    /// One entry per question for its position: from the one before the changeset to the one after it, or none
    /// when they are equal. The engine records a step for every operation that renumbers the question in its container
    /// (a block, or the tour outside blocks) and one for the final renumbering of the tour; the values in between were
    /// never saved. The entry belongs to the last operation with a step, and is a side effect (no operation) when only
    /// the final renumbering has one. That operation need not be the reason of the shift: the first one in a later block
    /// takes all its questions from positions in the tour to positions in the block. A question deleted by the changeset
    /// has no position after it: its entry ends with the position it was deleted with, the one in its snapshot.
    /// </summary>
    private static IEnumerable<ChangeRecord> FoldQuestionPositions(List<ChangeRecord> records)
    {
        var folded = new Dictionary<ChangeRecord, ChangeRecord?>(); // step → the entry in its place, null = none
        var positions = records
            .Where(r => r is { Entity: ChangeEntities.Question, Field: "orderIndex" })
            .GroupBy(r => r.Target, ReferenceEqualityComparer.Instance);

        foreach (var steps in positions.Select(g => g.ToList()))
        {
            foreach (var step in steps)
                folded[step] = null;

            var last = steps.FindLast(r => r.OperationIndex != null) ?? steps[^1];
            if (!Equals(steps[0].Before, steps[^1].After))
            {
                folded[last] = new ChangeRecord
                {
                    OperationIndex = last.OperationIndex, Entity = last.Entity, Target = last.Target, Field = last.Field,
                    Before = steps[0].Before, After = steps[^1].After, FixedLabel = last.FixedLabel
                };
            }
        }

        return records.Select(r => folded.GetValueOrDefault(r, r)).OfType<ChangeRecord>();
    }

    /// <summary>"Тур 2, запитання 14" / "Тема 3 «Річки», 40" / "Тур 1, блок «Назва»" / "Пакет".</summary>
    public static string Label(object target, Package package)
    {
        var shvager = package.Type == PackageType.Shvager;
        return target switch
        {
            Package => "Пакет",
            Tour tour => TourLabel(tour, shvager),
            Block block => $"{TourLabel(TourOf(block, package), shvager)}, блок {BlockName(block)}",
            Question question => shvager
                ? $"{TourLabel(TourOf(question, package), shvager)}, {question.Number}"
                : $"{TourLabel(TourOf(question, package), shvager)}, запитання {question.Number}",
            _ => target.GetType().Name
        };
    }

    private static string TourLabel(Tour? tour, bool shvager) => tour switch
    {
        null => "?",
        _ when !shvager => "Тур " + tour.Number,
        _ when string.IsNullOrWhiteSpace(tour.Title) => "Тема " + tour.Number,
        _ => $"Тема {tour.Number} «{tour.Title}»"
    };

    private static string BlockName(Block block) =>
        string.IsNullOrWhiteSpace(block.Name) ? $"№{block.OrderIndex + 1}" : $"«{block.Name}»";

    private static Tour? TourOf(Block block, Package package) =>
        package.Tours.FirstOrDefault(t => t.Blocks.Contains(block));

    private static Tour? TourOf(Question question, Package package) =>
        package.Tours.FirstOrDefault(t => t.Questions.Contains(question));

    private static int? IdOf(object target) => target switch
    {
        Package p => EntitySnapshots.SavedId(p.Id),
        Tour t => EntitySnapshots.SavedId(t.Id),
        Block b => EntitySnapshots.SavedId(b.Id),
        Question q => EntitySnapshots.SavedId(q.Id),
        _ => null
    };

    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        DateOnly d => JsonValue.Create(d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)),
        QuestionLocation location => new JsonObject
        {
            ["tourId"] = EntitySnapshots.SavedId(location.Tour.Id),
            ["blockId"] = location.Block is { } block ? EntitySnapshots.SavedId(block.Id) : null,
            ["position"] = location.Position
        },
        IEnumerable<Author> authors => new JsonArray(authors
            .Select(a => (JsonNode)new JsonObject
            {
                ["id"] = EntitySnapshots.SavedId(a.Id),
                ["name"] = a.FullName
            })
            .ToArray()),
        IEnumerable<Tag> tags => new JsonArray(tags
            .Select(t => (JsonNode)new JsonObject
            {
                ["id"] = EntitySnapshots.SavedId(t.Id),
                ["name"] = t.Name
            })
            .ToArray()),
        _ => JsonValue.Create(value.ToString())
    };
}

/// <summary>
/// Full JSON content of questions, tours and blocks, stored for deleted entities (enough to restore them)
/// and returned for added ones.
/// </summary>
public static class EntitySnapshots
{
    /// <summary>The id of an entity, or null while it has none: it stays 0 until the entity is saved.</summary>
    public static int? SavedId(int id) => id > 0 ? id : null;

    /// <summary>
    /// Freezes a block that is about to be deleted: its fields and editors, and the questions it holds
    /// (<paramref name="questions"/>, in order). Those questions outlive the block (they return to the tour),
    /// so their ids — like the editors' — are read when rendered: one created by this changeset has none yet.
    /// </summary>
    public static Func<JsonNode> FreezeBlock(Block block, Tour tour, IEnumerable<Question> questions)
    {
        var copy = new Block
        {
            Id = block.Id, OrderIndex = block.OrderIndex, Name = block.Name, Preamble = block.Preamble, Editors = block.Editors.ToList()
        };
        var tourId = tour.Id;
        var held = questions.ToList();
        return () => Block(copy, SavedId(tourId), held.Select(q => SavedId(q.Id)));
    }

    /// <summary>
    /// Freezes a question that is about to be deleted. Its content is copied now; author ids are
    /// read when rendered (an author created by this changeset has no id until it is saved).
    /// </summary>
    public static Func<JsonNode> FreezeQuestion(Question question, Tour tour)
    {
        var copy = CopyQuestion(question);
        var tourCopy = new Tour { Id = tour.Id, Number = tour.Number };
        return () => Question(copy, tourCopy);
    }

    /// <summary>Freezes a tour that is about to be deleted, with its blocks and the given questions.</summary>
    public static Func<JsonNode> FreezeTour(Tour tour, IEnumerable<Question> questions)
    {
        var copy = new Tour
        {
            Id = tour.Id,
            OrderIndex = tour.OrderIndex,
            Number = tour.Number,
            Type = tour.Type,
            Title = tour.Title,
            Stage = tour.Stage,
            Preamble = tour.Preamble,
            Comment = tour.Comment,
            Editors = tour.Editors.ToList(),
            Blocks = tour.Blocks.Select(b => new Block
            {
                Id = b.Id, OrderIndex = b.OrderIndex, Name = b.Name, Preamble = b.Preamble, Editors = b.Editors.ToList()
            }).ToList(),
            Questions = questions.Select(CopyQuestion).ToList()
        };
        return () => Tour(copy);
    }

    /// <summary>A copy that keeps the live <see cref="Question.Block"/>: the block's id is read when rendered.</summary>
    private static Question CopyQuestion(Question q) => new()
    {
        Id = q.Id,
        TourId = q.TourId,
        BlockId = q.BlockId,
        Block = q.Block,
        OrderIndex = q.OrderIndex,
        Number = q.Number,
        HostInstructions = q.HostInstructions,
        Text = q.Text,
        HandoutText = q.HandoutText,
        HandoutUrl = q.HandoutUrl,
        Answer = q.Answer,
        AcceptedAnswers = q.AcceptedAnswers,
        RejectedAnswers = q.RejectedAnswers,
        AnswerForm = q.AnswerForm,
        Comment = q.Comment,
        CommentAttachmentUrl = q.CommentAttachmentUrl,
        Source = q.Source,
        Authors = q.Authors.ToList()
    };

    public static JsonObject? Of(object target, Package package) => target switch
    {
        Question question => Question(question, package.Tours.FirstOrDefault(t => t.Questions.Contains(question))),
        Tour tour => Tour(tour),
        Block block => package.Tours.FirstOrDefault(t => t.Blocks.Contains(block)) is { } tour
            ? Block(block, SavedId(tour.Id),
                tour.Questions.Where(q => q.Block == block).OrderBy(q => q.OrderIndex).ThenBy(q => q.Id).Select(q => SavedId(q.Id)))
            : Block(block, block.TourId, []),
        _ => null
    };

    /// <summary>
    /// A block: its fields, editors and the ids of its questions in order (<c>questionIds</c>, not <c>questions</c>:
    /// the history UI reads a <c>questions</c> array as a tour's content).
    /// </summary>
    public static JsonObject Block(Block block, int? tourId, IEnumerable<int?> questionIds) => new()
    {
        ["id"] = SavedId(block.Id),
        ["tourId"] = tourId,
        ["orderIndex"] = block.OrderIndex,
        ["name"] = block.Name,
        ["preamble"] = block.Preamble,
        ["editors"] = Authors(block.Editors),
        ["questionIds"] = new JsonArray(questionIds.Select(questionId => (JsonNode?)JsonValue.Create(questionId)).ToArray())
    };

    public static JsonObject Question(Question question, Tour? tour) => new()
    {
        ["id"] = SavedId(question.Id),
        ["tourId"] = tour != null ? SavedId(tour.Id) : question.TourId,
        // By reference: a block created by this changeset has no id until it is saved (BlockId is stale until then).
        ["blockId"] = question.Block is { } block ? SavedId(block.Id) : question.BlockId,
        ["orderIndex"] = question.OrderIndex,
        ["number"] = question.Number,
        ["hostInstructions"] = question.HostInstructions,
        ["text"] = question.Text,
        ["handoutText"] = question.HandoutText,
        ["handoutUrl"] = question.HandoutUrl,
        ["answer"] = question.Answer,
        ["acceptedAnswers"] = question.AcceptedAnswers,
        ["rejectedAnswers"] = question.RejectedAnswers,
        ["answerForm"] = question.AnswerForm,
        ["comment"] = question.Comment,
        ["commentAttachmentUrl"] = question.CommentAttachmentUrl,
        ["source"] = question.Source,
        ["authors"] = Authors(question.Authors)
    };

    public static JsonObject Tour(Tour tour) => new()
    {
        ["id"] = SavedId(tour.Id),
        ["orderIndex"] = tour.OrderIndex,
        ["number"] = tour.Number,
        ["type"] = AgentApi.AgentApiNames.Of(tour.Type),
        ["title"] = tour.Title,
        ["stage"] = tour.Stage,
        ["preamble"] = tour.Preamble,
        ["comment"] = tour.Comment,
        ["editors"] = Authors(tour.Editors),
        ["blocks"] = new JsonArray(tour.Blocks.OrderBy(b => b.OrderIndex).Select(b => (JsonNode)new JsonObject
        {
            ["id"] = SavedId(b.Id),
            ["orderIndex"] = b.OrderIndex,
            ["name"] = b.Name,
            ["preamble"] = b.Preamble,
            ["editors"] = Authors(b.Editors)
        }).ToArray()),
        ["questions"] = new JsonArray(tour.Questions.OrderBy(q => q.OrderIndex).ThenBy(q => q.Id)
            .Select(q => (JsonNode)Question(q, tour)).ToArray())
    };

    private static JsonArray Authors(IEnumerable<Author> authors) =>
        new(authors.OrderBy(a => a.LastName).ThenBy(a => a.FirstName)
            .Select(a => (JsonNode)new JsonObject { ["id"] = SavedId(a.Id), ["name"] = a.FullName }).ToArray());
}
