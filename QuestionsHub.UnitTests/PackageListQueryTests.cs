using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using Xunit;

namespace QuestionsHub.UnitTests;

public class PackageListQueryTests
{
    private static PackageListFilter Parse(string queryString) =>
        PackageListQuery.Parse(new QueryCollection(QueryHelpers.ParseQuery(queryString)));

    [Fact]
    public void Parse_NoQuery_IsTheFirstPageOfTheDefaultTab()
    {
        Parse("").Should().Be(new PackageListFilter(Type: PackageType.Www));
    }

    [Fact]
    public void Parse_AllParameters_AreRead()
    {
        Parse("?type=shvager&search=%D0%9A%D1%83%D0%B1%D0%BE%D0%BA+2024&editor=5&tag=7&sort=PlayedFrom&dir=Asc&page=3")
            .Should().Be(new PackageListFilter(
                TitleSearch: "Кубок 2024", EditorId: 5, TagId: 7, Type: PackageType.Shvager,
                SortField: PackageSortField.PlayedFrom, SortDir: SortDirection.Asc, Page: 3));
    }

    [Theory]
    [InlineData("?type=SHVAGER")]
    [InlineData("?type=1")]
    public void Parse_Type_IgnoresCase_AndAcceptsTheNumber(string queryString)
    {
        Parse(queryString).Type.Should().Be(PackageType.Shvager);
    }

    [Theory]
    [InlineData("?page=abc&editor=x&tag=1.5")]
    [InlineData("?page=0")]
    [InlineData("?page=-3")]
    [InlineData("?page=2147483647")] // would overflow the offset of the query
    [InlineData("?page=99999999999")]
    [InlineData("?type=7&sort=7&dir=7")]
    [InlineData("?type=junk&sort=junk&dir=junk")]
    [InlineData("?search=%20%20&editor=&tag=&page=")]
    [InlineData("?pageSize=100")]
    public void Parse_ValuesThatMakeNoSense_AreIgnored(string queryString)
    {
        Parse(queryString).Should().Be(new PackageListFilter(Type: PackageType.Www));
    }

    [Theory]
    [InlineData("", "/")]
    [InlineData("?page=4", "/")] // the address of the first page: the pager adds the number
    [InlineData("?type=Www&sort=PublicationDate&dir=Desc", "/")]
    [InlineData("?type=1", "/?type=shvager")]
    [InlineData("?dir=asc&tag=7&editor=5&search=a%26b+c&type=shvager&sort=playedfrom",
        "/?type=shvager&search=a%26b%20c&editor=5&tag=7&sort=PlayedFrom&dir=Asc")]
    public void ToUrl_KeepsWhatDiffersFromTheDefault(string queryString, string expected)
    {
        var filter = Parse(queryString);

        PackageListQuery.ToUrl(filter).Should().Be(expected);
        Parse(expected[1..]).Should().Be(filter with { Page = 1 }, "the address must lead to the same list");
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("?type=shvager&sort=PlayedFrom&dir=Asc&page=2", false)]
    [InlineData("?search=%20", false)]
    [InlineData("?search=a", true)]
    [InlineData("?editor=5", true)]
    [InlineData("?tag=7", true)]
    public void IsFiltered_SearchEditorOrTag(string queryString, bool expected)
    {
        Parse(queryString).IsFiltered.Should().Be(expected);
    }
}
