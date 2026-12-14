using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;
using Xunit;

namespace QuestionsHub.UnitTests.Results;

public class ShvagerStatsMapperTests
{
    private static readonly ShvagerSheet Sheet = ShvagerSheetParser.Parse(ResultsFixtures.Read("shvager_osin2026_kolo1.csv"));

    /// <summary>
    /// A Своя гра package built from the sheet itself: tour per theme, question per row (ids = 100·tour + value/10),
    /// with the question part of the text only — as the site stores it.
    /// </summary>
    internal static Package PackageFor(ShvagerSheet sheet, Action<List<Tour>>? mutate = null)
    {
        var tours = sheet.Themes
            .Select((theme, t) => new Tour
            {
                OrderIndex = t,
                Number = (t + 1).ToString(),
                Title = theme.Title,
                Questions = theme.Questions
                    .Select((q, i) => new Question
                    {
                        Id = (t + 1) * 100 + q.Value / 10,
                        OrderIndex = i,
                        Number = q.Value.ToString(),
                        Text = QuestionPart(q.Text),
                        Answer = "a"
                    })
                    .ToList()
            })
            .ToList();
        mutate?.Invoke(tours);
        return new Package { Title = "Пакет", Type = PackageType.Shvager, Tours = tours };
    }

    private static string QuestionPart(string sheetText)
    {
        var text = sheetText.Split("\nВідповідь")[0];
        return text.Length > 4 && char.IsAsciiDigit(text[0]) ? text[4..] : text;
    }

    [Fact]
    public void Map_ThePackageOfTheTab_MapsEveryQuestion_WithoutWarnings()
    {
        var mapping = ShvagerStatsMapper.Map(PackageFor(Sheet), Sheet);

        mapping.MappedCount.Should().Be(40);
        mapping.Warnings.Should().BeEmpty();
        mapping.QuestionIds.Take(5).Should().Equal(101, 102, 103, 104, 105);
        mapping.QuestionIds[^1].Should().Be(805);
    }

    [Fact]
    public void Map_ReserveToursAfterTheThemes_AreIgnored()
    {
        var package = PackageFor(Sheet, tours => tours.Add(new Tour
        {
            OrderIndex = 8, Number = "9", Title = "ЗАПАС",
            Questions = [new Question { Id = 901, OrderIndex = 0, Number = "10-20", Text = "Резервне запитання", Answer = "a" }]
        }));

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.MappedCount.Should().Be(40);
        mapping.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Map_ARewrittenQuestionInAMatchingTheme_IsMappedByPosition_WithAWarning()
    {
        var package = PackageFor(Sheet, tours => tours[2].Questions[3].Text = "Зовсім інше формулювання запитання про серіал і пароль");

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.QuestionIds[13].Should().Be(304);
        mapping.Warnings.Should().ContainSingle().Which.Should().Contain("Тема 3").And.Contain("40").And.Contain("за номіналом");
    }

    [Fact]
    public void Map_SwappedThemes_GetNoStats()
    {
        var package = PackageFor(Sheet, tours => (tours[1].Questions, tours[2].Questions) = (tours[2].Questions, tours[1].Questions));

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.MappedCount.Should().Be(30);
        mapping.QuestionIds.Skip(5).Take(10).Should().OnlyContain(id => id == null);
        mapping.Warnings.Should().HaveCount(2).And.OnlyContain(w => w.Contains("не збігаються з туром"));
    }

    [Fact]
    public void Map_TwoQuestionsSwappedInsideATheme_AreLeftUnmapped_NotCrossAttached()
    {
        var package = PackageFor(Sheet, tours =>
        {
            var q = tours[0].Questions;
            (q[0].Text, q[1].Text) = (q[1].Text, q[0].Text);
        });

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.QuestionIds.Take(2).Should().OnlyContain(id => id == null);
        mapping.QuestionIds.Skip(2).Take(3).Should().Equal(103, 104, 105);
        mapping.Warnings.Should().HaveCount(2).And.OnlyContain(w => w.Contains("іншим запитанням теми"));
    }

    [Fact]
    public void Map_AQuestionWithAMergedNumber_IsNotPairedByValue()
    {
        var package = PackageFor(Sheet, tours => tours[0].Questions[0].Number = "10-20");

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.QuestionIds[0].Should().BeNull();
        mapping.Warnings.Should().ContainSingle().Which.Should().Contain("немає запитання з таким номіналом");
    }

    [Fact]
    public void Map_RowsWithoutTextInAMatchingTheme_AreMappedByValue_AndDontOutvoteTheTheme()
    {
        // Theme 1 with three of its five sheet rows text-less: the two with text decide, the rest follow by value
        var sheet = new ShvagerSheet
        {
            Themes = [Sheet.Themes[0] with
            {
                Questions = Sheet.Themes[0].Questions.Select((q, i) => i < 3 ? q with { Text = "" } : q).ToList()
            }],
            Battles = Sheet.Battles,
            Players = Sheet.Players,
            Warnings = []
        };

        var mapping = ShvagerStatsMapper.Map(PackageFor(Sheet), sheet);

        mapping.QuestionIds.Should().Equal(101, 102, 103, 104, 105);
        mapping.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Map_TheTabOfAnotherRound_IsRefused()
    {
        var other = ShvagerSheetParser.Parse(ResultsFixtures.Read("shvager_osin2026_kolo3.csv"));

        FluentActions.Invoking(() => ShvagerStatsMapper.Map(PackageFor(other), Sheet))
            .Should().Throw<ResultsLoadException>().WithMessage("*не відповідає пакету*0 з 40*");
    }

    [Fact]
    public void Map_MoreThemesThanTours_TheExtraThemesAreReported()
    {
        var package = PackageFor(Sheet, tours => tours.RemoveRange(6, 2));

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.MappedCount.Should().Be(30);
        mapping.Warnings.Should().HaveCount(2).And.OnlyContain(w => w.Contains("у пакеті немає туру"));
    }

    [Fact]
    public void Words_DropStressPrefixAnswerAndBrackets()
    {
        var words = ShvagerStatsMapper.Words("30. [Ведучому: читати повільно] Мале́нький кіт ЇЖАК, у ньому\nФорма: він\nКоментар: кіт");

        // stress-insensitive, й/ї kept whole (as и/і), short words and the answer part and the note dropped
        words.Should().BeEquivalentTo(ShvagerStatsMapper.Words("маленький КІТ їжак ньому"));
        words.Should().HaveCount(4);
        words.Should().NotContain(w => w.Contains("ведучому") || w.Contains("форма") || w.Contains("він"));
    }

    [Fact]
    public void Dice_IsSymmetric_AndZeroForEmpty()
    {
        var a = ShvagerStatsMapper.Words("один два три чотири");
        var b = ShvagerStatsMapper.Words("три чотири пять");

        ShvagerStatsMapper.Dice(a, b).Should().BeApproximately(2.0 * 2 / 7, 1e-9);
        ShvagerStatsMapper.Dice(b, a).Should().Be(ShvagerStatsMapper.Dice(a, b));
        ShvagerStatsMapper.Dice(a, []).Should().Be(0);
    }
}
