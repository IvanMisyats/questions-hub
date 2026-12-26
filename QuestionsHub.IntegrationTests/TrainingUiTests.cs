using System.Globalization;
using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The training page and its two forms through the real pipeline: login redirects, the antiforgery token, the lock
/// (first write wins), the verdict, the access rules, and that an unplayed question's answer never reaches the browser.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class TrainingUiTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    private static List<Question> QuestionsInOrder(Package package) =>
        package.Tours.OrderBy(t => t.OrderIndex).SelectMany(t => t.Questions.OrderBy(q => q.OrderIndex)).ToList();

    private static async Task<HttpClient> SignedIn(QuestionsHubAppFactory factory)
    {
        var user = await TestBrowser.CreateUser(factory, role: null);
        var browser = TestBrowser.Create(factory);
        await TestBrowser.Login(browser, user.Email, user.Password);
        return browser;
    }

    private static async Task<HttpResponseMessage> Post(
        HttpClient browser, string pageUrl, string action, params (string Name, string Value)[] fields)
    {
        var token = await TestBrowser.GetAntiforgeryToken(browser, pageUrl);
        var form = fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value))
            .Append(new KeyValuePair<string, string>("__RequestVerificationToken", token));
        using var content = new FormUrlEncodedContent(form);
        return await browser.PostAsync($"{pageUrl}/{action}", content);
    }

    private static async Task<List<TrainingAnswer>> AnswersOf(QuestionsHubAppFactory factory, int packageId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        return await db.TrainingAnswers.AsNoTracking().Where(a => a.PackageId == packageId).ToListAsync();
    }

    [SkippableFact]
    public async Task Anonymous_IsSentToLogin_AndCannotLock()
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var question = QuestionsInOrder(package)[0];
        using var browser = TestBrowser.Create(factory);

        using var page = await browser.GetAsync($"/package/{package.Id}/training");
        page.StatusCode.Should().Be(HttpStatusCode.Redirect);
        page.Headers.Location!.OriginalString.Should().Contain("/Account/Login");

        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["part"] = "Відповідь 1" });
        using var post = await browser.PostAsync($"/package/{package.Id}/training/{question.Id}/answer", content);
        post.StatusCode.Should().NotBe(HttpStatusCode.SeeOther);
        (await AnswersOf(factory, package.Id)).Should().BeEmpty();

        var packagePage = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}");
        packagePage.Should().Contain($"href=\"/package/{package.Id}/training\"").And.Contain("Режим тренування");
    }

    [SkippableFact]
    public async Task Training_ResumesAtTheFirstQuestion_UnplayedPageHoldsNoAnswer_AndIsNotCached()
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var first = QuestionsInOrder(package)[0];
        using var browser = await SignedIn(factory);

        using var start = await browser.GetAsync($"/package/{package.Id}/training");
        start.StatusCode.Should().Be(HttpStatusCode.Redirect);
        start.Headers.Location!.OriginalString.Should().EndWith($"/package/{package.Id}/training/{first.Id}");

        using var response = await browser.GetAsync($"/package/{package.Id}/training/{first.Id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();

        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        html.Should().Contain("Перше питання");
        html.Should().NotContain("Відповідь 1", "an unplayed question's answer must not reach the browser");
        html.Should().NotContain("answer-section");
        html.Should().Contain($"action=\"/package/{package.Id}/training/{first.Id}/answer\"");
        html.Should().Contain("id=\"training-timer\"").And.Contain("training.js");
        html.Should().Contain($"copyQuestionLink(this, {first.Id})", "the question card's copy-link button");
        html.Should().MatchRegex($"data-fav-kind=\"question\"\\s+data-fav-id=\"{first.Id}\"", "the question card's heart");
    }

    [SkippableFact]
    public async Task Lock_RevealsTheAnswer_FirstWriteWins_VerdictCanBeOverridden()
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var first = QuestionsInOrder(package)[0];
        var pageUrl = $"/package/{package.Id}/training/{first.Id}";
        using var browser = await SignedIn(factory);

        using var locked = await Post(browser, pageUrl, "answer", ("part", " відповідь 1 "), ("timer", "Regular"));
        locked.StatusCode.Should().Be(HttpStatusCode.SeeOther);
        locked.Headers.Location!.OriginalString.Should().Be($"{pageUrl}#answer");

        var html = await TestBrowser.GetDecodedHtml(browser, pageUrl);
        html.Should().Contain("Відповідь 1").And.Contain("Зараховано").And.Contain("рішення системи");
        html.Should().Contain($"data-locked-question=\"{first.Id}\"");
        html.Should().NotContain("id=\"training-form\"");

        // A second tab, a double submit: the stored answer never changes
        using (var again = await Post(browser, pageUrl, "answer", ("part", "щось інше"), ("timer", "Regular")))
            again.StatusCode.Should().Be(HttpStatusCode.SeeOther);
        var answer = (await AnswersOf(factory, package.Id)).Should().ContainSingle().Subject;
        answer.Answer.Should().Be("відповідь 1");
        answer.Outcome.Should().Be(TrainingAnswer.Correct);

        using (var verdict = await Post(browser, pageUrl, "verdict", ("correct", "false")))
            verdict.StatusCode.Should().Be(HttpStatusCode.SeeOther);
        var overridden = await TestBrowser.GetDecodedHtml(browser, pageUrl);
        overridden.Should().Contain("Не зараховано").And.Contain("ваше рішення");
        (await AnswersOf(factory, package.Id)).Single().Outcome.Should().Be(TrainingAnswer.NotTaken);

        var packagePage = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}");
        packagePage.Should().Contain("Продовжити тренування");
    }

    [SkippableFact]
    public async Task FormUrl_Opened_WithGet_LeadsBackToTheQuestion()
    {
        // The login page's return URL after a session expired mid-question is the form's own URL
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var first = QuestionsInOrder(package)[0];
        using var browser = await SignedIn(factory);

        using var response = await browser.GetAsync($"/package/{package.Id}/training/{first.Id}/answer");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be($"/package/{package.Id}/training/{first.Id}");
        (await AnswersOf(factory, package.Id)).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task LastQuestion_Unfinished_LinksToTheFirstOtherUnplayedQuestion()
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var questions = QuestionsInOrder(package);
        using var browser = await SignedIn(factory);

        // Q1 skipped, Q2 played, the last question open and unplayed
        using (var locked = await Post(browser, $"/package/{package.Id}/training/{questions[1].Id}", "answer",
                   ("part", "x"), ("timer", "Regular")))
            locked.StatusCode.Should().Be(HttpStatusCode.SeeOther);

        var last = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}/training/{questions[2].Id}");

        last.Should().Contain($"href=\"/package/{package.Id}/training/{questions[0].Id}\" class=\"btn")
            .And.Contain("До незіграних");
    }

    [SkippableFact]
    public async Task Lock_WithoutTheAntiforgeryToken_IsRefused()
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var first = QuestionsInOrder(package)[0];
        using var browser = await SignedIn(factory);

        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["part"] = "Відповідь 1" });
        using var post = await browser.PostAsync($"/package/{package.Id}/training/{first.Id}/answer", content);

        post.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AnswersOf(factory, package.Id)).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task PackageTheUserCannotView_PageAndLock_NotFound_NothingStored()
    {
        await using var factory = CreateFactory();
        var visible = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var adminId = await TestData.AdminId(factory);
        var draft = await TestData.CreatePackage(factory, ownerId: adminId, status: PackageStatus.Draft);
        var hiddenQuestion = QuestionsInOrder(draft)[0];
        using var browser = await SignedIn(factory);

        using (var page = await browser.GetAsync($"/package/{draft.Id}/training/{hiddenQuestion.Id}"))
            page.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // A question of a hidden package posted under a visible package's URL, with a valid token
        var visibleUrl = $"/package/{visible.Id}/training/{QuestionsInOrder(visible)[0].Id}";
        var token = await TestBrowser.GetAntiforgeryToken(browser, visibleUrl);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["part"] = "Відповідь 1",
            ["__RequestVerificationToken"] = token
        });
        using var post = await browser.PostAsync($"/package/{visible.Id}/training/{hiddenQuestion.Id}/answer", content);

        post.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AnswersOf(factory, draft.Id)).Should().BeEmpty();
        (await AnswersOf(factory, visible.Id)).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task QuestionOfAnotherPackage_InThisPackagesUrl_NotFound()
    {
        await using var factory = CreateFactory();
        var first = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var second = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        using var browser = await SignedIn(factory);

        var foreign = QuestionsInOrder(second)[0];

        using (var page = await browser.GetAsync($"/package/{first.Id}/training/{foreign.Id}"))
            page.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Posted under the wrong package's URL: refused, not locked behind a URL that would then 404
        var token = await TestBrowser.GetAntiforgeryToken(browser, $"/package/{first.Id}/training/{QuestionsInOrder(first)[0].Id}");
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["part"] = foreign.Answer,
            ["__RequestVerificationToken"] = token
        });
        using var post = await browser.PostAsync($"/package/{first.Id}/training/{foreign.Id}/answer", content);
        post.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AnswersOf(factory, second.Id)).Should().BeEmpty();
    }

    /// <summary>
    /// A Своя гра package: the theme «Річки» (10…40, every answer «Дніпро») and a reserve theme («10-20», «30»), which
    /// training doesn't offer.
    /// </summary>
    private static async Task<Package> CreateShvagerPackage(QuestionsHubAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var package = new Package
        {
            Title = "Своя гра для тренування", Type = PackageType.Shvager, Status = PackageStatus.Published, PackageEditors = [],
            Tours =
            [
                new Tour
                {
                    OrderIndex = 0, Number = "1", Title = "Річки", Preamble = "Усі відповіді в цій темі — назви річок",
                    Questions = Enumerable.Range(1, 4).Select(i => new Question
                    {
                        OrderIndex = i - 1, Number = (i * 10).ToString(CultureInfo.InvariantCulture), Text = $"Питання за {i * 10}", Answer = "Дніпро"
                    }).ToList()
                },
                new Tour
                {
                    OrderIndex = 1, Number = "2", Title = "Резервна тема",
                    Questions =
                    [
                        new Question { OrderIndex = 0, Number = "10-20", Text = "Резервне питання", Answer = "Резерв" },
                        new Question { OrderIndex = 1, Number = "30", Text = "Ще одне резервне", Answer = "Резерв" }
                    ]
                }
            ]
        };
        db.Packages.Add(package);
        await db.SaveChangesAsync();
        return package;
    }

    [SkippableFact]
    public async Task Shvager_ButtonOnThePackagePage_QuestionShowsTheGameButtonsAndTheTheme_ReserveThemeNotOffered()
    {
        await using var factory = CreateFactory();
        var package = await CreateShvagerPackage(factory);
        var first = QuestionsInOrder(package)[0];
        var reserve = package.Tours[1].Questions[0];
        using var browser = await SignedIn(factory);

        var packagePage = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}");
        packagePage.Should().Contain($"href=\"/package/{package.Id}/training\"").And.Contain("Режим тренування");

        using (var start = await browser.GetAsync($"/package/{package.Id}/training"))
            start.Headers.Location!.OriginalString.Should().EndWith($"/package/{package.Id}/training/{first.Id}");

        var question = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}/training/{first.Id}");
        question.Should().Contain("data-game=\"shvager\"").And.Contain("data-action=\"press\"").And.Contain("data-action=\"pass\"");
        question.Should().Contain("Відповідаю").And.Contain("Усі відповіді в цій темі — назви річок");
        question.Should().Contain("name=\"pressed\" value=\"true\"", "without the script a hand-in is an answer, not a pass");
        question.Should().NotContain("Дніпро", "an unplayed question's answer must not reach the browser");
        question.Should().NotContain("Резервне питання").And.NotContain($"/training/{reserve.Id}\"");

        using (var page = await browser.GetAsync($"/package/{package.Id}/training/{reserve.Id}"))
            page.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var token = await TestBrowser.GetAntiforgeryToken(browser, $"/package/{package.Id}/training/{first.Id}");
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["part"] = "Резерв", ["timer"] = "Shvager", ["pressed"] = "true", ["__RequestVerificationToken"] = token
        });
        using var post = await browser.PostAsync($"/package/{package.Id}/training/{reserve.Id}/answer", content);
        post.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AnswersOf(factory, package.Id)).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Shvager_PassRightWrongBlank_ScoredByValue_VerdictOverride_PassStaysAPass()
    {
        await using var factory = CreateFactory();
        var package = await CreateShvagerPackage(factory);
        var questions = QuestionsInOrder(package).Take(4).ToList();
        string Url(int i) => $"/package/{package.Id}/training/{questions[i].Id}";
        using var browser = await SignedIn(factory);

        // 10: «Пас» with the right answer typed; 20: right; 30: wrong; 40: pressed, then nothing typed
        (string Part, string Pressed)[] plays = [("Дніпро", "false"), (" дніпро ", "true"), ("Дунай", "true"), ("", "true")];
        for (var i = 0; i < plays.Length; i++)
        {
            using var locked = await Post(browser, Url(i), "answer",
                ("part", plays[i].Part), ("timer", "Shvager"), ("pressed", plays[i].Pressed));
            locked.StatusCode.Should().Be(HttpStatusCode.SeeOther);
        }

        var answers = (await AnswersOf(factory, package.Id)).ToDictionary(a => a.QuestionId);
        answers[questions[0].Id].Should().Match<TrainingAnswer>(a => a.Answer == "" && a.Outcome == TrainingAnswer.NotTaken);
        answers[questions[1].Id].Outcome.Should().Be(TrainingAnswer.Correct);
        answers[questions[2].Id].Outcome.Should().Be(TrainingAnswer.Wrong);
        answers[questions[3].Id].Should().Match<TrainingAnswer>(a => a.Answer == "" && a.Outcome == TrainingAnswer.Wrong);
        answers.Values.Should().OnlyContain(a => a.Timer == TrainingTimer.Shvager);

        var pass = await TestBrowser.GetDecodedHtml(browser, Url(0));
        pass.Should().Contain("Пас · 0").And.MatchRegex(@"Ваша відповідь:</span>\s*<span[^>]*>пас</span>")
            .And.NotContain($"action=\"{Url(0)}/verdict\"");
        pass.Should().Contain("training-dot pass current");

        var right = await TestBrowser.GetDecodedHtml(browser, Url(1));
        right.Should().Contain("class=\"training-result taken\"").And.Contain("Не зараховувати (−20)").And.Contain("рішення системи");

        var wrong = await TestBrowser.GetDecodedHtml(browser, Url(2));
        wrong.Should().Contain("class=\"training-result wrong\"").And.Contain("Зарахувати (+30)").And.Contain("training-dot wrong current");

        // The user overrides the system on 30; a verdict on a pass changes nothing
        using (var verdict = await Post(browser, Url(2), "verdict", ("correct", "true")))
            verdict.StatusCode.Should().Be(HttpStatusCode.SeeOther);
        using (var verdict = await Post(browser, Url(0), "verdict", ("correct", "true")))
            verdict.StatusCode.Should().Be(HttpStatusCode.SeeOther);

        answers = (await AnswersOf(factory, package.Id)).ToDictionary(a => a.QuestionId);
        answers[questions[2].Id].Should().Match<TrainingAnswer>(a => a.Outcome == TrainingAnswer.Correct && a.SystemOutcome == TrainingAnswer.Wrong);
        answers[questions[0].Id].Outcome.Should().Be(TrainingAnswer.NotTaken);

        var overridden = await TestBrowser.GetDecodedHtml(browser, Url(2));
        overridden.Should().Contain("class=\"training-result taken\"").And.Contain("ваше рішення").And.Contain("Не зараховувати (−30)");

        // All four played: +20 +30 (2) · −40 (1) · разом 10; the reserve theme isn't part of the run
        using var summary = await browser.GetAsync($"/package/{package.Id}/training");
        summary.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = WebUtility.HtmlDecode(await summary.Content.ReadAsStringAsync());
        html.Should().Contain("Тренування завершено").And.MatchRegex(@"Разом <strong[^>]*>10</strong>");
        html.Should().MatchRegex(@"\+50</span> \(2\)").And.MatchRegex(@"−40</span> \(1\)").And.MatchRegex(@"разом <strong[^>]*>10</strong>");

        var packagePage = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}");
        packagePage.Should().Contain("Моє тренування");
    }

    [SkippableFact]
    public async Task AllPlayed_ShowsTheSummary()
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        using var browser = await SignedIn(factory);

        foreach (var question in QuestionsInOrder(package))
        {
            using var response = await Post(browser, $"/package/{package.Id}/training/{question.Id}", "answer",
                ("part", question.Answer), ("timer", "Regular"));
            response.StatusCode.Should().Be(HttpStatusCode.SeeOther);
        }

        var packagePage = await TestBrowser.GetDecodedHtml(browser, $"/package/{package.Id}");
        packagePage.Should().Contain("Моє тренування").And.NotContain("Продовжити тренування");

        using var summary = await browser.GetAsync($"/package/{package.Id}/training");
        summary.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = WebUtility.HtmlDecode(await summary.Content.ReadAsStringAsync());
        html.Should().Contain("Тренування завершено").And.MatchRegex(@"Взято <strong[^>]*>3</strong> з 3 запитань");
    }
}
