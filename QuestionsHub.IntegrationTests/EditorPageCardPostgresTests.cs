using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The package card and the forms of tours and blocks: what is typed is saved when the field loses focus, and shows at once
/// wherever else the page has it.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class EditorPageCardPostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private Task<Package> Saved(Package package) => Read(db => db.Packages.AsNoTracking().Include(p => p.Tours).ThenInclude(t => t.Blocks)
        .AsSplitQuery().SingleAsync(p => p.Id == package.Id));

    private readonly FailingSaves _saves = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.ConfigureDbContext<QuestionsHubDbContext>(options => options.AddInterceptors(_saves));
    }

    private sealed class FailingSaves : SaveChangesInterceptor
    {
        public bool Fail { get; set; }

        /// <summary>What happens while the next save is under way, which fails then.</summary>
        public Func<Task>? Meanwhile { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var (fail, meanwhile) = (Fail || Meanwhile != null, Meanwhile);
            Meanwhile = null;
            if (meanwhile != null)
                await meanwhile();
            return fail ? throw new InvalidOperationException("The test doesn't let this save through.") : result;
        }
    }

    private static string? Breadcrumb(EditorTab tab) => tab.Page.Find(".breadcrumb-item.active").TextContent;
    private static string? Value(EditorTab tab, string css) => tab.Page.Find(css).GetAttribute("value");
    private static string Text(EditorTab tab, string css) => tab.Page.Find(css).TextContent.Trim();
    private static string TourHeader(EditorTab tab, int tourId) => tab.Page.Find($"[data-tour-id='{tourId}'] .accordion-button > span").TextContent.Trim();

    [SkippableFact]
    public async Task TheCard_SavesWhatWasEdited_AndLeavesTheRest()
    {
        var (package, tab) = await Open("1[a1]", p => p.Description = "Опис");
        await using var _ = tab;
        await using (var other = await OpenTab(package))
            await other.Edit("#packageDescription", "Опис з іншої вкладки");

        await tab.Edit("#packageTitle", "  Нова назва ");
        tab.Status.Should().Be("Збережено");
        Value(tab, "#packageTitle").Should().Be("Нова назва", "the page shows it as it is saved");
        await tab.Edit("#packagePreamble", "Преамбула");
        await tab.Edit("#packagePlayedFrom", "2024-03-02");
        await tab.Edit("#packagePlayedTo", "2024-03-03");
        await tab.Edit("#packageAccessLevel", nameof(PackageAccessLevel.RegisteredOnly));

        var saved = await Saved(package);
        (saved.Title, saved.Description, saved.Preamble).Should().Be(("Нова назва", "Опис з іншої вкладки", "Преамбула"));
        (saved.PlayedFrom, saved.PlayedTo).Should().Be((new DateOnly(2024, 3, 2), new DateOnly(2024, 3, 3)));
        saved.AccessLevel.Should().Be(PackageAccessLevel.RegisteredOnly);

        await tab.Edit("#packagePlayedTo", "");
        (await Saved(package)).PlayedTo.Should().BeNull();
        Value(tab, "#packagePlayedTo").Should().BeNull();
    }

    [SkippableFact]
    public async Task TheTitle_ShowsInTheHeader_BeforeItIsSaved_AndStaysWhenTheStructureChanges()
    {
        var (package, tab) = await Open("1[a1]");
        await using var _ = tab;

        await tab.Page.Find("#packageTitle").ChangeAsync("Ще не збережено");
        Breadcrumb(tab).Should().Be("Ще не збережено");
        await tab.AddTour();

        await Expect(package, tab, "1[a1] 2[]", "Тур додано");
        (Value(tab, "#packageTitle"), Breadcrumb(tab)).Should().Be(("Ще не збережено", "Ще не збережено"));
        (await Saved(package)).Title.Should().Be("Структура");
        await tab.Page.Find("#packageTitle").BlurAsync(new FocusEventArgs());
        (await Saved(package)).Title.Should().Be("Ще не збережено");
    }

    /// <summary>A save that failed is made up for by the next one, of whatever field of the same form.</summary>
    [SkippableFact]
    public async Task AfterAFailedSave_TheNextFieldSavesBoth()
    {
        var (package, tab) = await Open("1[Б1(b1)]");
        await using var _ = tab;
        var (tour, block) = ($"#tour-{package.TourIds()["1"]}", $"[data-block-id='{package.BlockIds()["Б1"]}']");

        _saves.Fail = true;
        await tab.Edit("#packageTitle", "Назва");
        tab.Status.Should().Be("Помилка збереження");
        tab.Refusal.Should().BeNull("nothing is known to be gone: it may work the next time");
        await tab.Edit($"{tour} textarea", "Преамбула туру");
        await tab.Edit($"{block} input[type=text]", "Блок");
        await tab.Open(package.QuestionIds()["b1"]);
        await EditorTab.Edit(() => tab.QuestionField("Коментар"), "Коментар");
        (tab.Status, tab.DialogStatus).Should().Be(("Помилка збереження", "Помилка збереження"));

        _saves.Fail = false;
        await EditorTab.Edit(() => tab.QuestionField("Джерело"), "Джерело");
        tab.DialogStatus.Should().Be("Збережено");
        await tab.CloseDialog();
        await tab.Edit($"{block} textarea", "Преамбула блоку");
        await tab.Edit("#packageDescription", "Опис");
        tab.Status.Should().Be("Збережено");

        var saved = await Read(db => db.Packages.AsNoTracking().Include(p => p.Tours).ThenInclude(t => t.Blocks).ThenInclude(b => b.Questions)
            .AsSplitQuery().SingleAsync(p => p.Id == package.Id));
        (saved.Title, saved.Description).Should().Be(("Назва", "Опис"));
        saved.Tours[0].Preamble.Should().BeNull("its form wasn't touched again");
        (saved.Tours[0].Blocks[0].Name, saved.Tours[0].Blocks[0].Preamble).Should().Be(("Блок", "Преамбула блоку"));
        (saved.Tours[0].Blocks[0].Questions[0].Comment, saved.Tours[0].Blocks[0].Questions[0].Source).Should().Be(("Коментар", "Джерело"));
        await tab.Page.Find($"{tour} textarea").BlurAsync(new FocusEventArgs());
        (await Saved(package)).Tours[0].Preamble.Should().Be("Преамбула туру");
    }

    [SkippableFact]
    public async Task ThePackage_DeletedMeanwhile_KeepsTheTextOnThePage()
    {
        var (package, tab) = await Open("1[a1]");
        await using var _ = tab;
        await Read(db => db.Packages.Where(p => p.Id == package.Id).ExecuteDeleteAsync());

        await tab.Edit("#packageDescription", "довгий текст");

        tab.Status.Should().Be("Помилка збереження");
        tab.Refusal.Should().EndWith("Нічого не збережено: скопіюйте потрібний текст і оновіть сторінку.");
        Value(tab, "#packageDescription").Should().Be("довгий текст");
        await tab.Page.Find("[data-refusal] .btn-close").ClickAsync(new MouseEventArgs());
        tab.Refusal.Should().BeNull();
    }

    [SkippableFact]
    public async Task APackage_ThatIsNotThere()
    {
        await using var tab = await EditorTab.Open(Factory, packageId: int.MaxValue);

        Text(tab, ".alert-danger").Should().Be("Пакет не знайдено.");
        tab.Page.FindAll(".card, .breadcrumb").Should().BeEmpty();
    }

    /// <summary>The editors are in one of three places: the package, its tours or their blocks. The other places show them as text.</summary>
    [SkippableFact]
    public async Task Editors_ShowWhereTheyAreNotChosen()
    {
        var (tour, block, shared) = (NewAuthor("Тур"), NewAuthor("Блок"), NewAuthor("Спільний"));
        var (package, tab) = await Open("1[a1] 2[Б1(b1)]");
        await using var _ = tab;
        await Read(db =>
        {
            db.Authors.AddRange(tour, block, shared);
            return db.SaveChangesAsync();
        });
        var tours = package.TourIds();
        string Of(string number) => string.Join(' ', Text(tab, $"#tour-{tours[number]} .col-md-8").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        await tab.SetAuthors(0, tour); // Of the first tour: nobody is an editor of the package yet, and the open question has its own
        Text(tab, ".card-body .text-muted.small").Should().Contain(tour.FullName).And.EndWith("(визначаються з турів)");
        await tab.SetAuthors(1, block); // Of the block
        Of("2").Should().Be($"Редактори туру {block.FullName} (визначаються з блоків)");
        Text(tab, ".card-body .text-muted.small").Should().Contain($"{tour.FullName}, {block.FullName}");

        await tab.SetSharedEditors(true);
        await tab.SetPackageEditors(shared);
        Of("1").Should().Be($"Редактори туру {shared.FullName} (спільні для пакету)");
        Of("2").Should().Be(Of("1"));
        await tab.SetSharedEditors(false);
        Of("2").Should().Be($"Редактори туру {block.FullName} (визначаються з блоків)");
    }

    [SkippableFact]
    public async Task ABlock_ShowsItsNameInItsHeader()
    {
        var (package, tab) = await Open("1[Б1(a1) Б2(a2)]");
        await using var _ = tab;
        var block = $"[data-block-id='{package.BlockIds()["Б1"]}']";

        await tab.Page.Find($"{block} input[type=text]").ChangeAsync("Інша назва");
        Text(tab, $"{block} > .card-header .text-muted").Should().Be("— Інша назва");
        await tab.Edit($"{block} textarea", "Преамбула блоку");

        tab.Status.Should().Be("Збережено");
        var saved = (await Saved(package)).Tours[0].Blocks.Single(b => b.Id == package.BlockIds()["Б1"]);
        (saved.Name, saved.Preamble).Should().Be(("Інша назва", "Преамбула блоку"));

        // A closed block keeps only its header
        await tab.Page.Find($"{block} strong").ClickAsync(new MouseEventArgs());
        tab.Page.FindAll($"{block} .card-body").Should().BeEmpty();
        tab.Page.FindAll(".block-item .card-body").Should().ContainSingle();
    }

    [SkippableFact]
    public async Task Tours_AreOpenedAndClosed_AndANewOneIsOpen()
    {
        var (package, tab) = await Open("1[a1] 2[b1]");
        await using var _ = tab;
        var tours = package.TourIds();
        IEnumerable<string?> OpenTours() => tab.Page.FindAll(".accordion-collapse.show").Select(e => e.Id);
        Task Toggle(int id) => tab.Page.Find($"[data-tour-id='{id}'] .accordion-button").ClickAsync(new MouseEventArgs());

        OpenTours().Should().Equal($"tour-{tours["1"]}");
        await Toggle(tours["1"]);
        await Toggle(tours["2"]);
        OpenTours().Should().Equal($"tour-{tours["2"]}");
        tab.Page.Find($"[data-tour-id='{tours["1"]}'] .accordion-button").ClassList.Should().Contain("collapsed");

        await tab.AddTour();
        var added = await Read(db => db.Tours.Where(t => t.PackageId == package.Id).MaxAsync(t => t.Id));
        OpenTours().Should().Equal($"tour-{tours["2"]}", $"tour-{added}");
    }

    [SkippableFact]
    public async Task Themes_ShowTheirTitlesAndStages()
    {
        var author = NewAuthor("Тема");
        var (package, tab) = await Open("1[a1] 2[b1] 3[c1]", p => p.Type = PackageType.Shvager);
        await using var _ = tab;
        await Read(db =>
        {
            db.Authors.Add(author);
            return db.SaveChangesAsync();
        });
        var themes = package.TourIds();
        IEnumerable<string> Warnings() => tab.Page.FindAll("[data-stage-warning]").Select(w => w.TextContent.Trim());
        IEnumerable<string> Stages() => tab.Page.FindAll(".editor-stage").Select(s => s.TextContent);
        string Stage(string number) => $"#stage-{themes[number]}";

        await tab.Edit($"#tour-{themes["1"]} input", "Річки");
        TourHeader(tab, themes["1"]).Should().Be("Тема 1. Річки");
        tab.Status.Should().Be("Збережено");

        await tab.Page.Find(Stage("2")).ChangeAsync(" Етап  1 ");
        tab.Status.Should().Be("Збережено");
        Stages().Should().Equal("Етап 1");
        Warnings().Should().Equal("Тема 1 не належить до жодного етапу");
        await tab.Page.Find(Stage("1")).ChangeAsync("Етап 1");
        Warnings().Should().Equal("Кілька етапів мають назву «Етап 1» (починаються з тем 1, 2)");
        await tab.Page.Find(Stage("1")).ChangeAsync("");
        Stages().Should().Equal("Етап 1");
        (await Saved(package)).Tours.OrderBy(t => t.OrderIndex).Select(t => (t.Title, t.Stage)).Should()
            .Equal(("Річки", null), (null, "Етап 1"), (null, null));

        // The first author of a theme is the author of its questions, and the open question shows it
        await tab.SetAuthors(0, author);
        await tab.Open(package.QuestionIds()["a1"]);
        tab.QuestionAuthors.Should().Equal(author.Id);
    }

    [SkippableFact]
    public async Task AStage_OfAThemeThatIsGone_IsNotShown()
    {
        var (package, old) = await Open("1[a1] 2[b1]", p =>
        {
            p.Type = PackageType.Shvager;
            p.Tours[1].Stage = "Фінал";
        });
        await using var _ = old;
        await using (var other = await OpenTab(package))
            await other.DeleteTour(package.TourIds()["2"]);

        await old.Page.Find($"#stage-{package.TourIds()["2"]}").ChangeAsync("Півфінал");

        old.Status.Should().Be("Помилка збереження");
        old.Refusal.Should().StartWith("Цю тему вже видалено.");
        old.Page.FindAll(".editor-stage").Select(s => s.TextContent).Should().Equal("Фінал");
    }

    [SkippableFact]
    public async Task AStage_ThatIsntSaved_LeavesTheOneThatWasReadMeanwhile()
    {
        var (package, tab) = await Open("1[a1] 2[b1]", p =>
        {
            p.Type = PackageType.Shvager;
            p.Tours[1].Stage = "Фінал";
        });
        await using var _ = tab;
        var stage = $"#stage-{package.TourIds()["2"]}";
        _saves.Meanwhile = async () =>
        {
            await using (var other = await OpenTab(package))
                await other.Page.Find(stage).ChangeAsync("Суперфінал");
            await tab.AddTour(); // Reads the package again
        };

        await tab.Page.Find(stage).ChangeAsync("Півфінал");

        tab.Status.Should().Be("Помилка збереження");
        tab.Page.FindAll(".editor-stage").Select(s => s.TextContent).Should().Equal("Суперфінал");
    }
}
