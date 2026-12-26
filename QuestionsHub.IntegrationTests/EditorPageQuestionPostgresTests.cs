using AngleSharp.Dom;
using Bunit;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>The question editor: going from question to question, what is saved when, required fields, the number.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class EditorPageQuestionPostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private Task<Question> Saved(int id) => Read(db => db.Questions.AsNoTracking().SingleAsync(q => q.Id == id));

    private static IElement HeaderButton(EditorTab tab, string text) => tab.Page.FindAll(".modal-header button").Single(b => b.TextContent.Trim() == text);
    private static Task Next(EditorTab tab) => tab.Click(".modal-header button", text => text == "Наступне");
    private static Task Previous(EditorTab tab) => tab.Click(".modal-header button", text => text == "Попереднє");

    [SkippableFact]
    public async Task PreviousAndNext_GoThroughBlocksAndTours()
    {
        var (package, tab) = await Open("0[w1] 1[Б1(a1) Б2(a2) a3] 2[b1] 3[]");
        await using var _ = tab;
        await tab.Open(package.QuestionIds()["w1"]);

        List<(string?, string?)> seen = [];
        void See() => seen.Add((tab.QuestionText.GetAttribute("value"), tab.Dialog));
        See();
        HeaderButton(tab, "Попереднє").HasAttribute("disabled").Should().BeTrue();
        while (!HeaderButton(tab, "Наступне").HasAttribute("disabled"))
        {
            tab.Page.FindAll(".modal-header button").Should().NotContain(b => b.TextContent.Contains("Створити наступне"));
            await Next(tab);
            See();
        }

        seen.Should().Equal(
            ("w1", "Запитання 1 (Тур 0)"), ("a1", "Запитання 1 (Тур 1)"), ("a2", "Запитання 2 (Тур 1)"), ("a3", "Запитання 3 (Тур 1)"),
            ("b1", "Запитання 4 (Тур 2)")); // The tour after it has no questions
        HeaderButton(tab, "Створити наступне").HasAttribute("disabled").Should().BeFalse();

        var there = seen.ToList();
        seen.Clear();
        See();
        while (!HeaderButton(tab, "Попереднє").HasAttribute("disabled"))
        {
            await Previous(tab);
            See();
        }
        seen.Should().Equal(Enumerable.Reverse(there));
    }

    [SkippableFact]
    public async Task WhatIsTyped_ShowsBehindTheDialog_AndIsSavedOnTheWayToTheNextQuestion()
    {
        var (package, tab) = await Open("1[a1 a2] 2[Б1(b1)]");
        await using var _ = tab;
        var questions = package.QuestionIds();
        await tab.Open(questions["a1"]);

        await tab.QuestionText.ChangeAsync(" новий текст ");
        tab.Row(questions["a1"]).Should().Be("1 новий текст");
        tab.DialogStatus.Should().BeNull();
        await Next(tab);
        (await Saved(questions["a1"])).Text.Should().Be("новий текст");
        tab.DialogStatus.Should().BeNull("the status was of another question");

        await EditorTab.Edit(() => tab.QuestionField("Залік"), "залік");
        tab.DialogStatus.Should().Be("Збережено");
        await EditorTab.Edit(() => tab.QuestionField("Незалік"), "незалік");
        await EditorTab.Edit(() => tab.QuestionField("Коментар"), "коментар");
        await EditorTab.Edit(() => tab.QuestionField("Вказівка ведучому"), "вказівка");
        await EditorTab.Edit(() => tab.QuestionField("Роздатковий матеріал"), "роздатка");
        var saved = await Saved(questions["a2"]);
        (saved.AcceptedAnswers, saved.RejectedAnswers, saved.Comment, saved.HostInstructions, saved.HandoutText)
            .Should().Be(("залік", "незалік", "коментар", "вказівка", "роздатка"));
        tab.Page.FindAll(".modal-body label").Should().NotContain(l => l.TextContent == "Форма");

        await tab.CloseDialog();
        tab.Dialog.Should().BeNull();
        await tab.Open(questions["a2"]);
        tab.DialogStatus.Should().BeNull("the dialog was closed since");

        // An empty text has a row of its own in a block
        await tab.CloseDialog();
        await tab.Open(questions["b1"]);
        await EditorTab.Edit(() => tab.QuestionText, "");
        tab.Row(questions["b1"]).Should().Be("3 (порожнє запитання)");
    }

    [SkippableFact]
    public async Task CreateNext_SavesTheOpenQuestion()
    {
        var (package, tab) = await Open("1[a1]");
        await using var _ = tab;
        await tab.Open(package.QuestionIds()["a1"]);

        await tab.QuestionText.ChangeAsync("змінено");
        await tab.CreateNext();

        await Expect(package, tab, "1[змінено new]", "Запитання додано");
        tab.Dialog.Should().Be("Запитання 2 (Тур 1)");
        tab.QuestionText.GetAttribute("value").Should().BeNullOrEmpty();
        await Previous(tab);
        tab.QuestionText.GetAttribute("value").Should().Be("змінено");
    }

    [SkippableFact]
    public async Task RequiredFields_AreMarked_WhenTheQuestionIsOpenedAndWhenAFieldLosesFocus()
    {
        var author = NewAuthor("Автор");
        var (package, tab) = await Open("1[a1 a2]", p =>
        {
            p.Tours[0].Questions[1].Source = "Джерело";
            p.Tours[0].Questions[1].Authors = [author];
        });
        await using var _ = tab;
        var questions = package.QuestionIds();

        await tab.Open(questions["a1"]);
        tab.MarkedAsEmpty.Should().Equal("Джерело", "field", "Автори", "authors");
        await tab.QuestionField("Джерело").ChangeAsync("Книга");
        tab.MarkedAsEmpty.Should().Equal(["Джерело", "field", "Автори", "authors"], "the field still has the focus");
        await tab.QuestionField("Джерело").BlurAsync(new());
        tab.MarkedAsEmpty.Should().Equal("Автори", "authors");
        await tab.SetAuthors(^1, author);
        tab.MarkedAsEmpty.Should().BeEmpty();
        tab.DialogStatus.Should().Be("Збережено");
        (await Read(db => db.Questions.Where(q => q.Id == questions["a1"]).SelectMany(q => q.Authors).Select(a => a.Id).ToListAsync())).Should().Equal(author.Id);

        await EditorTab.Edit(() => tab.QuestionText, "");
        await EditorTab.Edit(() => tab.QuestionField("Відповідь"), " ");
        tab.MarkedAsEmpty.Should().Equal("field", "field");
        await Next(tab);
        tab.MarkedAsEmpty.Should().BeEmpty();
        await tab.CreateNext();
        tab.MarkedAsEmpty.Should().Equal("field", "field", "Джерело", "field", "Автори", "authors");
    }

    [SkippableFact]
    public async Task TheNumber_IsEditedOnlyInAManuallyNumberedPackage()
    {
        var (package, tab) = await Open("1[a1 a2]");
        await using var _ = tab;
        var question = package.QuestionIds()["a1"];
        await tab.Open(question);
        IElement Number() => tab.QuestionField("Номер");

        Number().HasAttribute("disabled").Should().BeTrue();
        tab.DialogBody.Should().Contain("Автоматична нумерація");
        await tab.SetNumberingMode(QuestionNumberingMode.Manual);
        tab.Dialog.Should().Be("Запитання 1 (Тур 1)", "the dialog stays open");
        Number().HasAttribute("disabled").Should().BeFalse();
        tab.DialogBody.Should().NotContain("Автоматична нумерація");

        await EditorTab.Edit(Number, "1а");
        tab.DialogStatus.Should().Be("Збережено");
        (tab.Dialog, tab.Row(question)).Should().Be(("Запитання 1а (Тур 1)", "1а a1"));
        (await Saved(question)).Number.Should().Be("1а");

        await using (var other = await OpenTab(package))
            await other.SetNumberingMode(QuestionNumberingMode.Global);
        await tab.QuestionText.ChangeAsync("змінено");
        await EditorTab.Edit(Number, "7");
        tab.DialogStatus.Should().Be("Збережено, крім номера: нумерація пакета вже автоматична. Оновіть сторінку.");
        Number().GetAttribute("value").Should().Be("1а", "it is what the page has read");
        var saved = await Saved(question);
        (saved.Number, saved.Text).Should().Be(("1", "змінено"));
    }

    [SkippableFact]
    public async Task AQuestionOfATheme_HasAValueAndAnAnswerForm()
    {
        var (package, tab) = await Open("1[a1 a2] 2[b1]", p =>
        {
            p.Type = PackageType.Shvager;
            p.Tours[0].Title = "Річки";
        });
        await using var _ = tab;
        var questions = package.QuestionIds();

        await tab.Open(questions["a2"]);
        tab.Dialog.Should().Be("Запитання за 20 (Тема 1. Річки)");
        tab.QuestionField("Вартість").HasAttribute("disabled").Should().BeTrue();
        tab.DialogBody.Should().Contain("Вартість призначається автоматично за позицією");
        await EditorTab.Edit(() => tab.QuestionField("Форма"), "таку назву");
        (await Saved(questions["a2"])).AnswerForm.Should().Be("таку назву");
        await Next(tab);
        tab.Dialog.Should().Be("Запитання за 10 (Тема 2)");
        await tab.CreateNext();
        tab.Dialog.Should().Be("Запитання за 20 (Тема 2)");
    }
}
