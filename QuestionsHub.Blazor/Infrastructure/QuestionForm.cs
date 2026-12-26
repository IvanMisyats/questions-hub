using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// The fields that the question editor saves together, as they are saved: trimmed and normalized. Like
/// <see cref="PackageCard"/>, only the difference from what the page loaded is written. The position, the tour and the block
/// are not here: only moving the question changes them. Media are saved by their own buttons.
/// </summary>
/// <param name="Number">Edited by hand only under manual numbering, see <see cref="PackageManagementService.SaveQuestion"/>.</param>
/// <param name="AuthorIds">In ascending order. Lists have no value equality: compare them with <c>SequenceEqual</c>.</param>
public sealed record QuestionForm(
    string Number,
    string Text,
    string Answer,
    string? HostInstructions,
    string? HandoutText,
    string? AcceptedAnswers,
    string? RejectedAnswers,
    string? AnswerForm,
    string? Comment,
    string? Source,
    IReadOnlyList<int> AuthorIds)
{
    public static QuestionForm Of(Question question) => new(
        question.Number.Trim(),
        TextNormalizer.Normalize(question.Text) ?? "",
        TextNormalizer.Normalize(question.Answer) ?? "",
        TextNormalizer.Normalize(question.HostInstructions),
        TextNormalizer.Normalize(question.HandoutText),
        TextNormalizer.Normalize(question.AcceptedAnswers),
        TextNormalizer.Normalize(question.RejectedAnswers),
        TextNormalizer.Normalize(question.AnswerForm),
        TextNormalizer.Normalize(question.Comment),
        // A source may contain a URL, where an apostrophe is intentional
        TextNormalizer.NormalizeExcludingApostrophes(question.Source),
        [.. question.Authors.Select(a => a.Id).Order()]);

    /// <summary>Sets on <paramref name="question"/> the number and the texts in which this form differs from <paramref name="loaded"/>.</summary>
    public void CopyEdits(QuestionForm loaded, Question question)
    {
        if (Number != loaded.Number)
            question.Number = Number;
        if (Text != loaded.Text)
            question.Text = Text;
        if (Answer != loaded.Answer)
            question.Answer = Answer;
        if (HostInstructions != loaded.HostInstructions)
            question.HostInstructions = HostInstructions;
        if (HandoutText != loaded.HandoutText)
            question.HandoutText = HandoutText;
        if (AcceptedAnswers != loaded.AcceptedAnswers)
            question.AcceptedAnswers = AcceptedAnswers;
        if (RejectedAnswers != loaded.RejectedAnswers)
            question.RejectedAnswers = RejectedAnswers;
        if (AnswerForm != loaded.AnswerForm)
            question.AnswerForm = AnswerForm;
        if (Comment != loaded.Comment)
            question.Comment = Comment;
        if (Source != loaded.Source)
            question.Source = Source;
    }
}
