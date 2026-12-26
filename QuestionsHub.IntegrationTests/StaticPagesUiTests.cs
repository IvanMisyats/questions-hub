using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// Public pages are plain server-rendered HTML: they never load Blazor's script (which older Safari
/// cannot parse), and what used to need a live circuit is links, GET forms and POST forms.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed partial class StaticPagesUiTests(PostgresFixture database)
{
    /// <summary>The script tag (the import map in the head lists the module too, but loads nothing).</summary>
    private const string BlazorScript = "<script src=\"_framework/blazor.web.js\"";

    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    [SkippableFact]
    public async Task PublicPages_Anonymous_AreCompleteWithoutBlazorScript()
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var question = package.Tours.First().Questions.First();
        var authorId = question.Authors.Single().Id;
        using var browser = TestBrowser.Create(factory);

        foreach (var url in PublicUrls(package.Id, question.Id, authorId).Concat(
                 [
                     "/search", "/disclaimer", "/Error", "/Account/Login", "/Account/Register",
                     "/Account/ForgotPassword", "/Account/ResendConfirmation", "/Account/ResetPassword",
                     "/Account/AccessDenied"
                 ]))
        {
            var html = await TestBrowser.GetDecodedHtml(browser, url);

            ExpectBlazorScript(html, url, expected: false);
            html.Should().NotContain("<blazor-ssr", $"{url} must not stream its content after a placeholder")
                .And.NotContain("Завантаження...", url);
        }

        var notFound = await browser.GetAsync("/no-such-page");
        notFound.StatusCode.Should().Be(HttpStatusCode.NotFound);
        ExpectBlazorScript(await notFound.Content.ReadAsStringAsync(), "/no-such-page", expected: false);
    }

    /// <summary>
    /// Editors and admins load Blazor's script only where an interactive tool is: the @rendermode
    /// pages and the agent-token panel on the profile. Public pages stay static for them too,
    /// including the admin forms on an author's page.
    /// </summary>
    [SkippableTheory]
    [InlineData("Editor", "/manage/packages")]
    [InlineData("Admin", "/admin/users")]
    public async Task BlazorScript_ForEditorsAndAdmins_OnlyWhereAToolIsInteractive(string role, string toolUrl)
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var question = package.Tours.First().Questions.First();
        var authorId = question.Authors.Single().Id;
        var user = await TestBrowser.CreateUser(factory, role);
        using var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, user.Email, user.Password);

        foreach (var url in PublicUrls(package.Id, question.Id, authorId).Append("/favorites"))
        {
            ExpectBlazorScript(await TestBrowser.GetDecodedHtml(browser, url), url, expected: false);
        }

        var profile = await TestBrowser.GetDecodedHtml(browser, "/Account/Profile");
        ExpectBlazorScript(profile, "/Account/Profile", expected: true);
        profile.Should().Contain("Токени доступу для агентів", "the agent-token panel is the reason for the script");

        var tool = await TestBrowser.GetDecodedHtml(browser, toolUrl);
        ExpectBlazorScript(tool, toolUrl, expected: true);
        tool.Should().Contain("disableDomPreservation: true", "enhanced navigation stays off");
    }

    [SkippableFact]
    public async Task Profile_PlainUser_SavesCityAndTeam_WithoutBlazorScript()
    {
        await using var factory = CreateFactory();
        var user = await TestBrowser.CreateUser(factory, role: null);
        using var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, user.Email, user.Password);

        var page = await TestBrowser.GetDecodedHtml(browser, "/Account/Profile");
        ExpectBlazorScript(page, "/Account/Profile", expected: false);
        page.Should().Contain("name=\"Model.City\"").And.Contain("name=\"Model.Team\"");

        using (var response = await PostRaw(browser, "/Account/Profile", "ProfileForm", new()
               {
                   ["Model.City"] = "Житомир",
                   ["Model.Team"] = "Ластівки",
               }))
        {
            ExpectRedirectTo(response, "/Account/Profile?saved=1"); // a refresh does not post again
        }

        var html = await TestBrowser.GetDecodedHtml(browser, "/Account/Profile?saved=1");
        html.Should().Contain("Профіль успішно оновлено!")
            .And.Contain("value=\"Олена\"").And.Contain("value=\"Житомир\"");
        using var scope = factory.Services.CreateScope();
        var saved = await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>()
            .Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        saved.City.Should().Be("Житомир");
        saved.Team.Should().Be("Ластівки");
        saved.FirstName.Should().Be("Олена");
    }

    [SkippableFact]
    public async Task Profile_Editor_InvalidSubmit_ShowsTheErrorAndKeepsTheTokenPanel()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        using var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, editor.Email, editor.Password);

        var html = await Post(browser, "/Account/Profile", "ProfileForm", new()
        {
            ["Model.City"] = new string('м', 101),
            ["Model.Team"] = "Ластівки",
        });

        html.Should().Contain("Місто не може бути довшим за 100 символів")
            .And.NotContain("Профіль успішно оновлено!")
            .And.Contain("Токени доступу для агентів");
        ExpectBlazorScript(html, "POST /Account/Profile", expected: true);
        using var scope = factory.Services.CreateScope();
        var saved = await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>()
            .Users.AsNoTracking().SingleAsync(u => u.Id == editor.Id);
        saved.Team.Should().BeNull();
    }

    /// <summary>Every navigation is a full page load, so the type filter must live in the URL.</summary>
    [SkippableFact]
    public async Task ManagePackages_TypeFilter_IsInTheUrl_AndSurvivesPagination()
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var prefix = Guid.NewGuid().ToString("N")[..8];
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Packages.Add(new Package { Title = $"{prefix} ЩДК", OwnerId = editor.Id, Type = PackageType.Www, PackageEditors = [] });
            for (var i = 1; i <= 11; i++)
            {
                db.Packages.Add(new Package
                {
                    Title = $"{prefix} Своя гра {i:00}", OwnerId = editor.Id, Type = PackageType.Shvager, PackageEditors = []
                });
            }
            await db.SaveChangesAsync();
        }
        using var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, editor.Email, editor.Password);

        var first = await TestBrowser.GetDecodedHtml(browser, "/manage/packages?type=Shvager");
        first.Should().MatchRegex("value=\"Shvager\" selected").And.Contain($"{prefix} Своя гра 11")
            .And.NotContain($"{prefix} ЩДК").And.Contain("href=\"/manage/packages/2?type=Shvager\"");

        var second = await TestBrowser.GetDecodedHtml(browser, "/manage/packages/2?type=Shvager");
        second.Should().Contain($"{prefix} Своя гра 01").And.NotContain($"{prefix} Своя гра 02").And.NotContain($"{prefix} ЩДК");

        var all = await TestBrowser.GetDecodedHtml(browser, "/manage/packages?type=junk");
        all.Should().Contain("href=\"/manage/packages/2\"", "an unknown type is ignored: all 12 packages, on two pages");
    }

    /// <summary>home-filters.js loads pages via AJAX, but the links stay real URLs (new tabs, script failures).</summary>
    [SkippableFact]
    public async Task Home_PaginationLinks_AreRealUrls()
    {
        await using var factory = CreateFactory();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            for (var i = 0; i < 25; i++)
            {
                db.Packages.Add(new Package
                {
                    Title = $"Своя гра {i}", Type = PackageType.Shvager, Status = PackageStatus.Published, PackageEditors = []
                });
            }
            await db.SaveChangesAsync();
        }
        using var browser = TestBrowser.Create(factory);

        var html = await TestBrowser.GetDecodedHtml(browser, "/?type=shvager");
        // Only the pagination nav: the footer's protected links legitimately use href="#".
        var start = html.IndexOf("pagination-container", StringComparison.Ordinal);
        var pagination = html[start..html.IndexOf("</nav>", start, StringComparison.Ordinal)];

        pagination.Should().Contain("href=\"/?type=shvager&page=2\" data-page=\"2\"").And.NotContain("href=\"#\"");
        (await browser.GetAsync("/?type=shvager&page=2")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [SkippableFact]
    public async Task EditorProfile_Questions_ShowMoreIsALinkToTheNextQuestion()
    {
        await using var factory = CreateFactory();
        var (authorId, questionIds) = await CreateAuthorWithQuestions(factory, 25);
        using var browser = TestBrowser.Create(factory);

        var firstPage = await TestBrowser.GetDecodedHtml(browser, $"/editor/{authorId}?view=questions");

        QuestionAnchors(firstPage).Should().Equal(questionIds.Take(20));
        firstPage.Should().Contain($"href=\"/editor/{authorId}?view=questions&shown=40#question-{questionIds[20]}\"");

        var secondPage = await TestBrowser.GetDecodedHtml(browser, $"/editor/{authorId}?view=questions&shown=40");

        QuestionAnchors(secondPage).Should().Equal(questionIds);
        secondPage.Should().NotContain("Показати більше");
    }

    [SkippableFact]
    public async Task EditorProfile_DefaultsToPackages_AndCapsShownCount()
    {
        await using var factory = CreateFactory();
        var (authorId, _) = await CreateAuthorWithQuestions(factory, 3);
        using var browser = TestBrowser.Create(factory);

        foreach (var shown in new[] { "-5", "abc", "99999999999" })
        {
            var html = await TestBrowser.GetDecodedHtml(browser, $"/editor/{authorId}?shown={shown}");

            html.Should().Contain("Список пакетів").And.NotContain("Список питань");
            QuestionAnchors(html).Should().BeEmpty();
        }
    }

    [SkippableFact]
    public async Task PackageResults_SourceCheckboxes_FilterThroughTheQueryString()
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        int first, second;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            var a = Source(package.Id, "Перше джерело", "Команда Альфа");
            var b = Source(package.Id, "Друге джерело", "Команда Бета");
            db.ResultsSources.AddRange(a, b);
            await db.SaveChangesAsync();
            (first, second) = (a.Id, b.Id);
        }

        using var browser = TestBrowser.Create(factory);
        var url = $"/package/{package.Id}/results";

        var all = await TestBrowser.GetDecodedHtml(browser, url);
        all.Should().Contain("Команда Альфа").And.Contain("Команда Бета")
            .And.Contain("data-autosubmit").And.NotContain(BlazorScript);

        var onlySecond = await TestBrowser.GetDecodedHtml(browser, $"{url}?sources=selected&source={second}");
        onlySecond.Should().Contain("Команда Бета").And.NotContain("Команда Альфа");
        onlySecond.Should().MatchRegex($"value=\"{second}\"\\s+checked").And.NotMatchRegex($"value=\"{first}\"\\s+checked");

        foreach (var noneTicked in new[] { $"{url}?sources=selected", $"{url}?sources=selected&source=junk" })
        {
            var none = await TestBrowser.GetDecodedHtml(browser, noneTicked);
            none.Should().Contain("Оберіть хоча б одне джерело результатів.").And.NotContain("Команда Альфа");
        }
    }

    [SkippableFact]
    public async Task EditorProfile_Admin_LinksAndUnlinksAUserThroughForms()
    {
        await using var factory = CreateFactory();
        var (authorId, _) = await CreateAuthorWithQuestions(factory, 1);
        var user = await TestBrowser.CreateUser(factory, role: null);
        using var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, TestBrowser.AdminEmail, TestBrowser.AdminPassword);
        var url = $"/editor/{authorId}";

        // Success redirects back to the page (post/redirect/get), so a refresh doesn't re-post a vanished form
        using (var link = await PostRaw(browser, url, "link-user", new() { ["LinkUserId"] = user.Id }))
            ExpectRedirectTo(link, url);
        (await AuthorUserId(factory, authorId)).Should().Be(user.Id);
        (await TestBrowser.GetDecodedHtml(browser, url)).Should().Contain(user.Email).And.Contain("Від'єднати");

        using (var unlink = await PostRaw(browser, url, "unlink-user", new()))
            ExpectRedirectTo(unlink, url);
        (await AuthorUserId(factory, authorId)).Should().BeNull();
        (await TestBrowser.GetDecodedHtml(browser, url)).Should().Contain("Автор не пов'язаний з жодним користувачем.");
    }

    [SkippableFact]
    public async Task EditorProfile_Admin_MergesIntoASearchedAuthor_AndLandsOnIt()
    {
        await using var factory = CreateFactory();
        var (sourceId, questionIds) = await CreateAuthorWithQuestions(factory, 2);
        var (targetId, _) = await CreateAuthorWithQuestions(factory, 1);
        var sourceLastName = await AuthorLastName(factory, sourceId);
        var targetLastName = await AuthorLastName(factory, targetId);
        using var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, TestBrowser.AdminEmail, TestBrowser.AdminPassword);
        var url = $"/editor/{sourceId}?merge={Uri.EscapeDataString(targetLastName)}";
        var filter = $"/api/packages/editors?search={sourceLastName[^10..]}";
        (await browser.GetStringAsync(filter)).Should().Contain(sourceLastName[^10..]);

        var search = await TestBrowser.GetDecodedHtml(browser, url);
        search.Should().Contain($"name=\"MergeTargetId\" value=\"{targetId}\"").And.Contain("data-confirm=");

        using var response = await PostRaw(browser, url, "merge-author", new() { ["MergeTargetId"] = targetId.ToString(CultureInfo.InvariantCulture) });

        ExpectRedirectTo(response, $"/editor/{targetId}");
        (await browser.GetStringAsync(filter)).Should().Be("[]", "the filter on the home page no longer offers the merged author");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        (await db.Authors.AnyAsync(a => a.Id == sourceId)).Should().BeFalse();
        (await db.Questions.Where(q => questionIds.Contains(q.Id)).AllAsync(q => q.Authors.Any(a => a.Id == targetId)))
            .Should().BeTrue();
    }

    [SkippableFact]
    public async Task EditorProfile_NonAdmin_CannotPostTheMergeForm()
    {
        await using var factory = CreateFactory();
        var (sourceId, _) = await CreateAuthorWithQuestions(factory, 1);
        var (targetId, _) = await CreateAuthorWithQuestions(factory, 1);
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        using var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, editor.Email, editor.Password);
        var url = $"/editor/{sourceId}?merge={Uri.EscapeDataString(await AuthorLastName(factory, targetId))}";

        using var response = await PostRaw(browser, url, "merge-author", new() { ["MergeTargetId"] = targetId.ToString(CultureInfo.InvariantCulture) });

        response.StatusCode.Should().NotBe(HttpStatusCode.Redirect);
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().Authors.AnyAsync(a => a.Id == sourceId))
            .Should().BeTrue("the merge form is rendered for admins only, so the post is not dispatched");
    }

    private static string[] PublicUrls(int packageId, int questionId, int authorId) =>
    [
        "/", $"/package/{packageId}", $"/question/{questionId}", $"/editor/{authorId}",
        $"/editor/{authorId}?view=questions", $"/package/{packageId}/results", "/editors",
        "/search/%D0%BF%D0%B8%D1%82%D0%B0%D0%BD%D0%BD%D1%8F"
    ];

    /// <summary>
    /// The page loads Blazor's script exactly when it renders an interactive component (whose
    /// prerendered markup is wrapped in <c>&lt;!--Blazor:</c> markers that the script picks up).
    /// </summary>
    private static void ExpectBlazorScript(string html, string url, bool expected)
    {
        html.Contains(BlazorScript, StringComparison.Ordinal).Should().Be(expected, $"{url}: blazor.web.js loaded?");
        html.Contains("<!--Blazor:", StringComparison.Ordinal).Should().Be(expected, $"{url}: interactive component rendered?");
    }

    /// <summary>Submits the server-rendered form named <paramref name="formName"/> and returns the decoded response HTML.</summary>
    private static async Task<string> Post(HttpClient browser, string url, string formName, Dictionary<string, string> fields)
    {
        using var response = await PostRaw(browser, url, formName, fields);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    private static void ExpectRedirectTo(HttpResponseMessage response, string path)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().EndWith(path);
    }

    private static async Task<HttpResponseMessage> PostRaw(
        HttpClient browser, string url, string formName, Dictionary<string, string> fields)
    {
        fields["_handler"] = formName;
        fields["__RequestVerificationToken"] = await TestBrowser.GetAntiforgeryToken(browser, url);
        using var form = new FormUrlEncodedContent(fields);
        return await browser.PostAsync(url, form);
    }

    /// <summary>A published package with one tour of <paramref name="count"/> questions by a new author, in display order.</summary>
    private static async Task<(int AuthorId, List<int> QuestionIds)> CreateAuthorWithQuestions(QuestionsHubAppFactory factory, int count)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var author = new Author { FirstName = "Автор", LastName = "Профіль" + Guid.NewGuid().ToString("N")[..10] };
        var questions = Enumerable.Range(0, count)
            .Select(i => new Question
            {
                OrderIndex = i, Number = (i + 1).ToString(CultureInfo.InvariantCulture), Text = $"Питання {i + 1}", Answer = "Відповідь", Authors = [author]
            })
            .ToList();
        var package = new Package
        {
            Title = "Пакет автора " + author.LastName,
            Status = PackageStatus.Published,
            TotalQuestions = count,
            PackageEditors = [],
            Tours = [new Tour { OrderIndex = 0, Number = "1", Editors = [author], Questions = questions }]
        };
        db.Packages.Add(package);
        await db.SaveChangesAsync();
        return (author.Id, questions.Select(q => q.Id).ToList());
    }

    private static ResultsSource Source(int packageId, string title, string teamName) => new()
    {
        PackageId = packageId,
        Url = "https://example.com/" + Guid.NewGuid().ToString("N"),
        Title = title,
        LoadedAt = DateTime.UtcNow,
        TeamsCount = 1,
        CreatedAt = DateTime.UtcNow,
        TeamResults = [new TeamResult { Name = teamName, Points = 10, Position = 1 }]
    };

    private static async Task<string?> AuthorUserId(QuestionsHubAppFactory factory, int authorId)
    {
        using var scope = factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>()
            .Authors.AsNoTracking().SingleAsync(a => a.Id == authorId)).UserId;
    }

    private static async Task<string> AuthorLastName(QuestionsHubAppFactory factory, int authorId)
    {
        using var scope = factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>()
            .Authors.AsNoTracking().SingleAsync(a => a.Id == authorId)).LastName;
    }

    /// <summary>Question ids of the "show more" anchors in the page, in order.</summary>
    private static List<int> QuestionAnchors(string html) =>
        QuestionAnchor().Matches(html).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();

    [GeneratedRegex("class=\"anchor-target\" id=\"question-(\\d+)\"")]
    private static partial Regex QuestionAnchor();
}
