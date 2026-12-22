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
    public void Map_Template_ARewrittenQuestionInAMatchingTheme_IsMappedByValue_WithAWarning()
    {
        var package = PackageFor(Sheet, tours => tours[2].Questions[3].Text = "Зовсім інше формулювання запитання про серіал і пароль");

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.QuestionIds[13].Should().Be(304);
        mapping.Warnings.Should().ContainSingle().Which.Should().Contain("відрізняється від пакета: 1 (тема 3: 40)").And.Contain("за номіналом");
    }

    [Fact]
    public void Map_Template_AMostlyRewrittenTheme_IsNotMappedByValue()
    {
        // Two of five questions match: enough to pair the theme, not enough to trust its values
        var package = PackageFor(Sheet, tours =>
        {
            foreach (var question in tours[2].Questions.Skip(2))
                question.Text = "Зовсім інше формулювання запитання про серіал і пароль";
        });

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.QuestionIds.Skip(10).Take(5).Should().Equal(301, 302, null, null, null);
        mapping.Warnings.Should().ContainSingle().Which.Should().Contain("немає в пакеті: 3 (тема 3: 30, 40, 50)");
    }

    [Fact]
    public void Map_Template_AWeakMatchCountsOnlyAtTheSameValue()
    {
        const string sheetText = "10. альфа бета гамма дельта епсилон дзета ета тета";
        const string weak = "альфа бета гамма один два три чотири пʼятнадцять"; // Dice 3/8
        ShvagerStatsMapper.Dice(ShvagerStatsMapper.Words(sheetText), ShvagerStatsMapper.Words(weak)).Should().BeInRange(0.3, 0.45);
        var theme = Sheet.Themes[0];

        int? MappedAs(bool template, string number)
        {
            // The theme's other questions agree in text, one of them at another value, so nothing is attached by value alone
            var sheet = With(Sheet, template, [theme with { Questions = [theme.Questions[0] with { Text = sheetText }, .. theme.Questions.Skip(1)] }]);
            var package = PackageFor(Sheet, tours =>
            {
                tours.RemoveRange(1, 7);
                tours[0].Questions[0].Text = weak;
                tours[0].Questions[0].Number = number;
                tours[0].Questions[4].Number = "60";
            });
            return ShvagerStatsMapper.Map(package, sheet).QuestionIds[0];
        }

        MappedAs(template: true, number: "10").Should().Be(101);
        MappedAs(template: true, number: "50").Should().BeNull();
        MappedAs(template: false, number: "10").Should().BeNull();
    }

    [Fact]
    public void Map_ThemesInAnotherOrder_ArePairedByText()
    {
        var package = PackageFor(Sheet, tours => (tours[1].Questions, tours[2].Questions) = (tours[2].Questions, tours[1].Questions));

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.QuestionIds.Skip(5).Take(10).Should().Equal(201, 202, 203, 204, 205, 301, 302, 303, 304, 305);
        mapping.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Map_QuestionsAtOtherValues_ArePairedByText_AndCounted()
    {
        var package = PackageFor(Sheet, tours =>
        {
            var q = tours[0].Questions;
            (q[0].Text, q[1].Text) = (q[1].Text, q[0].Text);
        });

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.QuestionIds.Take(5).Should().Equal(102, 101, 103, 104, 105);
        mapping.Warnings.Should().ContainSingle().Which.Should().Contain("іншим номіналом, ніж у пакеті: 2");
    }

    [Fact]
    public void Map_AQuestionWithAMergedNumber_IsPairedByItsText()
    {
        var package = PackageFor(Sheet, tours => tours[0].Questions[0].Number = "10-20");

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.QuestionIds[0].Should().Be(101);
        mapping.Warnings.Should().ContainSingle().Which.Should().Contain("іншим номіналом");
    }

    private static ShvagerSheet With(ShvagerSheet sheet, bool template, IReadOnlyList<ShvagerSheetTheme> themes) => new()
    {
        IsLeagueTemplate = template,
        Themes = themes,
        Battles = sheet.Battles,
        Players = sheet.Players,
        Warnings = []
    };

    [Fact]
    public void Map_RowsWithoutTextInAMatchingTheme_AreMappedByValue_AndDontOutvoteTheTheme()
    {
        // Theme 1 with three of its five sheet rows text-less: the two with text decide, the rest follow by value
        var sheet = With(Sheet, template: true,
            [Sheet.Themes[0] with { Questions = Sheet.Themes[0].Questions.Select((q, i) => i < 3 ? q with { Text = "" } : q).ToList() }]);

        var mapping = ShvagerStatsMapper.Map(PackageFor(Sheet), sheet);

        mapping.QuestionIds.Should().Equal(101, 102, 103, 104, 105);
        mapping.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Map_TheTabOfAnotherRound_IsRefused()
    {
        var other = ShvagerSheetParser.Parse(ResultsFixtures.Read("shvager_osin2026_kolo3.csv"));

        FluentActions.Invoking(() => ShvagerStatsMapper.Map(PackageFor(other), Sheet))
            .Should().Throw<ResultsLoadException>().WithMessage("*не відповідає пакету*0 з 8 тем*");
    }

    [Fact]
    public void Map_ThemesThatThePackageDoesNotHave_AreReportedByNumber_NeverByTitle()
    {
        var package = PackageFor(Sheet, tours => tours.RemoveRange(6, 2));

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.MappedCount.Should().Be(30);
        mapping.Warnings.Should().ContainSingle().Which.Should()
            .Contain("Тем таблиці, яких немає в пакеті: 2 (за порядком у таблиці: 7, 8)").And.NotContain(Sheet.Themes[6].Title);
    }

    [Fact]
    public void Map_FewerThanHalfOfTheThemesInThePackage_IsRefused()
    {
        ShvagerMapping MapTo(int tours) => ShvagerStatsMapper.Map(PackageFor(Sheet, all => all.RemoveRange(tours, 8 - tours)), Sheet);

        MapTo(4).MappedCount.Should().Be(20);
        FluentActions.Invoking(() => MapTo(3)).Should().Throw<ResultsLoadException>().WithMessage("*лише 3 з 8 тем*");
    }

    private static readonly ShvagerSheet Grid = ShvagerSheetParser.Parse(ResultsFixtures.Read("shvager_grid_text_in_b.csv"));

    [Fact]
    public void Map_OneTabOfAPackageMadeOfSeveral_MapsItsThemesOnly()
    {
        // The whole tournament in one package: this tab's themes come after another tab's
        var other = PackageFor(ShvagerSheetParser.Parse(ResultsFixtures.Read("shvager_grid_text_in_a.csv"))).Tours;
        var package = PackageFor(Grid);
        foreach (var tour in other)
        {
            tour.OrderIndex -= 8;
            tour.Questions.ForEach(q => q.Id += 5000);
        }
        package.Tours.AddRange(other);

        var mapping = ShvagerStatsMapper.Map(package, Grid);

        mapping.QuestionIds.Take(6).Should().Equal(101, 102, 103, 104, 105, 201);
        mapping.MappedCount.Should().Be(40);
        mapping.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Map_AnotherEditionOfTheRound_MapsTheSharedQuestions_AndNeverByValue()
    {
        // In every theme two questions are replaced and the rest move two values down; the themes go in reverse order
        var package = PackageFor(Grid, tours =>
        {
            foreach (var tour in tours)
            {
                var q = tour.Questions;
                for (var i = 0; i < 3; i++)
                    q[i].Text = q[i + 2].Text;
                for (var i = 0; i < 5; i++)
                    q[i].Id = i < 3 ? q[i].Id : q[i].Id + 9000;
                q[3].Text = $"Запитання іншої редакції {tour.Number} про щось своє";
                q[4].Text = $"Ще одне нове запитання {tour.Number}, якого таблиця не має";
                tour.OrderIndex = -tour.OrderIndex;
            }
        });

        var mapping = ShvagerStatsMapper.Map(package, Grid);

        // The sheet's 30, 40 and 50 are the package's 10, 20 and 30; its 10 and 20 aren't there
        mapping.QuestionIds.Should().Equal(Enumerable.Range(1, 8).SelectMany(t => new int?[] { null, null, t * 100 + 1, t * 100 + 2, t * 100 + 3 }));
        mapping.Warnings.Should().HaveCount(2);
        mapping.Warnings[0].Should().Contain("Запитань таблиці, яких немає в пакеті: 16 (тема 1: 10, 20; тема 2: 10, 20;");
        mapping.Warnings[1].Should().Contain("іншим номіналом, ніж у пакеті: 24");
    }

    [Fact]
    public void Map_AReplacedQuestionAtTheSameValue_IsLeftWithoutStats_OutsideTheTemplate()
    {
        // The theme's other four questions agree in text and value, and still it is another question
        var package = PackageFor(Grid, tours => tours[2].Questions[3].Text = "Зовсім інше запитання про серіал і пароль");

        var mapping = ShvagerStatsMapper.Map(package, Grid);

        mapping.QuestionIds[13].Should().BeNull();
        mapping.MappedCount.Should().Be(39);
        mapping.Warnings.Should().ContainSingle().Which.Should().Contain("немає в пакеті: 1 (тема 3: 40)");
    }

    [Fact]
    public void Map_TheSameQuestionTwiceInTheSheet_IsMappedOnce()
    {
        var theme = Grid.Themes[0];
        var sheet = With(Grid, template: false,
            [theme with { Questions = [.. theme.Questions.Take(4), theme.Questions[4] with { Text = theme.Questions[0].Text }] }, .. Grid.Themes.Skip(1)]);

        var mapping = ShvagerStatsMapper.Map(PackageFor(Grid), sheet);

        mapping.QuestionIds.Take(5).Should().Equal(101, 102, 103, 104, null);
        mapping.QuestionIds.Where(id => id != null).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Map_AThemeThatSharesOneQuestion_IsNotPaired()
    {
        var package = PackageFor(Grid, tours =>
        {
            for (var i = 1; i < 5; i++)
                tours[4].Questions[i].Text = $"Нове запитання номер {i} про щось зовсім інше";
        });

        var mapping = ShvagerStatsMapper.Map(package, Grid);

        mapping.QuestionIds.Skip(20).Take(5).Should().OnlyContain(id => id == null);
        mapping.Warnings.Should().ContainSingle().Which.Should().Contain("Тем таблиці, яких немає в пакеті: 1 (за порядком у таблиці: 5)");
    }

    [Fact]
    public void Map_AThemeTwiceInTheSheet_IsMappedOnce_ToTheTourAtItsPosition()
    {
        var copy = With(Grid, template: false, [Grid.Themes[0], .. Grid.Themes]);

        var mapping = ShvagerStatsMapper.Map(PackageFor(Grid), copy);

        // The first copy stands where the package has the theme
        mapping.QuestionIds.Take(10).Should().Equal(101, 102, 103, 104, 105, null, null, null, null, null);
        mapping.QuestionIds.Skip(10).Take(5).Should().Equal(201, 202, 203, 204, 205);
        mapping.Warnings.Should().ContainSingle().Which.Should().Contain("Тем таблиці, яких немає в пакеті: 1 (за порядком у таблиці: 2)");
    }

    [Fact]
    public void Map_ATourTwiceInThePackage_TheOneAtTheThemesPositionWins()
    {
        // The package's third tour repeats the texts of the second one
        var package = PackageFor(Grid, tours => tours[2].Questions.Zip(tours[1].Questions).ToList().ForEach(q => q.First.Text = q.Second.Text));

        var mapping = ShvagerStatsMapper.Map(package, With(Grid, template: false, [Grid.Themes[0], Grid.Themes[3], Grid.Themes[1]]));

        mapping.QuestionIds.Should().Equal(101, 102, 103, 104, 105, 401, 402, 403, 404, 405, 301, 302, 303, 304, 305);
    }

    [Fact]
    public void Map_TwoToursShareQuestionsWithATheme_TheOneWithMoreWins()
    {
        // Tour 1 took two questions of theme 2; tour 2 still has the other three and those two
        var package = PackageFor(Grid, tours =>
        {
            tours[0].Questions[0].Text = tours[1].Questions[0].Text;
            tours[0].Questions[1].Text = tours[1].Questions[1].Text;
        });

        var mapping = ShvagerStatsMapper.Map(package, With(Grid, template: false, [Grid.Themes[1]]));

        mapping.QuestionIds.Should().Equal(201, 202, 203, 204, 205);
    }

    [Fact]
    public void Map_AQuestionTwiceInATour_TheOneAtTheSameValueWins()
    {
        var package = PackageFor(Grid, tours => tours[0].Questions[1].Text = tours[0].Questions[3].Text);

        ShvagerStatsMapper.Map(package, Grid).QuestionIds.Take(5).Should().Equal(101, null, 103, 104, 105);
    }

    [Fact]
    public void Map_AThemeWithASingleQuestion_IsPairedByThatQuestion()
    {
        var theme = Grid.Themes[1];
        var sheet = With(Grid, template: false, [Grid.Themes[0], theme with { Questions = [theme.Questions[2]] }]);

        var mapping = ShvagerStatsMapper.Map(PackageFor(Grid), sheet);

        mapping.QuestionIds.Should().Equal(101, 102, 103, 104, 105, 203);
        mapping.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Map_Template_ByValue_OnlyWhenThePackageQuestionIsFree()
    {
        // The rewritten row repeats the value of a row whose text is in the package
        var theme = Sheet.Themes[0];
        var rewritten = theme.Questions[0] with { Text = "Зовсім інше формулювання запитання про серіал і пароль" };
        var sheet = With(Sheet, template: true, [theme with { Questions = [.. theme.Questions, rewritten] }]);

        var mapping = ShvagerStatsMapper.Map(PackageFor(Sheet), sheet);

        mapping.QuestionIds.Should().Equal(101, 102, 103, 104, 105, null);
        mapping.Warnings.Should().ContainSingle().Which.Should().Contain("немає в пакеті: 1 (тема 1: 10)");
    }

    [Fact]
    public void Map_Template_ByValue_OnlyWhenTheThemesOtherValuesAgree()
    {
        // 10 and 20 are swapped in the package, so the value says nothing about the rewritten question for 50
        var package = PackageFor(Sheet, tours =>
        {
            var q = tours[0].Questions;
            (q[0].Text, q[1].Text) = (q[1].Text, q[0].Text);
            q[4].Text = "Зовсім інше формулювання запитання про серіал і пароль";
        });

        var mapping = ShvagerStatsMapper.Map(package, Sheet);

        mapping.QuestionIds.Take(5).Should().Equal(102, 101, 103, 104, null);
        mapping.Warnings.Should().HaveCount(2).And.Contain(w => w.Contains("немає в пакеті: 1 (тема 1: 50)"));
    }

    [Fact]
    public void Map_Template_ARowWithTheTextOfAnotherQuestionOfTheTheme_IsNotMappedByValue()
    {
        // The sheet asks the question for 10 twice, the second time at 50: that row is a mistake, not a rewritten question
        var theme = Sheet.Themes[0];
        var sheet = With(Sheet, template: true,
            [theme with { Questions = [.. theme.Questions.Take(4), theme.Questions[4] with { Text = theme.Questions[0].Text }] }]);

        var mapping = ShvagerStatsMapper.Map(PackageFor(Sheet), sheet);

        mapping.QuestionIds.Should().Equal(101, 102, 103, 104, null);
    }

    [Fact]
    public void Map_AHugeThemeOfTheSameQuestion_NamesOnlySomeOfItsRows()
    {
        var question = Grid.Themes[0].Questions[0];
        var sheet = With(Grid, template: false,
            [.. Grid.Themes.Skip(1), Grid.Themes[0] with { Questions = [.. Grid.Themes[0].Questions, .. Enumerable.Repeat(question, 1500)] }]);
        var package = PackageFor(Grid, tours => tours[0].Questions.AddRange(
            Enumerable.Range(0, 300).Select(i => new Question { Id = 5000 + i, OrderIndex = 5 + i, Number = "60", Text = question.Text, Answer = "а" })));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var mapping = ShvagerStatsMapper.Map(package, sheet);

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the pairing isn't quadratic in the number of pairs");
        mapping.MappedCount.Should().Be(340);
        mapping.Warnings.Should().OnlyContain(w => w.Length < 300);
    }

    [Fact]
    public void Words_OfACellFullOfLineBreaks_AreFoundInLinearTime()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 40; i++)
            ShvagerStatsMapper.Words("слово" + new string('\n', CsvReader.MaxCellLength - 10)).Should().ContainSingle();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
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
