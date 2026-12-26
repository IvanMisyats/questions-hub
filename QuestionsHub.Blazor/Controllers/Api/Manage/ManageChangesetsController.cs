using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;

namespace QuestionsHub.Blazor.Controllers.Api.Manage;

/// <summary>The body of <c>POST /api/v1/manage/packages/{id}/changesets</c> (see docs/API.md, "Agent API").</summary>
public record ChangesetRequestBody(Guid? RequestId, string? ExpectedVersion, string? Summary, bool DryRun, JsonElement Operations);

/// <summary>
/// Agent write API: apply or preview a changeset on a package, and read the package's changeset
/// history. Everything outside the token's editing rights is 404.
/// </summary>
[ApiController]
[Route("api/v1/manage/packages/{packageId:int}/changesets")]
[Authorize(Policy = AgentPolicies.Read)]
[EnableRateLimiting(RateLimitPolicies.IpManage)]
[ClientRateLimit(RateLimitBudgets.AgentRead)]
public class ManageChangesetsController(PackageChangesetService changesets) : ControllerBase
{
    /// <summary>Request body limit (Kestrel); nginx allows 1 MB on the manage location.</summary>
    public const long MaxBodyBytes = Infrastructure.Api.ApiErrorResponses.AgentMaxBodyBytes;

    /// <summary>Applies the changeset atomically, or previews it with <c>dryRun: true</c>.</summary>
    [HttpPost]
    [Authorize(Policy = AgentPolicies.Write)]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> Apply(int packageId, [FromBody] ChangesetRequestBody body, CancellationToken ct) => this.Respond(async () =>
    {
        var request = new ChangesetRequest(body.RequestId, body.ExpectedVersion, body.Summary, body.DryRun, body.Operations);
        var result = await changesets.Execute(User, packageId, request, ct);
        return Ok(result.ResponseOrThrow());
    });

    /// <summary>Applied changesets of the package, newest first.</summary>
    [HttpGet]
    public async Task<ActionResult<ChangesetHistoryPage>> History(
        int packageId, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        if (!await changesets.CanEdit(User, packageId, ct))
            return NotFound(new { error = "Package not found." });

        return Ok(await changesets.GetHistory(packageId, page, pageSize, ct));
    }

    /// <summary>One applied changeset with its operations and diff.</summary>
    [HttpGet("{changesetId:int}")]
    public async Task<ActionResult<ChangesetDetailDto>> Detail(int packageId, int changesetId, CancellationToken ct)
    {
        if (!await changesets.CanEdit(User, packageId, ct))
            return NotFound(new { error = "Package not found." });

        var detail = await changesets.GetChangeset(packageId, changesetId, ct);
        return detail == null ? NotFound(new { error = "Changeset not found." }) : Ok(detail);
    }
}
