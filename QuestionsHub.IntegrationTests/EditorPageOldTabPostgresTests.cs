using Bunit;
using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// Actions in a tab that was opened before another one changed the same place. What the user sees themselves do happens to the
/// package as it is now, or the tab says why not; either way it then shows the package as it is.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class EditorPageOldTabPostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    /// <summary>The package has this structure, the old tab refused with this message (its beginning), and shows what the database has.</summary>
    private async Task Refused(Package package, EditorTab old, string layout, string message)
    {
        await Expect(package, old, layout, status: null);
        old.Refusal.Should().StartWith(message);
        await Shows(package, old);
    }

    private async Task Done(Package package, EditorTab old, string layout, string? status)
    {
        await Expect(package, old, layout, status);
        old.Refusal.Should().BeNull();
        await Shows(package, old);
    }

    /// <summary>The tab shows the same tours, blocks and questions, in the same order, as one opened now.</summary>
    private async Task Shows(Package package, EditorTab old)
    {
        await using var fresh = await OpenTab(package);
        await old.OpenBlocks();
        old.Items.Should().Equal(fresh.Items);
    }

    [SkippableFact]
    public async Task Tours()
    {
        const string start = "1[a1] 2[b1] 3[c1] 4[d1]";
        var (package, old) = await Open(start);
        await using var _ = old;
        await using var other = await OpenTab(package);
        var tours = package.TourIds();

        await other.MoveTour(tours["4"], after: null);
        await old.MoveTour(tours["1"], after: tours["2"]);
        await Done(package, old, "1[d1] 2[b1] 3[a1] 4[c1]", "Порядок турів змінено");

        await other.DeleteTour(tours["2"]);
        await old.MoveTour(tours["1"], after: tours["2"]);
        await Refused(package, old, "1[d1] 2[a1] 3[c1]", "Тур, після якого ви поставили цей, уже видалено");
        // The next action works on what the tab shows now, and the message goes away
        await old.MoveTour(tours["1"], after: null);
        await Done(package, old, "1[a1] 2[d1] 3[c1]", "Порядок турів змінено");
    }

    [SkippableFact]
    public async Task ATourThatIsGone()
    {
        var (package, old) = await Open("1[a1] 2[b1] 3[c1]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var tours = package.TourIds();

        await other.DeleteTour(tours["1"]);
        await old.DeleteTour(tours["1"]);
        await Refused(package, old, "1[b1] 2[c1]", "Цей тур уже видалено");
        old.Dialog.Should().BeNull();

        await other.DeleteTour(tours["2"]);
        await old.SetTourType(tours["2"], TourType.Warmup);
        await Refused(package, old, "1[c1]", "Цей тур уже видалено");
    }

    [SkippableFact]
    public async Task ASecondWarmup()
    {
        var (package, old) = await Open("1[a1] 2[b1]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var tours = package.TourIds();

        await other.AddWarmup();
        await old.AddWarmup();
        await Refused(package, old, "0[] 1[a1] 2[b1]", "У пакеті вже є розминка");
        old.Page.FindAll(".card-header button").Should().NotContain(b => b.TextContent.Contains("Додати розминку"));

        // Choosing the type means this tour, so the other one becomes a regular tour
        await old.SetTourType(tours["2"], TourType.Warmup);
        await Done(package, old, "0[b1] 1[] 2[a1]", "Тип туру змінено");
        old.TourTypes.Should().Equal("Warmup", "Regular", "Regular");
    }

    [SkippableFact]
    public async Task ATourThatIsNoLongerEmpty_IsNotDeleted()
    {
        var (package, old) = await Open("1[a1] 2[]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var tours = package.TourIds();

        await other.AddQuestionToTour(tours["2"]);
        (await old.DeleteTour(tours["2"])).Should().BeFalse("the tab shows an empty tour");
        await Refused(package, old, "1[a1] 2[new]", "У турі є запитання, яких на цій сторінці ще не було");

        // Now the tab shows the question, and asks
        (await old.DeleteTour(tours["2"])).Should().BeTrue();
        await Done(package, old, "1[a1]", "Тур видалено");
    }

    [SkippableFact]
    public async Task Questions_Dragged()
    {
        var (package, old) = await Open("1[a1 a2 a3] 2[Б1(b1) Б2(b2)] 3[]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var (tours, blocks, questions) = (package.TourIds(), package.BlockIds(), package.QuestionIds());
        const string done = "Порядок запитань оновлено";

        // A question the old tab doesn't show stays where it is
        await other.AddQuestionToTour(tours["1"]);
        await other.CloseDialog();
        await old.MoveQuestion(questions["a1"], tours["1"], null, after: questions["a3"]);
        await Done(package, old, "1[a2 a3 a1 new] 2[Б1(b1) Б2(b2)] 3[]", done);

        // The question was moved elsewhere, and the block to another tour
        await other.MoveQuestion(questions["a2"], tours["3"], null, after: null);
        await other.MoveBlock(blocks["Б1"], tours["3"], after: null);
        await old.MoveQuestion(questions["a2"], tours["2"], blocks["Б1"], after: questions["b1"]);
        await Done(package, old, "1[a3 a1 new] 2[Б2(b2)] 3[Б1(b1 a2)]", done);

        await other.DeleteQuestion(questions["a3"]);
        await old.MoveQuestion(questions["b2"], tours["1"], null, after: questions["a3"]);
        await Refused(package, old, "1[a1 new] 2[Б2(b2)] 3[Б1(b1 a2)]", "Запитання, після якого ви поставили це, вже видалено або переміщено");

        await other.Split(tours["1"]);
        await old.MoveQuestion(questions["b2"], tours["1"], null, after: null);
        await Refused(package, old, "1[?(a1) ?(new)] 2[Б2(b2)] 3[Б1(b1 a2)]", "Тур уже поділено на блоки");
    }

    [SkippableFact]
    public async Task Questions_Added()
    {
        var (package, old) = await Open("1[a1] 2[Б1(b1) Б2(b2)]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var (tours, blocks) = (package.TourIds(), package.BlockIds());

        await other.AddQuestionToTour(tours["1"]);
        await old.AddQuestionToTour(tours["1"]);
        await Done(package, old, "1[a1 new new] 2[Б1(b1) Б2(b2)]", "Запитання додано");
        old.Dialog.Should().Be("Запитання 3 (Тур 1)");
        await old.CloseDialog();

        // The block goes on being the place, wherever it is
        await other.CloseDialog();
        await other.MoveBlock(blocks["Б1"], tours["1"], after: null);
        await old.AddQuestionToBlock(blocks["Б1"]);
        await Done(package, old, "1[Б1(b1 new) a1 new new] 2[Б2(b2)]", "Запитання додано");
        old.Dialog.Should().Be("Запитання 2 (Тур 1)");
        await old.CloseDialog();

        await other.DeleteBlock(blocks["Б2"]);
        await old.AddQuestionToBlock(blocks["Б2"]);
        await Refused(package, old, "1[Б1(b1 new) a1 new new] 2[b2]", "Цей блок уже видалено");
        old.Dialog.Should().BeNull();
    }

    [SkippableFact]
    public async Task AQuestionThatIsGone()
    {
        var (package, old) = await Open("1[a1 a2 a3]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var questions = package.QuestionIds();

        await other.DeleteQuestion(questions["a1"]);
        await old.DeleteQuestion(questions["a1"]);
        await Refused(package, old, "1[a2 a3]", "Це запитання вже видалено");
        old.Dialog.Should().BeNull();
    }

    /// <summary>
    /// «Створити наступне» makes the page read the package again. The text of the open question that couldn't be saved stays in
    /// the dialog, to be copied.
    /// </summary>
    [SkippableFact]
    public async Task CreateNext_FromAQuestionThatIsGone_KeepsItsText()
    {
        var (package, old) = await Open("1[a1 a2]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var questions = package.QuestionIds();

        await old.Open(questions["a2"]);
        await other.DeleteQuestion(questions["a2"]);
        await old.QuestionText.ChangeAsync("довгий текст");
        await old.CreateNext();

        (await PackageLayout.Of(Factory, package.Id)).Should().Be("1[a1]");
        old.Dialog.Should().Be("Запитання 2 (Тур 1)");
        old.QuestionText.GetAttribute("value").Should().Be("довгий текст");
        old.DialogStatus.Should().Be("Помилка збереження");
        old.Refusal.Should().StartWith("Це запитання вже видалено");
    }

    /// <summary>A question is moved while it is open here: the dialog goes on with it, and saves it.</summary>
    [SkippableFact]
    public async Task CreateNext_WhenTheOpenQuestionWasMoved()
    {
        var (package, old) = await Open("1[Б1(b1) Б2(b2)]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var (tours, blocks, questions) = (package.TourIds(), package.BlockIds(), package.QuestionIds());

        await old.Open(questions["b2"]);
        await other.MoveQuestion(questions["b2"], tours["1"], blocks["Б1"], after: null);
        await other.DeleteBlock(blocks["Б2"]);
        await old.CreateNext();

        await Refused(package, old, "1[Б1(b2 b1)]", "Цей блок уже видалено");
        old.Dialog.Should().Be("Запитання 1 (Тур 1)");
        await old.QuestionText.ChangeAsync("виправлено");
        await old.QuestionText.BlurAsync(new Microsoft.AspNetCore.Components.Web.FocusEventArgs());
        (await PackageLayout.Of(Factory, package.Id)).Should().Be("1[Б1(виправлено b1)]");
    }

    [SkippableFact]
    public async Task Blocks()
    {
        var (package, old) = await Open("1[А1(a1) А2(a2)] 2[Б1(b1) Б2(b2)]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var (tours, blocks) = (package.TourIds(), package.BlockIds());

        await other.AddQuestionToBlock(blocks["А1"]);
        await other.CloseDialog();
        await other.AddBlock(tours["2"]);
        await old.MoveBlock(blocks["А1"], tours["2"], after: blocks["Б2"]);
        await Done(package, old, "1[А2(a2)] 2[Б1(b1) Б2(b2) А1(a1 new) ?()]", "Блок переміщено");

        await other.MoveBlock(blocks["Б1"], tours["1"], after: blocks["А2"]);
        await old.MoveBlock(blocks["Б2"], tours["2"], after: blocks["А1"]);
        await Done(package, old, "1[А2(a2) Б1(b1)] 2[А1(a1 new) Б2(b2) ?()]", "Порядок блоків змінено");

        await other.DeleteBlock(blocks["Б2"]);
        await old.MoveBlock(blocks["А2"], tours["2"], after: blocks["Б2"]);
        await Refused(package, old, "1[А2(a2) Б1(b1)] 2[А1(a1 new) ?() b2]", "Блок, після якого ви поставили цей, уже видалено або переміщено");

        await other.DeleteBlock(blocks["А2"]);
        await old.DeleteBlock(blocks["А2"]);
        await Refused(package, old, "1[Б1(b1) a2] 2[А1(a1 new) ?() b2]", "Цей блок уже видалено");
        old.Dialog.Should().BeNull();
    }

    [SkippableFact]
    public async Task ATourThatWasSplit()
    {
        var (package, old) = await Open("1[a1 a2 a3]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var tour = package.TourIds()["1"];

        await other.Split(tour);
        await old.Split(tour);
        await Refused(package, old, "1[?(a1 a2) ?(a3)]", "Тур уже поділено на блоки");
        await old.AddBlock(tour);
        await Done(package, old, "1[?(a1 a2) ?(a3) ?()]", status: null);
    }
}
