using Microsoft.EntityFrameworkCore;

namespace QuestionsHub.Blazor.Data;

internal static class DatabaseOptions
{
    /// <summary>
    /// The options of every context: the app's, and those of the tests that run a service without the app. With the retrying
    /// strategy, a transaction that the code opens itself has to run inside <c>CreateExecutionStrategy()</c>.
    /// </summary>
    public static DbContextOptionsBuilder UseQuestionsHubDatabase(this DbContextOptionsBuilder options, string? connectionString) =>
        options.UseNpgsql(connectionString, npgsql => npgsql.EnableRetryOnFailure(maxRetryCount: 3));
}
