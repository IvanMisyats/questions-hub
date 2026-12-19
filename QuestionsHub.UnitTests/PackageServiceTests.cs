using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.UnitTests.TestInfrastructure;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>
/// <see cref="PackageService.DeletePackageContent"/>, the deletion shared by the editor and the agent API: rows first,
/// then the package's files — a media file another package uses stays, an external URL is never a local file — and
/// the cached package lists.
/// </summary>
public sealed class PackageServiceTests : IDisposable
{
    private readonly string _uploads = Path.Combine(Path.GetTempPath(), "qh-package-delete-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryDbContextFactory _db = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose()
    {
        _cache.Dispose();
        using (var context = _db.CreateDbContext())
            context.Database.EnsureDeleted();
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

    [Fact]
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
                new Question { Number = "2", Text = "B", Answer = "B", CommentAttachmentUrl = "/media/shared.png" },
                new Question { Number = "3", Text = "C", Answer = "C", HandoutUrl = "https://example.com/pictures/external.png" }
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
                Id = jobId, OwnerId = "user", InputFileName = "p.docx", InputFilePath = "jobs/p.docx", PackageId = packageId
            });
            await context.SaveChangesAsync();
        }

        var jobFolder = Directory.CreateDirectory(Path.Combine(_uploads, "jobs", jobId.ToString())).FullName;
        var packageFolder = Directory.CreateDirectory(Path.Combine(_uploads, "packages", packageId.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;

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

    [Fact]
    public async Task DeletePackageContent_InvalidatesTheCachedPackageLists()
    {
        var service = Service();
        int packageId;
        await using (var context = _db.CreateDbContext())
        {
            var package = new Package { Title = "Опублікований", Status = PackageStatus.Published, Tours = [] };
            context.Packages.Add(package);
            await context.SaveChangesAsync();
            packageId = package.Id;
        }
        var anonymous = new PackageAccessContext(IsAdmin: false, IsEditor: false, HasVerifiedEmail: false, UserId: null);
        (await Lists().GetAccessiblePackageIds(anonymous)).Should().Contain(packageId, "now cached for an hour");

        await using (var context = _db.CreateDbContext())
        {
            var package = await context.Packages.Include(p => p.Tours).ThenInclude(t => t.Questions).SingleAsync(p => p.Id == packageId);
            await service.DeletePackageContent(context, package);
        }

        (await Lists().GetAccessiblePackageIds(anonymous)).Should().NotContain(packageId);
    }
}
