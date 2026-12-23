using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;
using Xunit;

namespace QuestionsHub.UnitTests;

public class ShvagerStagesTests
{
    /// <summary>
    /// Themes from a compact form: «A* B C*» is three themes, A and C start the stages «sA» and «sC».
    /// </summary>
    private static List<Tour> Themes(string layout) =>
        layout.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select((item, i) => new Tour
            {
                Id = item[0], Number = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), OrderIndex = i,
                Title = item[..1], Stage = item.EndsWith('*') ? "s" + item[0] : null
            })
            .ToList();

    /// <summary>The layout with the stage names in full: «A:sA B C:sC».</summary>
    private static string Print(IEnumerable<Tour> themes) =>
        string.Join(' ', themes.Select(t => t.Stage == null ? t.Title : $"{t.Title}:{t.Stage}"));

    private static string Move(string layout, char id, int position)
    {
        var before = Themes(layout);
        var moved = before.Single(t => t.Id == id);
        var after = before.Where(t => t != moved).ToList();
        after.Insert(position, moved);

        foreach (var (theme, stage) in ShvagerStages.AfterMove(before, after, moved))
            theme.Stage = stage;
        return Print(after);
    }

    #region Normalize

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(" \u00A0\n ", null)]
    [InlineData("  Етап   1 ", "Етап 1")]
    [InlineData("Етап\r\n2", "Етап 2")]
    [InlineData("Малий фінал — Б", "Малий фінал - Б")]
    public void Normalize_OneLine_EmptyIsNull(string? input, string? expected)
    {
        ShvagerStages.Normalize(input).Should().Be(expected);
    }

    #endregion

    #region Headings

    [Fact]
    public void WithHeadings_NamesTheFirstThemeOfEachStage()
    {
        ShvagerStages.WithHeadings(Themes("A* B C* D")).Select(x => (x.Theme.Title, x.Heading))
            .Should().Equal(("A", "sA"), ("B", null), ("C", "sC"), ("D", null));
    }

    [Fact]
    public void WithHeadings_NoStages_NoHeadings()
    {
        ShvagerStages.WithHeadings(Themes("A B")).Should().OnlyContain(x => x.Heading == null).And.HaveCount(2);
    }

    [Fact]
    public void WithHeadings_HiddenFirstTheme_TheNameGoesToTheNextShownOneOfThatStage()
    {
        ShvagerStages.WithHeadings(Themes("A* B C* D* E"), t => t.Title is "B" or "E").Select(x => (x.Theme.Title, x.Heading))
            .Should().Equal([("B", "sA"), ("E", "sD")], "stage C has no shown theme, so it has no heading");
    }

    [Fact]
    public void WithHeadings_StagesWithTheSameName_StayApart()
    {
        var themes = Themes("A* B C* D");
        foreach (var start in themes.Where(t => t.Stage != null))
            start.Stage = "Фінал";

        ShvagerStages.WithHeadings(themes).Select(x => x.Heading).Should().Equal("Фінал", null, "Фінал", null);
    }

    [Theory]
    [InlineData('A', null)]
    [InlineData('B', "sB")]
    [InlineData('C', "sB")]
    [InlineData('D', "sD")]
    [InlineData('Z', null)]
    public void StageOf_IsTheLastStageStartedAtOrBeforeTheTheme(char id, string? expected)
    {
        ShvagerStages.StageOf(Themes("A B* C D*"), id).Should().Be(expected);
    }

    #endregion

    #region Moving and deleting

    [Theory]
    [InlineData("A* B C", 'A', 'B')]
    [InlineData("A* B* C", 'A', null)] // the only theme of its stage
    [InlineData("A* B", 'B', null)]    // starts nothing
    [InlineData("A B*", 'B', null)]    // the last theme
    public void Heir_IsTheNextThemeOfTheStage(string layout, char id, char? heir)
    {
        var themes = Themes(layout);

        ShvagerStages.Heir(themes, themes.Single(t => t.Id == id))?.Id.Should().Be(heir);
        (ShvagerStages.Heir(themes, themes.Single(t => t.Id == id)) == null).Should().Be(heir == null);
    }

    [Theory]
    // A plain theme takes the stage of its new place
    [InlineData("A* B C* D", 'B', 2, "A:sA C:sC B D")]
    [InlineData("A* B C* D", 'D', 1, "A:sA D B C:sC")]
    // Right before a stage's first theme: the end of the previous stage
    [InlineData("A* B C* D", 'D', 2, "A:sA B D C:sC")]
    // The first theme of a stage leaves the name to the next one
    [InlineData("A* B C* D", 'C', 1, "A:sA C B D:sC")]
    [InlineData("A* B C* D", 'C', 3, "A:sA B D:sC C")]
    [InlineData("A* B C* D", 'A', 1, "B:sA A C:sC D")]
    [InlineData("A* B C* D", 'A', 3, "B:sA C:sC D A")]
    // The only theme of a stage takes its name along
    [InlineData("A* B C* D*", 'C', 0, "C:sC A:sA B D:sD")]
    [InlineData("A* B C* D*", 'C', 3, "A:sA B D:sD C:sC")]
    // Put before the package's first theme: takes over the stage that starts there
    [InlineData("A* B C* D", 'B', 0, "B:sA A C:sC D")]
    [InlineData("A* B C* D", 'D', 0, "D:sA A B C:sC")]
    [InlineData("A* B C* D", 'C', 0, "C:sA A B D:sC")]
    // Themes before the first stage stay outside it
    [InlineData("A B* C", 'C', 0, "C A B:sB")]
    [InlineData("A B* C", 'B', 0, "B A C:sB")]
    // Without stages nothing appears
    [InlineData("A B C", 'C', 0, "C A B")]
    // Dropped where it was
    [InlineData("A* B C* D", 'C', 2, "A:sA B C:sC D")]
    [InlineData("A* B C* D", 'A', 0, "A:sA B C:sC D")]
    public void AfterMove_NamesStayInTheirPlaces(string layout, char moved, int position, string expected)
    {
        Move(layout, moved, position).Should().Be(expected);
    }

    [Fact]
    public void AfterMove_EveryMove_KeepsEveryName_AndThePackageStartsWithAStage()
    {
        const string layout = "A* B C D* E* F";
        foreach (var id in "ABCDEF")
        {
            for (var position = 0; position < 6; position++)
            {
                var result = Move(layout, id, position);
                result.Split(' ').Where(t => t.Contains(':')).Select(t => t.Split(':')[1])
                    .Should().BeEquivalentTo(["sA", "sD", "sE"], $"{id} → {position}: {result}");
                result.Split(' ')[0].Should().Contain(":", $"{id} → {position}: {result}");
            }
        }
    }

    [Theory]
    [InlineData(0, null, "N:sA A B")]      // takes over the stage that starts the package
    [InlineData(1, null, "A:sA N B")]
    [InlineData(0, "sN", "N:sN A:sA B")]   // an own name wins
    [InlineData(1, "sN", "A:sA N:sN B")]
    public void AfterMove_AddedTheme(int position, string? stage, string expected)
    {
        var before = Themes("A* B");
        var added = new Tour { Id = 'N', Number = "0", Title = "N", Stage = stage };
        var after = before.ToList();
        after.Insert(position, added);

        foreach (var (theme, value) in ShvagerStages.AfterMove(before, after, added))
            theme.Stage = value;

        Print(after).Should().Be(expected);
    }

    #endregion

    #region Warnings

    [Theory]
    [InlineData("A B C")]
    [InlineData("A* B C*")]
    [InlineData("")]
    public void Warnings_NoneForAUsualPackage(string layout)
    {
        ShvagerStages.Warnings(Themes(layout)).Should().BeEmpty();
    }

    [Fact]
    public void Warnings_ThemesBeforeTheFirstStage()
    {
        ShvagerStages.Warnings(Themes("A B C*")).Should().Equal("Теми 1–2 не належать до жодного етапу");
        ShvagerStages.Warnings(Themes("A B* C")).Should().Equal("Тема 1 не належить до жодного етапу");
    }

    [Fact]
    public void Warnings_RepeatedName()
    {
        var themes = Themes("A* B C* D*");
        themes[0].Stage = "Етап 1";
        themes[2].Stage = "етап 1";

        ShvagerStages.Warnings(themes).Should().Equal("Кілька етапів мають назву «Етап 1» (починаються з тем 1, 3)");
    }

    #endregion
}
