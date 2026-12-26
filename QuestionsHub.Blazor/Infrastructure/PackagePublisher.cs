using System.Data;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.Telegram;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure;

/// <param name="Notify">Post to the Telegram channel.</param>
/// <param name="ExpectedVersion">
/// The package version that was reviewed, or null to skip the check. Any other value — an empty string included — must equal
/// the current version.
/// </param>
/// <param name="IgnoreWarnings">Publish although the package has publish warnings.</param>
/// <param name="AllowArchived">Publish from the archive too: the editor's right, an agent never gets it.</param>
/// <param name="NotifyOnlyIfOpen">
/// With <paramref name="Notify"/>: don't post a package that isn't open to everyone, because most of the channel's readers
/// couldn't open it. For the editor, where nobody is asked about the post.
/// </param>
public sealed record PublishOptions(
    bool Notify, string? ExpectedVersion = null, bool IgnoreWarnings = false, bool AllowArchived = false, bool NotifyOnlyIfOpen = false);

public enum PublishOutcome
{
    /// <summary>This call published the package.</summary>
    Published,
    /// <summary>It was published before: nothing was written and nothing was posted.</summary>
    AlreadyPublished,
    /// <summary>No such package, or the caller may not edit it.</summary>
    NotFound,
    /// <summary>An archived package, without <see cref="PublishOptions.AllowArchived"/>.</summary>
    Archived,
    /// <summary>The package isn't the one of <see cref="PublishOptions.ExpectedVersion"/>.</summary>
    VersionMismatch,
    /// <summary>Publish warnings, without <see cref="PublishOptions.IgnoreWarnings"/>.</summary>
    HasWarnings,
    /// <summary>Another change is being applied to the package.</summary>
    PackageBusy,
    /// <summary>Too many whole packages are being read, and the version check needs one.</summary>
    ReadsBusy
}

/// <summary>A published package as the database has it.</summary>
public sealed record PublishedPackage(int Id, string Title, PackageAccessLevel AccessLevel, DateTime? PublicationDate)
{
    public static PublishedPackage Of(Package package) =>
        new(package.Id, package.Title, package.AccessLevel, package.PublicationDate);
}

/// <param name="Package">Set when the package is published, by this call or before it.</param>
/// <param name="Warnings">The warnings that refused the call, or that <see cref="PublishOptions.IgnoreWarnings"/> overrode.</param>
/// <param name="Notification">
/// What became of the channel post; null when none was asked for, the package is restricted (<see cref="PublishOptions.NotifyOnlyIfOpen"/>)
/// or nothing was published.
/// </param>
public sealed record PublishResult(
    PublishOutcome Outcome,
    PublishedPackage? Package = null,
    IReadOnlyList<string>? Warnings = null,
    TelegramOutcome? Notification = null)
{
    public IReadOnlyList<string> Warnings { get; init; } = Warnings ?? [];
}

/// <summary>
/// Publishes a package: the only code that sets <see cref="PackageStatus.Published"/>, for the editor and for agents. Under the
/// package's write lock and in one Repeatable Read transaction with the write: rights on the current row, the status, the
/// version, the warnings. Then, with the lock released: the caches and the Telegram post, at most one per publication.
/// </summary>
public sealed class PackagePublisher(
    IDbContextFactory<QuestionsHubDbContext> dbContextFactory,
    PackageListService packageListService,
    TelegramNotificationService telegram)
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    /// <param name="canEdit">The caller's rights, asked about the current row; false reads as "not found".</param>
    /// <param name="ct">Stops the call only until its checks have passed.</param>
    public async Task<PublishResult> Publish(
        int packageId, PublishOptions options, Func<Package, bool> canEdit, CancellationToken ct = default)
    {
        PublishResult result;
        using (var packageLock = await PackageWriteLocks.TryAcquire(packageId, LockTimeout, ct))
        {
            if (packageLock == null)
                return new PublishResult(PublishOutcome.PackageBusy);

            result = await PublishUnderLock(packageId, options, canEdit, ct);
        }

        if (result.Outcome != PublishOutcome.Published)
            return result;

        packageListService.InvalidateCache();

        // The level that was published, whatever the caller believed
        var post = options.Notify && (!options.NotifyOnlyIfOpen || result.Package!.AccessLevel == PackageAccessLevel.All);
        return post
            ? result with { Notification = await telegram.NotifyPackagePublished(packageId) }
            : result;
    }

    private async Task<PublishResult> PublishUnderLock(
        int packageId, PublishOptions options, Func<Package, bool> canEdit, CancellationToken ct)
    {
        if (options.ExpectedVersion == null)
            return await CheckAndSave(packageId, options, canEdit, ct);

        // The version check materializes the whole graph: it takes a slot of the full-graph read gate, like GET.
        if (!await AgentPackageReader.TryEnterGraphRead(ct))
            return new PublishResult(PublishOutcome.ReadsBusy);

        try
        {
            return await CheckAndSave(packageId, options, canEdit, ct);
        }
        finally
        {
            AgentPackageReader.ExitGraphRead();
        }
    }

    /// <summary>
    /// One transaction, retried as a unit under the execution strategy. A concurrent change or deletion of the package's row
    /// (the editor saves without the lock) fails the write with a serialization error, and the retry sees the new state.
    /// </summary>
    private async Task<PublishResult> CheckAndSave(
        int packageId, PublishOptions options, Func<Package, bool> canEdit, CancellationToken ct)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(ct);
        var strategy = context.Database.CreateExecutionStrategy();

        // Set once an attempt's save succeeded, just before its commit. If the commit landed but its acknowledgement was lost,
        // the retry finds the package published, and by this call: nobody else publishes without the lock held here.
        PublishResult? committing = null;
        var checksPassed = false;

        return await strategy.ExecuteAsync(async () =>
        {
            // Every check passed once: from there it runs to the end, a retry included, also if the caller goes away.
            var attemptCt = checksPassed ? CancellationToken.None : ct;

            context.ChangeTracker.Clear();
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, attemptCt);

            // Rights from the current row; nothing else is looked at before they pass.
            var package = await context.Packages.FirstOrDefaultAsync(p => p.Id == packageId, attemptCt);
            if (package == null || !canEdit(package))
                return new PublishResult(PublishOutcome.NotFound);
            if (package.Status == PackageStatus.Published)
                return committing ?? new PublishResult(PublishOutcome.AlreadyPublished, PublishedPackage.Of(package));
            if (package.Status == PackageStatus.Archived && !options.AllowArchived)
                return new PublishResult(PublishOutcome.Archived);

            var graph = package;
            if (options.ExpectedVersion != null)
            {
                // Computed as for GET /packages/{id} (an untracked graph), from this transaction's snapshot.
                graph = await context.Packages.AsNoTracking().WithEditableGraph().FirstAsync(p => p.Id == packageId, attemptCt);
                if (options.ExpectedVersion != PackageGraph.Fingerprint(graph))
                    return new PublishResult(PublishOutcome.VersionMismatch);
            }
            else
            {
                graph = await context.Packages.AsNoTracking().Include(p => p.Tours).ThenInclude(t => t.Questions)
                    .FirstAsync(p => p.Id == packageId, attemptCt);
            }

            var warnings = PublishWarnings.Of(graph);
            if (warnings.Count > 0 && !options.IgnoreWarnings)
                return new PublishResult(PublishOutcome.HasWarnings, Warnings: warnings);

            package.Status = PackageStatus.Published;
            package.PublicationDate ??= Now();

            checksPassed = true;
            await context.SaveChangesAsync(CancellationToken.None);
            // Only a failure of the commit itself may have published the package (a failed save rolls back): set here, so a
            // retry that finds it published after a failed save is not reported, and posted, as this call's.
            committing = new PublishResult(PublishOutcome.Published, PublishedPackage.Of(package), warnings);
            await transaction.CommitAsync(CancellationToken.None);
            return committing;
        });
    }

    /// <summary>In whole microseconds, as PostgreSQL stores it: the date returned now is the one read later.</summary>
    private static DateTime Now()
    {
        var now = DateTime.UtcNow;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}
