using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using QuestionsHub.Blazor.Data;

namespace QuestionsHub.IntegrationTests.Infrastructure;

/// <summary>
/// Contexts over a database of <see cref="PostgresFixture"/> with the options of the app, for a test that builds a service itself:
/// starting the app takes 150–200 ms.
/// </summary>
public sealed class PostgresContexts(string connectionString, params IInterceptor[] interceptors) : IDbContextFactory<QuestionsHubDbContext>
{
    private readonly DbContextOptions<QuestionsHubDbContext> _options = Options(connectionString, interceptors);

    public QuestionsHubDbContext CreateDbContext() => new(_options);

    /// <summary>The same database seen through interceptors: to fail a command, or to look at what is sent.</summary>
    public PostgresContexts With(params IInterceptor[] added) => new(connectionString, [.. interceptors, .. added]);

    private static DbContextOptions<QuestionsHubDbContext> Options(string connectionString, IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<QuestionsHubDbContext>();
        builder.UseQuestionsHubDatabase(connectionString).AddInterceptors(interceptors);
        return builder.Options;
    }
}
