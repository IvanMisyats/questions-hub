using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// Engine behaviour that only a real PostgreSQL shows: unsaved entities keep id 0 (temporary keys
/// live in the change tracker), generated ids after saving, and Cyrillic case-insensitive matching.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class ChangesetEnginePostgresTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    private static async Task<(ChangesetEngine Engine, Package Package)> Open(QuestionsHubDbContext context, int packageId)
    {
        var package = await context.Packages.WithEditableGraph().FirstAsync(p => p.Id == packageId);
        var engine = new ChangesetEngine(context, package, new PackageRenumberingService());
        return (engine, package);
    }

    private static async Task Apply(ChangesetEngine engine, string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        await engine.Apply(ChangesetParser.Parse(document.RootElement));
    }

    [SkippableFact]
    public async Task SharedEditors_CopiesEveryNewUnsavedAuthor()
    {
        await using var factory = CreateFactory();
        var seeded = await TestData.CreatePackage(factory, ownerId: null);
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var (engine, package) = await Open(context, seeded.Id);
        var tour1 = package.Tours.OrderBy(t => t.OrderIndex).First();
        var block = package.Tours.SelectMany(t => t.Blocks).Single();
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await Apply(engine, $$"""
            [ { "op": "setTourEditors", "tourId": {{tour1.Id}}, "authors": [ { "firstName": "Перший", "lastName": "{{suffix}}" } ] },
              { "op": "setBlockEditors", "blockId": {{block.Id}}, "authors": [ { "firstName": "Другий", "lastName": "{{suffix}}" } ] },
              { "op": "setSharedEditors", "value": true } ]
            """);

        package.PackageEditors.Should().HaveCount(2, "both new authors still have id 0 and must not be merged");
        package.PackageEditors.Should().OnlyContain(a => a.Id == 0);

        await context.SaveChangesAsync();
        var dtos = ChangeFormatter.ToDtos(engine.Changes, package);
        dtos.Single(c => c.Entity == "package" && c.Field == "editors").After!.AsArray()
            .Select(a => a!["id"]).Should().OnlyContain(id => id != null, "ids are real once saved");
    }

    [SkippableFact]
    public async Task DryRunDiff_ReportsNewAuthorsWithoutIds()
    {
        await using var factory = CreateFactory();
        var seeded = await TestData.CreatePackage(factory, ownerId: null);
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var (engine, package) = await Open(context, seeded.Id);
        var question = package.Tours.SelectMany(t => t.Questions).First();

        await Apply(engine, $$"""[ { "op": "setQuestionAuthors", "questionId": {{question.Id}}, "authors": [ { "firstName": "Без", "lastName": "Id{{Guid.NewGuid():N}}" } ] } ]""");

        var dtos = ChangeFormatter.ToDtos(engine.Changes, package);
        dtos.Single().After!.AsArray().Single()!["id"].Should().BeNull();
    }

    [SkippableFact]
    public async Task DryRun_ReportsCreatedEntitiesWithoutIds()
    {
        await using var factory = CreateFactory();
        var seeded = await PackageLayout.Seed(factory, "1[a1 a2] 2[Б1(b1)]");
        using var scope = factory.Services.CreateScope();
        var (engine, package) = await Open(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>(), seeded.Id);

        await Apply(engine, $$"""[ { "op": "addQuestion", "tourId": {{seeded.TourIds()["1"]}}, "set": { "text": "Т", "answer": "В" } } ]""");

        var added = ChangeFormatter.ToDtos(engine.Changes, package).Single(c => c.Kind == "added");
        added.Id.Should().BeNull();
        added.Snapshot!["id"].Should().BeNull();
        added.Label.Should().Be("Тур 1, запитання 3");
    }

    [SkippableFact]
    public async Task DryRun_OfANewTour_ReportsNoIdForIt_NorForItsQuestions()
    {
        await using var factory = CreateFactory();
        var seeded = await PackageLayout.Seed(factory, "1[a1]");
        using var scope = factory.Services.CreateScope();
        var (engine, package) = await Open(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>(), seeded.Id);

        await Apply(engine, """[ { "op": "addTour", "questions": [ { "set": { "text": "Т", "answer": "В" } } ] } ]""");

        var tour = ChangeFormatter.ToDtos(engine.Changes, package).Single(c => c is { Kind: "added", Entity: "tour" });
        tour.Id.Should().BeNull();
        tour.Snapshot!["id"].Should().BeNull();
        var question = tour.Snapshot["questions"]!.AsArray().Should().ContainSingle().Which!;
        question["id"].Should().BeNull();
        question["tourId"].Should().BeNull();
    }

    [SkippableFact]
    public async Task DryRun_OfEveryBlockOperation_WritesNothing_AndReportsNewBlocksWithoutIds()
    {
        await using var factory = CreateFactory();
        const string layout = "1[А(q1 q2 q3) Б(q4)] 2[q5]";
        var seeded = await PackageLayout.Seed(factory, layout);
        var (tours, blocks, questions) = (seeded.TourIds(), seeded.BlockIds(), seeded.QuestionIds());

        using (var scope = factory.Services.CreateScope())
        {
            var (engine, package) = await Open(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>(), seeded.Id);
            await Apply(engine, $$"""
                [ { "op": "addBlock", "tourId": {{tours["2"]}}, "set": { "name": "В" } },
                  { "op": "addBlock", "tourId": {{tours["1"]}}, "position": 0, "questionIds": [ {{questions["q1"]}}, {{questions["q4"]}} ] },
                  { "op": "deleteBlock", "blockId": {{blocks["Б"]}} },
                  { "op": "moveBlock", "blockId": {{blocks["А"]}}, "position": 0 } ]
                """);

            var preview = ChangeFormatter.ToDtos(engine.Changes, package);
            preview.Where(c => c.Kind == "added").Should().HaveCount(2)
                .And.OnlyContain(c => c.Id == null && c.Snapshot!["id"] == null);
            preview.Single(c => c.Kind == "deleted").Id.Should().Be(blocks["Б"]);
            preview.Where(c => c.Field == "location" && c.OperationIndex == 1)
                .Should().NotBeEmpty().And.OnlyContain(c => c.After!["blockId"] == null, "a new block has no id in a dry run");
        }

        (await PackageLayout.Of(factory, seeded.Id)).Should().Be(layout);
    }

    [SkippableFact]
    public async Task WithoutSave_NothingIsPersisted_NotEvenNewAuthorsOrTags()
    {
        await using var factory = CreateFactory();
        var seeded = await TestData.CreatePackage(factory, ownerId: null);
        var questionId = seeded.Tours[0].Questions[0].Id;
        var suffix = Guid.NewGuid().ToString("N")[..12];

        using (var scope = factory.Services.CreateScope())
        {
            var (engine, package) = await Open(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>(), seeded.Id);
            await Apply(engine, $$"""
                [ { "op": "updateQuestion", "questionId": {{questionId}}, "set": { "text": "Змінено" } },
                  { "op": "setQuestionAuthors", "questionId": {{questionId}}, "authors": [ { "firstName": "Тимчасовий", "lastName": "{{suffix}}" } ] },
                  { "op": "setTags", "tags": [ "тимчасовий {{suffix}}" ] },
                  { "op": "setNumberingMode", "mode": "perTour" } ]
                """);
            engine.Changes.Should().NotBeEmpty();
            ChangeFormatter.ToDtos(engine.Changes, package)
                .Single(c => c.Field == "authors").After!.AsArray().Single()!["id"].Should().BeNull("not saved, no id yet");
        }

        using var checkScope = factory.Services.CreateScope();
        var check = checkScope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        (await check.Questions.SingleAsync(q => q.Id == questionId)).Text.Should().Be("Перше питання");
        (await check.Authors.AnyAsync(a => a.LastName == suffix)).Should().BeFalse();
        (await check.Tags.AnyAsync(t => t.Name.EndsWith(suffix))).Should().BeFalse();
        (await check.Packages.SingleAsync(p => p.Id == seeded.Id)).NumberingMode.Should().Be(QuestionNumberingMode.Global);
    }

    [SkippableFact]
    public async Task Tags_MatchCyrillicCaseInsensitively_InPostgres()
    {
        await using var factory = CreateFactory();
        var seeded = await TestData.CreatePackage(factory, ownerId: null);
        var tagName = $"Кубок{Guid.NewGuid():N}"[..20];
        using (var seedScope = factory.Services.CreateScope())
        {
            var seedContext = seedScope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            seedContext.Tags.Add(new Tag { Name = tagName });
            await seedContext.SaveChangesAsync();
        }

        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var (engine, package) = await Open(context, seeded.Id);

        var upperName = tagName.ToUpperInvariant();
        await Apply(engine, $$"""[ { "op": "setTags", "tags": [ "{{upperName}}" ] } ]""");
        await context.SaveChangesAsync();

        package.Tags.Should().ContainSingle().Which.Name.Should().Be(tagName, "the existing tag is reused");
        (await context.Tags.CountAsync(t => t.Name == tagName)).Should().Be(1);
        (await context.Tags.AnyAsync(t => t.Name == upperName)).Should().BeFalse("no upper-case duplicate was created");
    }
}
