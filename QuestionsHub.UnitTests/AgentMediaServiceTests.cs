using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>The media upload's default history summary (the HTTP flow is covered by ManageMediaHttpTests).</summary>
public class AgentMediaServiceTests
{
    [Fact]
    public void DefaultSummary_NamesTheFieldAndTheFile()
    {
        AgentMediaService.DefaultSummary(handout: true, " table.png ").Should().Be("Роздатка: table.png");
        AgentMediaService.DefaultSummary(handout: false, "map.jpg").Should().Be("Ілюстрація до коментаря: map.jpg");
    }

    [Fact]
    public void DefaultSummary_StaysWithinTheChangesetLimit()
    {
        var summary = AgentMediaService.DefaultSummary(handout: true, new string('a', 600) + ".png");

        summary.Should().HaveLength(PackageChangesetService.MaxSummaryLength).And.StartWith("Роздатка: aaa");
    }

    [Theory]
    [InlineData(@"C:\dir\table.png")]
    [InlineData("/tmp/dir/table.png")]
    [InlineData(@"mixed/dirs\table.png")]
    public void DefaultSummary_KeepsOnlyTheFileName_WhicheverSeparatorTheClientUsed(string fileName)
    {
        AgentMediaService.DefaultSummary(handout: true, fileName).Should().Be("Роздатка: table.png");
    }

    [Fact]
    public void DefaultSummary_DropsControlCharacters()
    {
        AgentMediaService.DefaultSummary(handout: false, "ta\0b\r\nle\t.png\u007f").Should().Be("Ілюстрація до коментаря: table.png");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void DefaultSummary_NeverSplitsASurrogatePair(int padding)
    {
        // "Роздатка: " is 10 chars; with this padding the limit falls inside, or right after, an emoji's pair.
        var summary = AgentMediaService.DefaultSummary(handout: true, new string('a', padding) + string.Concat(Enumerable.Repeat("😀", 300)));

        summary.Length.Should().BeInRange(PackageChangesetService.MaxSummaryLength - 1, PackageChangesetService.MaxSummaryLength);
        char.IsHighSurrogate(summary[^1]).Should().BeFalse();
        summary.Should().EndWith("😀");
    }
}
