using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Import;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>An import that fails after it has copied media: neither the files nor the rows stay.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class ImportMediaCleanupPostgresTests(PostgresFixture database) : IDisposable
{
    private readonly PostgresContexts _contexts = database.EmptyDatabase("owner");
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "qh-compensation-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, true); }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailureAfterMediaCopy_AlwaysCompensates_EvenIfRollbackFails(bool cancel, bool rollbackFails)
    {
        var assets = Path.Combine(_folder, "assets");
        var handouts = Path.Combine(_folder, "handouts");
        Directory.CreateDirectory(assets);
        Directory.CreateDirectory(handouts);
        await File.WriteAllBytesAsync(Path.Combine(assets, "image.png"), [1, 2, 3]);
        await File.WriteAllTextAsync(Path.Combine(handouts, "existing.png"), "keep");
        using var cancellation = new CancellationTokenSource();
        var fault = new FailQuestionSave(cancellation, cancel, handouts);
        var rollback = new WatchRollback(rollbackFails);
        await using var db = _contexts.With(fault, rollback).CreateDbContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var importer = new PackageDbImporter(db, Options.Create(new MediaUploadOptions { UploadsPath = _folder }),
            new AuthorService(_contexts), new TagService(_contexts, cache), NullLogger<PackageDbImporter>.Instance, _contexts);
        var parsed = new ParseResult
        {
            Title = "test",
            Tours = [new TourDto { Number = "1", Questions = [new QuestionDto
            {
                Number = "1", Text = "Q", Answer = "A", HandoutAssetFileName = "image.png", CommentAssetFileName = "image.png"
            }] }]
        };

        var action = () => importer.Import(parsed, "owner", Guid.NewGuid(), assets, cancellation.Token);
        if (cancel) await action.Should().ThrowAsync<OperationCanceledException>();
        else await action.Should().ThrowAsync<DatabaseImportException>();
        fault.SawCopiedMedia.Should().BeTrue();
        fault.PackageWasWritten.Should().BeTrue("there is something to roll back");
        rollback.Called.Should().BeTrue();
        rollback.TokenWasIndependent.Should().BeTrue();
        Directory.GetFiles(handouts).Select(Path.GetFileName).Should().Equal("existing.png");
        File.Exists(Path.Combine(assets, "image.png")).Should().BeTrue();
        await using var check = _contexts.CreateDbContext();
        (await check.Packages.AnyAsync()).Should().BeFalse("a transaction whose rollback failed ends with its connection");
    }

    private sealed class FailQuestionSave(CancellationTokenSource cancellation, bool cancel, string handouts) : SaveChangesInterceptor
    {
        public bool SawCopiedMedia { get; private set; }
        public bool PackageWasWritten { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Question>().Any(e => e.State == EntityState.Added))
            {
                SawCopiedMedia = Directory.GetFiles(handouts).Length == 2;
                PackageWasWritten = eventData.Context.ChangeTracker.Entries<Package>().Single().State == EntityState.Unchanged;
                if (cancel)
                {
                    cancellation.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                throw new DbUpdateException("connection failed after copying media");
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Sees the rollback of the import, and breaks it before it reaches the server.</summary>
    private sealed class WatchRollback(bool fail) : DbTransactionInterceptor
    {
        public bool Called { get; private set; }
        public bool TokenWasIndependent { get; private set; }

        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Called = true;
            TokenWasIndependent = cancellationToken.CanBeCanceled && !cancellationToken.IsCancellationRequested;
            if (fail) throw new IOException("rollback connection lost");
            return ValueTask.FromResult(result);
        }
    }
}
