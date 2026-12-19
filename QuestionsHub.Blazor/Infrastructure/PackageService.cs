using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Auth;
using QuestionsHub.Blazor.Infrastructure.Media;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// Service for package operations including deletion with artifact cleanup.
/// </summary>
public class PackageService
{
    private const string MediaUrlPrefix = "/media/";

    private readonly IDbContextFactory<QuestionsHubDbContext> _dbContextFactory;
    private readonly MediaUploadOptions _mediaOptions;
    private readonly MediaService _mediaService;
    private readonly PackageListService _packageListService;
    private readonly ILogger<PackageService> _logger;
    private readonly AccessControlService _accessControl;

    public PackageService(
        IDbContextFactory<QuestionsHubDbContext> dbContextFactory,
        IOptions<MediaUploadOptions> mediaOptions,
        MediaService mediaService,
        PackageListService packageListService,
        ILogger<PackageService> logger,
        AccessControlService accessControl)
    {
        _dbContextFactory = dbContextFactory;
        _mediaOptions = mediaOptions.Value;
        _mediaService = mediaService;
        _packageListService = packageListService;
        _logger = logger;
        _accessControl = accessControl;
    }

    /// <summary>
    /// Deletes a package and all its associated artifacts (images, files, import job) if the current
    /// (signed-in) user may delete it.
    /// </summary>
    /// <param name="packageId">The ID of the package to delete.</param>
    /// <returns>Result indicating success or failure with details.</returns>
    public async Task<DeleteResult> DeletePackage(int packageId)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        var package = await context.Packages
            .Include(p => p.Tours)
                .ThenInclude(t => t.Questions)
            .FirstOrDefaultAsync(p => p.Id == packageId);

        if (package == null)
        {
            return new DeleteResult(false, "Пакет не знайдено.");
        }

        // Check authorization using AccessControlService
        if (!await _accessControl.CanDeletePackage(package))
        {
            return new DeleteResult(false, "Ви не маєте прав на видалення цього пакету.");
        }

        var deletedAssets = await DeletePackageContent(context, package);
        return new DeleteResult(true, null, deletedAssets);
    }

    /// <summary>
    /// Deletes a package <b>without any authorization check</b> — the editor's path (<see cref="DeletePackage"/>):
    /// <see cref="StagePackageDeletion"/>, save, <see cref="CompletePackageDeletion"/>. <paramref name="package"/>
    /// must be tracked by <paramref name="context"/> with its tours and their questions loaded.
    /// </summary>
    /// <returns>The number of media files deleted.</returns>
    public async Task<int> DeletePackageContent(QuestionsHubDbContext context, Package package)
    {
        var deletion = await StagePackageDeletion(context, package);
        await context.SaveChangesAsync(CancellationToken.None);
        return await CompletePackageDeletion(deletion);
    }

    /// <summary>
    /// Marks a package and its import jobs deleted in <paramref name="context"/> <b>without saving and without any
    /// authorization check</b>: the caller decides who may delete what, saves (inside its own transaction if it has
    /// one), and after the commit calls <see cref="CompletePackageDeletion"/> with the result.
    /// <paramref name="package"/> must be tracked by <paramref name="context"/> with its tours and their questions
    /// loaded (their media URLs are collected from them). Saving deletes the row with its tours, questions and import
    /// jobs; the database cascades the rest (blocks, changesets, results sources with their team results, question
    /// statistics, favorites, training answers).
    /// </summary>
    public async Task<PackageDeletion> StagePackageDeletion(QuestionsHubDbContext context, Package package, CancellationToken ct = default)
    {
        var mediaUrls = package.Tours
            .SelectMany(t => t.Questions)
            .SelectMany(q => new[] { q.HandoutUrl, q.CommentAttachmentUrl })
            .OfType<string>()
            .Where(url => url.StartsWith(MediaUrlPrefix, StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();

        var importJobs = await context.PackageImportJobs.Where(j => j.PackageId == package.Id).ToListAsync(ct);
        context.PackageImportJobs.RemoveRange(importJobs);
        context.Packages.Remove(package);
        return new PackageDeletion(package.Id, mediaUrls, importJobs.Select(j => j.Id).ToList());
    }

    /// <summary>
    /// After a staged deletion was committed: removes the package's upload folder, its import jobs' working folders and
    /// each of its media files (<c>/media/&lt;name&gt;</c>) that no question uses any more — so a file another package
    /// shares stays, and an external URL kept from an import is never touched — and invalidates the cached package
    /// lists. Not cancellable, and file problems are logged, never thrown: the package is already gone.
    /// </summary>
    /// <returns>The number of media files deleted.</returns>
    public async Task<int> CompletePackageDeletion(PackageDeletion deletion)
    {
        var packageId = deletion.PackageId;
        _logger.LogInformation(
            "Package {PackageId} deleted from the database; cleaning up {MediaCount} media files",
            packageId, deletion.MediaUrls.Count);

        _packageListService.InvalidateCache();
        DeleteFolder(Path.Combine(_mediaOptions.UploadsPath, _mediaOptions.PackagesFolder, packageId.ToString(CultureInfo.InvariantCulture)));
        foreach (var jobId in deletion.ImportJobIds)
            DeleteJobFolder(jobId);

        // The package's questions are gone, so a reference that remains is another package's.
        var deletedAssets = 0;
        foreach (var url in deletion.MediaUrls)
        {
            try
            {
                if (await _mediaService.DeleteIfUnreferenced(url, CancellationToken.None))
                    deletedAssets++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete media {Url} of deleted package {PackageId}", url, packageId);
            }
        }

        _logger.LogInformation(
            "Package {PackageId} deleted. Removed {DeletedAssets} assets.",
            packageId, deletedAssets);

        return deletedAssets;
    }

    /// <summary>
    /// Deletes an import job and its associated files.
    /// Only allows deletion of failed, cancelled, or orphaned jobs.
    /// </summary>
    /// <param name="jobId">The ID of the job to delete.</param>
    /// <param name="requestingUserId">The ID of the user requesting deletion.</param>
    /// <param name="isAdmin">Whether the requesting user is an admin.</param>
    public async Task<DeleteResult> DeleteImportJob(Guid jobId, string requestingUserId, bool isAdmin)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        var job = await context.PackageImportJobs
            .FirstOrDefaultAsync(j => j.Id == jobId);

        if (job == null)
        {
            return new DeleteResult(false, "Завдання не знайдено.");
        }

        // Check authorization
        if (!isAdmin && job.OwnerId != requestingUserId)
        {
            return new DeleteResult(false, "Ви не маєте прав на видалення цього завдання.");
        }

        // Don't allow deleting jobs that are still running
        if (job.Status is Domain.ImportJobStatus.Queued or Domain.ImportJobStatus.Running)
        {
            return new DeleteResult(false, "Неможливо видалити завдання, яке ще виконується.");
        }

        // If the job created a package, don't allow deleting the job directly
        // (user should delete the package instead, which will also delete the job)
        if (job.PackageId != null)
        {
            var packageExists = await context.Packages.AnyAsync(p => p.Id == job.PackageId);
            if (packageExists)
            {
                return new DeleteResult(false, "Видаліть спочатку пакет, створений цим завданням.");
            }
        }

        _logger.LogInformation("Deleting import job {JobId}", jobId);

        // Delete job working folder
        DeleteJobFolder(jobId);

        // Delete job from database
        context.PackageImportJobs.Remove(job);
        await context.SaveChangesAsync();

        _logger.LogInformation("Import job {JobId} deleted", jobId);

        return new DeleteResult(true, null);
    }

    private void DeleteJobFolder(Guid jobId) => DeleteFolder(Path.Combine(_mediaOptions.UploadsPath, "jobs", jobId.ToString()));

    private void DeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
                _logger.LogDebug("Deleted folder: {FolderPath}", path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete folder: {FolderPath}", path);
        }
    }
}

/// <summary>
/// Result of a package or job delete operation.
/// </summary>
public record DeleteResult(bool Success, string? ErrorMessage, int DeletedAssets = 0);

/// <summary>A staged package deletion: what <see cref="PackageService.CompletePackageDeletion"/> cleans up after the commit.</summary>
public sealed record PackageDeletion(int PackageId, IReadOnlyList<string> MediaUrls, IReadOnlyList<Guid> ImportJobIds);
