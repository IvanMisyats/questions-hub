using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using QuestionsHub.Blazor.Data;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The migration that gave tours and questions the positions of the places where the pages had shown them. Every test has a
/// database of its own at the previous migration, and writes and reads it with SQL: the model has gone on since.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class NormalizeOrderMigrationTests(PostgresFixture database)
{
    private const string Before = "20261226135912_RemoveUnusedColumnsFromModel";
    private const string Migration = "20261226144750_NormalizeOrder";

    private const int Www = 0, Shvager = 1;
    private const int Regular = 0, Warmup = 1, Shootout = 2;

    private sealed record TourRow(int Id, int PackageId, string Number, int Position, int Type = Regular);

    private sealed record BlockRow(int Id, int TourId, int Position);

    private sealed record QuestionRow(int Id, int TourId, int? BlockId, int Position);

    [SkippableFact]
    public async Task OddPositions_BecomeThoseOfTheOrderOnThePages()
    {
        await using var db = await Database();
        await Insert(db, [(1, Www), (2, Www), (3, Shvager), (4, Www)],
            [
                // By number, whatever the type and the position: a warmup in the middle, a shootout first, gaps, duplicates
                new(11, 1, "П", 0, Shootout), new(12, 1, "10", 1), new(13, 1, "2", 1), new(14, 1, "0", 5, Warmup),
                new(15, 1, "фінал", 9), new(16, 1, " 3 ", 3), new(17, 1, "2", 1),
                // Without numbers: by position, then id
                new(21, 2, "", 4), new(22, 2, "", 2), new(23, 2, "", 2), new(24, 2, "", 7),
                // Своя гра: by position, then id, never by number
                new(31, 3, "3", 0), new(32, 3, "1", 4), new(33, 3, "2", 4), new(34, 3, "1", 2),
                // A package with a tour of each kind of questions
                new(41, 4, "1", 0), new(42, 4, "2", 1), new(43, 4, "3", 2), new(44, 4, "4", 3)
            ],
            // The block with the higher id comes first
            [new(1, 41, 1), new(2, 41, 0), new(3, 42, 0)],
            [
                // Positions that restart in every block, and questions outside the blocks at the front
                new(101, 41, 1, 0), new(102, 41, 1, 1), new(103, 41, 2, 0), new(104, 41, 2, 1), new(105, 41, null, 0), new(106, 41, null, 1),
                // A question that points to a block of another tour counts as one outside the blocks
                new(111, 42, 2, 0), new(112, 42, 3, 1),
                // Gaps and equal positions without blocks
                new(121, 43, null, 5), new(122, 43, null, 2), new(123, 43, null, 5), new(124, 43, null, 3),
                // As it should be
                new(131, 44, null, 1), new(132, 44, null, 0)
            ]);

        await Migrate(db, Migration);

        (await Positions(db, "Tours", "PackageId")).Should().BeEquivalentTo(new Dictionary<int, int[]>
        {
            [1] = [14, 13, 17, 16, 12, 11, 15],
            [2] = [22, 23, 21, 24],
            [3] = [31, 34, 32, 33],
            [4] = [41, 42, 43, 44]
        }, o => o.WithStrictOrdering());
        (await Positions(db, "Questions", "TourId")).Should().BeEquivalentTo(new Dictionary<int, int[]>
        {
            [41] = [103, 104, 101, 102, 105, 106],
            [42] = [112, 111],
            [43] = [122, 124, 121, 123],
            [44] = [132, 131]
        }, o => o.WithStrictOrdering());
    }

    [SkippableFact]
    public async Task ChangesOnlyPositions_OnlyWhereTheyDiffer_AndNothingTheSecondTime()
    {
        await using var db = await Database();
        await Insert(db, [(1, Www), (2, Shvager), (3, Www)],
            [
                new(11, 1, "2", 0), new(12, 1, "1", 1), new(13, 1, "3", 2),
                new(21, 2, "2", 0), new(22, 2, "1", 1),
                new(31, 3, "0", 0, Warmup), new(32, 3, "1", 1)
            ],
            [new(1, 32, 0), new(2, 32, 1)],
            [
                new(101, 11, null, 0), new(102, 11, null, 0),
                new(201, 21, null, 0), new(202, 21, null, 1),
                new(301, 32, 1, 0), new(302, 32, 2, 1), new(303, 32, 2, 2), new(304, 32, null, 3)
            ]);
        await Execute(db, """
            INSERT INTO "ResultsSources" ("Id", "PackageId", "Platform", "Url", "CreatedAt", "StatsMapped") VALUES (1, 1, 0, 'https://example.org', now(), true);
            INSERT INTO "TeamResults" ("ResultsSourceId", "Name", "Points", "ResultsByQuestionJson") VALUES (1, 'Команда', 1, '{"101": 1, "102": 0}');
            INSERT INTO "QuestionStats" ("QuestionId", "CorrectCount", "TotalTeams") VALUES (101, 1, 1), (102, 0, 1);
            """);
        var content = await Content(db);
        var (tours, questions) = (await Versions(db, "Tours"), await Versions(db, "Questions"));

        await Migrate(db, Migration);

        (await Content(db)).Should().Equal(content, "only positions change");
        Changed(tours, await Versions(db, "Tours")).Should().Equal(11, 12);
        Changed(questions, await Versions(db, "Questions")).Should().Equal(102);

        // Down keeps the positions, and the next Up finds nothing to do
        (tours, questions) = (await Versions(db, "Tours"), await Versions(db, "Questions"));
        await Migrate(db, Before);
        await Migrate(db, Migration);
        Changed(tours, await Versions(db, "Tours")).Should().BeEmpty();
        Changed(questions, await Versions(db, "Questions")).Should().BeEmpty();
    }

    /// <summary>
    /// Random packages against a copy of the sort that the pages had. It left tours with the same number in whatever order they
    /// were loaded; they go by position. The numbers include all that a parser of whole numbers might read differently in SQL
    /// and in .NET: signs, white space, other digits, too many of them.
    /// </summary>
    [SkippableFact]
    public async Task RandomPackages_KeepTheOrderThatThePagesShowed()
    {
        string[] numbers =
        [
            "0", "1", "2", "3", "4", "5", "9", "10", "11", "12", "П", "п", "", " ", "007", "+1", "-1", "+", "-", "--1", "1-", "(1)", "1.5",
            "1,5", "1 2", "1e3", "0x1", " 1", "1 ", "\t2", "3\n", "4\r\n", "\v5\f", "6\u0085", "1\u00A0", "\u00A01", "\u20091", "\u200B1", "٣", "१", "１", "²",
            "−1", "2147483647", "2147483648", "-2147483648", "-2147483649", "99999999999999999999999999999999999999999999999999",
            "00000000000000000000000000000000000000000000000007", "Тур 2", "2а", "а2", "Фінал", "фінал", "Final", "'; --", "\\d", "%"
        ];
        var random = new Random(1);
        List<(int, int)> packages = [];
        List<TourRow> tours = [];
        List<BlockRow> blocks = [];
        List<QuestionRow> questions = [];
        for (var package = 1; package <= 400; package++)
        {
            packages.Add((package, package % 5 == 0 ? Shvager : Www));
            var tourCount = random.Next(1, 12);
            for (var i = 0; i < tourCount; i++)
            {
                var tour = new TourRow(tours.Count + 1, package, numbers[random.Next(numbers.Length)], random.Next(-1, tourCount + 2), random.Next(3));
                tours.Add(tour);
                var own = Enumerable.Range(0, random.Next(3) == 0 ? random.Next(1, 4) : 0)
                    .Select(position => new BlockRow(blocks.Count + 1 + position, tour.Id, position)).OrderBy(_ => random.Next()).ToList();
                blocks.AddRange(own.Select((b, index) => b with { Id = own.Min(x => x.Id) + index }));
                var blockIds = blocks.Skip(blocks.Count - own.Count).Select(b => (int?)b.Id).Append(null).ToArray();
                for (var q = random.Next(6); q > 0; q--)
                    questions.Add(new QuestionRow(questions.Count + 1, tour.Id, blockIds[random.Next(blockIds.Length)], random.Next(6)));
            }
        }
        await using var db = await Database();
        await Insert(db, packages, tours, blocks, questions);

        await Migrate(db, Migration);

        var types = packages.ToDictionary(p => p.Item1, p => p.Item2);
        var shownTours = tours.GroupBy(t => t.PackageId).ToDictionary(g => g.Key, g => (types[g.Key] == Shvager
            ? g.OrderBy(t => t.Position).ThenBy(t => t.Id)
            : g.OrderBy(t => int.TryParse(t.Number, NumberStyles.Integer, new CultureInfo("uk-UA"), out var number) ? number : int.MaxValue)
                .ThenBy(t => t.Number, StringComparer.Ordinal).ThenBy(t => t.Position).ThenBy(t => t.Id)).Select(t => t.Id).ToArray());
        (await Positions(db, "Tours", "PackageId")).Should().BeEquivalentTo(shownTours, o => o.WithStrictOrdering());

        var blockPositions = blocks.ToDictionary(b => b.Id, b => b.Position);
        var shownQuestions = questions.GroupBy(q => q.TourId).ToDictionary(g => g.Key, g => g
            .OrderBy(q => q.BlockId is { } id ? blockPositions[id] : int.MaxValue).ThenBy(q => q.Position).ThenBy(q => q.Id)
            .Select(q => q.Id).ToArray());
        (await Positions(db, "Questions", "TourId")).Should().BeEquivalentTo(shownQuestions, o => o.WithStrictOrdering());
    }

    private async Task<NpgsqlConnection> Database()
    {
        database.SkipIfUnavailable();
        var connection = new NpgsqlConnection(await database.CreateEmptyDatabase());
        await connection.OpenAsync();
        await Migrate(connection, Before);
        return connection;
    }

    private static async Task Migrate(NpgsqlConnection connection, string target)
    {
        await using var context = new QuestionsHubDbContext(new DbContextOptionsBuilder<QuestionsHubDbContext>().UseNpgsql(connection).Options);
        await context.GetService<IMigrator>().MigrateAsync(target);
        (await context.Database.GetAppliedMigrationsAsync()).Last().Should().Be(target);
    }

    private static async Task Execute(NpgsqlConnection connection, string sql, params object[] arrays)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var array in arrays)
            command.Parameters.Add(new NpgsqlParameter { Value = array });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task Insert(NpgsqlConnection db, IReadOnlyCollection<(int Id, int Type)> packages, IReadOnlyCollection<TourRow> tours,
        IReadOnlyCollection<BlockRow> blocks, IReadOnlyCollection<QuestionRow> questions)
    {
        await Execute(db, """INSERT INTO "Packages" ("Id", "Title", "Type") SELECT id, 'Пакет', type FROM unnest($1, $2) AS x(id, type)""",
            packages.Select(p => p.Id).ToArray(), packages.Select(p => p.Type).ToArray());
        await Execute(db, """INSERT INTO "Tours" ("Id", "PackageId", "Number", "OrderIndex", "Type") SELECT * FROM unnest($1, $2, $3, $4, $5)""",
            tours.Select(t => t.Id).ToArray(), tours.Select(t => t.PackageId).ToArray(), tours.Select(t => t.Number).ToArray(),
            tours.Select(t => t.Position).ToArray(), tours.Select(t => t.Type).ToArray());
        await Execute(db, """INSERT INTO "Blocks" ("Id", "TourId", "OrderIndex") SELECT * FROM unnest($1, $2, $3)""",
            blocks.Select(b => b.Id).ToArray(), blocks.Select(b => b.TourId).ToArray(), blocks.Select(b => b.Position).ToArray());
        await Execute(db, """
            INSERT INTO "Questions" ("Id", "TourId", "BlockId", "OrderIndex", "Number", "Text", "Answer")
            SELECT id, tour, block, position, '1', 'Питання ' || id, 'Відповідь' FROM unnest($1, $2, $3, $4) AS x(id, tour, block, position)
            """,
            questions.Select(q => q.Id).ToArray(), questions.Select(q => q.TourId).ToArray(), questions.Select(q => q.BlockId).ToArray(),
            questions.Select(q => q.Position).ToArray());
    }

    private static async Task<List<T>> Read<T>(NpgsqlConnection connection, string sql, Func<NpgsqlDataReader, T> row)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync())
            rows.Add(row(reader));
        return rows;
    }

    /// <summary>The ids of each parent's rows by position; fails unless the positions are 0..n-1.</summary>
    private static async Task<Dictionary<int, int[]>> Positions(NpgsqlConnection connection, string table, string parent)
    {
        var rows = await Read(connection, $"""SELECT "{parent}", "Id", "OrderIndex" FROM "{table}" ORDER BY 1, 3""",
            r => (Parent: r.GetInt32(0), Id: r.GetInt32(1), Position: r.GetInt32(2)));
        var groups = rows.GroupBy(r => r.Parent).ToList();
        groups.Should().OnlyContain(g => g.Select(r => r.Position).SequenceEqual(Enumerable.Range(0, g.Count())));
        return groups.ToDictionary(g => g.Key, g => g.Select(r => r.Id).ToArray());
    }

    /// <summary>Every row of every table but for the positions of tours and questions, and the history of migrations.</summary>
    private static async Task<List<string>> Content(NpgsqlConnection connection)
    {
        var tables = await Read(connection, "SELECT tablename::text FROM pg_tables WHERE schemaname = 'public' AND tablename <> '__EFMigrationsHistory' ORDER BY 1",
            r => r.GetString(0));
        var content = new List<string>();
        foreach (var table in tables)
        {
            var without = table is "Tours" or "Questions" ? " - 'OrderIndex'" : "";
            content.AddRange(await Read(connection, $"""SELECT (to_jsonb(t){without})::text FROM "{table}" t ORDER BY 1""", r => $"{table}: {r.GetString(0)}"));
        }
        content.Should().Contain(row => row.StartsWith("TeamResults: "));
        return content;
    }

    /// <summary>The transaction that wrote each row last.</summary>
    private static async Task<Dictionary<int, string>> Versions(NpgsqlConnection connection, string table) =>
        (await Read(connection, $"""SELECT "Id", xmin::text FROM "{table}" """, r => (r.GetInt32(0), r.GetString(1)))).ToDictionary(r => r.Item1, r => r.Item2);

    private static IEnumerable<int> Changed(Dictionary<int, string> before, Dictionary<int, string> after) =>
        after.Where(row => before[row.Key] != row.Value).Select(row => row.Key).Order();
}
