using System.Globalization;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// The address of the home page's package list: <c>?type=&amp;search=&amp;editor=&amp;tag=&amp;sort=&amp;dir=&amp;page=</c>.
/// The page and the list fragment (<c>/api/packages/list</c>) both read it here, so the same address gives the same list.
/// </summary>
public static class PackageListQuery
{
    /// <summary>Far beyond any real list; a larger number would overflow the offset of the database query.</summary>
    private const int MaxPage = 100_000;

    /// <summary>
    /// Reads the filter from a query string. A value that can't be read is ignored, as if it were absent.
    /// The game type is always set: ЩДК unless the address names another one.
    /// </summary>
    public static PackageListFilter Parse(IQueryCollection query)
    {
        var search = query["search"].FirstOrDefault();
        var page = ParseNumber(query["page"].FirstOrDefault());

        return new PackageListFilter(
            TitleSearch: string.IsNullOrWhiteSpace(search) ? null : search,
            EditorId: ParseNumber(query["editor"].FirstOrDefault()),
            TagId: ParseNumber(query["tag"].FirstOrDefault()),
            Type: ParseEnum(query["type"].FirstOrDefault(), PackageType.Www),
            SortField: ParseEnum(query["sort"].FirstOrDefault(), PackageSortField.PublicationDate),
            SortDir: ParseEnum(query["dir"].FirstOrDefault(), SortDirection.Desc),
            Page: page is >= 1 and <= MaxPage ? page.Value : 1);
    }

    /// <summary>
    /// The home page address of the filter's first page (the pager adds <c>page</c>), without the default values.
    /// <c>buildBrowserUrl</c> in <c>home-filters.js</c> writes addresses that <see cref="Parse"/> reads the same way.
    /// </summary>
    public static string ToUrl(PackageListFilter filter)
    {
        var parameters = new List<string>();

        if (filter.Type == PackageType.Shvager)
            parameters.Add("type=shvager");

        if (!string.IsNullOrEmpty(filter.TitleSearch))
            parameters.Add($"search={Uri.EscapeDataString(filter.TitleSearch)}");

        if (filter.EditorId.HasValue)
            parameters.Add($"editor={filter.EditorId.Value}");

        if (filter.TagId.HasValue)
            parameters.Add($"tag={filter.TagId.Value}");

        if (filter.SortField != PackageSortField.PublicationDate)
            parameters.Add($"sort={filter.SortField}");

        if (filter.SortDir != SortDirection.Desc)
            parameters.Add($"dir={filter.SortDir}");

        return parameters.Count > 0 ? $"/?{string.Join('&', parameters)}" : "/";
    }

    private static int? ParseNumber(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static T ParseEnum<T>(string? value, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : fallback;
}
