using System.Data.Common;
using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>What the structural actions of the package editor do: the package they leave, what the page says and shows.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class EditorPageStructurePostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private const string Start = "0[w1] 1[a1 a2 a3] 2[Б1(b1 b2) Б2(b3) b4] 3[] П[s1]";

    [SkippableFact]
    public async Task Tours_AreDragged()
    {
        var (package, tab) = await Open(Start);
        await using var _ = tab;
        var tours = package.TourIds();

        await tab.MoveTour(tours["1"], after: tours["2"]);
        await Expect(package, tab, "0[w1] 1[Б1(b1 b2) Б2(b3) b4] 2[a1 a2 a3] 3[] П[s1]", "Порядок турів змінено");
        // The warmup stays first and the shootout last, wherever they are dropped
        await tab.MoveTour(tours["1"], after: null);
        await Expect(package, tab, Start, "Порядок турів змінено");
        await tab.MoveTour(tours["3"], after: tours["П"]);
        await Expect(package, tab, Start, "Порядок турів змінено");
    }

    /// <summary>sortable-interop.js finds a list by its id, and its attributes tell where a block or question was dropped.</summary>
    [SkippableFact]
    public async Task Lists_AreMadeSortable_AndSayWhereTheyAre()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1] 2[Б1(b1) b2]");
        await using var tab = await EditorTab.Open(Factory, package.Id);
        var (tour, tourWithBlocks, block) = (package.TourIds()["1"], package.TourIds()["2"], package.BlockIds()["Б1"]);
        string[] lists = ["Tours toursAccordion", $"Questions questions-tour-{tour}", $"Blocks blocks-tour-{tourWithBlocks}", $"Questions questions-block-{block}", $"Questions questions-orphan-{tourWithBlocks}"];
        (string?, string?, int Items) List(string id)
        {
            var list = tab.Page.Find(id);
            return (list.GetAttribute("data-tour-id"), list.GetAttribute("data-block-id"), list.Children.Length);
        }

        (await tab.MadeSortable(5)).Should().BeEquivalentTo(lists);
        tab.Page.FindAll($"#questions-block-{block}").Should().BeEmpty("the block is closed, so the script finds no list");
        await tab.OpenBlocks();
        (await tab.MadeSortable(1)).Should().Equal($"Questions questions-block-{block}");

        tab.Page.FindAll("#toursAccordion > .accordion-item").Select(t => t.GetAttribute("data-tour-id")).Should().Equal($"{tour}", $"{tourWithBlocks}");
        List($"#questions-tour-{tour}").Should().Be(($"{tour}", null, 1));
        List($"#blocks-tour-{tourWithBlocks}").Should().Be(($"{tourWithBlocks}", null, 1));
        List($"#questions-block-{block}").Should().Be(($"{tourWithBlocks}", $"{block}", 1));
        List($"#questions-orphan-{tourWithBlocks}").Should().Be(($"{tourWithBlocks}", "", 1));

        // The package was read again: there may be other lists
        await tab.MoveTour(tourWithBlocks, after: null);
        (await tab.MadeSortable(5)).Should().BeEquivalentTo(lists);
    }

    [SkippableFact]
    public async Task Tours_AreAdded()
    {
        var (package, tab) = await Open("1[a1] П[s1]");
        await using var _ = tab;

        await tab.AddTour();
        await Expect(package, tab, "1[a1] 2[] П[s1]", "Тур додано");
        await tab.AddWarmup();
        await Expect(package, tab, "0[] 1[a1] 2[] П[s1]", "Розминку додано");
        tab.Page.FindAll(".card-header button").Should().NotContain(b => b.TextContent.Contains("Додати розминку"));
        tab.Page.FindAll(".accordion-collapse.show").Should().HaveCount(3, "the first tour is open, and what was added too");
    }

    [SkippableFact]
    public async Task Tours_AreDeleted_AnEmptyOneWithoutAsking()
    {
        var (package, tab) = await Open(Start, p => p.Tours[3].Preamble = null);
        await using var _ = tab;
        var tours = package.TourIds();

        (await tab.DeleteTour(tours["3"])).Should().BeFalse();
        await Expect(package, tab, "0[w1] 1[a1 a2 a3] 2[Б1(b1 b2) Б2(b3) b4] П[s1]", "Тур видалено");
        (await tab.DeleteTour(tours["2"])).Should().BeTrue();
        await Expect(package, tab, "0[w1] 1[a1 a2 a3] П[s1]", "Тур видалено");
        tab.Dialog.Should().BeNull();
    }

    [SkippableFact]
    public async Task TourTypes_AreSet_AtMostOneOfEachSpecialType()
    {
        var (package, tab) = await Open(Start);
        await using var _ = tab;
        var tours = package.TourIds();

        await tab.SetTourType(tours["2"], TourType.Warmup);
        await Expect(package, tab, "0[Б1(b1 b2) Б2(b3) b4] 1[w1] 2[a1 a2 a3] 3[] П[s1]", "Тип туру змінено");
        await tab.SetTourType(tours["1"], TourType.Shootout);
        await Expect(package, tab, "0[Б1(b1 b2) Б2(b3) b4] 1[w1] 2[] 3[s1] П[a1 a2 a3]", "Тип туру змінено");
        await tab.SetTourType(tours["2"], TourType.Regular);
        await Expect(package, tab, "1[Б1(b1 b2) Б2(b3) b4] 2[w1] 3[] 4[s1] П[a1 a2 a3]", "Тип туру змінено");
    }

    [SkippableFact]
    public async Task Questions_AreDragged()
    {
        var (package, tab) = await Open(Start);
        await using var _ = tab;
        var (tours, blocks, questions) = (package.TourIds(), package.BlockIds(), package.QuestionIds());

        async Task Drag(string question, string tour, string? block, string? after, string layout)
        {
            await tab.MoveQuestion(questions[question], tours[tour], block == null ? null : blocks[block], after == null ? null : questions[after]);
            await Expect(package, tab, layout, "Порядок запитань оновлено");
        }

        await Drag("a1", "1", null, "a2", "0[w1] 1[a2 a1 a3] 2[Б1(b1 b2) Б2(b3) b4] 3[] П[s1]");
        await Drag("a3", "1", null, null, "0[w1] 1[a3 a2 a1] 2[Б1(b1 b2) Б2(b3) b4] 3[] П[s1]");
        await Drag("a3", "2", "Б1", "b1", "0[w1] 1[a2 a1] 2[Б1(b1 a3 b2) Б2(b3) b4] 3[] П[s1]");
        await Drag("b3", "2", "Б1", null, "0[w1] 1[a2 a1] 2[Б1(b3 b1 a3 b2) Б2() b4] 3[] П[s1]");
        await Drag("b4", "2", "Б2", null, "0[w1] 1[a2 a1] 2[Б1(b3 b1 a3 b2) Б2(b4)] 3[] П[s1]");
        await Drag("b1", "3", null, null, "0[w1] 1[a2 a1] 2[Б1(b3 a3 b2) Б2(b4)] 3[b1] П[s1]");
        await Drag("a1", "0", null, "w1", "0[w1 a1] 1[a2] 2[Б1(b3 a3 b2) Б2(b4)] 3[b1] П[s1]");
    }

    [SkippableFact]
    public async Task Questions_AreAdded_AndOpened()
    {
        var (package, tab) = await Open(Start);
        await using var _ = tab;

        await tab.AddQuestionToTour(package.TourIds()["1"]);
        await Expect(package, tab, "0[w1] 1[a1 a2 a3 new] 2[Б1(b1 b2) Б2(b3) b4] 3[] П[s1]", "Запитання додано");
        tab.Dialog.Should().Be("Запитання 4 (Тур 1)");
        await tab.CloseDialog();

        await tab.AddQuestionToBlock(package.BlockIds()["Б1"]);
        await Expect(package, tab, "0[w1] 1[a1 a2 a3 new] 2[Б1(b1 b2 new) Б2(b3) b4] 3[] П[s1]", "Запитання додано");
        tab.Dialog.Should().Be("Запитання 7 (Тур 2)");
    }

    /// <summary>The authors of a new question are the editors of the nearest level that has any, whichever button adds it.</summary>
    [SkippableTheory]
    [InlineData(false, "tour")]
    [InlineData(false, "tour block")]
    [InlineData(false, "")]
    [InlineData(false, "package")]
    [InlineData(true, "package")]
    [InlineData(true, "tour package")]
    [InlineData(true, "tour block package")]
    public async Task NewQuestions_GetAuthors(bool shared, string editors)
    {
        var (ofPackage, ofTour, ofBlock) = (NewAuthor("package"), NewAuthor("tour"), NewAuthor("block"));
        var (package, tab) = await Open("1[Б1(b1)] 2[a1]", p =>
        {
            p.SharedEditors = shared;
            p.PackageEditors = editors.Contains("package") ? [ofPackage] : [];
            foreach (var tour in p.Tours)
                tour.Editors = editors.Contains("tour") ? [ofTour] : [];
            p.Tours[0].Blocks[0].Editors = editors.Contains("block") ? [ofBlock] : [];
        });
        await using var _ = tab;
        int[] nearestOutsideBlocks = editors.Contains("tour") ? [ofTour.Id] : shared && editors.Contains("package") ? [ofPackage.Id] : [];
        int[] nearestInTheBlock = editors.Contains("block") ? [ofBlock.Id] : nearestOutsideBlocks;

        await tab.AddQuestionToTour(package.TourIds()["2"]);
        tab.QuestionAuthors.Should().Equal(nearestOutsideBlocks);
        await tab.CreateNext();
        tab.QuestionAuthors.Should().Equal(nearestOutsideBlocks);
        await tab.CloseDialog();

        await tab.AddQuestionToBlock(package.BlockIds()["Б1"]);
        tab.QuestionAuthors.Should().Equal(nearestInTheBlock);
        await tab.CloseDialog();
        (await PackageLayout.Of(Factory, package.Id)).Should().Be("1[Б1(b1 new)] 2[a1 new new]");
    }

    [SkippableFact]
    public async Task CreateNext_InABlock_TakesTheNearestEditors()
    {
        var editor = NewAuthor("tour");
        var (package, tab) = await Open("1[Б1(b1) Б2(b2)]", p => p.Tours[0].Editors = [editor]);
        await using var _ = tab;

        await tab.Open(package.QuestionIds()["b2"]);
        await tab.CreateNext();

        tab.Dialog.Should().Be("Запитання 3 (Тур 1)");
        tab.QuestionAuthors.Should().Equal(editor.Id);
        await Expect(package, tab, "1[Б1(b1) Б2(b2 new)]", "Запитання додано");
    }

    [SkippableFact]
    public async Task Questions_AreDeleted()
    {
        var (package, tab) = await Open(Start);
        await using var _ = tab;
        var questions = package.QuestionIds();

        await tab.DeleteQuestion(questions["a2"]);
        await Expect(package, tab, "0[w1] 1[a1 a3] 2[Б1(b1 b2) Б2(b3) b4] 3[] П[s1]", "Запитання видалено");
        await tab.DeleteQuestion(questions["b3"]);
        await Expect(package, tab, "0[w1] 1[a1 a3] 2[Б1(b1 b2) Б2() b4] 3[] П[s1]", "Запитання видалено");
        tab.Dialog.Should().BeNull();
    }

    [SkippableFact]
    public async Task Blocks_AreDragged()
    {
        var (package, tab) = await Open("1[А1(a1 a2) А2(a3) А3(a4)] 2[Б1(b1) Б2(b2) b3]");
        await using var _ = tab;
        var (tours, blocks) = (package.TourIds(), package.BlockIds());

        async Task Drag(string block, string tour, string? after, string layout, string status)
        {
            await tab.MoveBlock(blocks[block], tours[tour], after == null ? null : blocks[after]);
            await Expect(package, tab, layout, status);
        }

        await Drag("А1", "1", "А2", "1[А2(a3) А1(a1 a2) А3(a4)] 2[Б1(b1) Б2(b2) b3]", "Порядок блоків змінено");
        await Drag("А3", "1", null, "1[А3(a4) А2(a3) А1(a1 a2)] 2[Б1(b1) Б2(b2) b3]", "Порядок блоків змінено");
        await Drag("А2", "2", "Б1", "1[А3(a4) А1(a1 a2)] 2[Б1(b1) А2(a3) Б2(b2) b3]", "Блок переміщено");
        await Drag("Б2", "1", null, "1[Б2(b2) А3(a4) А1(a1 a2)] 2[Б1(b1) А2(a3) b3]", "Блок переміщено");
        await Drag("А3", "2", "А2", "1[Б2(b2) А1(a1 a2)] 2[Б1(b1) А2(a3) А3(a4) b3]", "Блок переміщено");
    }

    [SkippableFact]
    public async Task ATour_IsSplitIntoTwoBlocks()
    {
        var (package, tab) = await Open("1[a1 a2 a3] 2[]");
        await using var _ = tab;
        var tours = package.TourIds();

        await tab.Split(tours["1"]);
        await Expect(package, tab, "1[?(a1 a2) ?(a3)] 2[]", "Тур розділено на 2 блоки");
        tab.Page.FindAll(".block-item .card-body").Should().HaveCount(2, "the new blocks are open");
        await tab.Split(tours["2"]);
        await Expect(package, tab, "1[?(a1 a2) ?(a3)] 2[?() ?()]", "Тур розділено на 2 блоки");
    }

    [SkippableFact]
    public async Task Blocks_AreAdded_Last()
    {
        var (package, tab) = await Open("1[Б1(b1) Б2() b2]");
        await using var _ = tab;

        await tab.AddBlock(package.TourIds()["1"]);

        await Expect(package, tab, "1[Б1(b1) Б2() ?() b2]", null);
        tab.Page.FindAll(".block-item .card-body").Should().HaveCount(3, "the new block is open");
    }

    [SkippableFact]
    public async Task Blocks_AreDeleted_AndTheirQuestionsStay()
    {
        var (package, tab) = await Open("1[Б1(b1 b2) Б2() Б3(b3) b4]");
        await using var _ = tab;
        var blocks = package.BlockIds();

        (await tab.DeleteBlock(blocks["Б2"])).Should().BeFalse("it is empty");
        await Expect(package, tab, "1[Б1(b1 b2) Б3(b3) b4]", "Блок видалено");
        (await tab.DeleteBlock(blocks["Б1"])).Should().BeTrue();
        await Expect(package, tab, "1[Б3(b3) b1 b2 b4]", "Блок видалено");
        (await tab.DeleteBlock(blocks["Б3"])).Should().BeTrue();
        await Expect(package, tab, "1[b3 b1 b2 b4]", "Блок видалено");
    }

    [SkippableFact]
    public async Task Shvager_ThemesAndValues()
    {
        var (package, tab) = await Open("1[a1 a2] 2[b1] 3[c1]", p =>
        {
            p.Type = PackageType.Shvager;
            p.Tours[1].Stage = "Фінал";
        });
        await using var _ = tab;
        var (tours, questions) = (package.TourIds(), package.QuestionIds());

        await tab.AddTour();
        await Expect(package, tab, "1[a1 a2] 2[b1] 3[c1] 4[]", "Тему додано");
        await tab.AddQuestionToTour(tours["1"]);
        tab.Dialog.Should().StartWith("Запитання за 30 ");
        await tab.CloseDialog();
        await tab.MoveTour(tours["2"], after: null);
        await Expect(package, tab, "1[b1] 2[a1 a2 new] 3[c1] 4[]", "Порядок тем змінено");
        tab.Page.FindAll(".editor-stage").Select(s => s.TextContent).Should().Equal("Фінал");
        await tab.MoveQuestion(questions["a1"], tours["3"], null, questions["c1"]);
        await Expect(package, tab, "1[b1] 2[a2 new] 3[c1 a1] 4[]", "Порядок запитань оновлено");
        (await tab.DeleteTour(tours["3"])).Should().BeTrue();
        await Expect(package, tab, "1[b1] 2[a2 new] 3[]", "Тему видалено");
        tab.Page.FindAll("#packageNumberingMode, .accordion-body select").Should().BeEmpty();
    }

    /// <summary>The button is there until the page shows the change: a second click on it isn't another change, and no refusal.</summary>
    [SkippableTheory]
    [InlineData("warmup", "0[] 1[a1 a2] 2[] 3[Б1(b1) Б2()]", "Розминку додано")]
    [InlineData("tour", "1[a1 a2] 2[Б1(b1) Б2()]", "Тур видалено")]
    [InlineData("block", "1[a1 a2] 2[] 3[Б1(b1)]", "Блок видалено")]
    [InlineData("split", "1[?(a1) ?(a2)] 2[] 3[Б1(b1) Б2()]", "Тур розділено на 2 блоки")]
    public async Task ASecondClick_WhileTheFirstRuns_DoesNothing(string action, string expected, string status)
    {
        var (package, tab) = await Open("1[a1 a2] 2[] 3[Б1(b1) Б2()]");
        await using var _ = tab;
        var (tours, blocks) = (package.TourIds(), package.BlockIds());
        Task Click() => action switch
        {
            "warmup" => tab.AddWarmup(),
            "tour" => tab.DeleteTour(tours["2"]),
            "block" => tab.DeleteBlock(blocks["Б2"]),
            _ => tab.Split(tours["1"])
        };

        Task first, second;
        using (await PackageWriteLocks.Acquire(package.Id))
        {
            first = Click();
            second = Click();
            first.IsCompleted.Should().BeFalse("it waits for the package's lock");
        }
        await Task.WhenAll(first, second);

        await Expect(package, tab, expected, status);
        tab.Refusal.Should().BeNull();
    }

    [SkippableFact]
    public async Task ARefusal_Stays_WhenAnotherActionSucceedsMeanwhile()
    {
        var (package, tab) = await Open("1[a1] 2[]");
        await using var _ = tab;
        await using (var other = await OpenTab(package))
            await other.DeleteTour(package.TourIds()["2"]);

        Task refused, done;
        using (await PackageWriteLocks.Acquire(package.Id))
        {
            refused = tab.DeleteTour(package.TourIds()["2"]);
            done = tab.AddTour();
        }
        await Task.WhenAll(refused, done);

        (await PackageLayout.Of(Factory, package.Id)).Should().Be("1[a1] 2[]");
        tab.Refusal.Should().Be("Цей тур уже видалено.");
    }

    [SkippableFact]
    public async Task ADialog_ClosesBeforeTheDeletion_AndCantBeOpenedAgainMeanwhile()
    {
        var (package, tab) = await Open("1[a1 a2] 2[Б1(b1) b2]");
        await using var _ = tab;
        var (tours, questions) = (package.TourIds(), package.QuestionIds());

        async Task WhileDeleting(Func<Task> delete, string button, string status, string expected)
        {
            Task deletion;
            using (await PackageWriteLocks.Acquire(package.Id))
            {
                deletion = delete();
                await tab.Page.WaitForStateAsync(() => tab.Status == status);
                tab.Dialog.Should().BeNull();
                await tab.Page.Find(button).ClickAsync(new MouseEventArgs());
                tab.Dialog.Should().BeNull("it is being deleted already");
            }
            await deletion;
            (await PackageLayout.Of(Factory, package.Id)).Should().Be(expected);
            tab.Refusal.Should().BeNull();
        }

        await WhileDeleting(() => tab.DeleteTour(tours["2"]), $"#tour-{tours["2"]} .btn-outline-danger.w-100", "Видалення туру...", "1[a1 a2]");
        await WhileDeleting(() => tab.DeleteQuestion(questions["a1"]), $"[data-question-id='{questions["a1"]}'] .btn-danger", "Видалення запитання...", "1[a2]");
    }

    [SkippableFact]
    public async Task ADeletion_SaysWhatIsLost_AndCanBeCancelled()
    {
        const string start = "1[a1 a2] 2[] 3[Б1(b1) Б2()]";
        var (package, tab) = await Open(start, p =>
        {
            p.Tours[1].Preamble = "Преамбула";
            p.Tours[2].Blocks[1].Preamble = "Преамбула";
        });
        await using var _ = tab;
        var (tours, blocks) = (package.TourIds(), package.BlockIds());

        async Task Asks(string css, string title, string body)
        {
            foreach (var cancel in new[] { ".modal-footer .btn-secondary", ".modal-header .btn-close" })
            {
                await tab.Page.Find(css).ClickAsync(new MouseEventArgs());
                (tab.Dialog, tab.DialogBody).Should().Be((title, body));
                await tab.Page.Find(cancel).ClickAsync(new MouseEventArgs());
                tab.Dialog.Should().BeNull();
            }
        }

        const string deleteTour = ".btn-outline-danger.w-100";
        await Asks($"#tour-{tours["1"]} {deleteTour}", "Видалити тур", "Ви впевнені, що хочете видалити Тур 1? Всі 2 запитань туру будуть видалені.");
        await Asks($"#tour-{tours["2"]} {deleteTour}", "Видалити тур", "Ви впевнені, що хочете видалити Тур 2? Преамбула туру буде видалена.");
        await Asks($"[data-block-id='{blocks["Б1"]}'] > .card-header button", "Видалити блок", "Ви впевнені, що хочете видалити Б1? 1 запитань блоку залишаться у турі.");
        await Asks($"[data-block-id='{blocks["Б2"]}'] > .card-header button", "Видалити блок", "Ви впевнені, що хочете видалити Б2? Блок не містить запитань.");
        await Asks($"[data-question-id='{package.QuestionIds()["a2"]}'] .btn-danger", "Видалити запитання", "Ви впевнені, що хочете видалити Запитання 2?");
        await Expect(package, tab, start, status: null);
    }

    [SkippableFact]
    public async Task WhenThePackageCantBeReadAgain_ThePageSaysSo()
    {
        var (package, tab) = await Open("1[a1]");
        await using var _ = tab;

        _reads.FailAfterTheNextCommit = true;
        await tab.AddTour();
        _reads.Fail = false;

        await Expect(package, tab, "1[a1] 2[]", "Тур додано");
        tab.Refusal.Should().Be("Не вдалося прочитати пакет знову. Оновіть сторінку.");
        await tab.AddTour();
        await Expect(package, tab, "1[a1] 2[] 3[]", "Тур додано");
        tab.Refusal.Should().BeNull();
    }

    private readonly FailingReads _reads = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.ConfigureDbContext<QuestionsHubDbContext>(options => options.AddInterceptors(_reads, _reads.Commits));
    }

    /// <summary>Lets a change be saved, and then fails every query.</summary>
    private sealed class FailingReads : DbCommandInterceptor
    {
        public bool FailAfterTheNextCommit;
        public bool Fail;
        public IInterceptor Commits { get; }

        public FailingReads() => Commits = new AfterCommit(this);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            Fail ? throw new InvalidOperationException("The database can't be read.") : ValueTask.FromResult(result);

        private sealed class AfterCommit(FailingReads reads) : DbTransactionInterceptor
        {
            public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
            {
                if (reads.FailAfterTheNextCommit)
                    (reads.FailAfterTheNextCommit, reads.Fail) = (false, true);
                return Task.CompletedTask;
            }
        }
    }
}
