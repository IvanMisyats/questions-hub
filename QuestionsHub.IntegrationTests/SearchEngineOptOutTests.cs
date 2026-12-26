using System.Net;
using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The site stays out of search engines, web archives and AI training: every response says so in a header,
/// and robots.txt says it to crawlers that ask first.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class SearchEngineOptOutTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    [SkippableFact]
    public async Task EveryResponse_TellsSearchEnginesNotToIndex()
    {
        await using var factory = CreateFactory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        using var browser = TestBrowser.Create(factory);

        string[] urls =
        [
            "/", $"/package/{package.Id}", "/search", "/editors", "/disclaimer", // pages
            "/api/packages/list", // the part of the home page that its script loads
            "/robots.txt", "/images/icon.png", // static files
            "/api/v1/packages", // the API (401 without a key)
            "/media/no-such-file.png", "/no-such-page",
        ];

        foreach (var url in urls)
        {
            using var response = await browser.GetAsync(url);

            response.Headers.TryGetValues("X-Robots-Tag", out var values).Should().BeTrue(url);
            values.Should().Equal(["noindex, noarchive, nosnippet"], url);
        }
    }

    [SkippableFact]
    public async Task RobotsTxt_ClosesTheSite_ButLetsGoogleAndBingSeeTheRefusal()
    {
        await using var factory = CreateFactory();
        using var browser = TestBrowser.Create(factory);

        using var response = await browser.GetAsync("/robots.txt");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
        var rules = ParseGroups(await response.Content.ReadAsStringAsync());

        foreach (var agent in new[] { "*", "Google-Extended", "GPTBot", "ClaudeBot", "CCBot", "meta-webindexer" })
        {
            rules[agent].Should().Contain("Disallow: /", agent)
                .And.Contain("Content-Signal: search=no, ai-input=no, ai-train=no", agent)
                .And.NotContain("Allow: /", agent);
        }

        // Disallowed pages can stay in the results as bare links: these two must be able to ask and be refused
        foreach (var agent in new[] { "Googlebot", "bingbot" })
        {
            rules[agent].Should().Contain("Allow: /", agent)
                .And.Contain("Content-Signal: search=no, ai-input=no, ai-train=no", agent);
        }

        rules["TelegramBot"].Should().Contain("Allow: /", "links shared in Telegram keep their preview");
    }

    /// <summary>The rules of each user agent: consecutive User-agent lines share the rules that follow them.</summary>
    private static Dictionary<string, List<string>> ParseGroups(string robotsTxt)
    {
        const string agentField = "User-agent: ";
        var groups = new Dictionary<string, List<string>>();
        var rules = new List<string>();

        foreach (var line in robotsTxt.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('#')) continue;

            if (line.StartsWith(agentField, StringComparison.Ordinal))
            {
                if (rules.Count > 0) rules = [];
                groups.Add(line[agentField.Length..], rules); // Add: an agent named twice is a mistake
            }
            else
            {
                rules.Add(line);
            }
        }

        return groups;
    }
}
