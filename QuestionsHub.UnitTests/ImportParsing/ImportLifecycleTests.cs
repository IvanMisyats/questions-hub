using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.Import;
using QuestionsHub.Blazor.Infrastructure.Media;
using Xunit;

namespace QuestionsHub.UnitTests.ImportParsing;

/// <summary>What the states of an import job mean. The jobs in the database: <c>ImportLifecyclePostgresTests</c>.</summary>
public sealed class ImportLifecycleTests
{
    private static PackageImportJob Job() => new()
    {
        Id = Guid.NewGuid(), OwnerId = "owner", InputFileName = "test.qhub", InputFilePath = "absent.qhub",
        Status = ImportJobStatus.Running, Attempts = 1
    };

    [Theory]
    [InlineData(ImportJobStatus.Queued, false, 0, "queued")]
    [InlineData(ImportJobStatus.Running, true, 1, "running")]
    [InlineData(ImportJobStatus.Succeeded, true, 1, "succeeded")]
    [InlineData(ImportJobStatus.Failed, false, 1, "failed")]
    [InlineData(ImportJobStatus.Failed, true, 1, "retrying")]
    [InlineData(ImportJobStatus.Failed, true, 3, "failed")]
    [InlineData(ImportJobStatus.Cancelled, true, 1, "failed")]
    public void Status_UsesWorkerRetryEligibility(ImportJobStatus status, bool scheduled, int attempts, string expected)
    {
        var imports = new PackageImportService(null!, Options.Create(new PackageImportOptions()),
            Options.Create(new MediaUploadOptions()), NullLogger<PackageImportService>.Instance);
        var service = new AgentImportService(imports, null!, Options.Create(new PackageImportOptions()), NullLogger<AgentImportService>.Instance);
        var job = Job();
        job.Status = status;
        job.NextRetryAt = scheduled ? DateTime.UtcNow.AddHours(1) : null;
        job.Attempts = attempts;
        job.Type = PackageType.Shvager;
        service.Map(job).Status.Should().Be(expected);
        service.Map(job).RequestedGameType.Should().Be("shvager");
        service.Map(job).Warnings.Should().BeEmpty();
        new[] { job }.AsQueryable().Any(ImportJobLifecycle.Unfinished(3))
            .Should().Be(expected is "queued" or "running" or "retrying");
        ImportJobLifecycle.IsUnfinished(job, 3).Should().Be(expected is "queued" or "running" or "retrying");
        job.WarningsJson = "[\"Попередження\"]";
        service.Map(job).Warnings.Should().Equal("Попередження");
    }

    [Fact]
    public void ClaimAndFailure_ClearStaleLifecycleFields()
    {
        var job = Job();
        job.NextRetryAt = DateTime.UtcNow;
        job.FinishedAt = DateTime.UtcNow;
        job.ErrorMessage = "old";
        job.ErrorDetails = "private";
        ImportJobLifecycle.Claim(job, DateTime.UtcNow);
        job.NextRetryAt.Should().BeNull();
        job.FinishedAt.Should().BeNull();
        job.ErrorMessage.Should().BeNull();
        job.ErrorDetails.Should().BeNull();
        job.Attempts.Should().Be(2);
        job.NextRetryAt = DateTime.UtcNow;
        ImportJobLifecycle.Fail(job, "failed");
        job.NextRetryAt.Should().BeNull();
        job.FinishedAt.Should().NotBeNull();
        job.Status.Should().Be(ImportJobStatus.Failed);
    }

    [Fact]
    public void AgentUploads_HaveTenMinutes() =>
        new PackageImportOptions().AgentUploadTimeout.Should().Be(TimeSpan.FromMinutes(10), "docs/API.md says so");
}
