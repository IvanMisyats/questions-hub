using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The saves of the editor's tour, block and question forms from a tab that was opened before the package was changed
/// elsewhere: they write what was edited in the tab, and never put an old number or position back.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class EditorFormSavesPostgresTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    /// <summary>The package as an editor's tab has it, with the forms it loaded. Saves the way the page does.</summary>
    private sealed class Tab(PackageManagementService service, Package package)
    {
        private readonly LoadedForms _loaded = Load(package);

        public Tour Tour1 => package.Tours.Single(t => t.OrderIndex == 0);
        public Tour Tour2 => package.Tours.Single(t => t.OrderIndex == 1);
        public Question Question(string number) => package.Tours.SelectMany(t => t.Questions).Single(q => q.Number == number);

        public Task<PackageManagementService.EditorsSaveResult> Save(Tour tour) =>
            service.SaveTour(package.Id, tour.Id, _loaded.Of(tour), TourForm.Of(tour));

        public Task<PackageManagementService.OperationResult> Save(Block block) =>
            service.SaveBlock(package.Id, block.Id, _loaded.Of(block), BlockForm.Of(block));

        public Task<PackageManagementService.QuestionSaveResult> Save(Question question) =>
            service.SaveQuestion(package.Id, question.Id, _loaded.Of(question), QuestionForm.Of(question));

        private static LoadedForms Load(Package package)
        {
            var forms = new LoadedForms();
            forms.Load(package);
            return forms;
        }
    }

    private static async Task<Package> Read(IServiceProvider services, int packageId) =>
        await services.GetRequiredService<QuestionsHubDbContext>().Packages
            .Include(p => p.Tours).ThenInclude(t => t.Editors)
            .Include(p => p.Tours).ThenInclude(t => t.Blocks).ThenInclude(b => b.Editors)
            .Include(p => p.Tours).ThenInclude(t => t.Questions).ThenInclude(q => q.Authors)
            .AsNoTracking()
            .SingleAsync(p => p.Id == packageId);

    private static async Task<Tour> StoredTour(IServiceProvider services, Tour tour) =>
        (await Read(services, tour.PackageId)).Tours.Single(t => t.Id == tour.Id);

    private static async Task<Question> StoredQuestion(IServiceProvider services, int packageId, int questionId) =>
        (await Read(services, packageId)).Tours.SelectMany(t => t.Questions).Single(q => q.Id == questionId);

    private static async Task<Block> StoredBlock(IServiceProvider services, int packageId, int blockId) =>
        (await Read(services, packageId)).Tours.SelectMany(t => t.Blocks).Single(b => b.Id == blockId);

    /// <summary>
    /// Opens a tab with a new package: tour 1 with the questions 1 and 2, tour 2 with a block that holds the question 3.
    /// </summary>
    private static async Task<(int PackageId, Tab Tab, PackageManagementService Service)> OpenTab(
        QuestionsHubAppFactory factory, IServiceProvider services, Action<Package>? change = null)
    {
        var package = await TestData.CreatePackage(factory, ownerId: null);
        if (change != null)
        {
            var db = services.GetRequiredService<QuestionsHubDbContext>();
            change(await db.Packages.Include(p => p.Tours).ThenInclude(t => t.Editors)
                .Include(p => p.Tours).ThenInclude(t => t.Questions).ThenInclude(q => q.Authors)
                .SingleAsync(p => p.Id == package.Id));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        var service = services.GetRequiredService<PackageManagementService>();
        return (package.Id, new Tab(service, await Read(services, package.Id)), service);
    }

    private static async Task Structure(IServiceProvider services, Func<PackageStructureService, Task<StructureResult>> change) =>
        (await change(services.GetRequiredService<PackageStructureService>())).Refusal.Should().BeNull();

    private static Author NewAuthor() => new() { FirstName = "Автор", LastName = Guid.NewGuid().ToString("N")[..12] };

    /// <summary>What another tab or an agent does to a question meanwhile.</summary>
    private static async Task ChangeQuestion(IServiceProvider services, int questionId, Action<Question> change)
    {
        var db = services.GetRequiredService<QuestionsHubDbContext>();
        change(await db.Questions.Include(q => q.Authors).SingleAsync(q => q.Id == questionId));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    [SkippableFact]
    public async Task Tour_MovedElsewhere_KeepsItsNewNumberAndPosition()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider);
        await Structure(scope.ServiceProvider, s => s.MoveTour(packageId, tab.Tour2.Id, afterTourId: null));

        tab.Tour2.Preamble = " Нова преамбула ";
        var result = await tab.Save(tab.Tour2);

        result.Success.Should().BeTrue(result.ErrorMessage);
        var stored = await StoredTour(scope.ServiceProvider, tab.Tour2);
        stored.Preamble.Should().Be("Нова преамбула");
        (stored.Number, stored.OrderIndex).Should().Be(("1", 0));
        var other = await StoredTour(scope.ServiceProvider, tab.Tour1);
        (other.Number, other.OrderIndex).Should().Be(("2", 1));
    }

    [SkippableFact]
    public async Task Tour_MadeWarmupElsewhere_KeepsItsTypeNumberAndComment()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider);
        await Structure(scope.ServiceProvider, s => s.SetTourType(packageId, tab.Tour2.Id, TourType.Warmup));
        await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().Tours
            .Where(t => t.Id == tab.Tour2.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Comment, "Коментар агента"));

        tab.Tour2.Preamble = "Нова преамбула";
        (await tab.Save(tab.Tour2)).Success.Should().BeTrue();

        var stored = await StoredTour(scope.ServiceProvider, tab.Tour2);
        (stored.Preamble, stored.Type, stored.Number, stored.OrderIndex, stored.Comment)
            .Should().Be(("Нова преамбула", TourType.Warmup, "0", 0, "Коментар агента"));
    }

    [SkippableFact]
    public async Task Tour_TitleAndEditorsChangedElsewhere_AreKept()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (_, tab, _) = await OpenTab(factory, scope.ServiceProvider);
        var editor = NewAuthor();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var changed = await db.Tours.Include(t => t.Editors).SingleAsync(t => t.Id == tab.Tour1.Id);
        changed.Title = "Назва агента";
        changed.Editors.Clear();
        changed.Editors.Add(editor);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        tab.Tour1.Preamble = "Нова преамбула";
        (await tab.Save(tab.Tour1)).Success.Should().BeTrue();

        var stored = await StoredTour(scope.ServiceProvider, tab.Tour1);
        (stored.Preamble, stored.Title).Should().Be(("Нова преамбула", "Назва агента"));
        stored.Editors.Select(a => a.Id).Should().Equal(editor.Id);
    }

    [SkippableFact]
    public async Task Question_MovedElsewhere_KeepsItsNewNumberAndPosition()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider);
        var (first, second) = (tab.Question("1"), tab.Question("2"));
        await Structure(scope.ServiceProvider, s => s.MoveQuestion(packageId, second.Id, tab.Tour1.Id, toBlockId: null, afterQuestionId: null));

        second.Answer = "Нова відповідь";
        var result = await tab.Save(second);

        result.Should().Be(new PackageManagementService.QuestionSaveResult(true));
        var stored = await StoredQuestion(scope.ServiceProvider, packageId, second.Id);
        (stored.Answer, stored.Number, stored.OrderIndex).Should().Be(("Нова відповідь", "1", 0));
        var other = await StoredQuestion(scope.ServiceProvider, packageId, first.Id);
        (other.Number, other.OrderIndex).Should().Be(("2", 1));
    }

    [SkippableFact]
    public async Task Question_MovedToABlockOfAnotherTourElsewhere_StaysThere()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider);
        var question = tab.Question("1");
        var block = tab.Tour2.Blocks.Single();
        await Structure(scope.ServiceProvider, s => s.MoveQuestion(packageId, question.Id, tab.Tour2.Id, block.Id, afterQuestionId: tab.Question("3").Id));

        question.Comment = "Новий коментар";
        (await tab.Save(question)).Success.Should().BeTrue();

        var stored = await StoredQuestion(scope.ServiceProvider, packageId, question.Id);
        (stored.Comment, stored.TourId, stored.BlockId, stored.Number, stored.OrderIndex)
            .Should().Be(("Новий коментар", tab.Tour2.Id, block.Id, "3", 1));
    }

    [SkippableFact]
    public async Task Question_ManualNumbering_WritesTheNumberOnlyWhenItWasEdited()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider,
            p => p.NumberingMode = QuestionNumberingMode.Manual);
        var (first, second) = (tab.Question("1"), tab.Question("2"));
        await ChangeQuestion(scope.ServiceProvider, first.Id, q => q.Number = "9");
        await ChangeQuestion(scope.ServiceProvider, second.Id, q => q.Number = "10");

        first.Answer = "Нова відповідь";
        (await tab.Save(first)).Should().Be(new PackageManagementService.QuestionSaveResult(true));
        second.Number = " 2а ";
        (await tab.Save(second)).Should().Be(new PackageManagementService.QuestionSaveResult(true));

        var storedFirst = await StoredQuestion(scope.ServiceProvider, packageId, first.Id);
        (storedFirst.Answer, storedFirst.Number).Should().Be(("Нова відповідь", "9"));
        (await StoredQuestion(scope.ServiceProvider, packageId, second.Id)).Number.Should().Be("2а");
    }

    [SkippableTheory]
    [InlineData(PackageType.Www, QuestionNumberingMode.Global)]
    [InlineData(PackageType.Www, QuestionNumberingMode.PerTour)]
    [InlineData(PackageType.Shvager, QuestionNumberingMode.Manual)]
    public async Task Question_NumbersAreAutomaticInTheDatabase_RefusesTheNumberAndSavesTheRest(PackageType type, QuestionNumberingMode mode)
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider, p => (p.Type, p.NumberingMode) = (type, mode));
        var question = tab.Question("2");

        question.Number = "55";
        question.Answer = "Нова відповідь";
        var result = await tab.Save(question);

        result.Should().Be(new PackageManagementService.QuestionSaveResult(true, NumberRefused: true));
        var stored = await StoredQuestion(scope.ServiceProvider, packageId, question.Id);
        (stored.Answer, stored.Number).Should().Be(("Нова відповідь", "2"));
    }

    [SkippableFact]
    public async Task Question_OtherFieldsAndAuthorsChangedElsewhere_AreKept()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider);
        var question = tab.Question("1");
        var author = NewAuthor();
        await ChangeQuestion(scope.ServiceProvider, question.Id, q =>
        {
            (q.Text, q.Comment, q.HandoutUrl) = ("Текст агента", "Коментар агента", "/media/agent.png");
            q.Authors.Clear();
            q.Authors.Add(author);
        });

        question.Answer = "Нова відповідь";
        (await tab.Save(question)).Success.Should().BeTrue();

        var stored = await StoredQuestion(scope.ServiceProvider, packageId, question.Id);
        (stored.Answer, stored.Text, stored.Comment, stored.HandoutUrl)
            .Should().Be(("Нова відповідь", "Текст агента", "Коментар агента", "/media/agent.png"));
        stored.Authors.Select(a => a.Id).Should().Equal(author.Id);
    }

    [SkippableFact]
    public async Task Question_EditedAuthors_ReplaceTheList_WithoutADeletedAuthor()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider);
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var (added, deleted) = (NewAuthor(), NewAuthor());
        db.Authors.AddRange(added, deleted);
        await db.SaveChangesAsync();
        await db.Authors.Where(a => a.Id == deleted.Id).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        var question = tab.Question("1");

        question.Authors.Clear();
        question.Authors.AddRange([deleted, added]);
        (await tab.Save(question)).Success.Should().BeTrue();
        (await StoredQuestion(scope.ServiceProvider, packageId, question.Id)).Authors.Select(a => a.Id).Should().Equal(added.Id);

        question.Authors.Clear();
        (await tab.Save(question)).Success.Should().BeTrue();
        (await StoredQuestion(scope.ServiceProvider, packageId, question.Id)).Authors.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Question_TooLongAnswer_IsAFailure_AndNothingIsSaved()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider);
        var question = tab.Question("1");

        question.Answer = new string('я', 1001);
        question.Comment = "Новий коментар";
        (await tab.Save(question)).Success.Should().BeFalse();

        var stored = await StoredQuestion(scope.ServiceProvider, packageId, question.Id);
        (stored.Answer, stored.Comment).Should().Be(("Відповідь 1", null));
    }

    [SkippableFact]
    public async Task Block_SwappedElsewhere_IsSavedAndKeepsItsNewPosition()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, _, service) = await OpenTab(factory, scope.ServiceProvider);
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var tourId = await db.Tours.Where(t => t.PackageId == packageId && t.OrderIndex == 1).Select(t => t.Id).SingleAsync();
        db.Blocks.Add(new Block { TourId = tourId, OrderIndex = 1, Name = "Блок Б" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var tab = new Tab(service, await Read(scope.ServiceProvider, packageId));
        var (a, b) = (tab.Tour2.Blocks.Single(x => x.OrderIndex == 0), tab.Tour2.Blocks.Single(x => x.OrderIndex == 1));
        await Structure(scope.ServiceProvider, s => s.MoveBlock(packageId, b.Id, tourId, afterBlockId: null));

        b.Preamble = " Преамбула Б ";
        var result = await tab.Save(b);

        result.Success.Should().BeTrue(result.ErrorMessage);
        var stored = await StoredBlock(scope.ServiceProvider, packageId, b.Id);
        (stored.Preamble, stored.Name, stored.OrderIndex).Should().Be(("Преамбула Б", "Блок Б", 0));
        (await StoredBlock(scope.ServiceProvider, packageId, a.Id)).OrderIndex.Should().Be(1);
    }

    [SkippableFact]
    public async Task Block_MovedToAnotherTourElsewhere_StaysThere_AndKeepsItsEditors()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider);
        var block = tab.Tour2.Blocks.Single();
        var editor = NewAuthor();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var moved = await db.Blocks.Include(b => b.Editors).SingleAsync(b => b.Id == block.Id);
        (moved.TourId, moved.OrderIndex) = (tab.Tour1.Id, 4);
        moved.Editors.Clear();
        moved.Editors.Add(editor);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        block.Name = "Нова назва";
        (await tab.Save(block)).Success.Should().BeTrue();

        var stored = await StoredBlock(scope.ServiceProvider, packageId, block.Id);
        (stored.Name, stored.TourId, stored.OrderIndex).Should().Be(("Нова назва", tab.Tour1.Id, 4));
        stored.Editors.Select(a => a.Id).Should().Equal(editor.Id);

        block.Editors.Clear();
        (await tab.Save(block)).Success.Should().BeTrue();
        (await StoredBlock(scope.ServiceProvider, packageId, block.Id)).Editors.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task IdsOfAnotherPackage_AreRefused()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (otherId, other, service) = await OpenTab(factory, scope.ServiceProvider);
        var (packageId, _, _) = await OpenTab(factory, scope.ServiceProvider);
        var (tour, block, question) = (other.Tour1, other.Tour2.Blocks.Single(), other.Question("1"));
        var (tourForm, blockForm, questionForm) = (TourForm.Of(tour), BlockForm.Of(block), QuestionForm.Of(question));

        (await service.SaveTour(packageId, tour.Id, tourForm, tourForm with { Preamble = "чуже" })).ErrorMessage.Should().Be("Цей тур уже видалено.");
        (await service.SaveBlock(packageId, block.Id, blockForm, blockForm with { Name = "чуже" })).ErrorMessage.Should().Be("Цей блок уже видалено.");
        (await service.SaveQuestion(packageId, question.Id, questionForm, questionForm with { Text = "чуже" })).ErrorMessage
            .Should().Be("Це запитання вже видалено.");

        (await StoredTour(scope.ServiceProvider, tour)).Preamble.Should().BeNull();
        (await StoredBlock(scope.ServiceProvider, otherId, block.Id)).Name.Should().Be("Блок А");
        (await StoredQuestion(scope.ServiceProvider, otherId, question.Id)).Text.Should().Be("Перше питання");
    }

    [SkippableFact]
    public async Task Theme_ItsFirstAuthor_FillsOnlyTheQuestionsWithoutOne()
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider, p =>
        {
            p.Type = PackageType.Shvager;
            var theme = p.Tours.Single(t => t.OrderIndex == 0);
            theme.Editors.Clear();
            theme.Questions.ForEach(q => q.Authors.Clear());
        });
        var (first, second) = (tab.Question("1"), tab.Question("2"));
        var (themeAuthor, ownAuthor) = (NewAuthor(), NewAuthor());
        await ChangeQuestion(scope.ServiceProvider, second.Id, q => q.Authors.Add(ownAuthor));
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        db.Authors.Add(themeAuthor);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        tab.Tour1.Title = "Річки";
        (await tab.Save(tab.Tour1)).FilledQuestionIds.Should().BeEmpty("only an author fills the questions");
        tab.Tour1.Editors.Add(themeAuthor);
        var result = await tab.Save(tab.Tour1);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.FilledQuestionIds.Should().Equal(first.Id);
        var stored = await StoredTour(scope.ServiceProvider, tab.Tour1);
        (stored.Title, stored.Editors.Single().Id).Should().Be(("Річки", themeAuthor.Id));
        (await StoredQuestion(scope.ServiceProvider, packageId, first.Id)).Authors.Select(a => a.Id).Should().Equal(themeAuthor.Id);
        (await StoredQuestion(scope.ServiceProvider, packageId, second.Id)).Authors.Select(a => a.Id).Should().Equal(ownAuthor.Id);
    }

    [SkippableTheory]
    [InlineData(PackageType.Www, false)]
    [InlineData(PackageType.Shvager, true)]
    public async Task Tour_AnEditorOfAWwwTour_OrASecondAuthorOfATheme_FillsNothing(PackageType type, bool hasAuthor)
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var (packageId, tab, _) = await OpenTab(factory, scope.ServiceProvider, p =>
        {
            p.Type = type;
            var tour = p.Tours.Single(t => t.OrderIndex == 0);
            if (!hasAuthor)
                tour.Editors.Clear();
            tour.Questions.ForEach(q => q.Authors.Clear());
        });
        var editor = NewAuthor();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        db.Authors.Add(editor);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        tab.Tour1.Editors.Add(editor);
        var result = await tab.Save(tab.Tour1);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.FilledQuestionIds.Should().BeEmpty();
        (await StoredTour(scope.ServiceProvider, tab.Tour1)).Editors.Select(a => a.Id).Should().Contain(editor.Id)
            .And.HaveCount(hasAuthor ? 2 : 1);
        (await StoredQuestion(scope.ServiceProvider, packageId, tab.Question("1").Id)).Authors.Should().BeEmpty();
    }
}
