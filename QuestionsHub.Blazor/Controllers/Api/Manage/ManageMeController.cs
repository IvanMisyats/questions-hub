using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;

namespace QuestionsHub.Blazor.Controllers.Api.Manage;

[ApiController]
[Route("api/v1/manage")]
[Authorize(Policy = AgentPolicies.Read)]
[EnableRateLimiting(RateLimitPolicies.IpManage)]
[ClientRateLimit(RateLimitBudgets.AgentRead)]
public class ManageMeController : ControllerBase
{
    /// <summary>Who the token acts as, its scope, expiry and package allowlist.</summary>
    [HttpGet("me")]
    public ActionResult<AgentMeResponse> Me() => Ok(AgentMeResponse.Of(User));
}
