using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>
/// The forms of the editor page (<see cref="TourForm"/>, <see cref="BlockForm"/>, <see cref="QuestionForm"/>) and what the page
/// remembers of them. The saves themselves are tested on PostgreSQL (<c>EditorFormSavesPostgresTests</c>).
/// </summary>
public class EditorFormsTests
{
    private static Author Author(int id) => new() { Id = id, FirstName = "Автор", LastName = $"{id}" };

    private static Question Loaded() => new()
    {
        Id = 1, OrderIndex = 4, TourId = 5, BlockId = 6, Number = "1", Text = "текст", Answer = "відповідь", HostInstructions = "вказівка",
        HandoutText = "роздатка", AcceptedAnswers = "залік", RejectedAnswers = "незалік", AnswerForm = "форма", Comment = "коментар",
        Source = "джерело", Authors = [Author(2), Author(1)]
    };

    /// <summary>The same question after every field was changed elsewhere.</summary>
    private static Question ChangedElsewhere() => new()
    {
        Id = 1, OrderIndex = 0, TourId = 7, BlockId = null, Number = "9", Text = "Т", Answer = "В", HostInstructions = "І", HandoutText = "Р",
        AcceptedAnswers = "З", RejectedAnswers = "Н", AnswerForm = "Ф", Comment = "К", Source = "Д", Authors = [Author(3)]
    };

    public static TheoryData<Func<QuestionForm, QuestionForm>> QuestionEdits() => new()
    {
        form => form,
        form => form with { Number = "2а" },
        form => form with { Text = "новий" },
        form => form with { Answer = "нова" },
        form => form with { HostInstructions = "нова" },
        form => form with { HandoutText = "нова" },
        form => form with { AcceptedAnswers = "новий" },
        form => form with { RejectedAnswers = "новий" },
        form => form with { AnswerForm = "нова" },
        form => form with { Comment = null },
        form => form with { Source = "" }
    };

    [Theory]
    [MemberData(nameof(QuestionEdits), DisableDiscoveryEnumeration = true)]
    public void Question_OnlyTheEditedFieldIsCopied(Func<QuestionForm, QuestionForm> edit)
    {
        var loaded = QuestionForm.Of(Loaded());
        var stored = ChangedElsewhere();

        edit(loaded).CopyEdits(loaded, stored);

        // The same edit of what is stored now: everything else is as it was left elsewhere
        QuestionForm.Of(stored).Should().BeEquivalentTo(edit(QuestionForm.Of(ChangedElsewhere())));
        (stored.OrderIndex, stored.TourId, stored.BlockId).Should().Be((0, 7, null));
    }

    [Fact]
    public void TourAndBlock_OnlyTheEditedFieldIsCopied()
    {
        var tour = new Tour { Number = "1", OrderIndex = 0, Title = "Річки", Preamble = "Стара" };
        var loadedTour = TourForm.Of(tour);
        var storedTour = new Tour { Number = "3", OrderIndex = 2, Type = TourType.Shootout, Title = "Моря", Preamble = "Інша", Comment = "Коментар" };

        (loadedTour with { Preamble = null }).CopyEdits(loadedTour, storedTour);
        storedTour.Should().BeEquivalentTo(new Tour
        {
            Number = "3", OrderIndex = 2, Type = TourType.Shootout, Title = "Моря", Preamble = null, Comment = "Коментар"
        });
        (loadedTour with { Title = "Озера" }).CopyEdits(loadedTour, storedTour);
        storedTour.Title.Should().Be("Озера");

        var loadedBlock = BlockForm.Of(new Block { OrderIndex = 0, Name = "А", Preamble = "Стара" });
        var storedBlock = new Block { OrderIndex = 1, TourId = 8, Name = "Б", Preamble = "Інша" };

        (loadedBlock with { Name = "В" }).CopyEdits(loadedBlock, storedBlock);
        storedBlock.Should().BeEquivalentTo(new Block { OrderIndex = 1, TourId = 8, Name = "В", Preamble = "Інша" });
        (loadedBlock with { Preamble = "Нова" }).CopyEdits(loadedBlock, storedBlock);
        storedBlock.Preamble.Should().Be("Нова");
    }

    [Fact]
    public void SpacesApostrophesAndTheOrderOfAuthors_AreNotEdits()
    {
        var question = Loaded();
        question.Text = "п’ять – шість\u00A0";
        question.Source = "https://example.com/п’ять";
        var loaded = QuestionForm.Of(question);

        question.Number = " 1 ";
        question.Text = "п'ять - шість";
        question.Comment = "коментар" + Environment.NewLine;
        question.Authors.Reverse();

        QuestionForm.Of(question).Should().BeEquivalentTo(loaded, options => options.WithStrictOrdering());
        loaded.Text.Should().Be("пʼять - шість");
        loaded.Source.Should().Be("https://example.com/п’ять", "an apostrophe in a URL is intentional");
    }

    [Fact]
    public void LoadedForms_KeepWhatWasLoaded_WhileTheObjectIsEdited()
    {
        var question = Loaded();
        var block = new Block { Id = 1, Name = "А" };
        var tour = new Tour { Id = 1, Number = "1", Preamble = "Стара", Blocks = [block], Questions = [question] };
        var forms = new LoadedForms();
        forms.Load(new Package { Title = "Пакет", Tours = [tour] });

        (tour.Preamble, block.Name, question.Text) = ("Нова", "Б", "новий");

        (forms.Of(tour).Preamble, forms.Of(block).Name, forms.Of(question).Text).Should().Be(("Стара", "А", "текст"));

        forms.Set(question, QuestionForm.Of(question));
        forms.Of(question).Text.Should().Be("новий");
    }

    [Fact]
    public void LoadedForms_AnOldObjectIsComparedWithItsOwnForm_AfterThePackageIsReadAgain()
    {
        var (old, readAgain) = (Loaded(), ChangedElsewhere());
        var forms = new LoadedForms();
        forms.Load(new Package { Title = "Пакет", Tours = [new Tour { Number = "1", Questions = [old] }] });
        forms.Load(new Package { Title = "Пакет", Tours = [new Tour { Number = "1", Questions = [readAgain] }] });

        old.Id.Should().Be(readAgain.Id);
        forms.Of(old).Text.Should().Be("текст");
        forms.Of(readAgain).Text.Should().Be("Т");
    }

    [Fact]
    public void LoadedForms_FilledAuthorsAreSaved_AndOtherEditsStayUnsaved()
    {
        var question = Loaded();
        question.Authors.Clear();
        var forms = new LoadedForms();
        forms.Load(new Package { Title = "Пакет", Tours = [new Tour { Number = "1", Questions = [question] }] });

        question.Answer = "ще не збережена";
        question.Authors.AddRange([Author(5), Author(4)]);
        forms.SetAuthors(question);

        forms.Of(question).AuthorIds.Should().Equal(4, 5);
        forms.Of(question).Answer.Should().Be("відповідь");
    }

    [Fact]
    public void LoadedForms_AnUnknownObject_IsAnError_NotALostEdit()
    {
        var find = () => new LoadedForms().Of(new Tour { Number = "1" });

        find.Should().Throw<InvalidOperationException>();
    }
}
