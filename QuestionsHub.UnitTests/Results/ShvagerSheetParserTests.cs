using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;
using Xunit;

namespace QuestionsHub.UnitTests.Results;

/// <summary>
/// Fixtures are real captured tabs (players anonymized as «Гравець N»); golden values were computed with the
/// independent Python parser in tools/shvager/sheet_coverage.py.
/// </summary>
public class ShvagerSheetParserTests
{
    private static ShvagerSheet Parse(string fixture) => ShvagerSheetParser.Parse(ResultsFixtures.Read(fixture));

    private static (int Taken, int Wrong) Stat(ShvagerSheet sheet, ShvagerSheetQuestion question)
    {
        var taken = sheet.Battles.Count(b => b.PlayerIndexes.Any(p => question.Marks[p] == ShvagerMark.Correct));
        return (taken, question.Marks.Count(m => m == ShvagerMark.Wrong));
    }

    private static int Total(ShvagerSheet sheet, int player) => sheet.Questions.Sum(q => (int)q.Marks[player] * q.Value);

    [Fact]
    public void Parse_CleanRound_ReadsBattlesPlayersThemesAndMarks()
    {
        var sheet = Parse("shvager_osin2026_kolo1.csv");

        sheet.Battles.Should().HaveCount(26).And.OnlyContain(b => b.Played && b.PlayerIndexes.Count == 4);
        sheet.Battles[0].Should().BeEquivalentTo(new { Number = 1, Label = "Ліга А, червоний", Division = "А" });
        sheet.Battles.Select(b => b.Division).Distinct().Should().Equal("А", "Б1", "Б2", "В1", "В2", "В3");
        sheet.Players.Should().HaveCount(104);
        sheet.Players[0].Should().Be(new ShvagerSheetPlayer("Гравець 1", 0));
        sheet.Themes.Should().HaveCount(8).And.OnlyContain(t => t.Questions.Count == 5);
        sheet.Themes.Select(t => t.Title).Take(2).Should().Equal("Два імені", "Поховання");
        sheet.Themes[0].Questions.Select(q => q.Value).Should().Equal(10, 20, 30, 40, 50);

        var questions = sheet.Questions.ToList();
        Stat(sheet, questions[0]).Should().Be((25, 4));
        Stat(sheet, questions[^1]).Should().Be((0, 4));
        questions[0].Text.Should().StartWith("10. У ЦІЄЇ ЖІНКИ");
        sheet.Players.Select((_, p) => Total(sheet, p)).Sum().Should().Be(7500);
    }

    [Fact]
    public void Parse_TypoTwo_CountsAsOnePlus_WithWarnings()
    {
        var sheet = Parse("shvager_osin2026_kolo1.csv");

        sheet.Questions.SelectMany(q => q.Marks).Should().OnlyContain(m => m >= ShvagerMark.Wrong && m <= ShvagerMark.Correct);
        sheet.Warnings.Should().Contain(w => w.Contains("Незвичні позначки (2)"));
        // the sheet's own total counts the 2 twice: the tripwire flags that one player
        sheet.Warnings.Should().Contain(w => w.Contains("Суми очок 1 з 104 гравців") && w.Contains("формули самої таблиці"));
    }

    [Fact]
    public void Parse_BlankValueRow_TakesTheValueFromTheText_AndFlagsDoublePlus()
    {
        var sheet = Parse("shvager_vesna2026_kolo3.csv");

        sheet.Questions.Should().HaveCount(40);
        sheet.Themes.Should().OnlyContain(t => t.Questions.Select(q => q.Value).SequenceEqual(new[] { 10, 20, 30, 40, 50 }));
        sheet.Battles.Should().HaveCount(27).And.OnlyContain(b => b.Played);
        sheet.Players.Should().HaveCount(105);
        sheet.Warnings.Should().Contain(w => w.Contains("Номінал 1 запит. узято з тексту"));
        sheet.Warnings.Should().Contain(w => w.Contains("Двоє гравців одного бою") && w.Contains("(1 раз.)"));
        sheet.Warnings.Should().Contain(w => w.Contains("Суми очок 9 з 105"));
        sheet.Players.Select((_, p) => Total(sheet, p)).Sum().Should().Be(9210);
    }

    [Fact]
    public void Parse_EmptyBattleSlot_IsNotPlayed_AndThreePlayerBattlesAreRead()
    {
        var sheet = Parse("shvager_osin2026_kolo3.csv");

        sheet.Battles.Should().HaveCount(27);
        sheet.Battles.Count(b => b.Played).Should().Be(26);
        sheet.Battles.Where(b => b.Played).Select(b => b.PlayerIndexes.Count).Distinct().Should().BeEquivalentTo([3, 4]);
        sheet.Themes.Select(t => t.Title).First().Should().Be("Пʼять кімнат");
    }

    [Fact]
    public void Parse_FinalTab_HasFinalAndPlayoffDivisions_AndTwoPlayerBattle()
    {
        var sheet = Parse("shvager_zyma2022_final.csv");

        sheet.Battles.Should().HaveCount(6).And.OnlyContain(b => b.Played);
        sheet.Battles[0].Division.Should().Be("Фінал");
        sheet.Battles.Skip(1).Should().OnlyContain(b => b.Division == "Плей-оф");
        sheet.Battles.Select(b => b.PlayerIndexes.Count).Should().Contain(2);
        sheet.Players.Should().HaveCount(20);
        Stat(sheet, sheet.Questions.First()).Should().Be((6, 3));
        sheet.Players.Select((_, p) => Total(sheet, p)).Average().Should().Be(54);
    }

    [Fact]
    public void Parse_2021Round_KnowsLeagueG_AndANoteOffTheLabelGridDoesNotSplitABattle()
    {
        var sheet = Parse("shvager_lito2021_kolo1.csv");

        // «не грав» is written above one player of «Ліга А, зелений», off the 5-column label grid
        sheet.Battles.Should().HaveCount(19).And.OnlyContain(b => b.Played);
        sheet.Battles.Select(b => b.Division).Distinct().Should().BeEquivalentTo(["А", "Б", "В", "Г"]);
        sheet.Battles[2].Label.Should().Be("Ліга А, зелений");
        sheet.Battles[2].PlayerIndexes.Should().HaveCount(4);
        sheet.Warnings.Should().Contain(w => w.Contains("«не грав»"));
        sheet.Players.Should().HaveCount(76);
        Stat(sheet, sheet.Questions.First()).Should().Be((17, 1));
    }

    [Fact]
    public void Parse_RowWithMarksButNoText_IsAQuestion_AndSumRowsCloseTheTheme()
    {
        const string csv =
            ",,кільк. плюсів,кільк. мінусів,,\"Ліга А, червоний\",\r\n" +
            ",,,,,Гравець 1,Гравець 2\r\n" +
            ",Тема 1: Т,,,,,\r\n" +
            "10,10. Перше,1,0,,1,\r\n" +
            "20,,0,2,,-1,-1\r\n" +
            "Ʃ за тему,,,,,-10,-20\r\n" +
            ",Середній результат гравця на пакеті:,1,2,,30,40\r\n";

        var sheet = ShvagerSheetParser.Parse(csv);

        sheet.Themes.Should().ContainSingle().Which.Questions.Select(q => q.Value).Should().Equal(10, 20);
        sheet.Questions.Last().Text.Should().BeEmpty();
        sheet.Warnings.Should().Contain(w => w.Contains("без тексту"));
        // the summary line has counts and per-player numbers, but the theme was closed by its «Ʃ» row
        sheet.Warnings.Should().Contain(w => w.Contains("поза темою: 1"));
    }

    [Fact]
    public void Parse_CupTab_GroupLabelsHaveNoDivision()
    {
        var sheet = Parse("shvager_kubok2022_kolo1.csv");

        sheet.Battles.Should().HaveCount(23).And.OnlyContain(b => b.Played && b.Division == null);
        sheet.Players.Should().HaveCount(91);
        sheet.Themes.Select(t => t.Title).Take(2).Should().Equal("Секрет", "Еволюція");
        sheet.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Parse_EmptyFinalTab_Throws()
    {
        FluentActions.Invoking(() => Parse("shvager_osin2026_final.csv"))
            .Should().Throw<ResultsLoadException>().WithMessage("*немає запитань*");
    }

    [Fact]
    public void Parse_UnsupportedLayout_Throws()
    {
        FluentActions.Invoking(() => Parse("shvager_lito2021_final.csv"))
            .Should().Throw<ResultsLoadException>().WithMessage("*інший формат*");
    }

    [Fact]
    public void Parse_QuestionsWithoutAnyMarks_Throws()
    {
        const string csv = ",,кільк. плюсів,кільк. мінусів,,\"Ліга А, червоний\",,\r\n,,,,,Гравець 1,Гравець 2\r\n,Тема 1: Т,,,,,\r\n10,10. Текст,0,0,,,\r\n";

        FluentActions.Invoking(() => ShvagerSheetParser.Parse(csv))
            .Should().Throw<ResultsLoadException>().WithMessage("*ще не заповнено*");
    }

    [Fact]
    public void Parse_NoBattleLabels_Throws()
    {
        const string csv = ",,кільк. плюсів,кільк. мінусів\r\n,,,\r\n,Тема 1: Т,,\r\n10,10. Текст,0,0\r\n";

        FluentActions.Invoking(() => ShvagerSheetParser.Parse(csv))
            .Should().Throw<ResultsLoadException>().WithMessage("*жодного бою*");
    }

    [Fact]
    public void Parse_TextMarkAndHugeNumbers_AreSafe()
    {
        const string csv =
            ",,кільк. плюсів,кільк. мінусів,,\"Ліга А, червоний\",\r\n" +
            ",,,,,Гравець 1,Гравець 2\r\n" +
            ",Тема 1: Т,,,,,\r\n" +
            "99999999999999999999999,10. Текст,1,0,,1,так\r\n";

        var sheet = ShvagerSheetParser.Parse(csv);

        sheet.Questions.Should().ContainSingle().Which.Value.Should().Be(10);
        sheet.Questions.Single().Marks.Should().Equal(ShvagerMark.Correct, ShvagerMark.None);
        sheet.Warnings.Should().Contain(w => w.Contains("номінал у стовпці A") || w.Contains("узято з тексту"));
        sheet.Warnings.Should().Contain(w => w.Contains("з текстом замість позначки: 1"));
    }

    [Fact]
    public void Parse_QuestionRowWithoutAnyValue_IsKeptInItsTheme_ByItsCounts()
    {
        // Row 3 has neither a value in A nor a «NN.» prefix — but the sheet's count columns are numeric,
        // so it is a question (value 20 by position), not a new theme header that would split the theme
        const string csv =
            ",,кільк. плюсів,кільк. мінусів,,\"Ліга А, червоний\",\r\n" +
            ",,,,,Гравець 1,Гравець 2\r\n" +
            "junk,Тема 1: Авіація,,,,,\r\n" +
            "10,10. Перше,1,0,,1,\r\n" +
            ",[Роздатка] друге без номера,0,1,,,-1\r\n" +
            "30,30. Третє,0,0,,,\r\n" +
            ",Середній результат гравця на пакеті:,15,,,,\r\n";

        var sheet = ShvagerSheetParser.Parse(csv);

        sheet.Themes.Should().ContainSingle();
        sheet.Themes[0].Title.Should().Be("Авіація");
        sheet.Themes[0].Questions.Select(q => q.Value).Should().Equal(10, 20, 30);
        sheet.Themes[0].Questions[1].Marks.Should().Equal(ShvagerMark.None, ShvagerMark.Wrong);
        sheet.Warnings.Should().Contain(w => w.Contains("визначено за порядком у темі"));
    }

    [Fact]
    public void Parse_TheLastBattleEndsWithTheLabelGrid_NotAtTheSheetEdge()
    {
        // Two battles 5 columns apart; a helper column (numbers on question rows) further right is not a player
        const string csv =
            ",,кільк. плюсів,кільк. мінусів,,\"Ліга А, червоний\",,,,,\"Ліга Б1, жовтий\",,,,,,\r\n" +
            ",,,,,Гравець 1,Гравець 2,,,,Гравець 3,Гравець 4,,,,,\r\n" +
            ",Тема 1: Т,,,,,,,,,,,,,,,\r\n" +
            "10,10. Текст,1,0,,1,,,,,,,,,,,7\r\n";

        var sheet = ShvagerSheetParser.Parse(csv);

        sheet.Players.Select(p => p.Name).Should().Equal("Гравець 1", "Гравець 2", "Гравець 3", "Гравець 4");
        sheet.Warnings.Should().NotContain(w => w.Contains("без імені"));
    }

    [Fact]
    public void Parse_OneBattleWithANoteNextToItsLabel_UsesTheTemplateGrid()
    {
        // A one-battle final: the only gap (label → note) is no evidence of the grid
        const string csv =
            ",,кільк. плюсів,кільк. мінусів,,Фінал,,не грав,,,,,\r\n" +
            ",,,,,Гравець 1,Гравець 2,Гравець 3,Гравець 4,,,,\r\n" +
            ",Тема 1: Т,,,,,,,,,,,\r\n" +
            "10,10. Текст,1,0,,1,,,,,,,5\r\n";

        var sheet = ShvagerSheetParser.Parse(csv);

        sheet.Battles.Should().ContainSingle().Which.PlayerIndexes.Should().HaveCount(4);
        sheet.Battles[0].Division.Should().Be("Фінал");
        sheet.Players.Should().HaveCount(4, "the helper column M is outside the battle");
        sheet.Warnings.Should().Contain(w => w.Contains("«не грав»"));
    }

    [Fact]
    public void Parse_ABattleSlotWithoutALabel_IsItsOwnBattle()
    {
        // Labels at F, K and U on the 5-column grid; the slot at P has players but no label
        const string csv =
            ",,кільк. плюсів,кільк. мінусів,,А1,,,,,А2,,,,,,,,,,А4,,,\r\n" +
            ",,,,,П1,П2,,,,П3,П4,,,,П5,П6,,,,П7,П8,,\r\n" +
            ",Тема 1: Т,,,,,,,,,,,,,,,,,,,,,,\r\n" +
            "10,10. Текст,3,0,,1,,,,,1,,,,,1,,,,,1,,,\r\n";

        var sheet = ShvagerSheetParser.Parse(csv);

        sheet.Battles.Select(b => b.Label).Should().Equal("А1", "А2", ShvagerSheetParser.UnlabelledBattle, "А4");
        sheet.Battles.Should().OnlyContain(b => b.Played && b.PlayerIndexes.Count == 2);
        sheet.Warnings.Should().Contain(w => w.Contains("Боїв без назви") && w.Contains(": 1"));
    }

    [Fact]
    public void Parse_AThemeHeaderWithoutATitle_StillEndsTheTheme()
    {
        // No «Ʃ» rows; the second header has only leftover text in A
        const string csv =
            ",,кільк. плюсів,кільк. мінусів,,\"Ліга А, червоний\",\r\n" +
            ",,,,,Гравець 1,Гравець 2\r\n" +
            "junk,Тема 1: Перша,,,,,\r\n" +
            "10,10. Перше,1,0,,1,\r\n" +
            "Авіація,,,,,,\r\n" +
            "10,10. Друге,0,1,,,-1\r\n";

        var sheet = ShvagerSheetParser.Parse(csv);

        sheet.Themes.Should().HaveCount(2);
        sheet.Themes.Select(t => t.Questions.Count).Should().Equal(1, 1);
    }

    [Fact]
    public void Parse_ThemeHeaderWithAStrayMark_StaysAHeader()
    {
        // A real case (Весна 2025, Коло 4): a «1» left in a player cell of a theme header row
        const string csv =
            ",,кільк. плюсів,кільк. мінусів,,\"Ліга А, червоний\",\r\n" +
            ",,,,,Гравець 1,Гравець 2\r\n" +
            "junk,Тема 1: Перша,,,,,\r\n" +
            "10,10. Перше,1,0,,1,\r\n" +
            "Ʃ за тему,,,,,10,0\r\n" +
            "junk,Тема 2: Друга,,,,,1\r\n" +
            "10,10. Друге,0,1,,,-1\r\n";

        var sheet = ShvagerSheetParser.Parse(csv);

        sheet.Themes.Select(t => t.Title).Should().Equal("Перша", "Друга");
        sheet.Warnings.Should().Contain(w => w.Contains("рядках назв тем"));
    }

    [Fact]
    public void Parse_MarksInAColumnWithoutAName_AreCounted()
    {
        const string csv =
            ",,кільк. плюсів,кільк. мінусів,,\"Ліга А, червоний\",,\r\n" +
            ",,,,,Гравець 1,,Гравець 3\r\n" +
            ",Тема 1: Т,,,,,,\r\n" +
            "10,10. Текст,1,1,,-1,1,\r\n";

        var sheet = ShvagerSheetParser.Parse(csv);

        sheet.Players.Select(p => p.Name).Should().Equal("Гравець 1", ShvagerSheetParser.UnnamedPlayer, "Гравець 3");
        sheet.Questions.Single().Marks.Should().Equal(ShvagerMark.Wrong, ShvagerMark.Correct, ShvagerMark.None);
        sheet.Battles.Single().PlayerIndexes.Should().Equal(0, 1, 2);
        sheet.Warnings.Should().Contain(w => w.Contains("без імені гравця"));
    }

    [Theory]
    [InlineData("Ліга А, червоний", "А")]
    [InlineData("Ліга Б1, жовтий", "Б1")]
    [InlineData("Ліга В2 помаранчевий", "В2")]
    [InlineData("Ліга Г, синій", "Г")]
    [InlineData("Фінал", "Фінал")]
    [InlineData("Стиковоний бій 3", "Плей-оф")]
    [InlineData("А1", null)]
    [InlineData("не грав", null)]
    [InlineData("Лігатура", null)]
    public void Division_NormalizesKnownLabels(string label, string? expected)
    {
        ShvagerSheetParser.Division(label).Should().Be(expected);
    }
}
