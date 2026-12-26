using System.IO.Compression;
using System.Security.Claims;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.Import;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The jobs of the import queue in the database: enqueued, claimed by the worker, and left in a state that says what happened.
/// The worker takes any job that is due, so the queue is empty at the start of a test.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class ImportLifecyclePostgresTests(PostgresFixture database) : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "qh-lifecycle-" + Guid.NewGuid().ToString("N"));

    private readonly PostgresContexts _contexts = database.EmptyDatabase("owner", "other");

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private static PackageImportJob Job() => new()
    {
        Id = Guid.NewGuid(), OwnerId = "owner", InputFileName = "test.qhub", InputFilePath = "absent.qhub",
        Status = ImportJobStatus.Running, Attempts = 1
    };

    /// <summary>The services of the import, the interceptor on the context that the scope shares (the job, the package).</summary>
    private ServiceProvider Provider(params SaveChangesInterceptor[] interceptors)
    {
        var services = new ServiceCollection();
        var intercepted = _contexts.With(interceptors);
        services.AddScoped<QuestionsHubDbContext>(_ => intercepted.CreateDbContext());
        services.AddLogging();
        services.AddMemoryCache();
        services.AddSingleton<IDbContextFactory<QuestionsHubDbContext>>(_contexts);
        services.AddScoped<AuthorService>();
        services.AddScoped<TagService>();
        services.AddScoped<PackageDbImporter>();
        services.AddScoped<PackageImportService>();
        services.AddScoped<QhubExtractor>();
        services.AddScoped<DocxExtractor>();
        services.AddScoped<PackageParser>();
        services.AddHttpClient();
        services.Configure<MediaUploadOptions>(o => o.UploadsPath = _folder);
        services.Configure<PackageImportOptions>(_ => { });
        return services.BuildServiceProvider();
    }

    [SkippableFact]
    public async Task Enqueue_RemovesWrittenInput_WhenDatabaseSaveFails()
    {
        using var provider = Provider(new FailSave());
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<PackageImportService>();
        using var stream = new MemoryStream([1, 2, 3]);
        var action = () => service.Enqueue("owner", "test.qhub", stream, stream.Length);
        await action.Should().ThrowAsync<DbUpdateException>();
        Directory.GetDirectories(Path.Combine(_folder, "jobs")).Should().BeEmpty();
    }

    [SkippableTheory]
    [InlineData("../../../escaped.docx")]
    [InlineData("..\\..\\..\\escaped.docx")]
    [InlineData("/tmp/escaped.docx")]
    public async Task UploadName_WithAPath_IsStoredInsideTheJobFolder(string name)
    {
        using var provider = Provider();
        using var scope = provider.CreateScope();
        using var content = new MemoryStream([1, 2, 3]);

        var job = await scope.ServiceProvider.GetRequiredService<PackageImportService>().Enqueue("owner", name, content, content.Length);

        job.InputFileName.Should().Be("escaped.docx");
        job.InputFilePath.Should().Be(Path.Combine("jobs", job.Id.ToString(), "input", "escaped.docx"));
        File.Exists(Path.Combine(_folder, job.InputFilePath)).Should().BeTrue();
        Directory.GetFiles(_folder, "escaped.docx", SearchOption.AllDirectories).Should().ContainSingle();
    }

    [SkippableFact]
    public async Task Cancellation_IsPersistedWithIndependentToken_AndRethrown()
    {
        using var cancellation = new CancellationTokenSource();
        var interceptor = new CancelProgress(cancellation);
        using var provider = Provider(interceptor);
        var job = Job();
        using (var seed = provider.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Add(job);
            await db.SaveChangesAsync();
        }
        using var scope = provider.CreateScope();
        var action = () => scope.ServiceProvider.GetRequiredService<PackageImportService>().Process(job.Id, cancellation.Token);
        await action.Should().ThrowAsync<OperationCanceledException>();
        using var check = provider.CreateScope();
        var saved = await check.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().PackageImportJobs.SingleAsync();
        saved.Status.Should().Be(ImportJobStatus.Failed);
        saved.ErrorMessage.Should().Be("Обробку було скасовано");
        saved.FinishedAt.Should().NotBeNull();
        saved.NextRetryAt.Should().BeNull();
    }

    [SkippableFact]
    public async Task StaleRecovery_ClearsRetrySchedule()
    {
        using var provider = Provider();
        var job = Job();
        job.NextRetryAt = DateTime.UtcNow.AddMinutes(1);
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Add(job);
            await db.SaveChangesAsync();
        }
        var recovery = new StaleJobRecoveryService(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<StaleJobRecoveryService>.Instance);
        await recovery.StartAsync(default);
        using var check = provider.CreateScope();
        var saved = await check.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().PackageImportJobs.SingleAsync();
        saved.NextRetryAt.Should().BeNull();
        saved.Status.Should().Be(ImportJobStatus.Failed);
        saved.FinishedAt.Should().NotBeNull();
    }

    [SkippableFact]
    public async Task RecentAndActiveJobs_AreOwnerScoped_AndUiKeepsPollingRetries()
    {
        using var provider = Provider();
        var jobs = Enumerable.Range(0, 24).Select(i =>
        {
            var job = Job();
            job.Status = ImportJobStatus.Succeeded;
            job.CreatedAt = DateTime.UtcNow.AddMinutes(-i);
            return job;
        }).ToArray();
        var retry = Job();
        retry.Status = ImportJobStatus.Failed;
        retry.NextRetryAt = DateTime.UtcNow.AddHours(1);
        var foreign = Job();
        foreign.OwnerId = "other";
        foreign.CreatedAt = DateTime.UtcNow.AddDays(1);
        using (var seed = provider.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.AddRange(jobs);
            db.AddRange(retry, foreign);
            await db.SaveChangesAsync();
        }
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<PackageImportService>();
        (await service.GetRecentJobsForUser("owner")).Select(j => j.Id).Should().Equal(jobs.Take(20).Select(j => j.Id));
        (await service.GetActiveJobsForUser("owner")).Select(j => j.Id).Should().Equal(retry.Id);
        (await service.GetActiveJobs()).Select(j => j.Id).Should().BeEquivalentTo([retry.Id, foreign.Id]);
        service.IsRetryPending(retry).Should().BeTrue();
        service.IsUnfinished(retry).Should().BeTrue();
        service.IsUnfinished(jobs[0]).Should().BeFalse();

        var agentService = new AgentImportService(service, null!, Options.Create(new PackageImportOptions()), NullLogger<AgentImportService>.Instance);
        var agent = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner"), new Claim(ClaimTypes.Role, "Admin")]));
        (await agentService.List(agent)).Imports.Select(j => j.JobId).Should().Equal(jobs.Take(20).Select(j => j.Id));
        ((ClaimsIdentity)agent.Identity!).AddClaim(new Claim(AgentClaims.Packages, "1"));
        var action = () => agentService.List(agent);
        (await action.Should().ThrowAsync<AgentApiException>()).Which.StatusCode.Should().Be(403);
    }

    [SkippableFact]
    public async Task Worker_ClaimsDueRetry_ClearsDates_AndPersistsTimeout()
    {
        using var provider = Provider(new WaitForTimeout());
        var job = Job();
        job.Status = ImportJobStatus.Failed;
        job.NextRetryAt = DateTime.UtcNow.AddMinutes(-1);
        job.FinishedAt = DateTime.UtcNow.AddMinutes(-2);
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Add(job);
            await db.SaveChangesAsync();
        }
        using var worker = new PackageImportBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PackageImportOptions { JobTimeoutMinutes = 0 }), NullLogger<PackageImportBackgroundService>.Instance);
        var claimed = (await worker.TryDequeueJob(default))!;
        claimed.Id.Should().Be(job.Id);
        claimed.NextRetryAt.Should().BeNull();
        claimed.FinishedAt.Should().BeNull();
        claimed.Attempts.Should().Be(2);
        await worker.ProcessJobWithTimeout(claimed, default);
        using var check = provider.CreateScope();
        var saved = await check.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().PackageImportJobs.SingleAsync();
        saved.Status.Should().Be(ImportJobStatus.Failed);
        saved.ErrorMessage.Should().StartWith("Перевищено час очікування");
        saved.NextRetryAt.Should().BeNull();
        saved.FinishedAt.Should().NotBeNull();
    }

    [SkippableFact]
    public async Task Worker_UnrelatedCancellation_IsAnUnexpectedError_NotATimeout()
    {
        // An OperationCanceledException the job's token did not cause (e.g. an HttpClient timeout deep in the
        // pipeline) is an ordinary failure: neither "timed out" nor "cancelled".
        using var provider = Provider(new ThrowCancellation());
        var job = Job();
        job.Status = ImportJobStatus.Queued;
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Add(job);
            await db.SaveChangesAsync();
        }
        using var worker = new PackageImportBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PackageImportOptions()), NullLogger<PackageImportBackgroundService>.Instance);

        await worker.ProcessJobWithTimeout((await worker.TryDequeueJob(default))!, default);

        using var check = provider.CreateScope();
        var saved = await check.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().PackageImportJobs.SingleAsync();
        saved.Status.Should().Be(ImportJobStatus.Failed);
        saved.ErrorMessage.Should().Be("Неочікувана помилка при обробці");
    }

    [SkippableFact]
    public async Task Worker_MarkJobFailed_KeepsAScheduledRetry()
    {
        using var provider = Provider();
        var job = Job();
        job.Status = ImportJobStatus.Failed;
        job.NextRetryAt = DateTime.UtcNow.AddMinutes(2);
        job.ErrorMessage = "retriable";
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Add(job);
            await db.SaveChangesAsync();
        }
        using var worker = new PackageImportBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PackageImportOptions()), NullLogger<PackageImportBackgroundService>.Instance);

        await worker.MarkJobFailed(job.Id, "Перевищено час очікування обробки");

        using var check = provider.CreateScope();
        var saved = await check.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().PackageImportJobs.SingleAsync();
        saved.NextRetryAt.Should().NotBeNull();
        saved.ErrorMessage.Should().Be("retriable");
    }

    [SkippableFact]
    public async Task AgentUpload_TooSlow_Is408_AndFreesItsSlot()
    {
        using var provider = Provider();
        using var scope = provider.CreateScope();
        var imports = scope.ServiceProvider.GetRequiredService<PackageImportService>();
        using var limiter = new ClientRateLimiter(Options.Create(new RateLimitSettings()));
        var options = Options.Create(new PackageImportOptions { MaxActiveImportsPerUser = 1, AgentUploadTimeout = TimeSpan.FromMilliseconds(50) });
        var service = new AgentImportService(imports, new AgentWriteGuard(limiter), options, NullLogger<AgentImportService>.Instance);
        var agent = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "slow-" + Guid.NewGuid().ToString("N")),
            new Claim(AgentClaims.Scope, nameof(TokenScope.ReadWrite))]));

        var slow = () => service.Enqueue(agent, async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        (await slow.Should().ThrowAsync<AgentApiException>().WithMessage("The upload took too long.")).Which.StatusCode.Should().Be(408);

        // The slot of the timed-out upload is free again: the next one is admitted (and read).
        var read = false;
        var next = () => service.Enqueue(agent, _ =>
        {
            read = true;
            throw new AgentApiException(400, "stop here");
        });
        (await next.Should().ThrowAsync<AgentApiException>()).Which.StatusCode.Should().Be(400);
        read.Should().BeTrue();
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnqueueAndProcess_BothFormats_CreateOwnedDraft(bool docx)
    {
        using var provider = Provider();
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<PackageImportService>();
        using var input = new MemoryStream();
        if (docx)
        {
            using var document = WordprocessingDocument.Create(input, WordprocessingDocumentType.Document, true);
            var main = document.AddMainDocumentPart();
            string[] paragraphs = ["Пакет API", "Тур 1", "Питання 1. Запитання?", "Відповідь: Відповідь."];
            main.Document = new Document(new Body(paragraphs.Select(text => new Paragraph(new Run(new Text(text))))));
            main.Document.Save();
        }
        else
        {
            using var archive = new ZipArchive(input, ZipArchiveMode.Create, true);
            using var writer = new StreamWriter(archive.CreateEntry("package.json").Open());
            writer.Write("""{"formatVersion":"1.2","gameType":"www","title":"Імпорт API","tours":[{"number":"1","questions":[{"number":"1","text":"Запитання","answer":"Відповідь"}]}]}""");
        }
        input.Position = 0;
        var job = await service.Enqueue("owner", docx ? "package.docx" : "package.qhub", input, input.Length);
        using var worker = new PackageImportBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PackageImportOptions()), NullLogger<PackageImportBackgroundService>.Instance);
        var claimed = (await worker.TryDequeueJob(default))!;
        claimed.Id.Should().Be(job.Id);
        await worker.ProcessJobWithTimeout(claimed, default);
        using var check = provider.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var saved = await db.PackageImportJobs.SingleAsync();
        saved.Status.Should().Be(ImportJobStatus.Succeeded, saved.ErrorDetails);
        saved.NextRetryAt.Should().BeNull();
        saved.FinishedAt.Should().NotBeNull();
        var package = await db.Packages.SingleAsync();
        saved.PackageId.Should().Be(package.Id);
        package.OwnerId.Should().Be("owner");
        package.Status.Should().Be(PackageStatus.Draft);
        package.TotalQuestions.Should().Be(1);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongErrors_AreBounded_AndKeepFullDetails(bool retry)
    {
        var message = new string('Ж', 5000);
        using var provider = Provider(new ThrowLongError(message, retry));
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var job = Job();
        db.Add(job);
        await db.SaveChangesAsync();

        await scope.ServiceProvider.GetRequiredService<PackageImportService>().Process(job.Id, default);

        using var check = provider.CreateScope();
        var saved = await check.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().PackageImportJobs.SingleAsync();
        saved.Status.Should().Be(ImportJobStatus.Failed);
        saved.ErrorMessage.Should().HaveLength(1000).And.EndWith("…");
        saved.ErrorDetails.Should().Contain(message);
        saved.NextRetryAt.HasValue.Should().Be(retry);
    }

    [SkippableFact]
    public async Task Worker_LongError_IsPersisted_WithinModelLimit()
    {
        using var provider = Provider();
        var job = Job();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Add(job);
            await db.SaveChangesAsync();
        }
        using var worker = new PackageImportBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PackageImportOptions()), NullLogger<PackageImportBackgroundService>.Instance);
        var message = new string('E', 3000);
        await worker.MarkJobFailed(job.Id, message);
        using var check = provider.CreateScope();
        var dbCheck = check.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var saved = await dbCheck.PackageImportJobs.SingleAsync();
        var max = dbCheck.Model.FindEntityType(typeof(PackageImportJob))!.FindProperty(nameof(PackageImportJob.ErrorMessage))!.GetMaxLength();
        saved.ErrorMessage!.Length.Should().Be(max);
        saved.ErrorDetails.Should().Be(message);
        saved.Status.Should().Be(ImportJobStatus.Failed);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleAndWorkerRecovery_LinkedJob_IsSucceeded(bool workerRecovery)
    {
        using var provider = Provider();
        var job = Job();
        var package = new Package { Title = "Імпортований" };
        job.Package = package;
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Add(job);
            await db.SaveChangesAsync();
        }
        if (workerRecovery)
        {
            using var worker = new PackageImportBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new PackageImportOptions()), NullLogger<PackageImportBackgroundService>.Instance);
            await worker.MarkJobFailed(job.Id, "timeout");
        }
        else
            await new StaleJobRecoveryService(provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<StaleJobRecoveryService>.Instance).StartAsync(default);

        using var check = provider.CreateScope();
        var saved = await check.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().PackageImportJobs.SingleAsync();
        saved.Status.Should().Be(ImportJobStatus.Succeeded);
        saved.PackageId.Should().Be(package.Id);
        saved.ErrorMessage.Should().BeNull();
        saved.Progress.Should().Be(100);
    }

    [SkippableTheory]
    [InlineData("cancel")]
    [InlineData("save")]
    [InlineData("copy")]
    public async Task PostCommitInterruption_KeepsSucceededJob_WarningsAndPackage(string failure)
    {
        using var cancellation = new CancellationTokenSource();
        var interceptor = new InterruptFinalization(cancellation, failure);
        using var provider = Provider(interceptor);
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<PackageImportService>();
        using var input = new MemoryStream();
        using (var zip = new ZipArchive(input, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(zip.CreateEntry("package.json").Open()))
            writer.Write("""{"formatVersion":"1.2","title":"Package","tours":[{"number":"1","questions":[{"number":"1","text":"Q"}]}]}""");
        input.Position = 0;
        var job = await service.Enqueue("owner", "package.qhub", input, input.Length);
        // Make the optional original-copy destination unusable.
        if (failure == "copy") await File.WriteAllTextAsync(Path.Combine(_folder, "packages"), "occupied");

        await service.Process(job.Id, cancellation.Token);
        using var check = provider.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var saved = await db.PackageImportJobs.SingleAsync();
        saved.PackageId.Should().Be((await db.Packages.SingleAsync()).Id);
        saved.Status.Should().Be(ImportJobStatus.Succeeded);
        JsonSerializer.Deserialize<string[]>(saved.WarningsJson!)!.Should().Contain(w => w.Contains("відповідь відсутня"));
        saved.ErrorMessage.Should().BeNull();
        saved.NextRetryAt.Should().BeNull();
        interceptor.LinkSavedWithoutCancellation.Should().BeTrue();
        // Replaying a linked job must not create a duplicate package.
        await service.Process(job.Id, default);
        (await db.Packages.CountAsync()).Should().Be(1);
    }

    private sealed class WaitForTimeout : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<PackageImportJob>()
                .Any(e => e.Entity.Status == ImportJobStatus.Running && e.Entity.CurrentStep == "Extracting"))
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return result;
        }
    }

    /// <summary>Throws an OperationCanceledException of its own once, when the job reaches "Extracting".</summary>
    private sealed class ThrowCancellation : SaveChangesInterceptor
    {
        private bool _thrown;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_thrown && eventData.Context!.ChangeTracker.Entries<PackageImportJob>().Any(e => e.Entity.CurrentStep == "Extracting"))
            {
                _thrown = true;
                throw new OperationCanceledException("not the job's token");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) => throw new DbUpdateException("injected failure");
    }

    private sealed class CancelProgress(CancellationTokenSource source) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!source.IsCancellationRequested && eventData.Context!.ChangeTracker.Entries<PackageImportJob>()
                .Any(e => e.Entity.CurrentStep == "Extracting"))
            {
                source.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ThrowLongError(string message, bool retry) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<PackageImportJob>().Any(e => e.Entity.CurrentStep == "Extracting" && e.Entity.Status == ImportJobStatus.Running))
            {
                if (retry) throw new LLMException(message);
                throw new ExtractionException(message);
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class InterruptFinalization(CancellationTokenSource source, string failure) : SaveChangesInterceptor
    {
        private int _linkedSaves;
        public bool LinkSavedWithoutCancellation { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<PackageImportJob>().Any(e => e.Entity.PackageId.HasValue))
            {
                _linkedSaves++;
                if (_linkedSaves == 1)
                {
                    LinkSavedWithoutCancellation = !cancellationToken.CanBeCanceled;
                    if (failure == "cancel") source.Cancel();
                }
                if (_linkedSaves == 2 && failure == "save") throw new DbUpdateException("post-commit failure");
            }
            return ValueTask.FromResult(result);
        }
    }
}
