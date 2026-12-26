using System.Data.Common;
using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Telegram;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// <see cref="PackagePublisher"/> on PostgreSQL: what is written and when, one Telegram message per publication, and what
/// happens when calls, deletions, failures and a lost commit acknowledgement meet.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PackagePublisherPostgresTests(PostgresFixture database) : IDisposable
{
    private static readonly PublishOptions Silent = new(Notify: false);
    private static readonly PublishOptions Loud = new(Notify: true);

    /// <summary>What the editor's «Опублікувати» passes.</summary>
    private static readonly PublishOptions Editor = new(Notify: true, AllowArchived: true, NotifyOnlyIfOpen: true);

    private readonly TelegramStub _telegram = new();

    public void Dispose() => _telegram.Dispose();

    private QuestionsHubAppFactory Factory(params IInterceptor[] interceptors)
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database, configureServices: services =>
        {
            _telegram.Register(services);
            if (interceptors.Length > 0)
                services.ConfigureDbContext<QuestionsHubDbContext>(options => options.AddInterceptors(interceptors));
        });
    }

    private static async Task<PublishResult> Publish(QuestionsHubAppFactory factory, int packageId, PublishOptions options,
        Func<Package, bool>? canEdit = null, CancellationToken ct = default)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PackagePublisher>()
            .Publish(packageId, options, canEdit ?? (_ => true), ct);
    }

    private static async Task<T> Query<T>(QuestionsHubAppFactory factory, Func<QuestionsHubDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>());
    }

    private static Task<Package> Stored(QuestionsHubAppFactory factory, int packageId) =>
        Query(factory, db => db.Packages.AsNoTracking().SingleAsync(p => p.Id == packageId));

    private static Task<string> Version(QuestionsHubAppFactory factory, int packageId) => Query(factory, async db =>
        PackageGraph.Fingerprint(await db.Packages.AsNoTracking().WithEditableGraph().SingleAsync(p => p.Id == packageId)));

    /// <summary>A Своя гра draft with one incomplete theme: two warnings.</summary>
    private static Task<Package> CreateIncompleteShvager(QuestionsHubAppFactory factory, PackageStatus status = PackageStatus.Draft) =>
        Query(factory, async db =>
        {
            var package = new Package
            {
                Title = "Своя гра", Type = PackageType.Shvager, Status = status,
                Tours = [new Tour { OrderIndex = 0, Number = "1", Questions = [new Question { OrderIndex = 0, Number = "10", Text = "Т", Answer = "В" }] }]
            };
            db.Packages.Add(package);
            await db.SaveChangesAsync();
            return package;
        });

    private static readonly string[] IncompleteWarnings = ["Тема 1 не має назви", "Тема 1: 1 запитань замість 5"];

    private async Task Sql(string sql, int packageId)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", packageId);
        (await command.ExecuteNonQueryAsync()).Should().BeGreaterThan(0);
    }

    [SkippableTheory]
    [InlineData(PackageStatus.Draft)]
    [InlineData(PackageStatus.Archived)]
    public async Task TheEditor_PublishesFromADraftAndFromTheArchive_WithOneMessage(PackageStatus from)
    {
        await using var factory = Factory();
        var title = $"Кубок {Guid.NewGuid():N}";
        var package = await TestData.CreatePackage(factory, ownerId: null, from, title);
        var version = await Version(factory, package.Id);
        var before = DateTime.UtcNow.AddSeconds(-1);

        var result = await Publish(factory, package.Id, Editor);

        result.Outcome.Should().Be(PublishOutcome.Published);
        result.Notification.Should().Be(TelegramOutcome.Sent);
        result.Warnings.Should().BeEmpty();
        _telegram.Messages.Should().ContainSingle().Which.Should().Contain($"/package/{package.Id}\">{title}</a>");

        var stored = await Stored(factory, package.Id);
        stored.Status.Should().Be(PackageStatus.Published);
        stored.PublicationDate.Should().BeAfter(before).And.BeBefore(DateTime.UtcNow.AddSeconds(1));
        result.Package.Should().Be(new PublishedPackage(package.Id, title, PackageAccessLevel.All, stored.PublicationDate));
        (await Version(factory, package.Id)).Should().Be(version, "nothing but the status and the date is written");
    }

    [SkippableFact]
    public async Task WithoutNotify_NothingIsSent()
    {
        await using var factory = Factory();
        var package = await TestData.CreatePackage(factory, ownerId: null);

        var result = await Publish(factory, package.Id, Silent);

        result.Outcome.Should().Be(PublishOutcome.Published);
        result.Notification.Should().BeNull();
        _telegram.Messages.Should().BeEmpty();
    }

    /// <summary>An agent is asked for the post and gets it; the editor isn't asked and posts only what everyone can open.</summary>
    [SkippableTheory]
    [InlineData(PackageAccessLevel.RegisteredOnly)]
    [InlineData(PackageAccessLevel.EditorsOnly)]
    public async Task ARestrictedPackage_IsPostedOnlyWhenAskedFor(PackageAccessLevel level)
    {
        await using var factory = Factory();
        var (byEditor, byAgent) = (await TestData.CreatePackage(factory, ownerId: null), await TestData.CreatePackage(factory, ownerId: null));
        await Query(factory, db => db.Packages.Where(p => p.Id == byEditor.Id || p.Id == byAgent.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.AccessLevel, level)));

        var silent = await Publish(factory, byEditor.Id, Editor);
        silent.Outcome.Should().Be(PublishOutcome.Published);
        silent.Notification.Should().BeNull();
        _telegram.Messages.Should().BeEmpty();

        (await Publish(factory, byAgent.Id, Loud)).Notification.Should().Be(TelegramOutcome.Sent);
        _telegram.Messages.Should().ContainSingle().Which.Should().Contain($"/package/{byAgent.Id}\"");
    }

    [SkippableFact]
    public async Task AnEarlierPublicationDate_IsKept()
    {
        await using var factory = Factory();
        var package = await TestData.CreatePackage(factory, ownerId: null);
        await Sql("""UPDATE "Packages" SET "PublicationDate" = '2024-05-06T07:08:09Z' WHERE "Id" = @id""", package.Id);

        var result = await Publish(factory, package.Id, Silent);

        result.Package!.PublicationDate.Should().Be(new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc));
        (await Stored(factory, package.Id)).PublicationDate.Should().Be(result.Package.PublicationDate);
    }

    [SkippableFact]
    public async Task APublishedPackage_IsLeftAlone_WhateverTheOptions()
    {
        await using var factory = Factory();
        var package = await CreateIncompleteShvager(factory);
        var first = await Publish(factory, package.Id, new PublishOptions(Notify: false, IgnoreWarnings: true));

        // It has warnings, the version is stale, and a message is asked for: still a no-op.
        foreach (var options in new[] { Loud, Editor, new PublishOptions(Notify: true, ExpectedVersion: "stale") })
        {
            var repeated = await Publish(factory, package.Id, options);

            repeated.Outcome.Should().Be(PublishOutcome.AlreadyPublished);
            repeated.Package.Should().Be(first.Package, "the date returned first is the one stored");
            repeated.Notification.Should().BeNull();
            repeated.Warnings.Should().BeEmpty();
        }
        _telegram.Messages.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task AnArchivedPackage_IsRefused_UnlessAllowed()
    {
        await using var factory = Factory();
        var package = await TestData.CreatePackage(factory, ownerId: null, PackageStatus.Archived);

        (await Publish(factory, package.Id, Loud)).Outcome.Should().Be(PublishOutcome.Archived);

        await ShouldBeUntouched(factory, package.Id, PackageStatus.Archived);
    }

    [SkippableTheory]
    [InlineData(PackageStatus.Draft)]
    [InlineData(PackageStatus.Published)]
    [InlineData(PackageStatus.Archived)]
    public async Task WithoutTheRight_ItIsNotFound_WhateverTheStatus(PackageStatus status)
    {
        await using var factory = Factory();
        var package = await TestData.CreatePackage(factory, ownerId: null, status);
        Package? asked = null;

        var refused = await Publish(factory, package.Id, Loud, p =>
        {
            asked = p;
            return false;
        });
        var missing = await Publish(factory, int.MaxValue, Loud);

        refused.Should().BeEquivalentTo(new PublishResult(PublishOutcome.NotFound)).And.BeEquivalentTo(missing);
        asked!.Id.Should().Be(package.Id);
        await ShouldBeUntouched(factory, package.Id, status);
    }

    [SkippableFact]
    public async Task ExpectedVersion_AStaleOrEmptyOneRefuses_TheCurrentOnePublishes()
    {
        await using var factory = Factory();
        var package = await TestData.CreatePackage(factory, ownerId: null);
        var version = await Version(factory, package.Id);

        foreach (var stale in new[] { new string('0', 64), "" })
            (await Publish(factory, package.Id, Loud with { ExpectedVersion = stale })).Outcome.Should().Be(PublishOutcome.VersionMismatch);
        await ShouldBeUntouched(factory, package.Id, PackageStatus.Draft);

        (await Publish(factory, package.Id, Loud with { ExpectedVersion = version })).Outcome.Should().Be(PublishOutcome.Published);
        _telegram.Messages.Should().ContainSingle();
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Warnings_Refuse_UntilTheyAreIgnored(bool withVersion)
    {
        await using var factory = Factory();
        var package = await CreateIncompleteShvager(factory);
        var options = Loud with { ExpectedVersion = withVersion ? await Version(factory, package.Id) : null };

        var refused = await Publish(factory, package.Id, options);

        refused.Outcome.Should().Be(PublishOutcome.HasWarnings);
        refused.Warnings.Should().Equal(IncompleteWarnings);
        refused.Package.Should().BeNull();
        await ShouldBeUntouched(factory, package.Id, PackageStatus.Draft);

        var published = await Publish(factory, package.Id, options with { IgnoreWarnings = true });

        published.Outcome.Should().Be(PublishOutcome.Published);
        published.Warnings.Should().Equal(IncompleteWarnings);
    }

    [SkippableFact]
    public async Task AStaleVersion_ComesBeforeTheWarnings()
    {
        await using var factory = Factory();
        var package = await CreateIncompleteShvager(factory);

        (await Publish(factory, package.Id, Loud with { ExpectedVersion = "stale", IgnoreWarnings = true }))
            .Outcome.Should().Be(PublishOutcome.VersionMismatch);
        (await Publish(factory, package.Id, Loud with { ExpectedVersion = "stale" })).Outcome.Should().Be(PublishOutcome.VersionMismatch);
    }

    [SkippableFact]
    public async Task TheMessage_IsSentAfterTheCommit_WithTheLockReleasedAndTheCachesCleared()
    {
        await using var factory = Factory();
        var package = await TestData.CreatePackage(factory, ownerId: null);
        var tag = $"тег-{Guid.NewGuid():N}";
        await Query(factory, async db =>
        {
            (await db.Packages.Include(p => p.Tags).SingleAsync(p => p.Id == package.Id)).Tags.Add(new Tag { Name = tag });
            return await db.SaveChangesAsync();
        });
        var editorId = package.Tours[0].Editors[0].Id;

        async Task<(bool Editor, bool Tag)> Listed()
        {
            using var scope = factory.Services.CreateScope();
            var editors = await scope.ServiceProvider.GetRequiredService<PackageListService>().GetEditorsForFilter(PackageAccessContext.Anonymous);
            var tags = await scope.ServiceProvider.GetRequiredService<TagService>().GetPopularPublished(PackageAccessContext.Anonymous, limit: int.MaxValue);
            return (editors.Any(e => e.Id == editorId), tags.Any(t => t.Name == tag));
        }

        // Both lists are cached now, without the draft's editor and tag
        (await Listed()).Should().Be((false, false));

        PackageStatus? statusAtMessage = null;
        (bool, bool)? listedAtMessage = null;
        var lockWasFree = false;
        _telegram.Answer = async _ =>
        {
            statusAtMessage = (await Stored(factory, package.Id)).Status;
            listedAtMessage = await Listed();
            using var packageLock = await PackageWriteLocks.TryAcquire(package.Id, TimeSpan.Zero, CancellationToken.None);
            lockWasFree = packageLock != null;
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        await Publish(factory, package.Id, Loud);

        statusAtMessage.Should().Be(PackageStatus.Published);
        listedAtMessage.Should().Be((true, true));
        lockWasFree.Should().BeTrue();
    }

    [SkippableFact]
    public async Task AFailedNotification_LeavesThePackagePublished()
    {
        await using var factory = Factory();
        var package = await TestData.CreatePackage(factory, ownerId: null);
        _telegram.Answer = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));

        var result = await Publish(factory, package.Id, Loud);

        result.Outcome.Should().Be(PublishOutcome.Published);
        result.Notification.Should().Be(TelegramOutcome.Failed);
        (await Stored(factory, package.Id)).Status.Should().Be(PackageStatus.Published);
        _telegram.Messages.Should().ContainSingle("it isn't retried");
    }

    [SkippableFact]
    public async Task AFailedSave_Throws_AndPostsNothing()
    {
        var save = new WhenPublishing();
        await using var factory = Factory(save);
        var package = await TestData.CreatePackage(factory, ownerId: null);
        save.Arm(package.Id, () => throw new InvalidOperationException("The disk is full."));

        var publish = () => Publish(factory, package.Id, Editor);

        (await publish.Should().ThrowAsync<InvalidOperationException>()).WithMessage("The disk is full.");
        save.Fired.Should().Be(1);
        await ShouldBeUntouched(factory, package.Id, PackageStatus.Draft);
    }

    [SkippableFact]
    public async Task OnceTheChecksPassed_TheCallerGoingAwayStopsNothing()
    {
        var save = new WhenPublishing();
        await using var factory = Factory(save);
        var package = await TestData.CreatePackage(factory, ownerId: null);
        using var caller = new CancellationTokenSource();
        save.Arm(package.Id, () => caller.CancelAsync());

        var result = await Publish(factory, package.Id, Loud, ct: caller.Token);

        save.Fired.Should().Be(1);
        result.Outcome.Should().Be(PublishOutcome.Published);
        result.Notification.Should().Be(TelegramOutcome.Sent);
        (await Stored(factory, package.Id)).Status.Should().Be(PackageStatus.Published);
    }

    [SkippableFact]
    public async Task ACallerGoneBeforeTheChecks_PublishesNothing()
    {
        await using var factory = Factory();
        var package = await TestData.CreatePackage(factory, ownerId: null);
        using var caller = new CancellationTokenSource();

        // Cancelled while the rights are asked about: the graph for the version is still to be read
        var publish = () => Publish(factory, package.Id, Loud with { ExpectedVersion = "any" }, _ =>
        {
            caller.Cancel();
            return true;
        }, caller.Token);

        await publish.Should().ThrowAsync<OperationCanceledException>();
        await ShouldBeUntouched(factory, package.Id, PackageStatus.Draft);
    }

    [SkippableFact]
    public async Task SimultaneousCalls_OnePublishesAndPosts_TheOthersChangeNothing()
    {
        await using var factory = Factory();
        var package = await TestData.CreatePackage(factory, ownerId: null);

        var results = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(i => Publish(factory, package.Id, i % 2 == 0 ? Loud : Editor)));

        results.Select(r => r.Outcome).Should().BeEquivalentTo(
            [PublishOutcome.Published, .. Enumerable.Repeat(PublishOutcome.AlreadyPublished, 5)]);
        results.Select(r => r.Package).Distinct().Should().ContainSingle();
        _telegram.Messages.Should().ContainSingle();
    }

    [SkippableFact]
    public async Task DeletedAfterTheChecks_ItIsNotFound_AndNothingIsPosted()
    {
        var save = new WhenPublishing();
        await using var factory = Factory(save);
        var package = await TestData.CreatePackage(factory, ownerId: null);
        save.Arm(package.Id, () => Sql("""DELETE FROM "Packages" WHERE "Id" = @id""", package.Id));

        var result = await Publish(factory, package.Id, Loud);

        save.Fired.Should().Be(1);
        result.Outcome.Should().Be(PublishOutcome.NotFound);
        _telegram.Messages.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task PublishedElsewhereAfterTheChecks_ItIsNotThisCallsPublication()
    {
        var save = new WhenPublishing();
        await using var factory = Factory(save);
        var package = await TestData.CreatePackage(factory, ownerId: null);
        save.Arm(package.Id, () => Sql(
            $"""UPDATE "Packages" SET "Status" = {(int)PackageStatus.Published} WHERE "Id" = @id""", package.Id));

        var result = await Publish(factory, package.Id, Loud);

        save.Fired.Should().Be(1);
        result.Outcome.Should().Be(PublishOutcome.AlreadyPublished);
        _telegram.Messages.Should().BeEmpty();
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditedAfterTheChecks_TheRetryPublishesTheNewState(bool callerGone)
    {
        // The editor saves the card without the package lock
        var save = new WhenPublishing();
        await using var factory = Factory(save);
        var package = await TestData.CreatePackage(factory, ownerId: null);
        using var caller = new CancellationTokenSource();
        save.Arm(package.Id, async () =>
        {
            await Sql("""UPDATE "Packages" SET "Title" = 'Нова назва' WHERE "Id" = @id""", package.Id);
            if (callerGone) await caller.CancelAsync();
        });

        var result = await Publish(factory, package.Id, Loud, ct: caller.Token);

        save.Fired.Should().Be(1);
        result.Outcome.Should().Be(PublishOutcome.Published);
        result.Package!.Title.Should().Be("Нова назва");
        (await Stored(factory, package.Id)).Title.Should().Be("Нова назва");
        _telegram.Messages.Should().ContainSingle().Which.Should().Contain("Нова назва");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALostCommitAcknowledgement_IsStillThisCallsPublication_WithItsOneMessage(bool callerGone)
    {
        var commit = new LoseCommitAcknowledgement();
        await using var factory = Factory(commit);
        var package = await TestData.CreatePackage(factory, ownerId: null);
        using var caller = new CancellationTokenSource();
        commit.Arm(package.Id, () =>
        {
            if (callerGone) caller.Cancel();
        });

        var result = await Publish(factory, package.Id, Loud, ct: caller.Token);

        commit.Fired.Should().Be(1);
        result.Outcome.Should().Be(PublishOutcome.Published);
        result.Notification.Should().Be(TelegramOutcome.Sent);
        result.Package!.PublicationDate.Should().Be((await Stored(factory, package.Id)).PublicationDate);
        _telegram.Messages.Should().ContainSingle();
    }

    private async Task ShouldBeUntouched(QuestionsHubAppFactory factory, int packageId, PackageStatus status)
    {
        var stored = await Stored(factory, packageId);
        stored.Status.Should().Be(status);
        stored.PublicationDate.Should().BeNull();
        _telegram.Messages.Should().BeEmpty();
    }

    /// <summary>Runs an action once, when the publication is about to be saved: every check has passed, inside its transaction.</summary>
    private sealed class WhenPublishing : SaveChangesInterceptor
    {
        private int _packageId;
        private Func<Task>? _action;
        public int Fired;

        public void Arm(int packageId, Func<Task> action) => (_packageId, _action) = (packageId, action);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_action != null && IsPublishing(eventData.Context!, _packageId) && Interlocked.Exchange(ref Fired, 1) == 0)
                await _action();
            return result;
        }
    }

    /// <summary>The first commit of the publication succeeds, but its caller sees a broken connection.</summary>
    private sealed class LoseCommitAcknowledgement : DbTransactionInterceptor
    {
        private int _packageId;
        private Action? _action;
        public int Fired;

        public void Arm(int packageId, Action action) => (_packageId, _action) = (packageId, action);

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            var saved = eventData.Context!.ChangeTracker.Entries<Package>()
                .Any(e => e.Entity.Id == _packageId && e.Entity.Status == PackageStatus.Published);
            if (_action == null || !saved || Interlocked.Exchange(ref Fired, 1) != 0)
                return Task.CompletedTask;

            _action();
            throw new NpgsqlException("The connection was lost after the commit.", new IOException());
        }
    }

    private static bool IsPublishing(DbContext context, int packageId) =>
        context.ChangeTracker.Entries<Package>().Any(e =>
            e.State == EntityState.Modified && e.Entity.Id == packageId && e.Entity.Status == PackageStatus.Published);
}
