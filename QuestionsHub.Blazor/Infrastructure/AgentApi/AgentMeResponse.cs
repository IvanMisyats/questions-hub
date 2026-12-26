using System.Globalization;
using System.Security.Claims;
using QuestionsHub.Blazor.Controllers;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure.AgentApi;

/// <summary>The agent's identity: who the token acts as and what it may do.</summary>
public record AgentMeResponse(AgentUserDto User, AgentTokenDto Token)
{
    /// <summary>The agent principal as returned by <c>/me</c> and the MCP <c>whoami</c> tool.</summary>
    public static AgentMeResponse Of(ClaimsPrincipal agent)
    {
        var user = new AgentUserDto(
            agent.GetUserId()!,
            agent.Identity?.Name ?? "",
            agent.FindAll(ClaimTypes.Role).Select(c => c.Value).Order().ToList());

        var token = new AgentTokenDto(
            agent.GetTokenId()!.Value,
            agent.FindFirst(AgentClaims.TokenName)?.Value ?? "",
            Enum.TryParse<TokenScope>(agent.FindFirst(AgentClaims.Scope)?.Value, out var scope) ? AgentApiNames.Of(scope) : "",
            DateTime.Parse(agent.FindFirst(AgentClaims.ExpiresAt)!.Value, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind),
            agent.GetPackageAllowlist()?.Order().ToList());

        return new AgentMeResponse(user, token);
    }
}

public record AgentUserDto(string Id, string Name, IReadOnlyList<string> Roles);

/// <param name="PackageIds">Packages the token is limited to; null = every package the user can edit.</param>
public record AgentTokenDto(int Id, string Name, string Scope, DateTime ExpiresAt, IReadOnlyList<int>? PackageIds);
