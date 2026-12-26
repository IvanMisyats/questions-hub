using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// <see cref="PackageService.DeletePackageContent"/>, the deletion shared by the editor and the agent API: rows first,
/// then the package's files — a media file another package uses stays, an external URL is never a local file — and
/// the cached package lists.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PackageServicePostgresTests(PostgresFixture database) : IDisposable
{
    private readonly string _uploads = Path.Combine(Path.GetTempPath(), "qh-package-delete-" + Guid.NewGuid().ToString("N"));
    private readonly PostgresContexts _db = database.EmptyDatabase("owner");
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose()
    {
        _cache.Dispose();
        if (Directory.Exists(_uploads))
            Directory.Delete(_uploads, recursive: true);
    }

    private PackageListService Lists() => new(_db, _cache);

    private PackageService Service()
    {
        var options = Options.Create(new MediaUploadOptions { UploadsPath = _uploads });
        var media = new MediaService(options, _db, NullLogger<MediaService>.Instance);
        // The core does not authorize; only DeletePackage (the editor's entry point) uses the access control.
        return new PackageService(_db, options, media, Lists(), NullLogger<PackageService>.Instance, accessControl: null!);
    }

    private string Handout(string name)
    {
        var path = Path.Combine(_uploads, "handouts", name);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    [SkippableFact]
    public async Task DeletePackageContent_DeletesThePackageAndItsOwnFiles_AndKeepsAFileAnotherPackageUses()
    {
        var service = Service();
        var own = Handout("own.png");
        var shared = Handout("shared.png");
        var namesake = Handout("external.png");

        var jobId = Guid.NewGuid();
        int packageId, otherId;
        await using (var context = _db.CreateDbContext())
        {
            var package = new Package { Title = "Видалити", Tours = [new Tour { Number = "1", Questions =
            [
                new Question { Number = "1", Text = "A", Answer = "A", HandoutUrl = "/media/own.png", CommentAttachmentUrl = "/media/own.png" },
                new Question { Number = "2", OrderIndex = 1, Text = "B", Answer = "B", CommentAttachmentUrl = "/media/shared.png" },
                new Question { Number = "3", OrderIndex = 2, Text = "C", Answer = "C", HandoutUrl = "https://example.com/pictures/external.png" }
            ] }] };
            var other = new Package { Title = "Інший", Tours = [new Tour { Number = "1", Questions =
            [
                new Question { Number = "1", Text = "D", Answer = "D", HandoutUrl = "/media/shared.png" }
            ] }] };
            context.Packages.AddRange(package, other);
            await context.SaveChangesAsync();
            packageId = package.Id;
            otherId = other.Id;
            context.PackageImportJobs.Add(new PackageImportJob
            {
                Id = jobId, OwnerId = "owner", InputFileName = "p.docx", InputFilePath = "jobs/p.docx", PackageId = packageId
            });
            await context.SaveChangesAsync();
        }

        var jobFolder = Directory.CreateDirectory(Path.Combine(_uploads, "jobs", jobId.ToString())).FullName;
        var packageFolder = Directory.CreateDirectory(Path.Combine(_uploads, "packages", packageId.ToString(CultureInfo.InvariantCulture))).FullName;

        int deleted;
        await using (var context = _db.CreateDbContext())
        {
            var package = await context.Packages.Include(p => p.Tours).ThenInclude(t => t.Questions).SingleAsync(p => p.Id == packageId);
            deleted = await service.DeletePackageContent(context, package);
        }

        deleted.Should().Be(1);
        File.Exists(own).Should().BeFalse();
        File.Exists(shared).Should().BeTrue("a question of another package uses it");
        File.Exists(namesake).Should().BeTrue("an external URL is not a local media file");
        Directory.Exists(jobFolder).Should().BeFalse();
        Directory.Exists(packageFolder).Should().BeFalse();

        await using (var context = _db.CreateDbContext())
        {
            (await context.Packages.AnyAsync(p => p.Id == packageId)).Should().BeFalse();
            (await context.Questions.CountAsync()).Should().Be(1);
            (await context.PackageImportJobs.AnyAsync()).Should().BeFalse();
            (await context.Questions.SingleAsync()).HandoutUrl.Should().Be("/media/shared.png");
            (await context.Packages.AnyAsync(p => p.Id == otherId)).Should().BeTrue();
        }
    }

    [SkippableFact]
    public async Task DeletePackageContent_InvalidatesTheEditorsAndTagsOfTheFilters()
    {
        var service = Service();
        var tags = new TagService(_db, _cache);
        int packageId;
        await using (var context = _db.CreateDbContext())
        {
            var package = new Package
            {
                Title = "Опублікований", Status = PackageStatus.Published, Tours = [],
                PackageEditors = [new Author { FirstName = "Олена", LastName = "Редакторка" }], Tags = [new Tag { Name = "тег" }]
            };
            context.Packages.Add(package);
            await context.SaveChangesAsync();
            packageId = package.Id;
        }
        (await Lists().GetEditorsForFilter(PackageAccessContext.Anonymous)).Should().ContainSingle("now cached for an hour");
        (await tags.GetPopularPublished(PackageAccessContext.Anonymous)).Should().ContainSingle("now cached for an hour");

        await using (var context = _db.CreateDbContext())
        {
            var package = await context.Packages.Include(p => p.Tours).ThenInclude(t => t.Questions).SingleAsync(p => p.Id == packageId);
            await service.DeletePackageContent(context, package);
        }

        (await Lists().GetEditorsForFilter(PackageAccessContext.Anonymous)).Should().BeEmpty();
        (await tags.GetPopularPublished(PackageAccessContext.Anonymous)).Should().BeEmpty();
    }
}
