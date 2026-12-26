using System.Globalization;
using System.Security.Claims;
using QuestionsHub.Blazor.Controllers;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;

namespace QuestionsHub.Blazor.Infrastructure.AgentApi;

/// <summary>
/// What a token must have to change something: the readWrite scope (403) and a permit of its budget (429). Each service calls
/// these where its own order of checks wants them, because which refusal wins and what costs a permit are part of the contract.
/// </summary>
public sealed class AgentWriteGuard(ClientRateLimiter rateLimiter)
{
    /// <summary>The <c>Retry-After</c> hint when the write budget is used up.</summary>
    public static readonly int WriteRetryAfterSeconds = RetryAfterSeconds(RateLimitBudgets.AgentWrite);

    /// <exception cref="AgentApiException">403: the token is read-only.</exception>
    public static void RequireWriteScope(ClaimsPrincipal agent)
    {
        if (agent.FindFirst(AgentClaims.Scope)?.Value != nameof(TokenScope.ReadWrite))
            throw new AgentApiException(403, "The token's scope does not allow changes (read-only token).");
    }

    /// <summary>Takes one permit of the token's write budget, which all kinds of changes share.</summary>
    /// <param name="what">How the refusal names the budget.</param>
    /// <exception cref="AgentApiException">429: the budget is used up.</exception>
    public void ChargeWrite(ClaimsPrincipal agent, string what = "Write")
    {
        if (!TryChargeWrite(agent))
            throw Exceeded(what, WriteRetryAfterSeconds);
    }

    /// <summary><see cref="ChargeWrite"/> for a caller that reports the refusal itself.</summary>
    public bool TryChargeWrite(ClaimsPrincipal agent) =>
        TryCharge(RateLimitBudgets.AgentWrite, agent.RequireTokenId().ToString(CultureInfo.InvariantCulture));

    /// <summary>Takes one permit of the user's hourly import budget, which all of the user's tokens share.</summary>
    /// <exception cref="AgentApiException">429: the budget is used up.</exception>
    public void ChargeImport(ClaimsPrincipal agent)
    {
        if (!TryCharge(RateLimitBudgets.AgentImport, agent.GetUserId()!))
            throw Exceeded("Import", RetryAfterSeconds(RateLimitBudgets.AgentImport));
    }

    private bool TryCharge(string budget, string principalId)
    {
        using var lease = rateLimiter.Acquire(budget, principalId);
        return lease.IsAcquired;
    }

    private static AgentApiException Exceeded(string what, int retryAfterSeconds) =>
        new(429, $"{what} rate limit exceeded. Please retry later.", retryAfterSeconds);

    private static int RetryAfterSeconds(string budget) => (int)RateLimitBudgets.WindowFor(budget).TotalSeconds;
}
