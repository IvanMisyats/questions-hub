using System.Data;
using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Controllers;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;

namespace QuestionsHub.Blazor.Infrastructure.AgentApi;

/// <summary>
/// A draft deletion was refused: <see cref="StatusCode"/> is the HTTP status, <see cref="RetryAfterSeconds"/> the hint
/// for a 429/503.
/// </summary>
public sealed class AgentPackageDeleteException(int statusCode, string message, int? retryAfterSeconds = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>A deleted draft: its id and title, and how many of its media files were removed from the server.</summary>
public sealed record DeletedDraft(int PackageId, string Title, int DeletedMediaFiles);

/// <summary>
/// Deletes a <b>draft</b> for an agent (<c>DELETE /api/v1/manage/packages/{id}</c>, MCP <c>delete_package</c>), shared by
/// REST and MCP: scope (403), the write budget (429), the package's write lock (503) — then, under the lock and in one
/// Repeatable Read transaction with the delete, rights from the current database row (404 outside them), the status
/// (409 unless a draft) and the optional <c>expectedVersion</c> (409 when stale). The deletion itself is the editor's
/// (<see cref="PackageService.StagePackageDeletion"/>, <see cref="PackageService.CompletePackageDeletion"/>).
/// </summary>
public sealed class AgentPackageDeleter(
    IDbContextFactory<QuestionsHubDbContext> dbContextFactory,
    PackageService packageService,
    ClientRateLimiter rateLimiter,
    ILogger<AgentPackageDeleter> logger)
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    /// <param name="expectedVersion">
    /// The package <c>version</c> the caller saw, or null to skip the check. Any other value — an empty string included —
    /// must equal the current version.
    /// </param>
    /// <exception cref="AgentPackageDeleteException">Any refusal, with its HTTP status.</exception>
    public async Task<DeletedDraft> DeleteDraft(ClaimsPrincipal agent, int packageId, string? expectedVersion, CancellationToken ct = default)
    {
        var tokenId = agent.GetTokenId()
            ?? throw new InvalidOperationException("Package deletion requires a principal authenticated with a personal access token.");
        if (agent.FindFirst(AgentClaims.Scope)?.Value != nameof(TokenScope.ReadWrite))
            throw new AgentPackageDeleteException(403, "The token's scope does not allow changes (read-only token).");

        using (var lease = rateLimiter.Acquire(RateLimitBudgets.AgentWrite, tokenId.ToString(CultureInfo.InvariantCulture)))
        {
            if (!lease.IsAcquired)
            {
                throw new AgentPackageDeleteException(429, "Write rate limit exceeded. Please retry later.",
                    (int)RateLimitBudgets.WindowFor(RateLimitBudgets.AgentWrite).TotalSeconds);
            }
        }

        // Serializes with changesets, media uploads and results loading on this package.
        using var packageLock = await PackageWriteLocks.TryAcquire(packageId, LockTimeout, ct)
            ?? throw new AgentPackageDeleteException(503, "Another change is being applied to this package. Retry shortly.", 5);

        // The version check materializes the whole graph: it takes a slot of the full-graph read gate, like GET.
        var readsGraph = expectedVersion != null;
        if (readsGraph)
        {
            try
            {
                await AgentPackageReader.EnterGraphRead(ct);
            }
            catch (AgentApiBusyException ex)
            {
                throw new AgentPackageDeleteException(503, ex.Message, 5);
            }
        }

        PackageDeletion deletion;
        string title;
        try
        {
            (deletion, title) = await DeleteRows(agent, packageId, expectedVersion, ct);
        }
        finally
        {
            if (readsGraph)
                AgentPackageReader.ExitGraphRead();
        }

        // Committed: files and caches, whatever happens to the request now.
        var deletedMedia = await packageService.CompletePackageDeletion(deletion);

        // The draft's change history is deleted with it: this line is the only record of the deletion.
        logger.LogInformation(
            "Agent token {TokenId} of user {UserId} deleted draft {PackageId} «{Title}» with {DeletedMedia} media files",
            tokenId, agent.GetUserId(), packageId, title, deletedMedia);

        return new DeletedDraft(packageId, title, deletedMedia);
    }

    /// <summary>
    /// The checks and the row delete as one Repeatable Read transaction, retried as a unit under the execution strategy.
    /// The editor saves and publishes without the package lock: if it commits a change to a row this transaction then
    /// deletes, the delete fails with a serialization error and the retry reads the new state (published → 409, edited
    /// → a stale <c>expectedVersion</c>). Rights, status and version are thus those of the state actually deleted.
    /// </summary>
    private async Task<(PackageDeletion Deletion, string Title)> DeleteRows(
        ClaimsPrincipal agent, int packageId, string? expectedVersion, CancellationToken ct)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(ct);
        var strategy = context.Database.CreateExecutionStrategy();

        // Set once an attempt's save succeeded, just before its commit: if the commit landed but its acknowledgement was
        // lost, the retry finds the package gone and must still report success (and clean up), not 404.
        (PackageDeletion Deletion, string Title)? committing = null;

        return await strategy.ExecuteAsync(async attemptCt =>
        {
            context.ChangeTracker.Clear();
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, attemptCt);

            // Rights from the current row, not from the token's claims alone; nothing else is read before they pass.
            var package = await context.Packages.FirstOrDefaultAsync(p => p.Id == packageId, attemptCt);
            if (package == null && committing is { } committed)
                return committed;
            if (package == null || !agent.CanEditAsAgent(package))
                throw new AgentPackageDeleteException(404, "Package not found.");
            if (package.Status != PackageStatus.Draft)
            {
                throw new AgentPackageDeleteException(409,
                    $"Only drafts can be deleted through the API; this package is {AgentApiNames.Of(package.Status)} — ask its owner to delete it in the editor.");
            }

            // Computed as for GET /packages/{id} (an untracked graph), from this transaction's snapshot.
            if (expectedVersion != null)
            {
                var graph = await context.Packages.AsNoTracking().WithEditableGraph().FirstAsync(p => p.Id == packageId, attemptCt);
                if (expectedVersion != PackageGraph.Fingerprint(graph))
                {
                    throw new AgentPackageDeleteException(409,
                        "The package changed since 'expectedVersion'. Re-read it (GET /api/v1/manage/packages/{id}) and make sure it is still the draft to delete.");
                }
            }

            await context.Entry(package).Collection(p => p.Tours).Query().Include(t => t.Questions).LoadAsync(attemptCt);
            var deletion = await packageService.StagePackageDeletion(context, package, attemptCt);

            // Every check passed: from here the deletion runs to the end, also if the client goes away.
            await context.SaveChangesAsync(CancellationToken.None);
            // Only a failure of the commit itself may have deleted the package (a failed save rolls back): set here, so a
            // retry that finds the package gone after a failed save (deleted by someone else) is not reported as ours.
            committing = (deletion, package.Title);
            await transaction.CommitAsync(CancellationToken.None);
            return (deletion, package.Title);
        }, ct);
    }
}
