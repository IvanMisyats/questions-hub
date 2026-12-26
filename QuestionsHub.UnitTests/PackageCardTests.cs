using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>What counts as an edit of the package's card. Saving it: <c>PackageManagementServicePostgresTests</c>.</summary>
public class PackageCardTests
{
    [Fact]
    public void PackageCard_SpacesAroundATextAreNotAnEdit()
    {
        var package = new Package { Title = " Пакет ", Description = "Опис" + Environment.NewLine, Preamble = null };
        var loaded = PackageCard.Of(package);

        package.Title = "Пакет";
        package.Description = "  Опис";

        PackageCard.Of(package).Should().Be(loaded).And.Be(new PackageCard("Пакет", "Опис", null, PackageAccessLevel.All, null, null));
    }

    [Fact]
    public void PackageCard_UnsavedEdits_MoveToThePackageReadAgain_AndStayUnsaved()
    {
        var page = new Package { Title = "Стара назва", Preamble = "Стара преамбула" };
        var loaded = PackageCard.Of(page);
        page.Title = "Ще не збережена назва";
        var readAgain = new Package { Title = "Стара назва", Preamble = "Нова преамбула", AccessLevel = PackageAccessLevel.EditorsOnly };

        var nowLoaded = PackageCard.MoveEdits(page, loaded, readAgain);

        nowLoaded.Should().Be(new PackageCard("Стара назва", null, "Нова преамбула", PackageAccessLevel.EditorsOnly, null, null));
        PackageCard.Of(readAgain).Should().Be(nowLoaded with { Title = "Ще не збережена назва" });
    }
}
