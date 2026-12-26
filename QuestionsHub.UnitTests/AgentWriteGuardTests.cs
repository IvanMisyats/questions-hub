using System.Security.Claims;
using FluentAssertions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>The scope and the budgets that stand before every change through the agent API.</summary>
public sealed class AgentWriteGuardTests : IDisposable
{
    private readonly ClientRateLimiter _limiter =
        new(Options.Create(new RateLimitSettings { AgentWritePerMinute = 2, AgentImportPerHour = 1 }));

    private AgentWriteGuard Guard => new(_limiter);

    public void Dispose() => _limiter.Dispose();

    private static ClaimsPrincipal Agent(string? scope = "ReadWrite", int? tokenId = 7, string userId = "user")
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId), new(ClaimTypes.Role, "Admin") };
        if (scope != null)
            claims.Add(new(AgentClaims.Scope, scope));
        if (tokenId is { } id)
            claims.Add(new(AgentClaims.TokenId, $"{id}"));
        return new(new ClaimsIdentity(claims, "test"));
    }

    [Theory]
    [InlineData("Read")]
    [InlineData("readWrite")]
    [InlineData("")]
    [InlineData(null)]
    public void AnyScopeButReadWrite_Is403(string? scope)
    {
        var refusal = FluentActions.Invoking(() => AgentWriteGuard.RequireWriteScope(Agent(scope)))
            .Should().Throw<AgentApiException>().WithMessage("The token's scope does not allow changes (read-only token).").Which;

        refusal.StatusCode.Should().Be(403);
        refusal.RetryAfterSeconds.Should().BeNull();
    }

    [Fact]
    public void ReadWriteScope_Passes() => AgentWriteGuard.RequireWriteScope(Agent());

    [Fact]
    public void WriteBudget_IsTheTokens_WhateverItIsSpentOn()
    {
        Guard.ChargeWrite(Agent());
        Guard.TryChargeWrite(Agent()).Should().BeTrue();

        Guard.TryChargeWrite(Agent()).Should().BeFalse();
        var refusal = Guard.Invoking(g => g.ChargeWrite(Agent(), "Results"))
            .Should().Throw<AgentApiException>().WithMessage("Results rate limit exceeded. Please retry later.").Which;
        (refusal.StatusCode, refusal.RetryAfterSeconds).Should().Be((429, 60));

        Guard.ChargeWrite(Agent(tokenId: 8)); // Another token of the same user has its own
    }

    [Fact]
    public void WriteBudget_NeedsAToken() =>
        Guard.Invoking(g => g.ChargeWrite(Agent(tokenId: null))).Should().Throw<InvalidOperationException>();

    [Fact]
    public void ImportBudget_IsTheUsers_WhicheverTokenSpendsIt()
    {
        Guard.ChargeImport(Agent());

        var refusal = Guard.Invoking(g => g.ChargeImport(Agent(tokenId: 8)))
            .Should().Throw<AgentApiException>().WithMessage("Import rate limit exceeded. Please retry later.").Which;
        (refusal.StatusCode, refusal.RetryAfterSeconds).Should().Be((429, 3600));

        Guard.ChargeImport(Agent(userId: "another"));
        Guard.ChargeWrite(Agent()); // The two budgets are apart
    }
}
