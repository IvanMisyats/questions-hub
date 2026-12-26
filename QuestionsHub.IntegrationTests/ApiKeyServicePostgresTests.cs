using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using QuestionsHub.Blazor.Infrastructure.Api;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>ApiKeyService: the keys of the public API, from creating one to revoking it.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class ApiKeyServicePostgresTests : IDisposable
{
    private readonly MemoryCache _cache;
    private readonly ApiKeyService _service;

    public ApiKeyServicePostgresTests(PostgresFixture database)
    {
        _cache = new MemoryCache(new MemoryCacheOptions());
        _service = new ApiKeyService(database.EmptyDatabase(), _cache);
    }

    public void Dispose()
    {
        _cache.Dispose();
    }

    [SkippableFact]
    public async Task Create_ReturnsClientAndRawKey()
    {
        var (client, rawKey) = await _service.Create("Test Client", "dev@example.com");

        client.Name.Should().Be("Test Client");
        client.ContactEmail.Should().Be("dev@example.com");
        client.IsActive.Should().BeTrue();
        client.KeyHash.Should().HaveLength(64);

        rawKey.Should().StartWith("qh_live_");
        rawKey.Should().HaveLength(40); // "qh_live_" (8) + 32 hex chars
        client.KeyPrefix.Should().Be(rawKey[..16]);
    }

    [SkippableFact]
    public async Task Validate_ValidKey_ReturnsClient()
    {
        var (_, rawKey) = await _service.Create("Valid Client");

        var result = await _service.Validate(rawKey);

        result.Should().NotBeNull();
        result!.Name.Should().Be("Valid Client");
    }

    [SkippableFact]
    public async Task Validate_InvalidKey_ReturnsNull()
    {
        await _service.Create("Some Client");

        var result = await _service.Validate("qh_live_invalid_key_12345678901");

        result.Should().BeNull();
    }

    [SkippableFact]
    public async Task Validate_RevokedKey_ReturnsNull()
    {
        var (client, rawKey) = await _service.Create("Revoked Client");
        await _service.Revoke(client.Id);

        var result = await _service.Validate(rawKey);

        result.Should().BeNull();
    }

    [SkippableFact]
    public async Task Revoke_ExistingClient_ReturnsTrue()
    {
        var (client, _) = await _service.Create("To Revoke");

        var result = await _service.Revoke(client.Id);

        result.Should().BeTrue();
    }

    [SkippableFact]
    public async Task Revoke_NonExistentClient_ReturnsFalse()
    {
        var result = await _service.Revoke(9999);

        result.Should().BeFalse();
    }

    [SkippableFact]
    public async Task UpdateLastUsed_WritesTheTimeOfThatClientOnly()
    {
        var (used, _) = await _service.Create("Used");
        await _service.Create("Not used");

        await _service.UpdateLastUsed(used.Id);

        var clients = (await _service.GetAll()).ToDictionary(c => c.Name, c => c.LastUsedAt);
        clients["Used"].Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1), "a failure of this write is swallowed");
        clients["Not used"].Should().BeNull();
    }

    [SkippableFact]
    public async Task GetAll_ReturnsAllClients()
    {
        await _service.Create("Client A");
        await _service.Create("Client B");

        var all = await _service.GetAll();

        all.Should().HaveCount(2);
    }
}
