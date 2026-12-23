using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using QuestionsHub.Blazor.Controllers;
using QuestionsHub.Blazor.Controllers.Api.Manage;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;

namespace QuestionsHub.Blazor.Infrastructure.AgentApi;

/// <summary>
/// A publication was refused, so nothing was published: <see cref="StatusCode"/> is the HTTP status,
/// <see cref="RetryAfterSeconds"/> the hint for a 429/503, <see cref="Warnings"/> the publish warnings of a 422.
/// </summary>
public sealed class AgentPackagePublishException(
    int statusCode, string message, int? retryAfterSeconds = null, IReadOnlyList<string>? warnings = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
    public IReadOnlyList<string>? Warnings { get; } = warnings;
}

/// <summary>The body of <c>POST /api/v1/manage/packages/{id}/publish</c>.</summary>
/// <param name="Notify">Post to the Telegram channel. Always stated by the caller: neither choice can be taken back.</param>
/// <param name="ExpectedVersion">The reviewed <c>version</c>; null skips the check, an empty string never matches.</param>
public sealed record PublishPackageRequest(bool Notify, string? ExpectedVersion = null, bool IgnoreWarnings = false)
{
    /// <summary>
    /// Reads the body strictly: the default binding would turn a missing or misspelt <c>notify</c> into false and take the
    /// last of two.
    /// </summary>
    /// <exception cref="AgentPackagePublishException">400, naming the property.</exception>
    public static PublishPackageRequest Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw Invalid("the body must be a JSON object");

        bool? notify = null;
        string? expectedVersion = null;
        var ignoreWarnings = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in body.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                throw Invalid($"'{property.Name}' is given twice");

            switch (property.Name)
            {
                case "notify":
                    notify = Bool(property);
                    break;
                case "ignoreWarnings":
                    ignoreWarnings = Bool(property);
                    break;
                case "expectedVersion":
                    expectedVersion = property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null
                        ? property.Value.GetString()
                        : throw Invalid("'expectedVersion' must be a string");
                    break;
                default:
                    throw Invalid($"unknown property '{property.Name}' (allowed: notify, expectedVersion, ignoreWarnings)");
            }
        }

        return new PublishPackageRequest(
            notify ?? throw Invalid("'notify' is required: true posts to the site's Telegram channel, false publishes silently"),
            expectedVersion, ignoreWarnings);
    }

    private static bool Bool(JsonProperty property) => property.Value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Invalid($"'{property.Name}' must be true or false")
    };

    private static AgentPackagePublishException Invalid(string reason) => new(400, $"Invalid request — {reason}.");
}

/// <summary>
/// Publishes a <b>draft</b> for an agent (<c>POST /api/v1/manage/packages/{id}/publish</c>, MCP <c>publish_package</c>), shared
/// by REST and MCP: scope (403), the write budget (429), then the editor's own <see cref="PackagePublisher"/> with the rights of
/// the token (404 outside them). An archived package is refused (409): only the editor publishes one.
/// </summary>
public sealed class AgentPackagePublisher(
    PackagePublisher publisher,
    ClientRateLimiter rateLimiter,
    ILogger<AgentPackagePublisher> logger)
{
    /// <exception cref="AgentPackagePublishException">Any refusal, with its HTTP status.</exception>
    public async Task<ManagePublishResponse> Publish(
        ClaimsPrincipal agent, int packageId, PublishPackageRequest request, CancellationToken ct = default)
    {
        var tokenId = agent.GetTokenId()
            ?? throw new InvalidOperationException("Publishing requires a principal authenticated with a personal access token.");
        if (agent.FindFirst(AgentClaims.Scope)?.Value != nameof(TokenScope.ReadWrite))
            throw new AgentPackagePublishException(403, "The token's scope does not allow changes (read-only token).");

        using (var lease = rateLimiter.Acquire(RateLimitBudgets.AgentWrite, tokenId.ToString(CultureInfo.InvariantCulture)))
        {
            if (!lease.IsAcquired)
            {
                throw new AgentPackagePublishException(429, "Write rate limit exceeded. Please retry later.",
                    (int)RateLimitBudgets.WindowFor(RateLimitBudgets.AgentWrite).TotalSeconds);
            }
        }

        var options = new PublishOptions(request.Notify, request.ExpectedVersion, request.IgnoreWarnings);
        var result = await publisher.Publish(packageId, options, agent.CanEditAsAgent, ct);
        var package = result.Package ?? throw Refusal(result);

        var notification = AgentApiNames.Of(result.Notification);
        var changed = result.Outcome == PublishOutcome.Published;
        if (changed)
        {
            // The only record of who published: a publication has no row in the change history.
            logger.LogInformation(
                "Agent token {TokenId} of user {UserId} published package {PackageId} «{Title}» (notify: {Notify}, notification: {Notification})",
                tokenId, agent.GetUserId(), packageId, package.Title, request.Notify, notification);
        }

        return new ManagePublishResponse(
            package.Id,
            package.Title,
            AgentApiNames.Of(PackageStatus.Published),
            AgentApiNames.Of(package.AccessLevel),
            package.PublicationDate,
            changed,
            notification,
            result.Warnings);
    }

    private static AgentPackagePublishException Refusal(PublishResult result) => result.Outcome switch
    {
        PublishOutcome.NotFound => new(404, "Package not found."),
        PublishOutcome.Archived => new(409,
            "Only drafts can be published through the API; this package is archived — ask its owner to publish it in the editor."),
        PublishOutcome.VersionMismatch => new(409,
            "The package changed since 'expectedVersion'; nothing was published. Re-read it (GET /api/v1/manage/packages/{id}) and make sure it is still ready."),
        PublishOutcome.HasWarnings => new(422,
            "The package has publish warnings; nothing was published. Show them to the user and repeat the call with ignoreWarnings: true only if they agree.",
            warnings: result.Warnings),
        PublishOutcome.PackageBusy => new(503,
            "Another change is being applied to this package; nothing was published. Retry shortly.", 5),
        PublishOutcome.ReadsBusy => new(503,
            "The server is busy reading other packages; nothing was published. Retry shortly.", 5),
        _ => throw new ArgumentOutOfRangeException(nameof(result), result.Outcome, null)
    };
}
