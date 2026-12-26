using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// A form that is saved while the package is read again, and the other way round: the reading replaces every object the forms
/// work with, so one waits for the other. The rest of the session is tested without a database.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class EditorSessionPostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private static readonly StructureResult Done = new(null, []);

    private async Task<(AsyncServiceScope Scope, Package Seeded, EditorSession Session)> OpenSession(Func<Task>? beforeEachReading = null)
    {
        var seeded = await PackageLayout.Seed(Factory, "1[Б1(b1)]");
        var scope = Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var reads = EditorReads.Of(seeded.Id, services.GetRequiredService<IDbContextFactory<QuestionsHubDbContext>>(), services.GetRequiredService<PackageResultsService>());
        var package = (await reads.Package())!;
        var gated = reads with
        {
            Package = async () =>
            {
                await (beforeEachReading?.Invoke() ?? Task.CompletedTask);
                return await reads.Package();
            }
        };
        return (scope, seeded, new EditorSession(package, [], gated, services.GetRequiredService<PackageManagementService>(), NullLogger.Instance));
    }

    private Task<Package> Saved(Package package) => Read(db => db.Packages.AsNoTracking().Include(p => p.Tours).ThenInclude(t => t.Blocks).ThenInclude(b => b.Questions)
        .AsSplitQuery().SingleAsync(p => p.Id == package.Id));

    [SkippableFact]
    public async Task ASave_WaitsUntilThePackageIsReadAgain()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (scope, seeded, session) = await OpenSession(() => reading.Task);
        await using var _ = scope;
        var (tour, block, question) = (session.Package.Tours[0], session.Package.Tours[0].Blocks[0], session.Package.Tours[0].Questions[0]);

        var change = session.ChangeStructure("Зміна...", "Змінено", _ => Task.FromResult(Done));
        // The user goes on typing in what the page still shows
        (session.Package.Title, tour.Preamble, block.Name, question.Text) = ("Назва", "Преамбула", "Блок", "Текст");
        Task[] saves = [session.SaveCard(), session.SaveTour(tour), session.SaveBlock(block), session.SaveQuestion(question)];
        await Task.Delay(100);
        (await Saved(seeded)).Title.Should().Be("Структура");
        saves.Should().OnlyContain(s => !s.IsCompleted);
        reading.SetResult();
        await Task.WhenAll([change, .. saves]);

        session.Package.Tours[0].Should().NotBeSameAs(tour);
        var saved = await Saved(seeded);
        (saved.Title, saved.Tours[0].Preamble, saved.Tours[0].Blocks[0].Name, saved.Tours[0].Blocks[0].Questions[0].Text)
            .Should().Be(("Назва", "Преамбула", "Блок", "Текст"), "each form is saved from the object it was typed into");
        session.SaveStatus.Should().Be("Збережено");
    }

    [SkippableFact]
    public async Task TheReading_WaitsUntilAFormIsSaved()
    {
        var readings = 0;
        var (scope, seeded, session) = await OpenSession(() =>
        {
            readings++;
            return Task.CompletedTask;
        });
        await using var _ = scope;

        Task save, change;
        using (var other = Factory.Services.CreateScope())
        {
            var db = other.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            var strategy = db.Database.CreateExecutionStrategy();
            (save, change) = await strategy.ExecuteAsync(async () =>
            {
                // The save waits for this lock on the row
                await using var transaction = await db.Database.BeginTransactionAsync();
                await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Packages" WHERE "Id" = {seeded.Id} FOR UPDATE""");
                session.Package.Title = "Назва";
                var saving = session.SaveCard();
                session.IsSaving.Should().BeTrue();
                var changing = session.ChangeStructure("Зміна...", "Змінено", _ => Task.FromResult(Done));
                await Task.Delay(200);
                (saving.IsCompleted, changing.IsCompleted, readings).Should().Be((false, false, 0));
                await transaction.CommitAsync();
                return (saving, changing);
            });
        }
        await Task.WhenAll(save, change);

        (readings, session.IsSaving, session.Package.Title).Should().Be((1, false, "Назва"));
        // It was read with the title that was saved, so nothing is left to save
        session.SaveStatus = null;
        await session.SaveCard();
        session.SaveStatus.Should().BeNull();
    }
}
