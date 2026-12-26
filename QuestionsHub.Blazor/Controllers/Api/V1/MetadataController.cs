using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Api;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;

namespace QuestionsHub.Blazor.Controllers.Api.V1;

[ApiController]
[Route("api/v1")]
[Authorize(AuthenticationSchemes = ApiKeyAuthenticationOptions.Scheme)]
[EnableCors("PublicApi")]
[EnableRateLimiting(RateLimitPolicies.IpPublicApi)]
[ClientRateLimit(RateLimitBudgets.AppGeneral)]
public class MetadataController : ControllerBase
{
    private readonly PackageListService _packageListService;
    private readonly TagService _tagService;

    public MetadataController(
        PackageListService packageListService,
        TagService tagService)
    {
        _packageListService = packageListService;
        _tagService = tagService;
    }

    /// <summary>
    /// Get editors for filter dropdowns, of the published packages open to everyone. Optionally search by name.
    /// </summary>
    [HttpGet("editors")]
    public async Task<IActionResult> GetEditors([FromQuery] string? search = null)
    {
        var editors = await _packageListService.GetEditorsForFilter(PackageAccessContext.Anonymous, search);
        return Ok(new { editors });
    }

    /// <summary>
    /// Get popular tags across the published packages open to everyone.
    /// </summary>
    [HttpGet("tags/popular")]
    public async Task<IActionResult> GetPopularTags([FromQuery] int count = 10)
    {
        count = Math.Clamp(count, 1, 50);
        var tags = await _tagService.GetPopularPublished(PackageAccessContext.Anonymous, count);
        return Ok(new { tags });
    }
}
