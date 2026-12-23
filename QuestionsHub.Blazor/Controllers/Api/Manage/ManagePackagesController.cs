using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.Api;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;

namespace QuestionsHub.Blazor.Controllers.Api.Manage;

/// <summary>
/// Agent package API: packages the token can edit (drafts included), their full editable tree,
/// author/tag lookups, and publishing or deleting a draft. A package outside the user's editing rights or the token's
/// allowlist is 404.
/// </summary>
[ApiController]
[Route("api/v1/manage")]
[Authorize(Policy = AgentPolicies.Read)]
[EnableRateLimiting(RateLimitPolicies.IpManage)]
[ClientRateLimit(RateLimitBudgets.AgentRead)]
public class ManagePackagesController(AgentPackageReader reader) : ControllerBase
{
    /// <summary>Packages the token can edit, newest first.</summary>
    /// <param name="status">Optional filter: draft, published or archived.</param>
    /// <param name="search">Optional: part of the title (case-insensitive).</param>
    [HttpGet("packages")]
    public async Task<ActionResult<ManagePackageListResponse>> List(
        [FromQuery] string? status = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (!AgentPackageReader.TryParseStatus(status, out var statusFilter))
            return BadRequest(new { error = AgentPackageReader.InvalidStatusError });

        return Ok(await reader.ListPackages(User, statusFilter, search, page, pageSize, ct));
    }

    /// <summary>The full editable tree of a package, with its content <c>version</c>.</summary>
    [HttpGet("packages/{id:int}")]
    public async Task<ActionResult<ManagePackageDto>> Get(int id, CancellationToken ct)
    {
        ManagePackageDto? package;
        try
        {
            package = await reader.GetPackage(User, id, ct);
        }
        catch (AgentApiBusyException ex)
        {
            Response.Headers.RetryAfter = "5";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = ex.Message });
        }

        return package == null ? NotFound(new { error = "Package not found." }) : Ok(package);
    }

    /// <summary>
    /// Publishes a <b>draft</b>, with or without a post to the Telegram channel (see docs/API.md, "Publishing a draft").
    /// Bound as raw JSON: <see cref="PublishPackageRequest.Parse"/> refuses what the default binding would guess.
    /// </summary>
    [HttpPost("packages/{id:int}/publish")]
    [Authorize(Policy = AgentPolicies.Write)]
    [RequestSizeLimit(ApiErrorResponses.AgentMaxBodyBytes)]
    public async Task<IActionResult> Publish(
        int id, [FromBody] JsonElement body, [FromServices] AgentPackagePublisher publisher, CancellationToken ct)
    {
        try
        {
            return Ok(await publisher.Publish(User, id, PublishPackageRequest.Parse(body), ct));
        }
        catch (AgentPackagePublishException ex)
        {
            if (ex.RetryAfterSeconds is { } seconds)
                Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            return StatusCode(ex.StatusCode, ex.Warnings == null
                ? new { error = ex.Message }
                : new { error = ex.Message, warnings = ex.Warnings });
        }
    }

    /// <summary>
    /// Deletes a <b>draft</b> permanently, with its media files, import job and change history (see docs/API.md,
    /// "Deleting a draft"); 204. Optional query <c>expectedVersion</c>: the package's <c>version</c>.
    /// </summary>
    [HttpDelete("packages/{id:int}")]
    [Authorize(Policy = AgentPolicies.Write)]
    public async Task<IActionResult> Delete(int id, [FromServices] AgentPackageDeleter deleter, CancellationToken ct)
    {
        // Read as sent: model binding turns "?expectedVersion=" into null, which would skip the check.
        var expectedVersion = Request.Query.TryGetValue("expectedVersion", out var values) ? values.ToString() : null;
        try
        {
            await deleter.DeleteDraft(User, id, expectedVersion, ct);
            return NoContent();
        }
        catch (AgentPackageDeleteException ex)
        {
            if (ex.RetryAfterSeconds is { } seconds)
                Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            return StatusCode(ex.StatusCode, new { error = ex.Message });
        }
    }

    /// <summary>Authors whose first or last name starts with <paramref name="search"/>.</summary>
    [HttpGet("authors")]
    public async Task<ActionResult<IReadOnlyList<ManageAuthorDto>>> Authors([FromQuery] string? search, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(search))
            return BadRequest(new { error = "Query parameter 'search' is required." });

        return Ok(await reader.SearchAuthors(search, ct));
    }

    /// <summary>Tags matching <paramref name="search"/>.</summary>
    [HttpGet("tags")]
    public async Task<ActionResult<IReadOnlyList<ManageTagDto>>> Tags([FromQuery] string? search, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(search))
            return BadRequest(new { error = "Query parameter 'search' is required." });

        return Ok(await reader.SearchTags(search, ct));
    }
}
