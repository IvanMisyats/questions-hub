using DotNet.Testcontainers.Builders;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using QuestionsHub.Blazor.Domain;
using Testcontainers.PostgreSql;
using Xunit;

namespace QuestionsHub.IntegrationTests.Infrastructure;

/// <summary>
/// One PostgreSQL 16 container shared by every test in the <see cref="IntegrationCollection"/>, with two databases that have
/// the app's schema: the shared one of the tests that start the app (<see cref="QuestionsHubAppFactory"/>), where every test
/// works with rows of its own, and one for the tests of services, empty at the start of each (<see cref="EmptyDatabase"/>).
/// When Docker is not available the fixture records why and tests skip instead of failing.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    /// <summary>What a database needs before the app's migrations can run (folder <c>db/scripts</c>).</summary>
    private static readonly string[] SetupScripts = ["01-extensions.sql", "03-fts-setup.sql"];

    /// <summary>
    /// Deletes the rows of every table: 2–3 ms, while TRUNCATE takes 25 and a new database from a template 40. Foreign keys are
    /// off, so the order doesn't matter. A connection that a test has left open in a transaction fails the next test, not hangs it.
    /// </summary>
    private const string DeleteEverything =
        """
        DO $$
        DECLARE name text;
        BEGIN
            SET LOCAL session_replication_role = replica;
            SET LOCAL lock_timeout = '5s';
            FOR name IN SELECT tablename FROM pg_tables WHERE schemaname = 'public' AND tablename <> '__EFMigrationsHistory' LOOP
                EXECUTE format('DELETE FROM %I', name);
            END LOOP;
            FOR name IN SELECT sequencename FROM pg_sequences WHERE schemaname = 'public' LOOP
                PERFORM setval(format('%I', name)::regclass, 1, false);
            END LOOP;
        END $$;
        """;

    private PostgreSqlContainer? _container;
    private PostgresContexts? _emptied;

    /// <summary>Connection string of the running container (null when unavailable).</summary>
    public string? ConnectionString { get; private set; }

    /// <summary>Why the database is unavailable, or null when it is running.</summary>
    public string? UnavailableReason { get; private set; }

    public async Task InitializeAsync()
    {
        // Same setup as the db-setup service in docker-compose.yml: hunspell dictionaries in
        // tsearch_data, then the extension and FTS scripts (user permissions are not needed —
        // tests connect as the superuser).
        var dictionaries = Path.Combine(RepoRoot, "db", "dictionaries");
        var dictionary = await File.ReadAllBytesAsync(Path.Combine(dictionaries, "uk_UA.dic"));
        var affix = await File.ReadAllBytesAsync(Path.Combine(dictionaries, "uk_UA.aff"));

        try
        {
            _container = new PostgreSqlBuilder("postgres:16-alpine")
                .WithDatabase("questionshub_test")
                // As in the compose files: compiling a query of many joins takes half a second at every call
                .WithCommand("-c", "jit=off")
                .WithResourceMapping(dictionary, FilePath.Of("/usr/local/share/postgresql/tsearch_data/uk_ua.dict"))
                .WithResourceMapping(affix, FilePath.Of("/usr/local/share/postgresql/tsearch_data/uk_ua.affix"))
                .Build();

            await _container.StartAsync();
        }
        catch (DockerUnavailableException ex) when (!IsCi)
        {
            // Only a missing Docker engine skips, and never on CI: any other setup failure fails
            // the tests instead of silently disabling them.
            UnavailableReason = $"Docker is not available, integration tests skipped: {ex.Message}";
            return;
        }

        foreach (var script in SetupScripts)
        {
            var result = await _container.ExecScriptAsync(await ReadScript(script));
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"{script} failed: {result.Stderr}");
        }

        ConnectionString = _container.GetConnectionString();
        await using (var context = new PostgresContexts(ConnectionString).CreateDbContext())
            await context.Database.MigrateAsync();

        _emptied = new PostgresContexts(await CopySharedDatabase("questionshub_emptied"));
    }

    /// <summary>Only before the first test: a database with connections can't be a template.</summary>
    private async Task<string> CopySharedDatabase(string name)
    {
        NpgsqlConnection.ClearAllPools();
        var shared = new NpgsqlConnectionStringBuilder(ConnectionString);
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "postgres", Pooling = false }.ConnectionString);
        await admin.OpenAsync();
        await using var copy = new NpgsqlCommand($"CREATE DATABASE {name} TEMPLATE {shared.Database}", admin);
        await copy.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(ConnectionString) { Database = name }.ConnectionString;
    }

    /// <summary>
    /// A database with the app's schema and no rows, for a test of a service without the app: it can count rows, read whole lists
    /// or "top N", and take the next job of the queue. It belongs to the test that asked last: the call deletes what the previous
    /// one has left and starts the ids at 1. Skips the test without Docker.
    /// </summary>
    /// <param name="users">Ids of users to create: owners of packages, people who have favorites.</param>
    public PostgresContexts EmptyDatabase(params string[] users)
    {
        SkipIfUnavailable();
        using var context = _emptied!.CreateDbContext();
        context.Database.ExecuteSqlRaw(DeleteEverything);
        context.Users.AddRange(users.Select(id => new ApplicationUser
        {
            Id = id, FirstName = "Олена", LastName = "Користувач", UserName = id, Email = $"{id}@test.local"
        }));
        context.SaveChanges();
        return _emptied;
    }

    private static async Task<string> ReadScript(string name) =>
        (await File.ReadAllTextAsync(Path.Combine(RepoRoot, "db", "scripts", name))).TrimStart('﻿');

    /// <summary>
    /// A database of its own in the same container, set up like the shared one but without tables: for a test of a migration,
    /// which needs data at an older schema. It sorts text by the rules of Ukrainian, unlike the image's default, which happens
    /// to sort by code point: SQL that needs a collation has to name it. Returns the connection string; the database goes away
    /// with the container.
    /// </summary>
    public async Task<string> CreateEmptyDatabase()
    {
        var name = "test_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name} TEMPLATE template0 LOCALE_PROVIDER icu ICU_LOCALE 'uk'", admin);
            await create.ExecuteNonQueryAsync();
        }

        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = name, Pooling = false }.ConnectionString;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var script in SetupScripts)
        {
            await using var command = new NpgsqlCommand(await ReadScript(script), connection);
            await command.ExecuteNonQueryAsync();
        }

        return connectionString;
    }

    /// <summary>GitHub Actions (and most CI systems) set <c>CI=true</c>.</summary>
    private static bool IsCi =>
        string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The repository root (the folder containing <c>db/scripts</c>).</summary>
    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "db", "scripts")))
                dir = dir.Parent;

            return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root with db/scripts not found.");
        }
    }

    public async Task DisposeAsync()
    {
        if (_container != null)
            await _container.DisposeAsync();
    }

    /// <summary>Skips the calling test when the database container is not running.</summary>
    public void SkipIfUnavailable() => Skip.If(UnavailableReason != null, UnavailableReason);
}

[CollectionDefinition(Name)]
public sealed class IntegrationCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "Integration";
}
