using System.Net;
using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The editor of a package with tournament results: the structure can't be changed, and the page says so before the user tries.
/// Everything else stays editable.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class EditorPageResultsPostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private const string Start = "1[a1 a2] 2[Б1(b1) b2]";
    private const string Tournament = "https://rating.chgk.info/tournament/77";

    private readonly RatingStub _rating = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddHttpClient(PackageResultsServiceExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _rating);
    }

    /// <summary>Stands in for the rating site: one tournament with one team that has a mask of the four questions.</summary>
    private sealed class RatingStub : HttpMessageHandler
    {
        /// <summary>The body of the tournament; its results come after <see cref="Answer"/>.</summary>
        public string Info { get; set; } = """{ "name": "Кубок", "dateStart": "2024-03-01T22:00:00+00:00", "dateEnd": "2024-03-02T22:00:00+00:00", "questionQty": { "1": 2, "2": 2 } }""";
        public Task Answer { get; set; } = Task.CompletedTask;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Answer;
            var results = request.RequestUri!.AbsolutePath.EndsWith("/results", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(results ? """[{ "team": { "id": 1, "name": "Команда" }, "mask": "1010", "questionsTotal": 2, "position": 1 }]""" : Info)
            };
        }
    }

    private static readonly string[] AllControls =
    [
        "Додати розминку", "Додати тур",
        "tour-drag-handle", "type", "Видалити", "☰ Розділити на 2 блоки", "question-drag-handle", "×", "question-drag-handle", "×", "Додати запитання",
        "tour-drag-handle", "type", "Видалити", "+ Додати блок", "block-drag-handle", "×", "question-drag-handle", "×", "+ Додати запитання",
        "question-drag-handle", "×", "Додати тур"
    ];

    /// <summary>Nothing that changes the structure can be used, and the page says what to do.</summary>
    private static void Locked(EditorTab tab)
    {
        tab.StructureControls.Should().BeEmpty();
        tab.StructureNote.Should().StartWith("До пакета додано результати турнірів").And.Contain("спершу видаліть усі джерела в розділі «Результати»");
    }

    private static void Unlocked(EditorTab tab)
    {
        tab.StructureControls.Should().Equal(AllControls);
        tab.StructureNote.Should().BeNull();
    }

    [SkippableFact]
    public async Task TheStructure_IsLocked_WhileThePackageHasResults()
    {
        var (package, tab) = await Open(Start);
        await using var _ = tab;
        Unlocked(tab);

        await tab.AttachResults();
        Locked(tab);
        await using (var fresh = await OpenTab(package))
            Locked(fresh);

        await tab.DeleteResults();
        Unlocked(tab);
        await tab.AddTour();
        await Expect(package, tab, Start + " 3[]", "Тур додано");
    }

    [SkippableFact]
    public async Task TheThemesOfAShvagerPackage_AreLockedToo()
    {
        var (_, tab) = await Open("1[a1] 2[b1]", p => p.Type = PackageType.Shvager);
        await using var _ = tab;
        tab.StructureControls.Should().NotBeEmpty();

        await tab.AttachResults();

        Locked(tab);
        tab.StructureNote.Should().Contain("переміщувати теми та запитання").And.NotContain("блоки");
    }

    [SkippableFact]
    public async Task EverythingElse_StaysEditable()
    {
        var (package, tab) = await Open(Start);
        await using var _ = tab;
        await tab.AttachResults();
        var (tours, questions) = (package.TourIds(), package.QuestionIds());

        await tab.SetNumberingMode(QuestionNumberingMode.PerTour);
        await Expect(package, tab, Start, "Режим нумерації змінено");
        await tab.Page.Find($"#tour-{tours["1"]} textarea").ChangeAsync("Преамбула");
        await tab.Page.Find($"#tour-{tours["1"]} textarea").BlurAsync(new FocusEventArgs());
        tab.Status.Should().Be("Збережено");

        // The last question of its tour: only from here a next one can be created
        await tab.Open(questions["b2"]);
        tab.Page.FindAll(".modal-header button").Single(b => b.TextContent.Trim() == "Створити наступне").HasAttribute("disabled").Should().BeTrue();
        await tab.QuestionText.ChangeAsync("нове");
        await tab.QuestionText.BlurAsync(new FocusEventArgs());
        await Expect(package, tab, "1[a1 a2] 2[Б1(b1) нове]", "Збережено");
        tab.Refusal.Should().BeNull();
    }

    [SkippableFact]
    public async Task Results_AreLoaded_AndFillThePlayDatesOfTheCard()
    {
        var (package, tab) = await Open(Start);
        await using var _ = tab;
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _rating.Answer = answer.Task;
        string? Date(string css) => tab.Page.Find(css).GetAttribute("value");
        await tab.Page.Find("#packageTitle").ChangeAsync("Ще не збережено");

        var loading = tab.AttachResults(Tournament);
        await tab.Page.WaitForStateAsync(() => tab.Sources.SequenceEqual(["Завантаження результатів..."]));
        tab.Page.Find("button[title='Завантажити результати']").HasAttribute("disabled").Should().BeTrue();
        tab.Page.Find("input[type=url]").HasAttribute("disabled").Should().BeTrue();
        Locked(tab);
        (Date("#packagePlayedFrom"), Date("#packagePlayedTo")).Should().Be((null, null));
        answer.SetResult();
        await loading;

        tab.Sources.Should().ContainSingle().Which.Should().StartWith("Завантажено: 1 команд, зі статистикою запитань (");
        tab.SourcesError.Should().BeNull();
        (Date("#packagePlayedFrom"), Date("#packagePlayedTo")).Should().Be(("2024-03-02", "2024-03-03"));
        tab.Page.Find("button[title='Оновити результати']").HasAttribute("disabled").Should().BeFalse();
        Date("input[type=url]").Should().BeNullOrEmpty();
        // The dates are the saved ones, so only the title is left to save
        await tab.Page.Find("#packageTitle").BlurAsync(new FocusEventArgs());
        var saved = await Read(db => db.Packages.AsNoTracking().SingleAsync(p => p.Id == package.Id));
        (saved.Title, saved.PlayedFrom).Should().Be(("Ще не збережено", new DateOnly(2024, 3, 2)));
    }

    [SkippableFact]
    public async Task Results_ThatCantBeLoaded_SayWhy_AndAreLoadedLater()
    {
        var (_, tab) = await Open(Start);
        await using var _ = tab;
        var info = _rating.Info;
        _rating.Info = "[]";

        await tab.AttachResults(Tournament);
        tab.Sources.Should().Equal("rating.chgk.info повернув несподівані дані — спробуйте пізніше.");
        tab.Page.Find("details pre").TextContent.Should().Contain(nameof(InvalidOperationException));

        _rating.Info = info;
        await tab.Page.Find("button[title='Завантажити результати']").ClickAsync(new MouseEventArgs());
        tab.Sources.Should().ContainSingle().Which.Should().StartWith("Завантажено: 1 команд");
        tab.Page.FindAll("details pre").Should().BeEmpty();
    }

    [SkippableFact]
    public async Task ALink_ThatCantBeAttached()
    {
        var (_, tab) = await Open(Start);
        await using var _ = tab;

        await tab.AttachResults(" ");
        tab.SourcesError.Should().Be("Вкажіть посилання на результати.");
        await tab.AttachResults("не посилання");
        tab.SourcesError.Should().StartWith("Некоректне посилання");
        tab.Page.Find("input[type=url]").GetAttribute("value").Should().Be("не посилання", "it can be corrected");
        Unlocked(tab);

        // Enter does what the button does
        await tab.Page.Find("input[type=url]").ChangeAsync("https://example.com/results");
        await tab.Page.Find("input[type=url]").KeyDownAsync(new KeyboardEventArgs { Key = "a" });
        tab.Sources.Should().BeEmpty();
        await tab.Page.Find("input[type=url]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        tab.Sources.Should().Equal("Зовнішнє посилання — не завантажується автоматично.");
        tab.SourcesError.Should().BeNull();
        tab.Page.FindAll("button[title='Оновити результати'], button[title='Завантажити результати']").Should().BeEmpty();
    }

    [SkippableFact]
    public async Task DeletingResults_SaysWhatIsLost_AndCanBeCancelled()
    {
        var (_, tab) = await Open(Start);
        await using var _ = tab;
        await tab.AttachResults(Tournament);

        await tab.Page.Find("button[title='Видалити джерело']").ClickAsync(new MouseEventArgs());
        tab.Dialog.Should().Be("Видалити джерело результатів");
        tab.DialogBody.Should().Be($"Ви впевнені, що хочете видалити джерело Рейтинг МАК ({Tournament})? "
            + "Завантажені результати (1 команд) і відповідна статистика запитань будуть видалені.");
        await tab.Click(".modal-footer button", text => text == "Скасувати");
        tab.Dialog.Should().BeNull();
        Locked(tab);

        await tab.DeleteResults();
        tab.Dialog.Should().BeNull();
        tab.Sources.Should().BeEmpty();
        Unlocked(tab);
    }

    /// <summary>A tab that was opened before the results were attached: the refusal, then the package as it is, locked.</summary>
    [SkippableTheory]
    [InlineData("tour type")]
    [InlineData("drag")]
    [InlineData("delete")]
    [InlineData("create next")]
    public async Task AnOldTab_LearnsOfTheResults_WhenItTries(string action)
    {
        var (package, old) = await Open(Start);
        await using var _ = old;
        await using var other = await OpenTab(package);
        var (tours, questions) = (package.TourIds(), package.QuestionIds());
        if (action == "create next")
            await old.Open(questions["b2"]);

        await other.AttachResults();
        Unlocked(old);
        await (action switch
        {
            "tour type" => old.SetTourType(tours["2"], TourType.Warmup),
            "drag" => old.MoveQuestion(questions["a1"], tours["1"], null, after: questions["a2"]),
            "delete" => old.DeleteTour(tours["1"]),
            _ => old.CreateNext()
        });

        await Expect(package, old, Start, status: null);
        old.Refusal.Should().StartWith("До пакета додано результати турнірів, тому його структуру змінити не можна.");
        old.Items.Should().Equal(other.Items);
        old.TourTypes.Should().Equal("Regular", "Regular");
        old.Dialog.Should().Be(action == "create next" ? "Запитання 4 (Тур 2)" : null);
        Locked(old);
    }
}
