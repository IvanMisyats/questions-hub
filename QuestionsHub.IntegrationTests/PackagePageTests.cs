using System.Data.Common;
using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The package page loads its package with one statement per collection. The page must not show it: lists without a
/// position of their own keep a fixed order, and an edit made between two statements doesn't mix into the page.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed partial class PackagePageTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory(IInterceptor? interceptor = null)
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database, configureServices: services =>
        {
            if (interceptor != null)
                services.ConfigureDbContext<QuestionsHubDbContext>(options => options.AddInterceptors(interceptor));
        });
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditorsAuthorsAndTags_AreListedById(bool sharedEditors)
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, PackageStatus.Published);
        var suffix = Guid.NewGuid().ToString("N")[..12];
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            await db.Packages.Where(p => p.Id == package.Id).ExecuteUpdateAsync(p => p.SetProperty(x => x.SharedEditors, sharedEditors));

            // By id the names go backwards, and the links are stored in a third order: neither may decide
            List<int> people = [], tags = [];
            foreach (var name in new[] { "Яна", "Марко", "Андрій" })
            {
                var author = new Author { FirstName = name, LastName = suffix };
                var tag = new Tag { Name = $"{name}-{suffix}" };
                db.AddRange(author, tag);
                await db.SaveChangesAsync();
                people.Add(author.Id);
                tags.Add(tag.Id);
            }

            await db.Database.ExecuteSqlAsync($"""DELETE FROM "TourEditors" WHERE "ToursId" IN (SELECT "Id" FROM "Tours" WHERE "PackageId" = {package.Id})""");
            await db.Database.ExecuteSqlAsync($"""DELETE FROM "BlockEditors" WHERE "BlocksId" IN (SELECT b."Id" FROM "Blocks" b JOIN "Tours" t ON t."Id" = b."TourId" WHERE t."PackageId" = {package.Id})""");
            await db.Database.ExecuteSqlAsync($"""DELETE FROM "QuestionAuthors" WHERE "QuestionsId" IN (SELECT q."Id" FROM "Questions" q JOIN "Tours" t ON t."Id" = q."TourId" WHERE t."PackageId" = {package.Id})""");
            foreach (var i in new[] { 1, 2, 0 })
            {
                await db.Database.ExecuteSqlAsync($"""INSERT INTO "PackageEditors" ("PackagesId", "PackageEditorsId") VALUES ({package.Id}, {people[i]})""");
                await db.Database.ExecuteSqlAsync($"""INSERT INTO "PackageTags" ("PackagesId", "TagsId") VALUES ({package.Id}, {tags[i]})""");
                await db.Database.ExecuteSqlAsync($"""INSERT INTO "TourEditors" ("ToursId", "EditorsId") SELECT "Id", {people[i]} FROM "Tours" WHERE "PackageId" = {package.Id}""");
                await db.Database.ExecuteSqlAsync($"""INSERT INTO "BlockEditors" ("BlocksId", "EditorsId") SELECT b."Id", {people[i]} FROM "Blocks" b JOIN "Tours" t ON t."Id" = b."TourId" WHERE t."PackageId" = {package.Id}""");
                await db.Database.ExecuteSqlAsync($"""INSERT INTO "QuestionAuthors" ("QuestionsId", "AuthorsId") SELECT q."Id", {people[i]} FROM "Questions" q JOIN "Tours" t ON t."Id" = q."TourId" WHERE t."PackageId" = {package.Id}""");
            }
        }

        using var browser = TestBrowser.Create(factory);
        var html = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}");

        var expected = $"Яна {suffix}, Марко {suffix}, Андрій {suffix}";
        Lists(html, "Редактори:</strong>", "</p>").Should().Equal(expected);
        Lists(html, "Редактори туру:</strong>", "</p>").Should().Equal(expected);
        Lists(html, "Редактори блоку:</strong>", "</p>").Should().Equal(expected);
        Lists(html, "Автор(и):</span>", "</div>").Should().Equal(expected, expected, expected);
        TagLink().Matches(html).Select(m => m.Groups[1].Value).Should().Equal($"Яна-{suffix}", $"Марко-{suffix}", $"Андрій-{suffix}");
    }

    [SkippableFact]
    public async Task QuestionAddedWhileThePageLoads_LeavesTheAuthorsOfTheOthers()
    {
        var edit = new BeforeAuthorsAreRead();
        await using var factory = CreateFactory(edit);
        var package = await TestData.CreatePackage(factory, ownerId: null, PackageStatus.Published);
        var tour = package.Tours.Single(t => t.OrderIndex == 0);
        var author = tour.Editors.Single();
        using var browser = TestBrowser.Create(factory);

        // The new question comes before the last tour: a split query that met its author without having read the
        // question itself would leave every later question without authors.
        edit.Action = async () =>
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Attach(author);
            db.Questions.Add(new Question
            {
                TourId = tour.Id, OrderIndex = 2, Number = "4", Text = "Додане питання", Answer = "Відповідь 4", Authors = [author]
            });
            await db.SaveChangesAsync();
        };
        var during = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}");
        var after = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}");

        edit.Fired.Should().Be(1, "the question was added between the statements of the first page");
        during.Should().NotContain("Додане питання");
        Lists(during, "Автор(и):</span>", "</div>").Should().Equal(Enumerable.Repeat(author.FullName, 3));
        after.Should().Contain("Додане питання");
        Lists(after, "Автор(и):</span>", "</div>").Should().Equal(Enumerable.Repeat(author.FullName, 4));
    }

    /// <summary>The visible text of every fragment between <paramref name="start"/> and <paramref name="end"/>.</summary>
    private static List<string> Lists(string html, string start, string end) =>
        html.Split(start).Skip(1)
            .Select(rest => MarkupOrSpace().Replace(rest[..rest.IndexOf(end, StringComparison.Ordinal)], " "))
            .Select(text => WebUtility.HtmlDecode(text).Replace(" ,", ",", StringComparison.Ordinal).Trim())
            .ToList();

    [GeneratedRegex(@"(<[^>]*>|\s)+")]
    private static partial Regex MarkupOrSpace();

    [GeneratedRegex("<a href=\"/\\?tag=\\d+\"[^>]*>([^<]*)</a>")]
    private static partial Regex TagLink();

    /// <summary>Runs <see cref="Action"/> once, just before the statement that reads the authors of a package's questions.</summary>
    private sealed class BeforeAuthorsAreRead : DbCommandInterceptor
    {
        public Func<Task>? Action { get; set; }
        public int Fired;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Action != null
                && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal)
                && command.CommandText.Contains("\"QuestionAuthors\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref Fired, 1) == 0)
                await Action();
            return result;
        }
    }
}
