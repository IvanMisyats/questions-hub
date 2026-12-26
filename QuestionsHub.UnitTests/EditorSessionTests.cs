using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Results;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>
/// The state of a tab of the package editor, over a "database" that is a function: it gives a new package at every read. What
/// the session saves is tested with the database, in the integration tests.
/// </summary>
public class EditorSessionTests
{
    private static readonly StructureResult Done = new(null, []);
    private static readonly StructureResult Refused = new("Цей тур уже видалено.", []);

    /// <summary>What the database has now; a test changes it to what another tab or a change of the structure left there.</summary>
    private Func<Task<Package?>> _read = () => Task.FromResult<Package?>(NewPackage());
    private List<ResultsSourceInfo> _sources = [];
    private Func<Task<List<ResultsSourceInfo>>>? _readSources;
    private Func<Task<(DateOnly?, DateOnly?)>> _playDates = () => Task.FromResult<(DateOnly?, DateOnly?)>((null, null));

    /// <summary>What the header said each time the page was rendered in the middle of an action.</summary>
    private readonly List<string?> _rendered = [];

    /// <summary>Tours 1 and 2, questions 11 and 12 in the first one, 21 in the second.</summary>
    private static Package NewPackage(params int[] without)
    {
        var package = new Package
        {
            Id = 7,
            Title = "Назва",
            Tours =
            [
                new Tour { Id = 1, Number = "1", OrderIndex = 0, Questions = [Question(11, 0), Question(12, 1)] },
                new Tour { Id = 2, Number = "2", OrderIndex = 1, Questions = [Question(21, 0)] }
            ]
        };
        foreach (var tour in package.Tours)
            tour.Questions.RemoveAll(q => without.Contains(q.Id));
        return package;
    }

    private static Question Question(int id, int position) =>
        new() { Id = id, OrderIndex = position, Number = $"{id}", Text = $"Текст {id}", Answer = "Відповідь" };

    private async Task<EditorSession> Open()
    {
        var reads = new EditorReads(() => _read(), () => _readSources?.Invoke() ?? Task.FromResult(_sources), () => _playDates());
        // Without a database: a test that saves something fails
        var saves = new PackageManagementService(null!, null!, NullLogger<PackageManagementService>.Instance);
        var session = new EditorSession((await reads.Package())!, _sources, reads, saves, NullLogger.Instance);
        session.Changed += () => _rendered.Add(session.SaveStatus);
        return session;
    }

    private static ResultsSourceInfo Source() => new(1, ResultsPlatform.Other, "https://example.com",
        Title: null, DisplayUrl: null, LoadedAt: null, LoadError: null, LoadErrorDetail: null, ResultsAvailableAfter: null, TeamsCount: null,
        StatsMapped: false, WarningsJson: null);

    #region A change of the structure

    [Fact]
    public async Task AChange_ShowsItsProgress_AndThenThePackageAsItIsNow()
    {
        var session = await Open();
        var before = session.Package;
        _read = () => Task.FromResult<Package?>(NewPackage(without: 11));
        _sources = [Source()];
        var ids = new List<int>();

        var result = await session.ChangeStructure("Видалення...", "Видалено", id =>
        {
            _rendered.Should().Equal("Видалення...");
            ids.Add(id);
            return Task.FromResult(Done);
        });

        result.Should().Be(Done);
        ids.Should().Equal(7);
        session.Package.Should().NotBeSameAs(before);
        session.FindQuestion(11).Should().BeNull();
        session.HasResults.Should().BeTrue("the results are read again too");
        (session.SaveStatus, session.Refusal).Should().Be(("Видалено", null));
    }

    [Fact]
    public async Task ARefusedChange_ReadsThePackageToo_AndMakesTheDropDownListsAnew()
    {
        var session = await Open();
        var (before, lists) = (session.Package, session.SelectsKey);

        await session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(Refused));

        session.Package.Should().NotBeSameAs(before);
        session.SelectsKey.Should().NotBe(lists);
        (session.SaveStatus, session.Refusal).Should().Be((null, "Цей тур уже видалено."));

        lists = session.SelectsKey;
        await session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(Done));
        session.Refusal.Should().BeNull("the user has changed something else since");
        session.SelectsKey.Should().Be(lists, "the lists show what was chosen");
    }

    [Fact]
    public async Task ARefusal_ThatCameMeanwhile_Stays()
    {
        var session = await Open();
        var first = new TaskCompletionSource<StructureResult>();
        var change = session.ChangeStructure("Додавання...", "Додано", _ => first.Task);
        await session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(Refused));

        first.SetResult(Done);
        await change;

        (session.SaveStatus, session.Refusal).Should().Be(("Додано", "Цей тур уже видалено."));
    }

    [Fact]
    public async Task WhatCanHappenOnce_IgnoresASecondClick_WhileItRuns()
    {
        var session = await Open();
        var answer = new TaskCompletionSource<StructureResult>();
        var changes = 0;
        Task<StructureResult> Click(object once) => session.ChangeStructure("Видалення...", "Видалено", _ =>
        {
            changes++;
            return answer.Task;
        }, once);

        var first = Click(("tour", 1));
        session.IsUnderWay(("tour", 1)).Should().BeTrue();
        (await Click(("tour", 1))).Should().BeEquivalentTo(Done);
        var another = Click(("tour", 2));
        changes.Should().Be(2);
        answer.SetResult(Done);
        await Task.WhenAll(first, another);

        session.IsUnderWay(("tour", 1)).Should().BeFalse();
        await Click(("tour", 1));
        changes.Should().Be(3);
    }

    [Fact]
    public async Task WhatCanHappenOnce_CanBeTriedAgain_AfterItFailed()
    {
        var session = await Open();

        var change = () => session.ChangeStructure("Видалення...", "Видалено", _ => throw new InvalidOperationException(), once: 1);

        await change.Should().ThrowAsync<InvalidOperationException>();
        session.IsUnderWay(1).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, "Не вдалося прочитати пакет знову. Оновіть сторінку.")]
    [InlineData(true, "Цей тур уже видалено. Не вдалося прочитати пакет знову. Оновіть сторінку.")]
    public async Task WhenThePackageCantBeReadAgain_ThePageKeepsTheOneItHas(bool refused, string message)
    {
        var session = await Open();
        var before = session.Package;
        _read = () => throw new InvalidOperationException("no connection");

        await session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(refused ? Refused : Done));

        session.Package.Should().BeSameAs(before);
        (session.SaveStatus, session.Refusal).Should().Be((refused ? null : "Видалено", message));

        // The next reading isn't held up by the one that failed
        _read = () => Task.FromResult<Package?>(NewPackage());
        await session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(Done));
        session.Package.Should().NotBeSameAs(before);
        session.Refusal.Should().BeNull();
    }

    [Fact]
    public async Task WhenThePackageIsGone_ThePageKeepsIt()
    {
        var session = await Open();
        var before = session.Package;
        _read = () => Task.FromResult<Package?>(null);

        await session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(Refused));

        session.Package.Should().BeSameAs(before);
        session.Refusal.Should().Be(Refused.Refusal);
    }

    [Fact]
    public async Task UnsavedEdits_OfTheCardStay_AndNothingElse()
    {
        var session = await Open();
        session.Package.Title = "Нова назва";
        session.Package.Tours[0].Preamble = "Преамбула";
        _read = () =>
        {
            var package = NewPackage();
            package.Description = "Опис з іншої вкладки";
            return Task.FromResult<Package?>(package);
        };

        for (var i = 0; i < 2; i++) // After the first time it is still an edit
        {
            await session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(Done));
            (session.Package.Title, session.Package.Description).Should().Be(("Нова назва", "Опис з іншої вкладки"));
            session.Package.Tours[0].Preamble.Should().BeNull();
        }
    }

    [Fact]
    public async Task TwoReadings_GoOneAfterTheOther()
    {
        var session = await Open();
        var first = new TaskCompletionSource<Package?>();
        var readings = 0;
        _read = () => ++readings == 1 ? first.Task : Task.FromResult<Package?>(NewPackage());

        var changes = Enumerable.Range(0, 3)
            .Select(_ => session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(Done))).ToList();
        readings.Should().Be(1, "the others wait for the first one");
        first.SetResult(NewPackage());
        await Task.WhenAll(changes);

        readings.Should().Be(3);
        session.Refusal.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePackageAndItsResults_AreReplacedTogether(bool readable)
    {
        var session = await Open();
        var before = session.Package;
        _sources = [Source()];
        var sources = new TaskCompletionSource<List<ResultsSourceInfo>>();
        _readSources = () => sources.Task;

        var change = session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(Done));

        session.Package.Should().BeSameAs(before, "the page still shows it, and an event may come from there");
        before.Title = "Уведено, поки читались результати";
        if (readable)
            sources.SetResult(_sources);
        else
            sources.SetException(new InvalidOperationException("no connection"));
        await change;

        (session.Package != before, session.HasResults, session.Refusal == null).Should().Be((readable, readable, readable));
        session.Package.Title.Should().Be("Уведено, поки читались результати");
    }

    #endregion

    #region The open question

    [Fact]
    public async Task TheOpenQuestion_IsTheOneThePackageHasNow()
    {
        var session = await Open();
        session.OpenedQuestion.Should().BeNull();
        session.OpenQuestion(12);
        var before = session.OpenedQuestion!.Value;
        (before.Tour.Id, before.Question.Id).Should().Be((1, 12));

        _read = () =>
        {
            var package = NewPackage(without: 12);
            package.Tours[1].Questions.Add(Question(12, 1));
            return Task.FromResult<Package?>(package);
        };
        await session.ChangeStructure("Переміщення...", null, _ => Task.FromResult(Done));

        var now = session.OpenedQuestion!.Value;
        (now.Tour.Id, now.Question.Id).Should().Be((2, 12));
        now.Question.Should().NotBeSameAs(before.Question).And.BeSameAs(session.Package.Tours[1].Questions[1]);

        session.CloseQuestion();
        session.OpenedQuestion.Should().BeNull();
    }

    [Fact]
    public async Task TheOpenQuestion_ThatIsGone_IsClosed()
    {
        var session = await Open();
        session.OpenQuestion(12);

        _read = () => Task.FromResult<Package?>(NewPackage(without: 12));
        await session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(Done));
        session.OpenedQuestion.Should().BeNull();

        _read = () => Task.FromResult<Package?>(NewPackage());
        await session.ChangeStructure("Видалення...", "Видалено", _ => Task.FromResult(Done));
        session.OpenedQuestion.Should().BeNull("a dialog doesn't open by itself");
    }

    [Fact]
    public async Task ANewQuestion_IsOpened_OnceThePageHasIt()
    {
        var session = await Open();
        session.OpenQuestion(11);

        await session.AddQuestion(_ => Task.FromResult(Refused));
        session.OpenedQuestion!.Value.Question.Id.Should().Be(11);

        // It was added, but the page couldn't read it
        _read = () => throw new InvalidOperationException("no connection");
        await session.AddQuestion(_ => Task.FromResult(new StructureResult(null, [31])));
        session.OpenedQuestion!.Value.Question.Id.Should().Be(11);

        _read = () =>
        {
            var package = NewPackage();
            package.Tours[1].Questions.Add(Question(31, 1));
            return Task.FromResult<Package?>(package);
        };
        await session.AddQuestion(_ => Task.FromResult(new StructureResult(null, [31])));
        session.OpenedQuestion!.Value.Question.Id.Should().Be(31);
        session.SaveStatus.Should().Be("Запитання додано");
        _rendered.Should().Contain("Додавання запитання...");
    }

    #endregion

    #region Results

    private static readonly DateOnly First = new(2024, 3, 2);

    [Fact]
    public async Task PlayDates_FilledByTheResults_AreShown_AndCountAsSaved()
    {
        var session = await Open();
        _sources = [Source()];
        _playDates = () => Task.FromResult<(DateOnly?, DateOnly?)>((First, First.AddDays(1)));

        await session.RefreshSources();

        session.HasResults.Should().BeTrue();
        (session.Package.PlayedFrom, session.Package.PlayedTo).Should().Be((First, First.AddDays(1)));
        await session.SaveCard(); // Would fail without a database: there is nothing to save
        session.SaveStatus.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlayDates_ThatTheUserEntered_Stay(bool whileTheDatabaseIsRead)
    {
        var session = await Open();
        void Enter() => session.Package.PlayedTo = new DateOnly(2020, 1, 1);
        if (!whileTheDatabaseIsRead)
            Enter();
        _playDates = async () =>
        {
            await Task.Yield();
            Enter();
            return (First, null);
        };

        await session.RefreshSources();

        (session.Package.PlayedFrom, session.Package.PlayedTo).Should().Be((null, new DateOnly(2020, 1, 1)));
    }

    [Fact]
    public async Task PlayDates_ThatTheUserCleared_AreNotFilledIn()
    {
        _read = () =>
        {
            var package = NewPackage();
            package.PlayedFrom = First;
            return Task.FromResult<Package?>(package);
        };
        var session = await Open();
        session.Package.PlayedFrom = null; // Not saved yet
        _playDates = () => Task.FromResult<(DateOnly?, DateOnly?)>((First, null));

        await session.RefreshSources();

        session.Package.PlayedFrom.Should().BeNull();
    }

    #endregion

    [Fact]
    public async Task ASaveThatIsRefused_SaysWhatToDoWithTheText()
    {
        var session = await Open();

        session.ShowSaved(success: false, error: null);
        (session.SaveStatus, session.Refusal).Should().Be(("Помилка збереження", null));
        session.ShowSaved(success: false, "Цей тур уже видалено.");
        session.Refusal.Should().Be("Цей тур уже видалено. Нічого не збережено: скопіюйте потрібний текст і оновіть сторінку.");
        session.ShowSaved(success: true, null);
        session.SaveStatus.Should().Be("Збережено");
        session.Refusal.Should().NotBeNull("the user hasn't closed it, and what was refused is still not saved");
    }
}
