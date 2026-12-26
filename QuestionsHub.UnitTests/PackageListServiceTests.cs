using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure;
using Xunit;

namespace QuestionsHub.UnitTests;

public class PackageListServiceTests
{
    [Theory]
    [InlineData("normal", "normal")]
    [InlineData("test%", "test\\%")]
    [InlineData("test_", "test\\_")]
    [InlineData("test\\", "test\\\\")]
    [InlineData("100% complete_test\\path", "100\\% complete\\_test\\\\path")]
    [InlineData("", "")]
    public void EscapeLikePattern_EscapesSpecialCharacters(string input, string expected)
    {
        // Act
        var result = PackageListService.EscapeLikePattern(input);

        // Assert
        result.Should().Be(expected);
    }
}
