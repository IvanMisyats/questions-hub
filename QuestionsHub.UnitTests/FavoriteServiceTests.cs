using System.Globalization;
using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Favorites;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>What the favorites feature decides without the database. The service: <c>FavoriteServicePostgresTests</c>.</summary>
public class FavoriteServiceTests
{
    [Fact]
    public void Lookup_AnonymousIsSharedAndReadOnly()
    {
        FavoriteLookup.Anonymous.IsAnonymous.Should().BeTrue();
        FavoriteLookup.Anonymous.Has(FavoriteKind.Question, 1).Should().BeFalse();
        FluentActions.Invoking(() => FavoriteLookup.Anonymous.Add(FavoriteKind.Question, 1))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void KindSegments_RoundTrip_AndRejectAnythingElse()
    {
        foreach (var kind in Enum.GetValues<FavoriteKind>())
            FavoriteKindSegments.Parse(kind.ToSegment()).Should().Be(kind);

        FavoriteKindSegments.Parse("Package").Should().BeNull();
        FavoriteKindSegments.Parse("0").Should().BeNull();
        FavoriteKindSegments.Parse("").Should().BeNull();
    }

    [Theory]
    [InlineData("2025-05-01", null, null, new[] { 2025 })]
    [InlineData("2024-11-01", "2026-02-01", null, new[] { 2024, 2025, 2026 })]
    [InlineData("2026-02-01", "2025-01-01", null, new[] { 2026 })]
    [InlineData(null, null, "2023-06-01", new[] { 2023 })]
    [InlineData("2025-05-01", null, "2023-06-01", new[] { 2025 })]
    [InlineData(null, null, null, new int[0])]
    public void PlayedYears_UsesThePlayedPeriod_ThenThePublicationYear(
        string? from, string? to, string? published, int[] expected)
    {
        var years = FavoriteService.PlayedYears(
            from == null ? null : DateOnly.Parse(from, CultureInfo.InvariantCulture),
            to == null ? null : DateOnly.Parse(to, CultureInfo.InvariantCulture),
            published == null ? null : DateTime.SpecifyKind(DateTime.Parse(published, CultureInfo.InvariantCulture), DateTimeKind.Utc));

        years.Should().Equal(expected);
    }
}
