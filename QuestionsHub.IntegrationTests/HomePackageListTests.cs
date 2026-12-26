using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The package list of the home page has one rendering, reached in two ways: as a part of the page, and as the
/// fragment <c>/api/packages/list</c> that home-filters.js puts in its place when a filter or the page changes.
/// The tests share one database, so each narrows the list to its own packages with a tag of its own.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed partial class HomePackageListTests(PostgresFixture database)
{
    private const string AllPackages = "Пакетів на сайті ";
    private const string Found = "Знайдено ";
    private const string NoPackages = "Поки немає пакетів. Слідкуйте за оновленнями.";
    private const string NothingFound = "За вашим запитом нічого не знайдено.";

    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    [SkippableTheory]
    [InlineData("")]
    [InlineData("&sort=PlayedFrom&dir=Asc")]
    [InlineData("&type=shvager")]
    public async Task Pages_HaveNoRepeatsAndNoGaps_AndEqualThePageItself(string parameters)
    {
        await using var factory = CreateFactory();
        var type = parameters.Contains("shvager", StringComparison.Ordinal) ? PackageType.Shvager : PackageType.Www;
        var (tagId, expected) = await Seed(factory, 30, (package, i) =>
        {
            package.Type = type;
            package.PublicationDate = new DateTime(2020, 1, 31, 0, 0, 0, DateTimeKind.Utc).AddDays(-i);
            package.PlayedFrom = new DateOnly(2019, 1, 1).AddDays(i);
        });
        using var browser = TestBrowser.Create(factory);

        var pages = new List<int>();
        foreach (var page in new[] { "", "&page=2" })
        {
            var query = $"?tag={tagId}{parameters}{page}";
            var fragment = await GetFragment(browser, query);
            PackageIds(await browser.GetStringAsync("/" + query)).Should().Equal(PackageIds(fragment), query);
            Text(fragment).Should().Contain(Found + "30 пакетів", "the header counts the whole list, not the page");
            pages.AddRange(PackageIds(fragment));
        }

        pages.Should().Equal(expected, "24 on the first page and the other 6 on the second, in order");
        PackageIds(await GetFragment(browser, $"?tag={tagId}{parameters}")).Should().HaveCount(24);
        PackageIds(await GetFragment(browser, $"?tag={tagId}{parameters}&page=3")).Should().BeEmpty();
    }

    /// <summary>Byte for byte, icons' fingerprinted addresses and the pager's links included, whoever asks.</summary>
    [SkippableTheory]
    [InlineData(null)]
    [InlineData("User")]
    [InlineData("Editor")]
    [InlineData("Admin")]
    public async Task TheSameAddress_GivesTheSameHtml(string? role)
    {
        await using var factory = CreateFactory();
        var (tagId, _) = await Seed(factory, 30, (package, i) =>
        {
            package.Title = $"<b>Кубок</b> & \"друзі\" {i}";
            package.Description = "Опис <script>alert(1)</script>";
            package.PublicationDate = DateTime.UtcNow.AddDays(-i);
            package.PlayedFrom = new DateOnly(2025, 1, 1);
            package.PlayedTo = new DateOnly(2025, 3, 1);
            package.PackageEditors = [new Author { FirstName = "Редактор", LastName = Guid.NewGuid().ToString("N")[..12] }];
            package.ResultsSources =
            [
                new ResultsSource { Url = $"https://example.com/{Guid.NewGuid():N}", LoadedAt = DateTime.UtcNow, TeamsCount = 1, CreatedAt = DateTime.UtcNow }
            ];
        });
        using var browser = TestBrowser.Create(factory);
        if (role != null)
        {
            var user = await TestBrowser.CreateUser(factory, role == "User" ? null : role);
            await TestBrowser.Login(browser, user.Email, user.Password);
        }

        string[] queries =
        [
            "", "?type=shvager", $"?tag={tagId}", $"?tag={tagId}&page=2",
            $"?search=%D0%9A%D1%83%D0%B1%D0%BE%D0%BA%3C&tag={tagId}", $"?search=%22&tag={tagId}&sort=PlayedFrom&dir=Asc",
            "?editor=2147483647", "?page=100000",
            "?page=abc", "?page=2147483647", "?editor=x&tag=x", "?type=7&sort=7&dir=7", "?search=%20", // ignored, not an error
        ];
        foreach (var query in queries)
        {
            var fragment = await GetFragment(browser, query);

            (await browser.GetStringAsync("/" + query)).Should().Contain(fragment, query);
        }

        var list = await GetFragment(browser, $"?tag={tagId}");
        list.Should().NotContain("<script>").And.NotContain("<b>Кубок");
        list.Should().MatchRegex("""<use href="icons\.\w+\.svg#i-bar-chart">""", "the same sprite as on the page, not a second download");
        WebUtility.HtmlDecode(list).Should().Contain("січень – березень 2025");
    }

    [SkippableFact]
    public async Task Texts_EveryActiveFilterCountsAsASearch()
    {
        await using var factory = CreateFactory();
        var name = Guid.NewGuid().ToString("N");
        var editor = new Author { FirstName = "Редактор", LastName = name };
        var (tagId, _) = await Seed(factory, 1, (package, _) => (package.Title, package.PackageEditors) = ($"Кубок {name}", [editor]));
        var (unusedTagId, _) = await Seed(factory, 0);
        using var browser = TestBrowser.Create(factory);

        foreach (var path in new[] { "/", "/api/packages/list" })
        {
            foreach (var query in new[] { "", "?type=shvager", "?sort=PlayedFrom&dir=Asc", "?search=%20%20" })
                (await GetText(browser, path + query)).Should().Contain(AllPackages, path + query).And.NotContain(Found, path + query);

            foreach (var query in new[] { $"?tag={tagId}", $"?editor={editor.Id}", $"?search={name}" })
                (await GetText(browser, path + query)).Should().Contain(Found + "1 пакетів", path + query).And.NotContain(AllPackages, path + query);

            foreach (var query in new[] { $"?tag={unusedTagId}", "?editor=2147483647", $"?search={name}{name}" })
                (await GetText(browser, path + query)).Should().Contain(Found + "0 пакетів", path + query)
                    .And.Contain(NothingFound, path + query).And.Contain("Скинути фільтри", path + query).And.NotContain(NoPackages, path + query);

            // An empty list without a filter: here a page beyond the last one
            (await GetText(browser, $"{path}?page=100000")).Should().Contain(AllPackages, path)
                .And.Contain(NoPackages, path).And.NotContain(NothingFound, path);
        }
    }

    [SkippableFact]
    public async Task AccessLevels_AreTheSameInTheFragment()
    {
        await using var factory = CreateFactory();
        var owner = await TestBrowser.CreateUser(factory, "Editor");
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var user = await TestBrowser.CreateUser(factory, role: null);
        var admin = await TestBrowser.CreateUser(factory, "Admin");
        var (tagId, ids) = await Seed(factory, 5, (package, i) =>
        {
            package.OwnerId = owner.Id;
            package.PublicationDate = new DateTime(2020, 1, 31, 0, 0, 0, DateTimeKind.Utc).AddDays(-i);
            (package.AccessLevel, package.Status) = i switch
            {
                0 => (PackageAccessLevel.All, PackageStatus.Published),
                1 => (PackageAccessLevel.RegisteredOnly, PackageStatus.Published),
                2 => (PackageAccessLevel.EditorsOnly, PackageStatus.Published),
                3 => (PackageAccessLevel.All, PackageStatus.Draft),
                _ => (PackageAccessLevel.All, PackageStatus.Archived),
            };
        });

        foreach (var (visitor, visible) in new (TestUser?, int)[] { (null, 1), (user, 2), (editor, 3), (owner, 3), (admin, 3) })
        {
            using var browser = TestBrowser.Create(factory);
            if (visitor != null)
                await TestBrowser.Login(browser, visitor.Email, visitor.Password);

            var fragment = await GetFragment(browser, $"?tag={tagId}");

            PackageIds(fragment).Should().Equal(ids.Take(visible), $"the visitor sees {visible} of the packages");
            Text(fragment).Should().Contain($"{Found}{visible} пакетів", "the count must not tell about the hidden ones");
            PackageIds(await browser.GetStringAsync($"/?tag={tagId}")).Should().Equal(ids.Take(visible));
        }
    }

    /// <summary>The home list has no heart buttons (docs/FAVORITES_PLAN.md, decision 5), on either path.</summary>
    [SkippableFact]
    public async Task Fragment_IsOnlyTheList()
    {
        await using var factory = CreateFactory();
        var (tagId, _) = await Seed(factory, 1);
        var user = await TestBrowser.CreateUser(factory, role: null);
        using var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, user.Email, user.Password);

        using var response = await browser.GetAsync($"/api/packages/list?tag={tagId}");
        var html = await response.Content.ReadAsStringAsync();

        response.Content.Headers.ContentType!.ToString().Should().Be("text/html; charset=utf-8");
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
        html.TrimStart().Should().StartWith("<div id=\"results-header\"");
        html.Should().Contain("id=\"packages-section\"")
            .And.NotContain("<html").And.NotContain("page-state").And.NotContain("<!--Blazor").And.NotContain("fav-btn");
        (await browser.GetStringAsync($"/?tag={tagId}")).Should().NotContain("fav-btn");
    }

    /// <summary>
    /// A tab opened before the list became HTML asks for the JSON it knew: it must get an error, for which its script
    /// shows a message with a reload link, and not a list it can't read.
    /// </summary>
    [SkippableFact]
    public async Task FormerJsonAddress_IsNotFound()
    {
        await using var factory = CreateFactory();
        using var browser = TestBrowser.Create(factory);

        using var response = await browser.GetAsync("/api/packages/search?type=Www");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task<string> GetFragment(HttpClient browser, string query)
    {
        using var response = await browser.GetAsync("/api/packages/list" + query);
        response.StatusCode.Should().Be(HttpStatusCode.OK, query);
        return (await response.Content.ReadAsStringAsync()).Trim();
    }

    private static async Task<string> GetText(HttpClient browser, string url) => Text(await browser.GetStringAsync(url));

    /// <summary>What a visitor reads: without tags and entities (tags carry the attributes of scoped CSS).</summary>
    private static string Text(string html) => WebUtility.HtmlDecode(HtmlTag().Replace(html, ""));

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex HtmlTag();

    /// <summary>The packages of the cards, in order. Only the cards link to a package on the home page.</summary>
    private static List<int> PackageIds(string html) =>
        CardLink().Matches(html).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();

    [GeneratedRegex("href=\"/package/(\\d+)\"")]
    private static partial Regex CardLink();

    /// <summary>Published packages with a new tag of their own; returns the tag and the ids in the order of creation.</summary>
    private static async Task<(int TagId, List<int> PackageIds)> Seed(
        QuestionsHubAppFactory factory, int count, Action<Package, int>? configure = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var tag = new Tag { Name = Guid.NewGuid().ToString("N") };
        db.Tags.Add(tag);
        var packages = Enumerable.Range(0, count).Select(i =>
        {
            var package = new Package { Title = $"Пакет {i}", Status = PackageStatus.Published, PackageEditors = [], Tags = [tag] };
            configure?.Invoke(package, i);
            return package;
        }).ToList();
        db.Packages.AddRange(packages);
        await db.SaveChangesAsync();
        return (tag.Id, packages.Select(p => p.Id).ToList());
    }
}
