using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Controllers.Api.V1.Dto;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Api;
using QuestionsHub.Blazor.Infrastructure.Search;
using QuestionsHub.Blazor.Utils;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The search on PostgreSQL: whatever a visitor types, it answers, and with nothing when the query has nothing to
/// search for. The tests share one database, so the expected questions are looked up in a package of their own.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class SearchPostgresTests(PostgresFixture database)
{
    private static readonly PackageAccessContext Anonymous = new(IsAdmin: false, IsEditor: false, HasVerifiedEmail: false, UserId: null);

    /// <summary>Queries without a single word of two or more characters.</summary>
    private static readonly string[] NothingToSearchFor =
    [
        "я", "я і", "а б в", "-я", "-а -б", "я OR і", "\"я\"", "\"я", "5", "2 + 2",
        "OR", "or OR", "-", "- -", "-я OR -",
        "\"", "\"\"", "\"\"\"", "\" \"", "\"-\"", "-\"\"",
        "'", "''", "'' ''", "-''", "\"''\"", "’’", "ʼʼ", "'' OR ''",
        "\\", "\\\\", "\\'", "'\\", "\\ \\", "-\\\\", "\"\\\\\"",
        "!", "&", "|", "(", ")", ":", "*", "?", ".", "%", "_", "\u20ac",
        "\u0301", "\u0301\u0301", "-\u0301\u0301", "\"\u0301 \u0301\"", "'\u0301", "\u0301'\u0301", "\ufe0f\ufe0f",
        "\0", "\0\0", "я\0", " ", "\t", "\u00a0\u00a0", "\"\u00a0\u00a0\"",
    ];

    /// <summary>Punctuation, operators and emoji: long enough to be a word, and found nowhere.</summary>
    private static readonly string[] Punctuation =
    [
        "!!", "!?", "...", "&&", "||", "()", "((", "))", ":*", "::", "**", "<->", "<>", "$$", "{}", "%%", "__", "//",
        "/*", "--", "---", "«»", "“”", "\"!!\"", "\"<->\"", "😀", "😀😀", "-😀", "\"😀\"", "👨‍👩‍👧", "\u200b\u200b", "\u0001\u0001",
        "&& || !!", "(( OR ))", "!! -((",
    ];

    /// <summary>What adds nothing to the word next to it.</summary>
    private static readonly string[] Ignored =
    [
        "''", "\u0301\u0301", "\\", "\\\\", "\0", "!", "!!", "&", "|", "()", ":*", "*", "<->", "OR", "\"\"", "😀",
    ];

    /// <summary>The package of <see cref="Seed"/>, once it is in the database.</summary>
    private static int? _packageId;

    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    [SkippableFact]
    public async Task NothingToSearchFor_FindsNothing_WithEveryFilterAndForEveryVisitor()
    {
        await using var factory = CreateFactory();
        await Seed(factory);
        using var scope = factory.Services.CreateScope();
        var search = scope.ServiceProvider.GetRequiredService<SearchService>();
        PackageAccessContext[] visitors =
        [
            Anonymous,
            new(IsAdmin: false, IsEditor: false, HasVerifiedEmail: true, UserId: "user"),
            new(IsAdmin: false, IsEditor: true, HasVerifiedEmail: true, UserId: "editor"),
            new(IsAdmin: true, IsEditor: true, HasVerifiedEmail: true, UserId: "admin"),
        ];

        foreach (var query in NothingToSearchFor.Concat(Punctuation))
        {
            foreach (var type in new PackageType?[] { null, PackageType.Www, PackageType.Shvager })
            {
                foreach (var visitor in visitors)
                    (await search.Search(query, visitor, typeFilter: type)).Should().BeEmpty(Describe(query));
            }
        }
    }

    [SkippableFact]
    public async Task Ignored_NextToAWord_ChangesNothing()
    {
        await using var factory = CreateFactory();
        var packageId = await Seed(factory);
        (await Find(factory, packageId, "бурмосик")).Should().Equal("1", "2");

        foreach (var ignored in Ignored)
        {
            foreach (var query in new[] { $"бурмосик {ignored}", $"{ignored} бурмосик", $"{ignored} бурмосик {ignored}" })
                (await Find(factory, packageId, query)).Should().Equal(["1", "2"], Describe(query));
        }
    }

    /// <summary>Whatever stands next to whatever: every pair of odd fragments, alone and around a word.</summary>
    [SkippableFact]
    public async Task EveryPairOfOddFragments_IsAnswered()
    {
        await using var factory = CreateFactory();
        await Seed(factory);
        using var scope = factory.Services.CreateScope();
        var search = scope.ServiceProvider.GetRequiredService<SearchService>();
        string[] fragments =
        [
            "", " ", "-", " -", "\"", " \"", "\" ", "'", "''", "\\", "\\\\", "\u0301", "\u0301\u0301", " \u0301\u0301", " OR ", "я", " я ",
            "!", "&", "|", "(", ")", ":", ":*", "*", "<->", "\0", "\t", "😀", "%", "та",
        ];
        var queries = fragments.SelectMany(first => fragments.SelectMany(second => new[] { first + second, $"{first}бурмосик{second}" }));

        await Parallel.ForEachAsync(queries.Distinct(), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (query, token) =>
        {
            var act = () => search.Search(query, Anonymous, cancellationToken: token);
            await act.Should().NotThrowAsync(Describe(query));
        });
    }

    /// <summary>PostgreSQL holds 32 pending operators; a line of dashes is as many negations.</summary>
    [SkippableTheory]
    [InlineData("{0}")]
    [InlineData("{0}бурмосик")]
    [InlineData("{0} бурмосик")]
    [InlineData("бурмосик {0}")]
    [InlineData("бурмосик\n{0}\nслон")]
    [InlineData("слон OR бурмосик бурмосик {0}річка")]
    [InlineData("\"бурмосик\"{0}слон")]
    [InlineData("бурмосик!{0}слон")]
    [InlineData("бурмосик{0}слон")]
    [InlineData("\"куди {0} подівся\"")]
    public async Task ALineOfDashes_MeansOneOrTwo(string format)
    {
        await using var factory = CreateFactory();
        var packageId = await Seed(factory);

        foreach (var dash in new[] { "-", "- ", "-!(", "-\u0301" })
        {
            foreach (var count in new[] { 29, 30, 31, 32, 33, 34, 35, 100, 101 })
            {
                var query = Query(count);
                var found = await Find(factory, packageId, query);

                // Inside a word the dashes are not operators, so there is nothing to compare with
                if (format != "бурмосик{0}слон")
                    found.Should().Equal(await Find(factory, packageId, Query(count % 2 == 0 ? 4 : 3)), Describe(query));
            }

            string Query(int count) => format.Replace("{0}", string.Concat(Enumerable.Repeat(dash, count)), StringComparison.Ordinal);
        }
    }

    [SkippableTheory]
    [InlineData("я ", 700)]
    [InlineData("бурмосик ", 100)]
    [InlineData("бурмосик", 300)]
    [InlineData("\"бурмосик ", 100)]
    [InlineData("бурмосик OR ", 100)]
    [InlineData("-бурмосик ", 100)]
    [InlineData("'", 5000)]
    [InlineData("п'", 1000)]
    [InlineData("\"", 5000)]
    [InlineData("\\", 5000)]
    [InlineData("(", 5000)]
    [InlineData("-", 5000)]
    [InlineData("-(", 2500)]
    [InlineData("\u0301", 5000)]
    [InlineData("😀", 1000)]
    public async Task ALongQuery_IsAnswered(string fragment, int count)
    {
        await using var factory = CreateFactory();
        var packageId = await Seed(factory);

        var act = () => Find(factory, packageId, string.Concat(Enumerable.Repeat(fragment, count)));

        await act.Should().NotThrowAsync();
    }

    /// <summary>The questions are numbered in <see cref="Seed"/>; the best match comes first.</summary>
    [SkippableTheory]
    [InlineData("бурмосик", "1", "2")] // more of the word, and in the answer
    [InlineData("бурмос", "1", "2")] // the beginning of a word
    [InlineData("слон", "3")] // another form of a word
    [InlineData("слонами", "3")]
    [InlineData("рупрехт", "4")] // stress marks in the text
    [InlineData("Ру\u0301прехт", "4")] // and in the query
    [InlineData("\"південний полюс\"", "4")]
    [InlineData("\"полюс південний\"")]
    [InlineData("бурмосик OR рупрехт", "1", "2", "4")]
    [InlineData("бурмосик подівся", "2")]
    [InlineData("\"бурмосик\" -додому", "1")]
    [InlineData("п'яний ґном", "5")]
    [InlineData("п’яний гном", "5")]
    [InlineData("полярнык", "4")] // a typo
    [InlineData("Бурмо\\сик", "1", "2")]
    [InlineData("я бурмосик", "1", "2")] // a one-letter word next to a longer one is not required
    [InlineData("\"і я теж\"", "5")] // but is a part of a phrase
    public async Task OrdinaryQueries_FindTheirQuestions(string query, params string[] expected)
    {
        await using var factory = CreateFactory();
        var packageId = await Seed(factory);

        (await Find(factory, packageId, query)).Should().Equal(expected);
    }

    /// <summary>However the operators are written, the database gets no more of them than the limit.</summary>
    [SkippableTheory]
    [InlineData("{0} OR ")]
    [InlineData("{0} or ")]
    [InlineData("{0} O\u0301R ")]
    [InlineData("{0} OR(")]
    [InlineData("{0} OR,")]
    [InlineData("{0} OR|")]
    [InlineData("\"{0}\"OR")]
    [InlineData("\"{0} {0}\" OR ")]
    [InlineData("{0} ( OR ")]
    [InlineData("{0} - OR ")]
    [InlineData("{0}\u2003OR\u3000")]
    [InlineData("-{0} ")]
    [InlineData("- {0} ")]
    [InlineData("\u0301-{0} ")]
    [InlineData("-({0} ")]
    [InlineData("{0}|-")]
    [InlineData("{0}&(-")]
    [InlineData("-\"{0} {0}\"")]
    [InlineData("- \"{0} {0}\" ")]
    [InlineData("-{0} OR ")]
    [InlineData("{0} -{0} OR ")]
    [InlineData("OR {0} - ")]
    public async Task OperatorsAboveTheLimit_DoNotReachTheDatabase(string fragment)
    {
        await using var factory = CreateFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var words = Enumerable.Range(0, 60).Select(i => $"слово{(char)('а' + i / 26)}{(char)('а' + i % 26)}");
        var query = string.Concat(words.Select(word => fragment.Replace("{0}", word, StringComparison.Ordinal)));

        var limited = SearchQueryParser.LimitOperators(query);

        var full = SearchQueryParser.ShortenNegations(TextNormalizer.NormalizeForFts(limited));
        var prefix = SearchQueryParser.BuildPrefixTsquery(limited);
        var sent = await db.Database.SqlQuery<string>(
            $"SELECT unnest(ARRAY[websearch_to_tsquery('ukrainian', {full})::text, to_tsquery('simple', {prefix})::text]) AS \"Value\"").ToListAsync();
        sent.Should().HaveCount(2).And.OnlyContain(tsquery => tsquery.Count(c => c == '|' || c == '!') <= SearchQueryParser.MaxOperators);
        limited.Length.Should().BeLessThan(query.Length);
    }

    /// <summary>The last alternative within the limit is searched for, the next one isn't.</summary>
    [SkippableFact]
    public async Task ALongListOfAlternatives_IsSearchedUpToTheLimit()
    {
        await using var factory = CreateFactory();
        var packageId = await Seed(factory);
        string List(int others) => string.Concat(Enumerable.Range(0, others).Select(i => $"щось{(char)('а' + i)} OR ")) + "бурмосик";

        (await Find(factory, packageId, List(SearchQueryParser.MaxOperators))).Should().BeEquivalentTo("1", "2");
        (await Find(factory, packageId, List(SearchQueryParser.MaxOperators + 1))).Should().BeEmpty();
    }

    [SkippableTheory]
    [InlineData("я")]
    [InlineData("''")]
    [InlineData("\u0301\u0301")]
    [InlineData("\\")]
    [InlineData("\"")]
    [InlineData("%00")] // decoded once more by the page
    [InlineData("---------------------------------------- !!")]
    public async Task Page_SaysThatNothingIsFound_NotThatTheSearchFailed(string query)
    {
        await using var factory = CreateFactory();
        await Seed(factory);
        using var browser = TestBrowser.Create(factory);

        foreach (var type in new[] { "", "?type=www", "?type=shvager" })
        {
            using var response = await browser.GetAsync($"/search/{Uri.EscapeDataString(query)}{type}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

            html.Should().NotContain("Помилка пошуку");
            html.Should().Contain("Нічого не знайдено");
        }
    }

    [SkippableFact]
    public async Task Api_AnswersWithAnEmptyList()
    {
        await using var factory = CreateFactory();
        await Seed(factory);
        string apiKey;
        using (var scope = factory.Services.CreateScope())
            (_, apiKey) = await scope.ServiceProvider.GetRequiredService<ApiKeyService>().Create("search");
        using var client = TestBrowser.Create(factory);
        client.DefaultRequestHeaders.Add("X-API-Key", apiKey);

        foreach (var query in new[] { "я", "2 + 2", "''", "\\", "-\u0301\u0301", "\0", new string('-', 40) })
        {
            using var response = await client.GetAsync($"/api/v1/search?q={Uri.EscapeDataString(query)}");
            response.StatusCode.Should().Be(HttpStatusCode.OK, Describe(query));
            (await response.Content.ReadFromJsonAsync<ApiSearchResponse>())!.Results.Should().BeEmpty(Describe(query));
        }
    }

    /// <summary>The numbers of the package's questions that the search finds for a guest, best first.</summary>
    private static async Task<List<string>> Find(QuestionsHubAppFactory factory, int packageId, string query)
    {
        using var scope = factory.Services.CreateScope();
        var results = await scope.ServiceProvider.GetRequiredService<SearchService>().Search(query, Anonymous, limit: 100);
        return results.Where(r => r.PackageId == packageId).Select(r => r.QuestionNumber).ToList();
    }

    /// <summary>
    /// The package that all the tests here search in. There is only one: copies of a question have the same rank,
    /// and enough of them would push the expected ones out of the limited result.
    /// </summary>
    private static async Task<int> Seed(QuestionsHubAppFactory factory)
    {
        if (_packageId is { } seeded)
            return seeded;

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        (string Text, string Answer)[] questions =
        [
            ("Бурмосик зустрів бурмосика біля річки.", "Бурмосик"),
            ("Куди подівся бурмосик?", "Додому"),
            ("Скільки слонів тримають землю?", "Чотири"),
            ("Полярник Ру\u0301прехт дійшов до краю світу.", "Південний полюс"),
            ("П\u02BCяний ґном живе у горах, і я теж.", "Карпати"),
        ];

        var package = new Package
        {
            Title = "Пошук",
            Status = PackageStatus.Published,
            TotalQuestions = questions.Length,
            PackageEditors = [],
            Tours =
            [
                new Tour
                {
                    OrderIndex = 0,
                    Number = "1",
                    Questions = questions
                        .Select((q, i) => new Question { OrderIndex = i, Number = $"{i + 1}", Text = q.Text, Answer = q.Answer })
                        .ToList()
                },
            ]
        };
        db.Packages.Add(package);
        await db.SaveChangesAsync();
        _packageId = package.Id;
        return package.Id;
    }

    /// <summary>The query for a failure message, with the characters that do not show.</summary>
    private static string Describe(string query)
    {
        var shown = System.Text.Json.JsonSerializer.Serialize(query.Length > 100 ? query[..100] + "…" : query);
        return "the query is " + shown.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);
    }
}
