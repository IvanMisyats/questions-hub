using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using QuestionsHub.Blazor.Infrastructure.Api;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// Who sees which package, on every place that shows packages: the tables of docs/AUTHENTICATION.md ("Package Access
/// Control") against the real pages and endpoints. The rules are written out here once more, on purpose without the app's
/// own code (<see cref="PackageAccessContext"/>), so that a change of a rule can't change what the tests expect.
/// Every package carries a word that stands nowhere else: a place shows the package when its answer holds the word.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed partial class PackageVisibilityTests(PostgresFixture database)
{
    public enum Viewer { Anonymous, Unverified, Verified, Editor, UnverifiedEditor, Admin }

    private enum Owner { None, Other, Viewer }

    /// <summary>The access levels that a viewer sees in other people's packages.</summary>
    private static readonly Dictionary<Viewer, PackageAccessLevel[]> Levels = new()
    {
        [Viewer.Anonymous] = [PackageAccessLevel.All],
        [Viewer.Unverified] = [PackageAccessLevel.All],
        [Viewer.Verified] = [PackageAccessLevel.All, PackageAccessLevel.RegisteredOnly],
        [Viewer.Editor] = [PackageAccessLevel.All, PackageAccessLevel.RegisteredOnly, PackageAccessLevel.EditorsOnly],
        [Viewer.UnverifiedEditor] = [PackageAccessLevel.All, PackageAccessLevel.EditorsOnly],
        [Viewer.Admin] = [PackageAccessLevel.All, PackageAccessLevel.RegisteredOnly, PackageAccessLevel.EditorsOnly],
    };

    /// <summary>Lists and search: published packages only, whoever asks.</summary>
    private static bool Listed(Viewer viewer, SeededPackage p) =>
        p.Status == PackageStatus.Published && (p.Owner == Owner.Viewer || Levels[viewer].Contains(p.Level));

    /// <summary>
    /// The filters: the same, but for every visitor with these levels alike, so an own package counts only if its level is open.
    /// </summary>
    private static bool Open(Viewer viewer, SeededPackage p) =>
        p.Status == PackageStatus.Published && Levels[viewer].Contains(p.Level);

    /// <summary>A direct link: archived packages too, drafts for their owner and admins.</summary>
    private static bool Viewable(Viewer viewer, SeededPackage p) =>
        viewer == Viewer.Admin || p.Owner == Owner.Viewer || (p.Status != PackageStatus.Draft && Levels[viewer].Contains(p.Level));

    /// <summary>Editing and everything that hands out the whole package.</summary>
    private static bool Editable(Viewer viewer, SeededPackage p) =>
        viewer == Viewer.Admin || (viewer is Viewer.Editor or Viewer.UnverifiedEditor && p.Owner == Owner.Viewer);

    [SkippableTheory]
    [InlineData(Viewer.Anonymous)]
    [InlineData(Viewer.Unverified)]
    [InlineData(Viewer.Verified)]
    [InlineData(Viewer.Editor)]
    [InlineData(Viewer.UnverifiedEditor)]
    [InlineData(Viewer.Admin)]
    public async Task ListsAndSearch_ShowPublishedPackages(Viewer viewer)
    {
        await using var factory = CreateFactory();
        var (browser, user) = await SignIn(factory, viewer);
        using var _ = browser;
        var seed = await Seed(factory, user?.Id);
        var expected = seed.Packages.Where(p => Listed(viewer, p)).ToList();
        expected.Should().NotBeEmpty().And.HaveCountLessThan(seed.Packages.Count);

        using var scope = new AssertionScope();
        string[] places =
        [
            $"/?tag={seed.TagId}",
            $"/api/packages/list?tag={seed.TagId}",
            $"/search/{seed.Word}",
            $"/editors?q={seed.MarkerStart}",
        ];
        foreach (var place in places)
            Names(seed, await browser.GetStringAsync(place)).Should().BeEquivalentTo(Names(expected), place);

        // The profile of an author who edited a tour, a block or the whole of every package, and wrote its questions
        foreach (var editor in new[] { seed.TourEditorId, seed.BlockEditorId, seed.PackageEditorId })
        {
            var profile = await browser.GetStringAsync($"/editor/{editor}");
            Names(seed, profile).Should().BeEquivalentTo(Names(expected), "the profile lists the edited packages");
            StatisticsCard().Matches(profile).First().Groups[1].Value
                .Should().Be(expected.Count.ToString(CultureInfo.InvariantCulture), "the profile counts the edited packages");
        }

        var questions = await browser.GetStringAsync($"/editor/{seed.TourEditorId}?view=questions&shown=100");
        Names(seed, questions).Should().BeEquivalentTo(Names(expected), "the profile lists the author's questions");
        StatisticsCard().Matches(questions).Last().Groups[1].Value
            .Should().Be(expected.Count.ToString(CultureInfo.InvariantCulture), "the profile counts the author's questions");
    }

    [SkippableTheory]
    [InlineData(Viewer.Anonymous)]
    [InlineData(Viewer.Unverified)]
    [InlineData(Viewer.Verified)]
    [InlineData(Viewer.Editor)]
    [InlineData(Viewer.UnverifiedEditor)]
    [InlineData(Viewer.Admin)]
    public async Task DirectLinks_ShowWhatTheViewerMayOpen(Viewer viewer)
    {
        await using var factory = CreateFactory();
        var (browser, user) = await SignIn(factory, viewer);
        using var _ = browser;
        var seed = await Seed(factory, user?.Id);
        var expected = Names(seed.Packages.Where(p => Viewable(viewer, p)));
        expected.Should().NotBeEmpty();

        using var scope = new AssertionScope();
        (await ShownAt(browser, seed, p => $"/package/{p.Id}")).Should().BeEquivalentTo(expected, "package page");
        (await ShownAt(browser, seed, p => $"/question/{p.QuestionId}")).Should().BeEquivalentTo(expected, "question page");
        (await ShownAt(browser, seed, p => $"/package/{p.Id}/results")).Should().BeEquivalentTo(expected, "results page");
    }

    /// <summary>Favorites and trainings are for users with a verified e-mail, and only of packages that they may open now.</summary>
    [SkippableTheory]
    [InlineData(Viewer.Anonymous)]
    [InlineData(Viewer.Unverified)]
    [InlineData(Viewer.Verified)]
    [InlineData(Viewer.Editor)]
    [InlineData(Viewer.UnverifiedEditor)]
    [InlineData(Viewer.Admin)]
    public async Task FavoritesAndTrainings_AreOfPackagesTheViewerMayOpen(Viewer viewer)
    {
        await using var factory = CreateFactory();
        var (browser, user) = await SignIn(factory, viewer);
        using var _ = browser;
        var seed = await Seed(factory, user?.Id);
        var expected = viewer is Viewer.Verified or Viewer.Editor or Viewer.Admin
            ? Names(seed.Packages.Where(p => Viewable(viewer, p)))
            : [];
        browser.DefaultRequestHeaders.Add("RequestVerificationToken", user == null ? "none" : await TestBrowser.GetAntiforgeryToken(browser));

        using var scope = new AssertionScope();
        foreach (var kind in new[] { "question", "package" })
        {
            (await AllowedAt(seed, async p => await browser.PutAsync($"/api/favorites/{kind}/{Id(p)}", content: null)))
                .Should().BeEquivalentTo(expected, $"adding a favorite {kind}");

            int Id(SeededPackage p) => kind == "package" ? p.Id : p.QuestionId;
        }

        (await ShownAt(browser, seed, p => $"/package/{p.Id}/training/{p.QuestionId}")).Should().BeEquivalentTo(expected, "training page");
        (await AllowedAt(seed, p => Post(browser, $"/package/{p.Id}/training/{p.QuestionId}/answer", ("part", "так"), ("timer", "Regular"))))
            .Should().BeEquivalentTo(expected, "answering in a training");

        // A favorite and an answer in every package, as if each had been open to the user once
        if (user != null)
            await SeedFavoritesAndAnswers(factory, user.Id, seed);

        (await AllowedAt(seed, p => Post(browser, $"/package/{p.Id}/training/{p.QuestionId}/verdict", ("correct", "true"))))
            .Should().BeEquivalentTo(expected, "judging an own answer");
        Names(seed, await GetPages(browser, "/favorites")).Should().BeEquivalentTo(expected, "favorite questions");
        Names(seed, await GetPages(browser, "/favorites", "?tab=packages")).Should().BeEquivalentTo(expected, "favorite packages");
        Names(seed, await GetPages(browser, "/training")).Should().BeEquivalentTo(expected, "own trainings");
    }

    [SkippableTheory]
    [InlineData(Viewer.Anonymous)]
    [InlineData(Viewer.Unverified)]
    [InlineData(Viewer.Verified)]
    [InlineData(Viewer.Editor)]
    [InlineData(Viewer.UnverifiedEditor)]
    [InlineData(Viewer.Admin)]
    public async Task EditorAndExport_AreForThoseWhoMayEdit(Viewer viewer)
    {
        await using var factory = CreateFactory();
        var (browser, user) = await SignIn(factory, viewer);
        using var _ = browser;
        var seed = await Seed(factory, user?.Id);
        var expected = Names(seed.Packages.Where(p => Editable(viewer, p)));

        using var scope = new AssertionScope();
        (await AllowedAt(seed, p => browser.GetAsync($"/api/packages/{p.Id}/export"))).Should().BeEquivalentTo(expected, "export");
        (await Where(seed, async p => (await browser.GetStringAsync($"/package/{p.Id}")).Contains($"/manage/package/{p.Id}\"", StringComparison.Ordinal)))
            .Should().BeEquivalentTo(expected, "the edit link of the package page");
        (await ShownAt(browser, seed, p => $"/manage/package/{p.Id}")).Should().BeEquivalentTo(expected, "package editor");

        // The newest packages come first, so the ones of this test are on the first pages of an admin's list too
        Names(seed, await GetPages(browser, "/manage/packages")).Should().BeEquivalentTo(expected, "«Мої пакети»");

        using (var services = factory.Services.CreateScope())
        {
            var changesets = services.ServiceProvider.GetRequiredService<PackageChangesetService>();
            (await Where(seed, p => changesets.UserCanEdit(user?.Id, p.Id))).Should().BeEquivalentTo(expected, "the change history");
        }

        (await Delete(factory, user, seed)).Should().BeEquivalentTo(expected, "deleting");
    }

    [SkippableTheory]
    [InlineData(Viewer.Editor)]
    [InlineData(Viewer.Admin)]
    public async Task AgentApi_GivesWhatTheTokensUserMayEdit(Viewer viewer)
    {
        await using var factory = CreateFactory();
        var user = await TestBrowser.CreateUser(factory, viewer.ToString());
        var seed = await Seed(factory, user.Id);
        var expected = Names(seed.Packages.Where(p => Editable(viewer, p)));
        using var agent = TestBrowser.Create(factory);
        agent.DefaultRequestHeaders.Authorization = new("Bearer", await TestData.CreateToken(factory, user.Id, TokenScope.Read));

        using var scope = new AssertionScope();
        Names(seed, await agent.GetStringAsync($"/api/v1/manage/packages?search={seed.MarkerStart}&pageSize=50"))
            .Should().BeEquivalentTo(expected, "list");
        (await ShownAt(agent, seed, p => $"/api/v1/manage/packages/{p.Id}")).Should().BeEquivalentTo(expected, "package");
        (await AllowedAt(seed, p => agent.GetAsync($"/api/v1/manage/packages/{p.Id}/export"))).Should().BeEquivalentTo(expected, "export");
        (await ForAToken(factory, user, seed)).Should().BeEquivalentTo(expected, "limiting a token to packages");

        // A token limited to packages opens those of them that its user may edit, whatever else the user may edit
        var allowed = seed.Packages.Where(p => Editable(viewer, p) && p.Status == PackageStatus.Archived).ToList();
        agent.DefaultRequestHeaders.Authorization = new("Bearer",
            await TestData.CreateToken(factory, user.Id, TokenScope.Read, allowed.Select(p => p.Id).ToArray()));
        Names(seed, await agent.GetStringAsync($"/api/v1/manage/packages?search={seed.MarkerStart}&pageSize=50"))
            .Should().BeEquivalentTo(Names(allowed), "list of a limited token");
        (await ShownAt(agent, seed, p => $"/api/v1/manage/packages/{p.Id}")).Should().BeEquivalentTo(Names(allowed), "package of a limited token");
    }

    /// <summary>
    /// The editors and the tags of the filters: of published packages whose level is open to the visitor, whoever owns them.
    /// The lists are in memory for all visitors, so they ask one after another, in both orders. The site has nothing but the
    /// packages of this test: the home page offers the 100 most popular tags, and those of other tests would push them out.
    /// </summary>
    [SkippableFact]
    public async Task Filters_OfferTheEditorsAndTagsOfOpenPackages()
    {
        await using var factory = await CreateFactoryWithOwnDatabase();
        var askers = new List<(string Name, Viewer Rights, Func<Task<string>> Editors, Func<Task<IEnumerable<string>>> Tags)>();
        var packages = new List<SeededPackage>();
        foreach (var viewer in Enum.GetValues<Viewer>())
        {
            var (browser, user) = await SignIn(factory, viewer);
            packages.AddRange((await Seed(factory, user?.Id)).Packages);
            askers.Add((viewer.ToString(), viewer, () => GetPersonal(browser, "/api/packages/editors?type=Www"), () => HomeTags(browser)));
        }

        // An application is asked with other limits than the home page's
        using var client = await CreateApiClient(factory);
        askers.Add(("public API", Viewer.Anonymous, () => GetPersonal(client, "/api/v1/editors"), async () =>
        {
            (await ApiTags(client, "?count=1")).Should().ContainSingle();
            (await ApiTags(client, "")).Should().HaveCount(10);
            return await ApiTags(client, "?count=50");
        }));

        using var scope = new AssertionScope();
        for (var round = 0; round < 2; round++, askers.Reverse())
        {
            await Invalidate(factory);
            foreach (var (name, rights, editors, tags) in askers)
            {
                var open = Names(packages.Where(p => Open(rights, p)));
                open.Should().NotBeEmpty();
                var names = await editors();
                foreach (var level in new[] { "package", "tour", "block" })
                    Names(packages.Where(p => names.Contains(level + p.Word, StringComparison.Ordinal))).Should().BeEquivalentTo(open, $"{name}, round {round}: editors of the {level}");
                var offered = (await tags()).ToHashSet();
                Names(packages.Where(p => offered.Contains("tag" + p.Word))).Should().BeEquivalentTo(open, $"{name}, round {round}: tags");
            }
        }
    }

    /// <summary>The filters chosen by the address name an editor and a tag only when the visitor is offered them.</summary>
    [SkippableTheory]
    [InlineData(Viewer.Anonymous)]
    [InlineData(Viewer.Unverified)]
    [InlineData(Viewer.Verified)]
    [InlineData(Viewer.Editor)]
    [InlineData(Viewer.UnverifiedEditor)]
    [InlineData(Viewer.Admin)]
    public async Task FiltersInTheAddress_AreNamedOnlyIfOffered(Viewer viewer)
    {
        await using var factory = await CreateFactoryWithOwnDatabase();
        var (browser, user) = await SignIn(factory, viewer);
        using var _ = browser;
        var seed = await Seed(factory, user?.Id);

        using var scope = new AssertionScope();
        foreach (var package in seed.Packages)
        {
            var page = WebUtility.HtmlDecode(await GetPersonal(browser, $"/?editor={package.OwnEditorId}&tag={package.OwnTagId}"));

            var name = Names([package]).Single();
            var editor = Open(viewer, package) ? $"Автор tour{package.Word}" : "Всі редактори";
            PageState().Match(page).Groups[1].Value.Should().Be(editor, name);
            PageState().Match(page).Groups[2].Value.Should().Be(Open(viewer, package) ? $"tag{package.Word}" : "", name);
            page.Should().Contain($"<span class=\"text-truncate\">{editor}</span>", name);

            // The card of a listed package names them as well
            page.Contains(package.Word, StringComparison.Ordinal).Should().Be(Listed(viewer, package), name);
        }
    }

    /// <summary>A change that takes a name away from a visitor counts at once, although the lists are in memory for an hour.</summary>
    [SkippableFact]
    public async Task Filters_ForgetWhatIsNoLongerOpen()
    {
        await using var factory = await CreateFactoryWithOwnDatabase();
        using var guest = TestBrowser.Create(factory);
        var (editor, user) = await SignIn(factory, Viewer.Editor);
        using var _ = editor;
        var package = (await Seed(factory, user!.Id)).Packages.Single(p => p is { Status: PackageStatus.Published, Level: PackageAccessLevel.All, Owner: Owner.Viewer });
        string[] all = ["package", "tour", "block", "tag"];
        (await Offered(guest)).Should().Equal(all);
        (await Offered(editor)).Should().Equal(all);

        // The access level, with the save of the package editor
        using (var scope = factory.Services.CreateScope())
        {
            var card = PackageCard.Of(await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().Packages.SingleAsync(p => p.Id == package.Id));
            var saved = await scope.ServiceProvider.GetRequiredService<PackageManagementService>()
                .SavePackageCard(package.Id, card, card with { AccessLevel = PackageAccessLevel.EditorsOnly });
            saved.Success.Should().BeTrue(saved.ErrorMessage);
        }

        (await Offered(guest)).Should().BeEmpty();
        (await Offered(editor)).Should().Equal(all);

        // The tags and the editors of the tour, as an agent changes them
        using var agent = TestBrowser.Create(factory);
        agent.DefaultRequestHeaders.Authorization = new("Bearer", await TestData.CreateToken(factory, user.Id));
        using var changes = JsonContent.Create(new
        {
            requestId = Guid.NewGuid(),
            operations = new object[]
            {
                new { op = "setTags", tags = Array.Empty<string>() },
                new { op = "setTourEditors", tourId = package.TourId, authors = Array.Empty<object>() }
            }
        });
        using var applied = await agent.PostAsync($"/api/v1/manage/packages/{package.Id}/changesets", changes);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        (await Offered(editor)).Should().Equal("package", "block");

        // The editors of the package, and the block, as the package editor changes them
        using (var scope = factory.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<PackageManagementService>().SetPackageEditors(package.Id, [])).Success.Should().BeTrue();
            (await Offered(editor)).Should().Equal("block");

            var block = await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().Blocks.SingleAsync(b => b.Tour.PackageId == package.Id);
            var deleted = await scope.ServiceProvider.GetRequiredService<PackageStructureService>().DeleteBlock(package.Id, block.Id);
            deleted.Refusal.Should().BeNull();
            (await Offered(editor)).Should().BeEmpty();
        }

        async Task<IEnumerable<string>> Offered(HttpClient browser)
        {
            var editors = await GetPersonal(browser, "/api/packages/editors?type=Www");
            var tags = await HomeTags(browser);
            return all.Where(kind => editors.Contains(kind + package.Word, StringComparison.Ordinal) || tags.Contains(kind + package.Word));
        }
    }

    /// <summary>An application's key opens what a guest sees in the lists, and nothing by a direct link that the lists don't show.</summary>
    [SkippableFact]
    public async Task PublicApi_GivesWhatAGuestSeesInTheLists()
    {
        await using var factory = CreateFactory();
        var seed = await Seed(factory, viewerId: null);
        var expected = Names(seed.Packages.Where(p => Listed(Viewer.Anonymous, p)));
        expected.Should().NotBeEmpty();
        using var client = await CreateApiClient(factory);

        using var scope = new AssertionScope();
        Names(seed, await client.GetStringAsync($"/api/v1/packages?tag={seed.TagId}&pageSize=50")).Should().BeEquivalentTo(expected, "list");
        Names(seed, await client.GetStringAsync($"/api/v1/search?q={seed.Word}&limit=100")).Should().BeEquivalentTo(expected, "search");
        (await ShownAt(client, seed, p => $"/api/v1/packages/{p.Id}")).Should().BeEquivalentTo(expected, "package");
    }

    /// <param name="Marker">The word that only this package has: in its title, its questions and the name of an author of its own.</param>
    /// <param name="Word">
    /// The word in the names of what else only this package has: an editor of the whole package, of its first tour
    /// (<paramref name="OwnEditorId"/>) and of its block, and a tag. The names start with "package", "tour", "block" and "tag".
    /// </param>
    private sealed record SeededPackage(
        int Id, int TourId, int QuestionId, Owner Owner, PackageStatus Status, PackageAccessLevel Level, string Marker,
        string Word, int OwnEditorId, int OwnTagId);

    /// <param name="Word">A word of every question.</param>
    /// <param name="MarkerStart">What all the markers start with.</param>
    private sealed record SeededPackages(
        List<SeededPackage> Packages, string Word, string MarkerStart, int TagId, int TourEditorId, int BlockEditorId, int PackageEditorId);

    private QuestionsHubAppFactory CreateFactory(string? connectionString = null)
    {
        database.SkipIfUnavailable();
        // The claims of a signed-in user are read anew for every request, so an e-mail set to unverified counts at once
        return new QuestionsHubAppFactory(database, connectionString: connectionString, configureServices: services =>
            services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.Zero));
    }

    private async Task<QuestionsHubAppFactory> CreateFactoryWithOwnDatabase()
    {
        database.SkipIfUnavailable();
        return CreateFactory(await database.CreateEmptyDatabase());
    }

    private static async Task<HttpClient> CreateApiClient(QuestionsHubAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var (_, apiKey) = await scope.ServiceProvider.GetRequiredService<ApiKeyService>().Create("visibility");
        var client = TestBrowser.Create(factory);
        client.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        return client;
    }

    /// <summary>
    /// A browser of the viewer. Signing in takes a verified e-mail, so the unverified viewers lose theirs afterwards.
    /// </summary>
    private static async Task<(HttpClient Browser, TestUser? User)> SignIn(QuestionsHubAppFactory factory, Viewer viewer)
    {
        var browser = TestBrowser.Create(factory);
        if (viewer == Viewer.Anonymous)
            return (browser, null);

        var user = await TestBrowser.CreateUser(factory, viewer switch
        {
            Viewer.Editor or Viewer.UnverifiedEditor => "Editor",
            Viewer.Admin => "Admin",
            _ => null
        });
        await TestBrowser.Login(browser, user.Email, user.Password);
        if (viewer is Viewer.Unverified or Viewer.UnverifiedEditor)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(set => set.SetProperty(u => u.EmailConfirmed, false));
        }

        return (browser, user);
    }

    /// <summary>A package of every status and access level for every owner: nobody, somebody else and the viewer, if signed in.</summary>
    private static async Task<SeededPackages> Seed(QuestionsHubAppFactory factory, string? viewerId)
    {
        var other = await TestBrowser.CreateUser(factory, "Editor");
        var markerStart = "m" + Letters();
        var word = "w" + Letters();
        var ownWordStart = "f" + Letters();
        var tag = new Tag { Name = Guid.NewGuid().ToString("N") };
        var (tourEditor, blockEditor, packageEditor) = (NewAuthor("Т" + Letters()), NewAuthor("Б" + Letters()), NewAuthor("П" + Letters()));

        var packages = new List<(Package Package, Owner Owner, string Marker)>();
        foreach (var owner in viewerId == null ? [Owner.None, Owner.Other] : Enum.GetValues<Owner>())
        foreach (var status in Enum.GetValues<PackageStatus>())
        foreach (var level in Enum.GetValues<PackageAccessLevel>())
        {
            var marker = $"{markerStart}{Suffix(packages.Count)}";
            packages.Add((NewPackage(owner, status, level, marker), owner, marker));
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        db.Packages.AddRange(packages.Select(p => p.Package));
        await db.SaveChangesAsync();

        return new SeededPackages(
            packages.Select(p => new SeededPackage(
                p.Package.Id, p.Package.Tours[0].Id, p.Package.Tours[0].Questions[0].Id, p.Owner, p.Package.Status, p.Package.AccessLevel, p.Marker,
                OwnWord(p.Marker), p.Package.Tours[0].Editors.Single(e => e != tourEditor).Id, p.Package.Tags.Single(t => t != tag).Id)).ToList(),
            word, markerStart, tag.Id, tourEditor.Id, blockEditor.Id, packageEditor.Id);

        Package NewPackage(Owner owner, PackageStatus status, PackageAccessLevel level, string marker) => new()
        {
            Title = $"Пакет {marker}",
            Status = status,
            AccessLevel = level,
            OwnerId = owner switch { Owner.Viewer => viewerId, Owner.Other => other.Id, _ => null },
            TotalQuestions = 1,
            Tags = [tag, new Tag { Name = "tag" + OwnWord(marker) }],
            SharedEditors = true,
            PackageEditors = [packageEditor, NewAuthor("package" + OwnWord(marker))],
            Tours =
            [
                new Tour
                {
                    OrderIndex = 0,
                    Number = "1",
                    Editors = [tourEditor, NewAuthor("tour" + OwnWord(marker))],
                    Questions =
                    [
                        new Question { OrderIndex = 0, Number = "1", Text = $"{word} {marker}", Answer = "Так", Authors = [tourEditor, NewAuthor(marker)] }
                    ]
                },
                new Tour { OrderIndex = 1, Number = "2", Blocks = [new Block { OrderIndex = 0, Name = "Блок", Editors = [blockEditor, NewAuthor("block" + OwnWord(marker))] }] }
            ]
        };

        static Author NewAuthor(string lastName) => new() { FirstName = "Автор", LastName = lastName };

        static string Suffix(int number) => $"{(char)('a' + number / 26)}{(char)('a' + number % 26)}";

        // Not the marker itself: that one would also be in the names on the cards and in the authors list
        string OwnWord(string marker) => ownWordStart + marker[^2..];
    }

    private static async Task SeedFavoritesAndAnswers(QuestionsHubAppFactory factory, string userId, SeededPackages seed)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        await db.Favorites.Where(f => f.UserId == userId).ExecuteDeleteAsync();
        await db.TrainingAnswers.Where(a => a.UserId == userId).ExecuteDeleteAsync();
        foreach (var package in seed.Packages)
        {
            db.Favorites.AddRange(
                new Favorite { UserId = userId, PackageId = package.Id, CreatedAt = DateTime.UtcNow },
                new Favorite { UserId = userId, PackageId = package.Id, QuestionId = package.QuestionId, CreatedAt = DateTime.UtcNow });
            db.TrainingAnswers.Add(new TrainingAnswer
            {
                UserId = userId, PackageId = package.Id, QuestionId = package.QuestionId, Answer = "так", AnsweredAt = DateTime.UtcNow
            });
        }

        await db.SaveChangesAsync();
    }

    /// <summary>Twelve letters that stand nowhere else in the database.</summary>
    private static string Letters() =>
        string.Concat(Guid.NewGuid().ToString("N")[..12].Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))));

    /// <summary>The packages whose marker is in the text, as a failure message should name them.</summary>
    private static List<string> Names(SeededPackages seed, string text) =>
        Names(seed.Packages.Where(p => text.Contains(p.Marker, StringComparison.Ordinal)));

    private static List<string> Names(IEnumerable<SeededPackage> packages) =>
        packages.Select(p => $"{p.Status} for {p.Level} of {p.Owner}").ToList();

    /// <summary>The packages whose page at the address has their marker.</summary>
    private static Task<List<string>> ShownAt(HttpClient browser, SeededPackages seed, Func<SeededPackage, string> url) =>
        Where(seed, async p => (await GetBody(browser, url(p))).Contains(p.Marker, StringComparison.Ordinal));

    /// <summary>The packages for which the request is carried out (forms answer with a redirect to a page of the package).</summary>
    private static Task<List<string>> AllowedAt(SeededPackages seed, Func<SeededPackage, Task<HttpResponseMessage>> send) =>
        Where(seed, async p =>
        {
            using var response = await send(p);
            response.StatusCode.Should().BeOneOf(
                HttpStatusCode.OK, HttpStatusCode.SeeOther, HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized, HttpStatusCode.Redirect);
            return response.StatusCode is HttpStatusCode.OK or HttpStatusCode.SeeOther;
        });

    private static async Task<List<string>> Where(SeededPackages seed, Func<SeededPackage, Task<bool>> isShown)
    {
        var shown = new List<SeededPackage>();
        foreach (var package in seed.Packages)
        {
            if (await isShown(package))
                shown.Add(package);
        }

        return Names(shown);
    }

    /// <summary>
    /// The packages that a new token of the user may be limited to. A user can have only a few tokens, so this asks for all
    /// the packages at once: the refusal names the others by id.
    /// </summary>
    private static async Task<List<string>> ForAToken(QuestionsHubAppFactory factory, TestUser user, SeededPackages seed)
    {
        using var scope = factory.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<PersonalAccessTokenService>()
            .Create(user.Id, new CreateTokenRequest("visibility", TokenScope.Read, 30, seed.Packages.Select(p => p.Id).ToList()));
        var refused = Number().Matches(result.ErrorMessage ?? "").Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture)).ToList();
        result.Success.Should().Be(refused.Count == 0, result.ErrorMessage);
        return Names(seed.Packages.Where(p => !refused.Contains(p.Id)));
    }

    /// <summary>
    /// Tries to delete every package and names the deleted ones. The button is on an interactive page, so this calls the
    /// service behind it, signed in as that page is.
    /// </summary>
    private static async Task<List<string>> Delete(QuestionsHubAppFactory factory, TestUser? user, SeededPackages seed)
    {
        using var scope = factory.Services.CreateScope();
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        if (user != null)
        {
            var signIn = scope.ServiceProvider.GetRequiredService<SignInManager<ApplicationUser>>();
            principal = await signIn.CreateUserPrincipalAsync((await signIn.UserManager.FindByIdAsync(user.Id))!);
        }

        ((IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(principal)));
        var packages = scope.ServiceProvider.GetRequiredService<PackageService>();
        foreach (var package in seed.Packages)
            await packages.DeletePackage(package.Id);

        var ids = seed.Packages.Select(p => p.Id).ToList();
        var left = await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().Packages
            .Where(p => ids.Contains(p.Id)).Select(p => p.Id).ToListAsync();
        return Names(seed.Packages.Where(p => !left.Contains(p.Id)));
    }

    private static async Task Invalidate(QuestionsHubAppFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<PackageListService>().InvalidateCache();
    }

    /// <summary>The tags that the home page offers as filters, without those of the cards.</summary>
    private static async Task<IEnumerable<string>> HomeTags(HttpClient browser) =>
        TagButton().Matches(await GetPersonal(browser, "/")).Select(m => m.Groups[1].Value);

    private static async Task<IEnumerable<string>> ApiTags(HttpClient client, string query)
    {
        using var answer = JsonDocument.Parse(await GetPersonal(client, "/api/v1/tags/popular" + query));
        return answer.RootElement.GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToList();
    }

    /// <summary>The body of an answer that is for this visitor: nothing in it may tell a cache on the way to keep it for others.</summary>
    private static async Task<string> GetPersonal(HttpClient browser, string url)
    {
        using var response = await browser.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, url);
        var caching = response.Headers.CacheControl;
        (caching is null or { Public: false, MaxAge: null, SharedMaxAge: null }).Should().BeTrue($"{url} has {caching}");
        // A renewed sign-in cookie comes with a date in 1970, which forbids keeping the answer
        (response.Content.Headers.Expires ?? DateTimeOffset.MinValue).Should().BeBefore(DateTimeOffset.UtcNow, url);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>The answer's body whatever its status: a refused page must not give the package away either.</summary>
    private static async Task<string> GetBody(HttpClient browser, string url)
    {
        using var response = await browser.GetAsync(url);
        ((int)response.StatusCode).Should().BeOneOf([200, 302, 401, 403, 404], url);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>The first three pages of a list, enough for the packages of one test at ten to a page.</summary>
    private static async Task<string> GetPages(HttpClient browser, string url, string query = "") =>
        await GetBody(browser, url + query) + await GetBody(browser, $"{url}/2{query}") + await GetBody(browser, $"{url}/3{query}");

    /// <summary>A form of the site; the antiforgery token is in the browser's headers.</summary>
    private static async Task<HttpResponseMessage> Post(HttpClient browser, string url, params (string Name, string Value)[] fields)
    {
        using var form = new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Name, f.Value)));
        return await browser.PostAsync(url, form);
    }

    /// <summary>The names of the chosen editor and tag, as the home page hands them to its script.</summary>
    [GeneratedRegex("id=\"page-state\"[^>]* data-editor-name=\"([^\"]*)\"[^>]* data-tag-name=\"([^\"]*)\"")]
    private static partial Regex PageState();

    [GeneratedRegex("<button[^>]* tag-filter-btn [^>]* data-tag-name=\"([^\"]*)\"")]
    private static partial Regex TagButton();

    /// <summary>The numbers on an author's profile: first the packages, then the questions.</summary>
    [GeneratedRegex("<h3 class=\"card-title\"[^>]*>(\\d+)</h3>")]
    private static partial Regex StatisticsCard();

    [GeneratedRegex("\\d+")]
    private static partial Regex Number();
}
