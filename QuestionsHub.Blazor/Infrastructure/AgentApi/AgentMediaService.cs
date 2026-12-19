using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Controllers;
using QuestionsHub.Blazor.Controllers.Api.V1;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;

namespace QuestionsHub.Blazor.Infrastructure.AgentApi;

/// <summary>
/// A media upload call failed: <see cref="StatusCode"/> is the HTTP status, <see cref="RetryAfterSeconds"/> the hint
/// for a 429/503, <see cref="OperationIndex"/> set when the changeset refused its operation (422).
/// </summary>
public sealed class AgentMediaException(int statusCode, string message, int? retryAfterSeconds = null, int? operationIndex = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
    public int? OperationIndex { get; } = operationIndex;
}

/// <summary>The uploaded form: the file part and the optional text parts.</summary>
/// <param name="OpenRead">Opens a new stream over the file's content (callable more than once).</param>
public sealed record AgentMediaUpload(string FileName, long Length, Func<Stream> OpenRead, string? ExpectedVersion, string? Summary);

/// <summary>The body of a successful upload: the file's absolute URL and the changeset that set it.</summary>
public record ManageMediaUploadResponse(string MediaUrl, ChangesetResponse Changeset);

/// <summary>
/// Uploads a file to one question field (Роздатка or Ілюстрація до коментаря) for an agent: authorization, the
/// package check, the in-progress caps and the write budget run before the body is read, which has a deadline (as
/// imports); the file is validated (type, size, content signature), saved under a random name and set by a
/// one-operation changeset (lock, version check, history, released-media cleanup). A file that ends up unused is
/// deleted again.
/// </summary>
public sealed class AgentMediaService(
    IDbContextFactory<QuestionsHubDbContext> dbContextFactory,
    PackageChangesetService changesets,
    MediaService mediaService,
    ClientRateLimiter rateLimiter,
    IConfiguration configuration,
    ILogger<AgentMediaService> logger)
{
    public const string HandoutTarget = "handout";
    public const string CommentTarget = "comment";

    /// <summary>Uploads in progress at once (from admission to the end of the changeset), per user across all tokens.</summary>
    public const int MaxUploadsPerUser = 2;

    /// <summary>Uploads in progress at once on the server.</summary>
    public const int MaxUploadsTotal = 4;

    /// <summary>How long a client may take to send the body (the same deadline as imports).</summary>
    internal static TimeSpan UploadTimeout { get; set; } = AgentImportService.DefaultUploadTimeout;

    // Each upload's body is buffered (memory, then a temp file) until its changeset ends; the caps bound that.
    // Single-instance app, so process-wide counters are enough.
    private static readonly Lock SlotLock = new();
    private static readonly Dictionary<string, int> UploadsInFlight = new(StringComparer.Ordinal);
    private static int _uploadsInFlightTotal;

    /// <param name="target"><c>handout</c> or <c>comment</c> (case-insensitive).</param>
    /// <param name="readUpload">Reads the request body; called only after every check that does not need it.</param>
    /// <exception cref="AgentMediaException">Any refusal, with its HTTP status.</exception>
    public async Task<ManageMediaUploadResponse> Upload(
        ClaimsPrincipal agent,
        int packageId,
        int questionId,
        string target,
        Func<CancellationToken, Task<AgentMediaUpload>> readUpload,
        CancellationToken ct = default)
    {
        var handout = target.ToLowerInvariant() switch
        {
            HandoutTarget => true,
            CommentTarget => false,
            _ => throw new AgentMediaException(400, "The media target must be 'handout' (Роздатка) or 'comment' (Ілюстрація до коментаря).")
        };

        var tokenId = agent.GetTokenId()
            ?? throw new InvalidOperationException("Media uploads require a principal authenticated with a personal access token.");
        if (agent.FindFirst(AgentClaims.Scope)?.Value != nameof(TokenScope.ReadWrite))
            throw new AgentMediaException(403, "The token's scope does not allow changes (read-only token).");

        if (!await changesets.CanEdit(agent, packageId, ct))
            throw new AgentMediaException(404, "Package not found.");
        await using (var context = await dbContextFactory.CreateDbContextAsync(ct))
        {
            if (!await context.Questions.AnyAsync(q => q.Id == questionId && q.Tour.PackageId == packageId, ct))
                throw new AgentMediaException(404, "Question not found in this package.");
        }

        // Held until this method ends, whatever the outcome; a refused upload does not use the write budget.
        using var slot = EnterUploadSlot(agent.GetUserId()!);

        // Charged once, here; the changeset below runs precharged.
        using (var lease = rateLimiter.Acquire(RateLimitBudgets.AgentWrite, tokenId.ToString(CultureInfo.InvariantCulture)))
        {
            if (!lease.IsAcquired)
            {
                throw new AgentMediaException(429, "Write rate limit exceeded. Please retry later.",
                    (int)RateLimitBudgets.WindowFor(RateLimitBudgets.AgentWrite).TotalSeconds);
            }
        }

        AgentMediaUpload upload;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(UploadTimeout);
            try
            {
                upload = await readUpload(deadline.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AgentMediaException(408, "The upload took too long.");
            }
        }
        if (upload.Summary?.Length > PackageChangesetService.MaxSummaryLength)
            throw new AgentMediaException(400, $"'summary' is longer than {PackageChangesetService.MaxSummaryLength} characters.");

        var (isValid, validationError) = mediaService.ValidateFile(upload.FileName, upload.Length);
        if (!isValid)
            throw new AgentMediaException(422, validationError!);

        await using (var header = upload.OpenRead())
        {
            if (!await MediaSignature.Matches(upload.FileName, header, ct))
            {
                throw new AgentMediaException(422,
                    $"Вміст файлу не відповідає його розширенню ({Path.GetExtension(upload.FileName).ToLowerInvariant()}).");
            }
        }

        MediaUploadResult saved;
        await using (var content = upload.OpenRead())
            saved = await mediaService.UploadAsync(content, upload.FileName);
        if (!saved.Success)
            throw new AgentMediaException(500, "The file could not be saved. Retry later.");
        var url = saved.RelativeUrl!;
        var field = handout ? "handoutUrl" : "commentAttachmentUrl";

        ChangesetResult? result = null;
        try
        {
            var operations = JsonSerializer.SerializeToElement(new JsonArray(new JsonObject
            {
                ["op"] = "updateQuestion",
                ["questionId"] = questionId,
                ["set"] = new JsonObject { [field] = url }
            }));
            var summary = string.IsNullOrWhiteSpace(upload.Summary) ? DefaultSummary(handout, upload.FileName) : upload.Summary;
            var request = new ChangesetRequest(Guid.NewGuid(), upload.ExpectedVersion, summary, DryRun: false, operations);
            result = await changesets.ExecutePrecharged(agent, packageId, request, [url], ct);
        }
        finally
        {
            // Not set by this upload (refused, failed or interrupted): the new file must not stay behind. Only if
            // unreferenced — a request confirmed by the changeset's own retry is applied and uses it.
            if (result is not { Status: ChangesetStatus.Ok, Response: { DryRun: false, Replayed: false } })
                await DeleteUnused(url);
        }

        if (result.Status != ChangesetStatus.Ok)
            throw Refusal(result);

        logger.LogInformation("Agent token {TokenId} uploaded {Field} {Url} to question {QuestionId} of package {PackageId}",
            tokenId, field, url, questionId, packageId);
        var siteBaseUrl = configuration["SiteUrl"] ?? "https://questions.com.ua";
        return new ManageMediaUploadResponse(PackagesController.ToAbsoluteUrl(url, siteBaseUrl)!, result.Response!);
    }

    /// <summary>
    /// «Роздатка: table.png» / «Ілюстрація до коментаря: table.png» from the client's file name: its last path
    /// segment (clients send either separator), without control characters, cut to the summary limit without
    /// splitting a surrogate pair.
    /// </summary>
    internal static string DefaultSummary(bool handout, string fileName)
    {
        var name = fileName[(fileName.LastIndexOfAny(['/', '\\']) + 1)..];
        name = string.Concat(name.Where(c => !char.IsControl(c))).Trim();
        var summary = (handout ? "Роздатка: " : "Ілюстрація до коментаря: ") + name;
        if (summary.Length <= PackageChangesetService.MaxSummaryLength)
            return summary;

        var cut = PackageChangesetService.MaxSummaryLength;
        if (char.IsHighSurrogate(summary[cut - 1]))
            cut--;
        return summary[..cut];
    }

    private async Task DeleteUnused(string url)
    {
        try
        {
            await mediaService.DeleteIfUnreferenced(url, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not remove the unused uploaded media {Url}", url);
        }
    }

    /// <summary>Takes an in-progress slot for the user, or refuses: 429 when the user is at the cap, 503 when the server is.</summary>
    private static UploadSlot EnterUploadSlot(string userId)
    {
        lock (SlotLock)
        {
            var mine = UploadsInFlight.GetValueOrDefault(userId);
            if (mine >= MaxUploadsPerUser)
                throw new AgentMediaException(429, "Too many media uploads in progress for this user; retry shortly.", 5);
            if (_uploadsInFlightTotal >= MaxUploadsTotal)
                throw new AgentMediaException(503, "The server is busy with other media uploads; retry shortly.", 5);

            UploadsInFlight[userId] = mine + 1;
            _uploadsInFlightTotal++;
        }

        return new UploadSlot(userId);
    }

    private sealed class UploadSlot(string userId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;

            lock (SlotLock)
            {
                if (UploadsInFlight.TryGetValue(userId, out var count) && count > 1)
                    UploadsInFlight[userId] = count - 1;
                else
                    UploadsInFlight.Remove(userId);
                _uploadsInFlightTotal--;
            }
        }
    }

    /// <summary>The changeset's refusal as the same HTTP status the changeset endpoint returns.</summary>
    private static AgentMediaException Refusal(ChangesetResult result) => result.Status switch
    {
        ChangesetStatus.Invalid when result.OperationIndex is { } index => new(422, result.Error!, operationIndex: index),
        ChangesetStatus.Invalid => new(400, result.Error!),
        ChangesetStatus.NotFound => new(404, result.Error!),
        ChangesetStatus.Conflict => new(409, result.Error!),
        // Not expected: ExecutePrecharged does not charge the write budget (charged above). Kept for completeness.
        ChangesetStatus.RateLimited => new(429, result.Error!, 60),
        ChangesetStatus.Busy => new(503, result.Error!, 5),
        _ => throw new InvalidOperationException($"Unexpected changeset status {result.Status}.")
    };
}
