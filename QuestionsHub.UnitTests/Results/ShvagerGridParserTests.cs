using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;
using Xunit;

namespace QuestionsHub.UnitTests.Results;

/// <summary>
/// Tabs of other tournaments, whose layout is found from their content. Fixtures are real captured tabs of published
/// packages (players anonymized as «Гравець N»); golden values come from an independent reading of the same CSV.
/// </summary>
public class ShvagerGridParserTests
{
    private static ShvagerSheet Parse(string fixture) => ShvagerSheetParser.Parse(ResultsFixtures.Read(fixture));

    private static ShvagerSheet ParseRows(params string[] rows) => ShvagerSheetParser.Parse(string.Join("\r\n", rows) + "\r\n");

    private static (int Plus, int Minus) Counts(ShvagerSheetQuestion question) =>
        (question.Marks.Count(m => m == ShvagerMark.Correct), question.Marks.Count(m => m == ShvagerMark.Wrong));

    private static int SumOfPoints(ShvagerSheet sheet) =>
        sheet.Questions.Sum(q => q.Value * q.Marks.Sum(m => (int)m));

    /// <summary>A theme of five questions; <paramref name="row"/> makes a row from the question's text and its index 0…4.</summary>
    private static string[] Theme(string header, Func<string, int, string> row) =>
        [header, .. Enumerable.Range(0, 5).Select(i => row($"{(i + 1) * 10}. Запитання {i + 1}", i))];

    [Theory]
    // text in A, counts in B–C, battles of 4 without a spacer
    [InlineData("shvager_grid_text_in_a.csv", 8, 20, 4, 6930, 19, 1, 4, 3)]
    // text in B («1.10» in A), counts in C–D
    [InlineData("shvager_grid_text_in_b.csv", 8, 18, 4, 3480, 10, 2, 0, 4)]
    // text in A, battles of 3
    [InlineData("shvager_grid_three_players.csv", 8, 7, 3, 5350, 7, 1, 1, 0)]
    // one battle, one label
    [InlineData("shvager_grid_final.csv", 10, 1, 4, 300, 1, 0, 0, 1)]
    public void Parse_RealGrids_ReadsThemesBattlesPlayersAndMarks(
        string fixture, int themes, int battles, int players, int points, int firstPlus, int firstMinus, int lastPlus, int lastMinus)
    {
        var sheet = Parse(fixture);

        sheet.IsLeagueTemplate.Should().BeFalse();
        sheet.Themes.Should().HaveCount(themes);
        sheet.Themes.Should().OnlyContain(t => t.Questions.Select(q => q.Value).SequenceEqual(new[] { 10, 20, 30, 40, 50 }));
        sheet.Battles.Should().HaveCount(battles).And.OnlyContain(b => b.Played && b.PlayerIndexes.Count == players);
        sheet.Players.Should().HaveCount(battles * players);
        sheet.Players[0].Name.Should().Be("Гравець 1");
        sheet.Players[^1].Should().Be(new ShvagerSheetPlayer($"Гравець {battles * players}", battles - 1));
        SumOfPoints(sheet).Should().Be(points);
        Counts(sheet.Questions.First()).Should().Be((firstPlus, firstMinus));
        Counts(sheet.Questions.Last()).Should().Be((lastPlus, lastMinus));
        sheet.Warnings.Should().BeEmpty("the counts agree with the sheet's own «Плюс»/«Мінус» columns");
    }

    [Fact]
    public void Parse_RealGrid_KeepsTheTournamentsBattleLabels()
    {
        var sheet = Parse("shvager_grid_three_players.csv");

        sheet.Battles.Select(b => b.Label).Should().Equal(
            "Фінал - Б29 (34)", "Малий фінал - Б30 (30)", "Б31 (32)", "Б32 (33)", "Б33 (31)", "Б34 (27)", "Б35 (28)");
        sheet.Battles[0].Division.Should().Be("Фінал");
        sheet.Themes.Select(t => t.Title).Take(2).Should().Equal("Іспанська", "Прізвища з подвійною Б");
        sheet.Questions.First().Text.Should().StartWith("10. Почнемо");
    }

    [Fact]
    public void Parse_ALeagueFinalWithoutALabelRow_IsOneBattle()
    {
        // The league's own 2021 final isn't in its template: row 1 is empty, the names start in C, no count columns
        var sheet = Parse("shvager_lito2021_final.csv");

        sheet.IsLeagueTemplate.Should().BeFalse();
        sheet.Themes.Should().HaveCount(9, "eight themes and the shoot-out");
        sheet.Questions.Should().HaveCount(45);
        sheet.Battles.Should().ContainSingle().Which.PlayerIndexes.Should().HaveCount(4);
        // «Ʃ» rows are no questions, a card that lost its «40.» still is one
        sheet.Themes[3].Questions.Select(q => q.Value).Should().Equal(10, 20, 30, 40, 50);
        sheet.Warnings.Should().Contain(w => w.Contains("Номінал 1 запит. визначено за порядком у темі"));
        sheet.Warnings.Should().NotContain(w => w.Contains("узято з тексту"), "this layout has no column of values");
    }

    [Fact]
    public void Parse_NamesInTheFirstRow_AreOneBattle_AndNeverALabelOrAWarning()
    {
        var sheet = ParseRows([
            ",Бій Тарас,Олена Плюснін,Гра Іван,Ліна Фінал-Коваль",
            .. Theme("Тема 1: Моря,,,,", (text, i) => $"{text},{(i == 0 ? "1" : "")},{(i == 1 ? "-1" : "")},,{(i == 2 ? "1" : "")}")]);

        sheet.Battles.Should().ContainSingle();
        sheet.Battles[0].Label.Should().Be(ShvagerSheetParser.UnlabelledBattle);
        sheet.Players.Select(p => p.Name).Should().Equal("Бій Тарас", "Олена Плюснін", "Гра Іван", "Ліна Фінал-Коваль");
        sheet.Themes.Should().ContainSingle().Which.Title.Should().Be("Моря");
        sheet.Questions.Select(q => Counts(q)).Should().Equal((1, 0), (0, 1), (1, 0), (0, 0), (0, 0));
        sheet.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Parse_ANameWhereALabelIsExpected_IsNeitherStoredNorQuoted()
    {
        // Labels at B and E (battles of 3), a note with a name above the second player, a name in brackets after a label
        var sheet = ParseRows([
            ",Бій 1 (Олена Коваль),Іван Мельник запізнився,,Бій 2,,",
            ",П1,П2,П3,П4,П5,П6",
            .. Theme("Тема 1: Т,,,,,,", (text, i) => $"{text},1,,,,-1,")]);

        sheet.Battles.Select(b => b.Label).Should().Equal("Бій 1", "Бій 2");
        sheet.Battles.Should().OnlyContain(b => b.PlayerIndexes.Count == 3);
        sheet.Warnings.Should().ContainSingle().Which.Should().Contain("Приміток у рядку назв боїв: 1");
        string.Join(' ', sheet.Warnings).Should().NotContain("Мельник").And.NotContain("Коваль");
    }

    [Fact]
    public void Parse_UnknownLabelsOnAGrid_StillSplitTheBattles_WithoutBeingStored()
    {
        var sheet = ParseRows([
            ",Червоний стіл,,,Синій стіл,,,Жовтий стіл,,",
            ",П1,П2,П3,П4,П5,П6,П7,П8,П9",
            .. Theme("Тема 1: Т,,,,,,,,,", (text, _) => $"{text},1,,,,1,,,,-1")]);

        sheet.Battles.Should().HaveCount(3).And.OnlyContain(b => b.PlayerIndexes.Count == 3 && b.Label == ShvagerSheetParser.UnlabelledBattle);
    }

    [Fact]
    public void Parse_ABattleSlotWithoutALabel_IsItsOwnBattle_AndNamesPastTheGridAreReported()
    {
        // Labels at B, H and K; the slot at E has players but no label; the names at N and O are past the last battle
        var sheet = ParseRows([
            ",Бій 1,,,,,,Бій 3,,,Бій 4,,,,",
            ",П1,П2,П3,П4,П5,П6,П7,П8,П9,П10,П11,П12,Разом,Середнє",
            .. Theme("Тема 1: Т,,,,,,,,,,,,,,", (text, _) => $"{text},1,,,1,,,1,,,1,,,4,1")]);

        sheet.Battles.Select(b => b.Label).Should().Equal("Бій 1", ShvagerSheetParser.UnlabelledBattle, "Бій 3", "Бій 4");
        sheet.Players.Should().HaveCount(12);
        sheet.Warnings.Should().Contain(w => w.Contains("Боїв без назви") && w.Contains(": 1"));
        sheet.Warnings.Should().Contain(w => w.Contains("поза боями: 2"));
    }

    [Theory]
    [InlineData(4, 3, 4, 4)]
    [InlineData(4, 4, 3, 4)]
    [InlineData(3, 4, 3, 3)]
    public void Parse_BattlesOfDifferentWidths_StartAtTheirLabels(params int[] widths)
    {
        // The first player of every battle has a plus
        var sheet = ParseRows([
            "," + string.Join(',', widths.Select((w, i) => $"Бій {i + 1}" + new string(',', w - 1))),
            "," + string.Join(',', Enumerable.Range(1, widths.Sum()).Select(p => $"П{p}")),
            .. Theme("Тема 1: Т", (text, _) => $"{text}," + string.Join(',', widths.Select(w => "1" + new string(',', w - 1))))]);

        sheet.Battles.Select(b => b.Label).Should().Equal("Бій 1", "Бій 2", "Бій 3", "Бій 4");
        sheet.Battles.Select(b => b.PlayerIndexes.Count).Should().Equal(widths);
        sheet.Questions.Should().OnlyContain(q => sheet.Battles.All(b => q.Marks[b.PlayerIndexes[0]] == ShvagerMark.Correct));
        sheet.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Parse_UnknownLabelsAtUnevenGaps_AreRefused()
    {
        FluentActions.Invoking(() => ParseRows([
                ",Червоні,,,,Сині,,,Жовті,,,", ",П1,П2,П3,П4,П5,П6,П7,П8,П9,П10,П11", .. Theme("Тема 1: Т", (text, _) => $"{text},1,,,,1,,,1,,,")]))
            .Should().Throw<ResultsLoadException>().WithMessage("*межі боїв*поза ними*");
    }

    [Fact]
    public void Parse_ALastBattleWiderThanTheOthers_LosesAPlayerOnlyWithAWarning()
    {
        // Could as well be a helper column: skipped, and said
        var sheet = ParseRows([
            ",Бій 1,,,Бій 2,,,", ",П1,П2,П3,П4,П5,П6,П7", .. Theme("Тема 1: Т", (text, _) => $"{text},1,,,1,,,")]);

        sheet.Battles.Select(b => b.PlayerIndexes.Count).Should().Equal(3, 3);
        sheet.Warnings.Should().ContainSingle().Which.Should().Contain("поза боями: 1");
    }

    [Fact]
    public void Parse_TheOnlyLabelNotOverTheFirstPlayer_StillCoversAllPlayers()
    {
        var sheet = ParseRows([",,Фінал,,", ",П1,П2,П3,П4", .. Theme("Тема 1: Т", (text, _) => $"{text},1,,,-1")]);

        sheet.Battles.Should().ContainSingle().Which.Label.Should().Be("Фінал");
        sheet.Players.Select(p => p.Name).Should().Equal("П1", "П2", "П3", "П4");
    }

    [Fact]
    public void Parse_FivePlayersInABattle_AreReadWithAWarning_SixAreRefused()
    {
        var five = ParseRows([",П1,П2,П3,П4,Взято", .. Theme("Тема 1: Т", (text, _) => $"{text},1,,,,")]);

        five.Battles.Single().PlayerIndexes.Should().HaveCount(5);
        five.Warnings.Should().ContainSingle().Which.Should().Contain("більше ніж 4: 1").And.Contain("зайвий стовпець");
        FluentActions.Invoking(() => ParseRows([",П1,П2,П3,П4,П5,П6", .. Theme("Тема 1: Т", (text, _) => $"{text},1,,,,,")]))
            .Should().Throw<ResultsLoadException>().WithMessage("*гравців — 6*");
    }

    [Fact]
    public void Parse_CountHeadingsInTheLabelRow_AreFound()
    {
        var sheet = ParseRows([
            ",Кільк. плюсів,Кільк. мінусів,Бій 1,,", ",,,П1,П2,П3", .. Theme("Тема 1: Т", (text, _) => $"{text},1,0,1,,")]);

        sheet.Players.Should().HaveCount(3);
        sheet.Questions.Should().OnlyContain(q => q.Marks.Count(m => m == ShvagerMark.Correct) == 1);
        sheet.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Parse_AThemeRowWithCounts_IsAHeader_NotAQuestion()
    {
        var sheet = ParseRows([
            ",,,Бій 1,,", ",Плюс,Мінус,П1,П2,П3",
            .. Theme("Тема 1: Перша,5,0,,,", (text, _) => $"{text},1,0,1,,"),
            .. Theme("Тема 2: Друга,0,0,,,", (text, _) => $"{text},0,0,,,")]);

        sheet.Themes.Select(t => t.Title).Should().Equal("Перша", "Друга");
        sheet.Themes.Should().OnlyContain(t => t.Questions.Count == 5);
        sheet.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Parse_CountsThatDisagreeWithTheMarks_AreReported()
    {
        string[] Rows(Func<int, string> counts) => [
            ",,,Бій 1,,", ",Плюс,Мінус,П1,П2,П3",
            .. Theme("Тема 1: Т,,,,,", (text, i) => $"{text},{counts(i)},1,-1,")];

        ParseRows(Rows(_ => "1,1")).Warnings.Should().BeEmpty();
        ParseRows(Rows(i => i == 0 ? "2,1" : "1,1")).Warnings.Should().ContainSingle()
            .Which.Should().Contain("у 1 з 5 запит.").And.NotContain("прочитано неправильно");
        ParseRows(Rows(i => i < 3 ? "0,0" : "1,1")).Warnings.Should().ContainSingle()
            .Which.Should().Contain("у 3 з 5 запит.").And.Contain("прочитано неправильно");
    }

    [Fact]
    public void Parse_ACardWithoutItsNumber_IsAQuestionOfItsTheme_NotAHeader()
    {
        var rows = Theme("Тема 1: Т,,,", (text, _) => $"{text},1,,");
        rows[3] = "\"[Роздатка] без номера\nВідповідь: так\",,-1,";

        var sheet = ParseRows([",П1,П2,П3", .. rows, .. Theme("Тема 2: Друга,,,", (text, _) => $"{text},,,1")]);

        sheet.Themes.Select(t => t.Title).Should().Equal("Т", "Друга");
        sheet.Themes[0].Questions.Select(q => q.Value).Should().Equal(10, 20, 30, 40, 50);
        Counts(sheet.Themes[0].Questions[2]).Should().Be((0, 1));
        sheet.Warnings.Should().ContainSingle().Which.Should().Contain("визначено за порядком у темі");
    }

    [Fact]
    public void Parse_ThemesWithoutHeaders_EndAfterFiveQuestions()
    {
        var sheet = ParseRows([
            ",П1,П2,П3",
            .. Theme("", (text, _) => $"{text},1,,").Skip(1),
            .. Theme("", (text, _) => $"{text},,1,").Skip(1)]);

        sheet.Themes.Should().HaveCount(2).And.OnlyContain(t => t.Questions.Count == 5 && t.Title == "");
        sheet.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Тема 1: Т")]
    public void Parse_AShortThemeWithoutAHeaderAfterIt_DoesNotTakeTheNextThemesQuestions(string firstHeader)
    {
        var full = Theme("", (text, _) => $"{text},1,,").Skip(1).ToArray();

        // The first theme has no «50.»; the second and the third have no header
        var sheet = ParseRows([",П1,П2,П3", firstHeader, .. full.Take(4), .. full, .. full]);

        sheet.Themes.Select(t => t.Questions.Count).Should().Equal(4, 5, 5);
        sheet.Themes.Skip(1).Should().OnlyContain(t => t.Questions[0].Value == 10);
        sheet.Warnings.Should().ContainSingle().Which.Should().Contain("запитань не 5: 1");
    }

    [Fact]
    public void Parse_AMistypedValueInAThemeWithAHeader_DoesNotSplitTheTheme()
    {
        var rows = Theme("Тема 1: Т", (text, _) => $"{text},1,,");
        rows[4] = rows[4].Replace("40.", "30.");

        ParseRows([",П1,П2,П3", .. rows]).Themes.Should().ContainSingle().Which.Questions.Should().HaveCount(5);
    }

    [Fact]
    public void Parse_NumbersWithABracket_AreQuestions()
    {
        var rows = Theme("Тема 1: Т", (text, _) => $"{text.Replace('.', ')')},1,,");

        ParseRows([",П1,П2,П3", .. rows]).Questions.Select(q => q.Value).Should().Equal(10, 20, 30, 40, 50);
    }

    [Fact]
    public void Parse_CellsFullOfLineBreaks_AreReadInLinearTime()
    {
        // Each cell just under the length cap; a regex that rescans the breaks from every line takes seconds here
        var hostile = "\"x" + new string('\n', CsvReader.MaxCellLength - 10) + "\"";
        var csv = string.Join("\r\n", [",П1,П2,П3", .. Theme("Тема 1: Т", (text, _) => $"{text},1,,"), .. Enumerable.Repeat(hostile, 40)]);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        ShvagerSheetParser.Parse(csv).Questions.Should().HaveCount(5);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void Parse_MarksInARowWithoutText_AreReported()
    {
        var sheet = ParseRows([",П1,П2,П3", .. Theme("Тема 1: Т,,,", (text, _) => $"{text},1,,"), ",1,,-1"]);

        sheet.Questions.Should().HaveCount(5);
        sheet.Warnings.Should().ContainSingle().Which.Should().Contain("без тексту запитання: 1");
    }

    [Fact]
    public void Parse_ManyNamesWithoutBattleLabels_AreRefused()
    {
        FluentActions.Invoking(() => ParseRows([
                ",П1,П2,П3,П4,П5,П6,П7,П8", .. Theme("Тема 1: Т,,,,,,,,", (text, _) => $"{text},1,,,,,,,")]))
            .Should().Throw<ResultsLoadException>().WithMessage("*межі боїв*гравців — 8*");
    }

    [Fact]
    public void Parse_ALabelOverEveryPlayer_IsRefused()
    {
        // Something about each player (a town, a seed) stands where the battle labels are expected
        FluentActions.Invoking(() => ParseRows([
                ",Львів,Київ,Одеса", ",П1,П2,П3", .. Theme("Тема 1: Т,,,", (text, _) => $"{text},1,,")]))
            .Should().Throw<ResultsLoadException>().WithMessage("*межі боїв*");
    }

    [Theory]
    [InlineData("Гравець,IO,IO+,IO-\r\nП1,800,890,-90\r\nП2,650,650,0\r\nП3,640,700,-60\r\n", "*не знайдено запитань*")]
    [InlineData(",Тема 1,,,,\r\n,10,20,30,40,50\r\nП1,1,,,-1,\r\nП2,,1,,,\r\n", "*не знайдено запитань*")]
    [InlineData(",,,\r\n,,,\r\n,,,\r\n,,,\r\n", "*не знайдено запитань*")]
    [InlineData("10. а,1\r\n20. б,\r\n30. в,\r\n40. г,\r\n50. ґ,\r\n", "*імен*гравців*")]
    [InlineData("Плюс\r\n", "*менше трьох рядків*")]
    [InlineData("", "*менше трьох рядків*")]
    public void Parse_OtherTables_AreRefusedWithAMessage(string csv, string message)
    {
        FluentActions.Invoking(() => ShvagerSheetParser.Parse(csv)).Should().Throw<ResultsLoadException>().WithMessage(message);
    }

    [Fact]
    public void Parse_AGridWithoutAnyMarks_IsRefused()
    {
        FluentActions.Invoking(() => ParseRows([",П1,П2,П3", .. Theme("Тема 1: Т,,,", (text, _) => $"{text},,,")]))
            .Should().Throw<ResultsLoadException>().WithMessage("*ще не заповнено*");
    }

    [Theory]
    [InlineData("Бій 22 (35)", "Бій 22 (35)")]
    [InlineData("бій №3", "бій №3")]
    [InlineData("Фінал - Б29 (34)", "Фінал - Б29 (34)")]
    [InlineData("Малий  фінал", "Малий фінал")]
    [InlineData("Б31 (32)", "Б31 (32)")]
    [InlineData("Група А", "Група А")]
    [InlineData("Ліга 2, бій 7", "Ліга 2")]
    [InlineData("Бій 3: Олена Коваль", "Бій 3")]
    [InlineData("Бій Олени Коваль", "Бій")]
    [InlineData("Бійченко Іван", null)]
    [InlineData("Богдан 1", null)]
    [InlineData("Граб Олег", null)]
    [InlineData("не грав", null)]
    [InlineData("7", null)]
    [InlineData("", null)]
    public void BattleLabel_KeepsOnlyTheBattlePart(string cell, string? expected)
    {
        ShvagerSheetLayout.BattleLabel(cell).Should().Be(expected);
    }
}
