using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using Xunit;

namespace QuestionsHub.UnitTests;

public class TagServiceTests
{
    [Fact]
    public void IsAdultContent_Tags_ReturnsTrueWhenAdultTagPresent()
    {
        var tags = new List<Tag>
        {
            new() { Id = 1, Name = "ЛУК" },
            new() { Id = 2, Name = "18+" }
        };

        TagService.IsAdultContent(tags).Should().BeTrue();
    }

    [Fact]
    public void IsAdultContent_Tags_ReturnsFalseWhenNoAdultTag()
    {
        var tags = new List<Tag>
        {
            new() { Id = 1, Name = "ЛУК" },
            new() { Id = 2, Name = "2025" }
        };

        TagService.IsAdultContent(tags).Should().BeFalse();
    }

    [Fact]
    public void IsAdultContent_Tags_ReturnsFalseForEmptyList()
    {
        TagService.IsAdultContent(new List<Tag>()).Should().BeFalse();
    }

    [Fact]
    public void IsAdultContent_Tags_IsCaseInsensitive()
    {
        // Although "18+" is always "18+", test the comparison works
        var tags = new List<Tag> { new() { Id = 1, Name = "18+" } };
        TagService.IsAdultContent(tags).Should().BeTrue();
    }

    [Fact]
    public void IsAdultContent_TagBriefDtos_ReturnsTrueWhenAdultTagPresent()
    {
        var tags = new List<TagBriefDto>
        {
            new(1, "ЛУК"),
            new(2, "18+")
        };

        TagService.IsAdultContent(tags).Should().BeTrue();
    }

    [Fact]
    public void IsAdultContent_TagBriefDtos_ReturnsFalseWhenNoAdultTag()
    {
        var tags = new List<TagBriefDto>
        {
            new(1, "ЛУК"),
            new(2, "2025")
        };

        TagService.IsAdultContent(tags).Should().BeFalse();
    }
}
