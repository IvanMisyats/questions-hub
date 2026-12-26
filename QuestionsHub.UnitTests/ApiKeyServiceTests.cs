using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Api;
using Xunit;

namespace QuestionsHub.UnitTests;

public class ApiKeyServiceTests
{
    [Fact]
    public void HashKey_ProducesDeterministicResult()
    {
        var key = "qh_live_abc123";
        var hash1 = ApiKeyService.HashKey(key);
        var hash2 = ApiKeyService.HashKey(key);

        hash1.Should().Be(hash2);
        hash1.Should().HaveLength(64); // SHA-256 hex
    }

    [Fact]
    public void HashKey_DifferentKeys_ProduceDifferentHashes()
    {
        var hash1 = ApiKeyService.HashKey("qh_live_key1");
        var hash2 = ApiKeyService.HashKey("qh_live_key2");

        hash1.Should().NotBe(hash2);
    }
}
