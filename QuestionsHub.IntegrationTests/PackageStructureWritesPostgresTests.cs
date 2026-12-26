using System.Data;
using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// What holds for every structural change of the editor, whatever it changes: the ids belong to the package, results keep the
/// structure, the package's lock is held, and it is saved as a whole or not at all.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PackageStructureWritesPostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private const string Start = "0[w1] 1[a1 a2] 2[Б1(b1 b2) Б2(b3) b4] 3[c1] П[s1]";
    private const string HasResults = "До пакета додано результати турнірів";
    private const string Busy = "Пакет зараз змінює інша вкладка, агент або завантаження результатів";

    private readonly Faults _faults = new();
    private readonly BeforeSave _beforeSave = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.ConfigureDbContext<QuestionsHubDbContext>(options => options.AddInterceptors(_faults, _beforeSave));
    }

    /// <summary>The package a change is made in, and where its ids come from.</summary>
    private sealed record Ids(int Package, Dictionary<string, int> Tours, Dictionary<string, int> Blocks, Dictionary<string, int> Questions)
    {
        public static Ids Of(Package package) => new(package.Id, package.TourIds(), package.BlockIds(), package.QuestionIds());
    }

    /// <summary>One change of each kind, all possible in <see cref="Start"/>.</summary>
    private static readonly Dictionary<string, Func<PackageStructureService, Ids, Task<StructureResult>>> Changes = new()
    {
        ["add tour"] = (s, p) => s.AddTour(p.Package),
        ["delete tour"] = (s, p) => s.DeleteTour(p.Package, p.Tours["1"], [p.Questions["a1"], p.Questions["a2"]]),
        ["move tour"] = (s, p) => s.MoveTour(p.Package, p.Tours["1"], p.Tours["2"]),
        ["tour type"] = (s, p) => s.SetTourType(p.Package, p.Tours["1"], TourType.Warmup),
        ["add question"] = (s, p) => s.AddQuestion(p.Package, p.Tours["1"], null),
        ["add question to block"] = (s, p) => s.AddQuestion(p.Package, p.Tours["2"], p.Blocks["Б1"]),
        ["delete question"] = (s, p) => s.DeleteQuestion(p.Package, p.Questions["a1"]),
        ["move question"] = (s, p) => s.MoveQuestion(p.Package, p.Questions["a1"], p.Tours["2"], p.Blocks["Б1"], p.Questions["b1"]),
        ["add block"] = (s, p) => s.AddBlock(p.Package, p.Tours["1"]),
        ["delete block"] = (s, p) => s.DeleteBlock(p.Package, p.Blocks["Б1"]),
        ["move block"] = (s, p) => s.MoveBlock(p.Package, p.Blocks["Б1"], p.Tours["2"], p.Blocks["Б2"]),
        ["move block to another tour"] = (s, p) => s.MoveBlock(p.Package, p.Blocks["Б1"], p.Tours["3"], null),
        ["split"] = (s, p) => s.SplitTourIntoBlocks(p.Package, p.Tours["1"]),
    };

    private const string Numbering = "numbering";

    public static TheoryData<string> AllChanges => new(Changes.Keys);

    private static Task<StructureResult> Apply(string change, PackageStructureService service, Ids ids) =>
        change == Numbering ? service.SetNumberingMode(ids.Package, QuestionNumberingMode.PerTour) : Changes[change](service, ids);

    private async Task<StructureResult> Change(Func<PackageStructureService, Task<StructureResult>> change)
    {
        using var scope = Factory.Services.CreateScope();
        return await change(scope.ServiceProvider.GetRequiredService<PackageStructureService>());
    }

    private async Task Write(Func<QuestionsHubDbContext, Task> write)
    {
        using var scope = Factory.Services.CreateScope();
        await write(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>());
    }

    private Task AttachResults(int packageId) => Write(async db =>
    {
        // Not loaded: a source counts from the moment it is attached
        db.ResultsSources.Add(new ResultsSource { PackageId = packageId, Url = "https://example.com/results", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    });

    private static async Task ExpectUnlocked(int packageId)
    {
        using var writeLock = await PackageWriteLocks.TryAcquire(packageId, TimeSpan.Zero);
        writeLock.Should().NotBeNull("the change has let go of the lock");
    }

    [SkippableTheory]
    [MemberData(nameof(AllChanges))]
    [InlineData(Numbering)]
    public async Task AChange_IsSavedAsAWhole_OrNotAtAll(string change)
    {
        var package = await PackageLayout.Seed(Factory, Start);
        var ids = Ids.Of(package);
        _faults.OnCommit = true;

        var result = await Change(s => Apply(change, s, ids));

        _faults.Fired.Should().BeTrue();
        result.Refusal.Should().Be("Не вдалося зберегти зміну. Спробуйте ще раз.");
        result.Created.Should().BeEmpty();
        (await PackageLayout.Of(Factory, package.Id)).Should().Be(Start);
        await ExpectUnlocked(package.Id);

        // The same change is possible: it was not refused for another reason
        _faults.OnCommit = false;
        (await Change(s => Apply(change, s, ids))).Refusal.Should().BeNull();
    }

    [SkippableTheory]
    [MemberData(nameof(AllChanges))]
    public async Task AStructuralChange_IsRefused_WhenThePackageHasResults(string change)
    {
        var package = await PackageLayout.Seed(Factory, Start);
        await AttachResults(package.Id);

        var result = await Change(s => Apply(change, s, Ids.Of(package)));

        result.Refusal.Should().StartWith(HasResults);
        result.Created.Should().BeEmpty();
        (await PackageLayout.Of(Factory, package.Id)).Should().Be(Start);
        await ExpectUnlocked(package.Id);
    }

    [SkippableFact]
    public async Task TheNumberingMode_CanBeChanged_WhenThePackageHasResults()
    {
        var package = await PackageLayout.Seed(Factory, Start);
        await AttachResults(package.Id);

        (await Change(s => s.SetNumberingMode(package.Id, QuestionNumberingMode.PerTour))).Refusal.Should().BeNull();

        (await PackageLayout.Of(Factory, package.Id)).Should().Be(Start);
        await Write(async db => (await db.Questions.SingleAsync(q => q.Id == package.QuestionIds()["c1"])).Number.Should().Be("1"));
    }

    [SkippableFact]
    public async Task AResultsSource_AttachedWhileTheChangeWaits_Counts()
    {
        var package = await PackageLayout.Seed(Factory, Start);
        Task<StructureResult> change;
        using (await PackageWriteLocks.Acquire(package.Id))
        {
            change = Change(s => s.AddTour(package.Id));
            await Task.Delay(300);
            change.IsCompleted.Should().BeFalse("somebody else holds the lock");
            await AttachResults(package.Id);
        }

        (await change).Refusal.Should().StartWith(HasResults);
        (await PackageLayout.Of(Factory, package.Id)).Should().Be(Start);
    }

    [SkippableTheory]
    [MemberData(nameof(AllChanges))]
    [InlineData(Numbering)]
    public async Task AChange_IsRefused_WhileThePackageIsLocked(string change)
    {
        var package = await PackageLayout.Seed(Factory, Start);
        using var scope = Factory.Services.CreateScope();
        var service = new PackageStructureService(scope.ServiceProvider.GetRequiredService<IDbContextFactory<QuestionsHubDbContext>>(),
            new PackageRenumberingService(), scope.ServiceProvider.GetRequiredService<PackageListService>(), NullLogger<PackageStructureService>.Instance) { LockTimeout = TimeSpan.FromMilliseconds(50) };

        using (await PackageWriteLocks.Acquire(package.Id))
        {
            (await Apply(change, service, Ids.Of(package))).Refusal.Should().StartWith(Busy);
            (await PackageLayout.Of(Factory, package.Id)).Should().Be(Start);
        }

        (await Apply(change, service, Ids.Of(package))).Refusal.Should().BeNull();
    }

    /// <summary>Ids come from the browser. One of another package, in any place of any change, touches neither package.</summary>
    [SkippableFact]
    public async Task AnIdOfAnotherPackage_IsRefused()
    {
        var package = await PackageLayout.Seed(Factory, Start);
        var other = await PackageLayout.Seed(Factory, Start);
        var (mine, foreign, id) = (Ids.Of(package), Ids.Of(other), package.Id);

        var changes = new Dictionary<string, Func<PackageStructureService, Task<StructureResult>>>
        {
            ["delete tour"] = s => s.DeleteTour(id, foreign.Tours["1"], [.. foreign.Questions.Values]),
            ["move tour"] = s => s.MoveTour(id, foreign.Tours["1"], null),
            ["move tour after"] = s => s.MoveTour(id, mine.Tours["1"], foreign.Tours["2"]),
            ["tour type"] = s => s.SetTourType(id, foreign.Tours["1"], TourType.Warmup),
            ["add question to tour"] = s => s.AddQuestion(id, foreign.Tours["1"], null),
            ["add question to block"] = s => s.AddQuestion(id, mine.Tours["2"], foreign.Blocks["Б1"]),
            ["delete question"] = s => s.DeleteQuestion(id, foreign.Questions["a1"]),
            ["move question"] = s => s.MoveQuestion(id, foreign.Questions["a1"], mine.Tours["1"], null, null),
            ["move question to tour"] = s => s.MoveQuestion(id, mine.Questions["a1"], foreign.Tours["1"], null, null),
            ["move question to block"] = s => s.MoveQuestion(id, mine.Questions["a1"], mine.Tours["2"], foreign.Blocks["Б1"], null),
            ["move question after"] = s => s.MoveQuestion(id, mine.Questions["a1"], mine.Tours["1"], null, foreign.Questions["a2"]),
            ["add block"] = s => s.AddBlock(id, foreign.Tours["1"]),
            ["delete block"] = s => s.DeleteBlock(id, foreign.Blocks["Б1"]),
            ["move block"] = s => s.MoveBlock(id, foreign.Blocks["Б1"], mine.Tours["1"], null),
            ["move block to tour"] = s => s.MoveBlock(id, mine.Blocks["Б1"], foreign.Tours["1"], null),
            ["move block after"] = s => s.MoveBlock(id, mine.Blocks["Б1"], mine.Tours["2"], foreign.Blocks["Б2"]),
            ["split"] = s => s.SplitTourIntoBlocks(id, foreign.Tours["1"]),
        };

        foreach (var (name, change) in changes)
        {
            var result = await Change(change);
            result.Refusal.Should().MatchRegex("[ув]же видалено", name);
            (await PackageLayout.Of(Factory, package.Id)).Should().Be(Start, name);
            (await PackageLayout.Of(Factory, other.Id)).Should().Be(Start, name);
        }
    }

    [SkippableTheory]
    [MemberData(nameof(AllChanges))]
    [InlineData(Numbering)]
    public async Task AChange_InADeletedPackage_IsRefused(string change)
    {
        var package = await PackageLayout.Seed(Factory, Start);
        await Write(db => db.Packages.Where(p => p.Id == package.Id).ExecuteDeleteAsync());

        (await Change(s => Apply(change, s, Ids.Of(package)))).Refusal.Should().Be("Пакет уже видалено.");
    }

    /// <summary>A form is saved without the lock. What it wrote survives a change that had read the package before.</summary>
    [SkippableFact]
    public async Task AFormSavedMeanwhile_IsKept()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1 a2] 2[b1]");
        var (tours, questions) = (package.TourIds(), package.QuestionIds());
        var loaded = QuestionForm.Of(package.Tours[0].Questions[0]);
        _beforeSave.Run = async () =>
        {
            using var scope = Factory.Services.CreateScope();
            var saved = await scope.ServiceProvider.GetRequiredService<PackageManagementService>()
                .SaveQuestion(package.Id, questions["a1"], loaded, loaded with { Text = "виправлено" });
            saved.Success.Should().BeTrue(saved.ErrorMessage);
        };

        (await Change(s => s.MoveQuestion(package.Id, questions["a1"], tours["2"], null, questions["b1"]))).Refusal.Should().BeNull();

        _beforeSave.Run.Should().BeNull("the form was saved in between");
        _faults.Transactions.Should().Be(2, "the change started again from what the form left");
        (await PackageLayout.Of(Factory, package.Id)).Should().Be("1[a2] 2[b1 виправлено]");
    }

    /// <summary>Nothing of the attempt that failed is left in the next one: the question is added once.</summary>
    [SkippableFact]
    public async Task AChangeThatStartsAgain_IsMadeOnce()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1 a2]");
        _beforeSave.Run = () => Write(db => db.Packages.Where(p => p.Id == package.Id).ExecuteUpdateAsync(p => p.SetProperty(x => x.Title, "Інша назва")));

        var result = await Change(s => s.AddQuestion(package.Id, package.TourIds()["1"], null));

        _faults.Transactions.Should().Be(2);
        result.Created.Should().ContainSingle();
        (await PackageLayout.Of(Factory, package.Id)).Should().Be("1[a1 a2 new]");
    }

    [SkippableFact]
    public async Task ChangesMadeAtOnce_AllHappen()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1] 2[Б1(b1)]");
        var (tours, blocks, questions) = (package.TourIds(), package.BlockIds(), package.QuestionIds());

        var results = await Task.WhenAll(
            Change(s => s.AddQuestion(package.Id, tours["1"], null)),
            Change(s => s.AddQuestion(package.Id, tours["1"], null)),
            Change(s => s.AddQuestion(package.Id, tours["2"], blocks["Б1"])),
            Change(s => s.MoveQuestion(package.Id, questions["a1"], tours["2"], blocks["Б1"], null)),
            Change(s => s.AddTour(package.Id, TourType.Warmup)),
            Change(s => s.AddTour(package.Id, TourType.Warmup)));

        results.Count(r => r.Success).Should().Be(5, "the second warmup is refused");
        (await PackageLayout.Of(Factory, package.Id)).Should().Be("0[] 1[new new] 2[Б1(a1 b1 new)]");
    }

    /// <summary>Counts the transactions of the changes and fails their commit.</summary>
    private sealed class Faults : DbTransactionInterceptor
    {
        public bool OnCommit;
        public bool Fired;
        public int Transactions;

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (eventData.IsolationLevel == IsolationLevel.RepeatableRead)
                Interlocked.Increment(ref Transactions);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (OnCommit)
            {
                Fired = true;
                throw new InvalidOperationException("The transaction can't be committed.");
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Runs something once, when a change has read the package and is about to save.</summary>
    private sealed class BeforeSave : SaveChangesInterceptor
    {
        public Func<Task>? Run;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref Run, null) is { } run)
                await run();
            return result;
        }
    }
}
