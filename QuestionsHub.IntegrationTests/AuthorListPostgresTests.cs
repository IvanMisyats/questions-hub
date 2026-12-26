using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The authors list: its numbers against those of the author's own page, the name search and the order of names. The database is
/// shared, so every test searches for its own unique last name. The rules of counting: <see cref="AuthorServicePostgresTests"/>.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class AuthorListPostgresTests(PostgresFixture database)
{
    private static readonly PackageAccessContext Anonymous = new(false, false, false, null);

    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

    private Author NewAuthor(string firstName, string lastName = "Прізвище") =>
        new() { FirstName = firstName, LastName = $"{lastName}{_suffix}" };

    private static Tour NewTour(Author[] editors, params Author[] questionAuthors) => new()
    {
        Number = "1",
        Editors = [.. editors],
        Questions = [.. questionAuthors.Select((a, i) => new Question { OrderIndex = i, Number = "1", Text = "Т", Answer = "В", Authors = [a] })]
    };

    private static Package NewPackage(PackageType type, params Tour[] tours)
    {
        foreach (var (position, tour) in tours.Index())
            tour.OrderIndex = position;
        return new() { Title = "Пакет", Type = type, Status = PackageStatus.Published, Tours = [.. tours] };
    }

    private static async Task Save(IServiceScope scope, params Package[] packages)
    {
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        db.Packages.AddRange(packages);
        await db.SaveChangesAsync();
    }

    [SkippableFact]
    public async Task Counts_AreTheSameAsOnTheAuthorsOwnPage()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<AuthorService>();
        var (tour, block, shared, writer) = (NewAuthor("Тур"), NewAuthor("Блок"), NewAuthor("Пакет"), NewAuthor("Запитання"));

        var mixed = NewPackage(PackageType.Www, NewTour([tour], writer, writer, tour), NewTour([tour, block], block),
            new Tour { Number = "3", Blocks = [new Block { Editors = [block, tour] }] });
        var together = NewPackage(PackageType.Www, NewTour([], shared));
        together.SharedEditors = true;
        together.PackageEditors = [shared, tour];
        var notShared = NewPackage(PackageType.Www, NewTour([], writer));
        notShared.PackageEditors = [writer];
        var restricted = NewPackage(PackageType.Www, NewTour([tour, writer], tour, writer));
        restricted.AccessLevel = PackageAccessLevel.EditorsOnly;
        var draft = NewPackage(PackageType.Www, NewTour([tour], tour));
        draft.Status = PackageStatus.Draft;
        await Save(scope, mixed, together, notShared, restricted, draft,
            NewPackage(PackageType.Shvager, NewTour([tour], tour, tour), NewTour([tour, block], block)));

        foreach (var access in new[] { Anonymous, new PackageAccessContext(false, true, true, "editor"), new PackageAccessContext(true, false, true, "admin") })
        {
            var list = await service.GetAuthorsWithCountsPaginated(access, searchQuery: _suffix);

            list.Items.Should().HaveCount(4);
            foreach (var item in list.Items)
            {
                var own = await service.GetAuthorStatistics(item.Id, access);
                own.Should().BeEquivalentTo(
                    new { item.WwwQuestionCount, item.WwwPackageCount, item.ShvagerQuestionCount, item.ShvagerPackageCount },
                    "{0}, {1}", item.FullName, access);
            }
        }

        // The numbers themselves, so that both can't be wrong in the same way
        var anonymous = await service.GetAuthorsWithCountsPaginated(Anonymous, searchQuery: _suffix);
        anonymous.Items.Select(a => (a.FirstName, a.WwwPackageCount, a.WwwQuestionCount, a.ShvagerPackageCount, a.ShvagerQuestionCount))
            .Should().Equal(("Тур", 2, 1, 1, 2), ("Блок", 1, 1, 1, 1), ("Пакет", 1, 1, 0, 0), ("Запитання", 0, 3, 0, 0));
    }

    [SkippableFact]
    public async Task Search_MatchesTheStartOfEitherName_OrAnyPartOfTheFullName_IgnoringCase()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<AuthorService>();
        var (olena, ihor) = (NewAuthor("Олена", "Їжак"), NewAuthor("Ігор", "Яворів"));
        await Save(scope, NewPackage(PackageType.Www, NewTour([olena, ihor])));

        async Task<IEnumerable<int>> Find(string query) =>
            (await service.GetAuthorsWithCountsPaginated(Anonymous, searchQuery: query)).Items.Select(a => a.Id);

        (await Find($"їЖАК{_suffix}")).Should().Equal(olena.Id);
        (await Find($"  лена їжак{_suffix} ")).Should().Equal(olena.Id);
        (await Find($"{_suffix}")).Should().BeEquivalentTo([olena.Id, ihor.Id]);
        (await Find($"немає{_suffix}")).Should().BeEmpty();
    }

    /// <summary>The list and the picker of the editor.</summary>
    [SkippableTheory]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("\\")]
    public async Task Search_TakesWildcardsLiterally(string wildcard)
    {
        var contexts = database.EmptyDatabase();
        var service = new AuthorService(contexts);
        var (literal, other) = (NewAuthor("Олена", $"{wildcard}я"), NewAuthor("Ігор", "ня"));
        await using (var db = contexts.CreateDbContext())
        {
            db.Packages.Add(NewPackage(PackageType.Www, NewTour([literal, other])));
            await db.SaveChangesAsync();
        }

        using var scope = new AssertionScope();
        (await service.GetAuthorsWithCountsPaginated(Anonymous, searchQuery: $"{wildcard}я{_suffix}")).Items.Select(a => a.Id).Should().Equal(literal.Id);
        (await service.SearchAuthors($"{wildcard}я{_suffix}")).Select(a => a.Id).Should().Equal(literal.Id);
        (await service.SearchAuthors($"олена {wildcard}Я{_suffix}")).Select(a => a.Id).Should().Equal(literal.Id);
    }

    [SkippableFact]
    public async Task EqualCounts_AreOrderedByName_AcrossPages()
    {
        database.SkipIfUnavailable();
        await using var factory = new QuestionsHubAppFactory(database);
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<AuthorService>();
        Author[] equal = [NewAuthor("Віра", "Бойко"), NewAuthor("Ганна", "Адамчук"), NewAuthor("Анна", "Бойко"), NewAuthor("Дарина", "Вовк")];
        var top = NewAuthor("Яна", "Яценко");
        await Save(scope, NewPackage(PackageType.Www, NewTour([.. equal, top], top)));

        var pages = new List<AuthorListResult>();
        for (var page = 1; page <= 3; page++)
            pages.Add(await service.GetAuthorsWithCountsPaginated(Anonymous, page, pageSize: 2, searchQuery: _suffix));

        pages.SelectMany(p => p.Items).Select(a => a.FirstName).Should().Equal("Яна", "Ганна", "Анна", "Віра", "Дарина");
        pages.Select(p => (p.Items.Count, p.TotalCount)).Should().Equal((2, 5), (2, 5), (1, 5));
    }
}
