using System.Runtime.CompilerServices;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// The forms of the tours, blocks and questions as the editor page loaded or last saved them. The difference from them is what
/// was edited in this tab and isn't saved yet. They are kept for the object, not for its id: when the package is read again,
/// the page gets new objects, and a save of an old one still compares it with what was loaded into it.
/// </summary>
public sealed class LoadedForms
{
    private readonly ConditionalWeakTable<Tour, TourForm> _tours = [];
    private readonly ConditionalWeakTable<Block, BlockForm> _blocks = [];
    private readonly ConditionalWeakTable<Question, QuestionForm> _questions = [];

    /// <summary>Remembers everything in a package that has just been read from the database.</summary>
    public void Load(Package package)
    {
        foreach (var tour in package.Tours)
        {
            Set(tour, TourForm.Of(tour));

            foreach (var block in tour.Blocks)
                Set(block, BlockForm.Of(block));

            foreach (var question in tour.Questions)
                Set(question, QuestionForm.Of(question));
        }
    }

    public TourForm Of(Tour tour) => Find(_tours, tour);
    public BlockForm Of(Block block) => Find(_blocks, block);
    public QuestionForm Of(Question question) => Find(_questions, question);

    public void Set(Tour tour, TourForm form) => _tours.AddOrUpdate(tour, form);
    public void Set(Block block, BlockForm form) => _blocks.AddOrUpdate(block, form);
    public void Set(Question question, QuestionForm form) => _questions.AddOrUpdate(question, form);

    /// <summary>
    /// The authors that the question has on the page are saved, by something else than its own form (its theme's or the
    /// package's authors were copied to it). Other edits of the question stay unsaved ones.
    /// </summary>
    public void SetAuthors(Question question) =>
        Set(question, Of(question) with { AuthorIds = QuestionForm.Of(question).AuthorIds });

    /// <summary>Fails for an unknown object: without its loaded form an edit would be lost silently.</summary>
    private static TForm Find<T, TForm>(ConditionalWeakTable<T, TForm> forms, T entity)
        where T : class
        where TForm : class =>
        forms.TryGetValue(entity, out var form)
            ? form
            : throw new InvalidOperationException($"This {typeof(T).Name} was put on the page without remembering its form.");
}
