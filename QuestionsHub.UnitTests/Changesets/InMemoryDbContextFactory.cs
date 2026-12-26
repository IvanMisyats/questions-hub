using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.UnitTests.Changesets;

/// <summary>
/// Holds the package graph for the tests of the changeset engine's rules, and for nothing else: the in-memory provider has no
/// constraints, transactions or SQL, so code that depends on the database is tested on PostgreSQL (QuestionsHub.IntegrationTests).
/// </summary>
public sealed class InMemoryDbContextFactory : IDbContextFactory<QuestionsHubDbContext>
{
    private readonly DbContextOptions<QuestionsHubDbContext> _options = new DbContextOptionsBuilder<QuestionsHubDbContext>()
        .UseInMemoryDatabase("package", new InMemoryDatabaseRoot())
        .Options;

    public QuestionsHubDbContext CreateDbContext() => new InMemoryDbContext(_options);

    /// <summary>Without the columns whose types only PostgreSQL has.</summary>
    private sealed class InMemoryDbContext(DbContextOptions<QuestionsHubDbContext> options) : QuestionsHubDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<Question>(entity =>
            {
                entity.Ignore(q => q.SearchVector);
                entity.Ignore(q => q.SearchTextNorm);
            });
        }
    }
}
