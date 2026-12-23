using System.Globalization;
using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;
using Xunit;

namespace QuestionsHub.UnitTests;

public class PublishWarningsTests
{
    private static Tour Theme(int number, string? title, string? stage = null, params string[] values) => new()
    {
        OrderIndex = number - 1,
        Number = number.ToString(CultureInfo.InvariantCulture),
        Title = title,
        Stage = stage,
        Questions = values.Select((value, i) => new Question { OrderIndex = i, Number = value, Text = "Текст", Answer = "Відповідь" }).ToList()
    };

    private static readonly string[] Five = ["10", "20", "30", "40", "50"];

    private static List<string> Of(params Tour[] themes) =>
        PublishWarnings.Of(new Package { Title = "Пакет", Type = PackageType.Shvager, Tours = [.. themes] });

    [Fact]
    public void CompleteThemes_HaveNoWarnings()
    {
        Of(Theme(1, "Річки", values: Five), Theme(2, "Гори", values: Five)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ThemeWithoutTitle_IsNamedByItsNumber(string? title)
    {
        Of(Theme(1, "Річки", values: Five), Theme(2, title, values: Five)).Should().Equal("Тема 2 не має назви");
    }

    [Fact]
    public void QuestionCountOtherThanFive_Warns_AlsoForAnEmptyTheme()
    {
        Of(Theme(1, "Річки", values: ["10", "20", "30", "40"]), Theme(2, null), Theme(3, "Гори", values: [.. Five, "60"])).Should().Equal(
            "Тема 1. Річки: 4 запитань замість 5",
            "Тема 2 не має назви",
            "Тема 2: 0 запитань замість 5",
            "Тема 3. Гори: 6 запитань замість 5");
    }

    [Fact]
    public void ReserveTheme_MayHoldAnyNumberOfQuestions()
    {
        Of(Theme(1, "Річки", values: Five), Theme(2, "Запасні", values: ["10-20", "30", "40-50"])).Should().BeEmpty();
    }

    [Fact]
    public void Stages_ComeAfterTheThemes_AndTheThemesAreReadInOrder()
    {
        // Loaded in another order than shown
        Of(Theme(3, "Озера", "Фінал", Five), Theme(1, "Річки", values: ["10"]), Theme(2, "Гори", "Етап 1", Five)).Should().Equal(
            "Тема 1. Річки: 1 запитань замість 5",
            "Тема 1 не належить до жодного етапу");
    }

    [Fact]
    public void AShvagerPackageWithoutThemes_Warns()
    {
        Of().Should().Equal("У пакеті немає тем");
    }

    private static Tour WwwTour(int number, TourType type, int questions)
    {
        var tour = Theme(number, null, null, Enumerable.Range(1, questions).Select(n => n.ToString(CultureInfo.InvariantCulture)).ToArray());
        tour.Type = type;
        return tour;
    }

    private static List<string> OfWww(params Tour[] tours) =>
        PublishWarnings.Of(new Package { Title = "Пакет", Type = PackageType.Www, Tours = [.. tours] });

    [Fact]
    public void Www_ToursOfAnyLength_WithoutATitle_HaveNoWarnings()
    {
        OfWww(WwwTour(1, TourType.Warmup, 1), WwwTour(2, TourType.Regular, 12), WwwTour(3, TourType.Regular, 15)).Should().BeEmpty();
    }

    [Fact]
    public void Www_EveryEmptyTour_IsNamedAsTheEditorNamesIt_InOrder()
    {
        OfWww(WwwTour(4, TourType.Shootout, 0), WwwTour(2, TourType.Regular, 1), WwwTour(3, TourType.Regular, 0), WwwTour(1, TourType.Warmup, 0))
            .Should().Equal("Розминка: немає запитань", "Тур 3: немає запитань", "Перестрілка: немає запитань");
    }

    [Fact]
    public void Www_WithoutAnyQuestion_HasOneWarning()
    {
        OfWww().Should().Equal("У пакеті немає запитань");
        OfWww(WwwTour(1, TourType.Regular, 0), WwwTour(2, TourType.Regular, 0)).Should().Equal("У пакеті немає запитань");
    }
}
