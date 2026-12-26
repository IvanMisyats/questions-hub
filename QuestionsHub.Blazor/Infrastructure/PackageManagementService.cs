using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// The writes of the package editor that don't change the structure of a package (those are <see cref="PackageStructureService"/>):
/// the package card and status, the forms of tours, blocks and questions, editors, tags and files. Each takes the package the user
/// may edit, refuses an id that isn't in it, and writes only what the user edited: the page may be older than the database.
/// </summary>
public class PackageManagementService(
    IDbContextFactory<QuestionsHubDbContext> dbContextFactory,
    PackageListService packageLists,
    ILogger<PackageManagementService> logger)
{
    #region Result Types

    /// <summary>
    /// Result of a package management operation.
    /// </summary>
    /// <param name="ErrorMessage">
    /// Why nothing was saved, in Ukrainian for the user. Null after an unexpected failure, which is in the log.
    /// </param>
    public record OperationResult(bool Success, string? ErrorMessage = null)
    {
        public static OperationResult Ok() => new(true);
        public static OperationResult Fail(string error) => new(false, error);
    }

    /// <summary>Result of <see cref="SaveTour"/> and <see cref="SetPackageEditors"/>.</summary>
    /// <param name="FilledQuestionIds">The questions that had no author and got the editors as theirs.</param>
    public record EditorsSaveResult(bool Success, IReadOnlyList<int> FilledQuestionIds, string? ErrorMessage = null);

    /// <summary>Result of <see cref="SetSharedEditors"/>.</summary>
    /// <param name="PackageEditors">The package editors the database has now; empty after a failure.</param>
    public record SharedEditorsResult(bool Success, IReadOnlyList<Author> PackageEditors, string? ErrorMessage = null);

    /// <summary>Result of <see cref="SetMedia"/>.</summary>
    /// <param name="PreviousUrl">The file the question had until now, for <see cref="Media.MediaService.DeleteIfUnreferenced"/>.</param>
    public record MediaSaveResult(bool Success, string? PreviousUrl, string? ErrorMessage = null);

    /// <summary>The two files a question can have.</summary>
    public enum MediaTarget
    {
        Handout,
        Comment
    }

    /// <summary>Result of <see cref="SaveQuestion"/>.</summary>
    /// <param name="NumberRefused">The number was edited, but the numbering is automatic: everything except it was saved.</param>
    public record QuestionSaveResult(bool Success, bool NumberRefused = false, string? ErrorMessage = null);

    #endregion

    #region Package Operations

    /// <summary>Creates an empty draft and returns its id.</summary>
    public async Task<int> CreatePackage(PackageType type, string? ownerId)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync();

        var package = new Package { Title = "Новий пакет", Type = type, Status = PackageStatus.Draft, OwnerId = ownerId };
        context.Packages.Add(package);
        await context.SaveChangesAsync();

        return package.Id;
    }

    /// <summary>
    /// Saves what was edited in the editor's package card. Never the status or the publication date: the page may have been
    /// opened before the package was published, and an ordinary save must not undo that.
    /// </summary>
    /// <param name="loaded">The card as the page loaded or last saved it.</param>
    /// <param name="card">The card as it is now; only the fields that differ are written.</param>
    public Task<OperationResult> SavePackageCard(int packageId, PackageCard loaded, PackageCard card) =>
        UpdatePackage(packageId, package => card.CopyEdits(loaded, package));

    /// <summary>Returns a package to the drafts or archives it. Writes only the status: its publication date is kept.</summary>
    /// <param name="status">Not <see cref="PackageStatus.Published"/>: only <see cref="PackagePublisher"/> publishes.</param>
    public Task<OperationResult> SetStatus(int packageId, PackageStatus status)
    {
        if (status == PackageStatus.Published)
            throw new ArgumentException($"A package is published by {nameof(PackagePublisher)}.", nameof(status));

        return UpdatePackage(packageId, package => package.Status = status);
    }

    /// <summary>Sets the publication date (UTC). Writes only this field.</summary>
    public Task<OperationResult> SetPublicationDate(int packageId, DateTime? date) =>
        UpdatePackage(packageId, package => package.PublicationDate = date);

    /// <summary>Changes the package's own row; only the fields that <paramref name="change"/> sets are written.</summary>
    private Task<OperationResult> UpdatePackage(int packageId, Action<Package> change) => Write(packageId, async context =>
    {
        var package = await context.Packages.FindAsync(packageId);
        if (package == null)
            return OperationResult.Fail(EditRefusals.PackageGone);

        change(package);
        await context.SaveChangesAsync();

        return OperationResult.Ok();
    }, new OperationResult(false));

    /// <summary>
    /// Sets whether all tours have the same editors, the package's. A package that starts to share them and has none takes the
    /// ones in use (<see cref="QuestionAuthors.InUse"/>).
    /// </summary>
    public Task<SharedEditorsResult> SetSharedEditors(int packageId, bool shared) => Write(packageId, async context =>
    {
        var package = await context.Packages.WithEditableGraph().FirstOrDefaultAsync(p => p.Id == packageId);
        if (package == null)
            return new SharedEditorsResult(false, [], EditRefusals.PackageGone);

        package.SharedEditors = shared;
        if (shared && package.PackageEditors.Count == 0)
        {
            package.PackageEditors.AddRange(QuestionAuthors.InUse(package));
        }
        await context.SaveChangesAsync();

        return new SharedEditorsResult(true, package.PackageEditors);
    }, new SharedEditorsResult(false, []));

    /// <summary>
    /// Sets the package's editors, the list as a whole; one that no longer exists is left out. In a Своя гра package they also
    /// become the authors of questions that have none (<see cref="QuestionAuthors.FilledByPackageEditors"/>).
    /// </summary>
    public Task<EditorsSaveResult> SetPackageEditors(int packageId, IReadOnlyList<int> authorIds) => Write(packageId, async context =>
    {
        var package = await context.Packages.WithEditableGraph().FirstOrDefaultAsync(p => p.Id == packageId);
        if (package == null)
            return new EditorsSaveResult(false, [], EditRefusals.PackageGone);

        await ReplaceAuthors(context, package.PackageEditors, authorIds);
        var filled = QuestionAuthors.FilledByPackageEditors(package);
        foreach (var question in filled)
        {
            question.Authors.AddRange(package.PackageEditors);
        }
        await context.SaveChangesAsync();

        return new EditorsSaveResult(true, [.. filled.Select(q => q.Id)]);
    }, new EditorsSaveResult(false, []));

    /// <summary>Sets the package's tags, the list as a whole; one that no longer exists is left out.</summary>
    public Task<OperationResult> SetTags(int packageId, IReadOnlyList<int> tagIds) => Write(packageId, async context =>
    {
        var package = await context.Packages.Include(p => p.Tags).FirstOrDefaultAsync(p => p.Id == packageId);
        if (package == null)
            return OperationResult.Fail(EditRefusals.PackageGone);

        var selected = await context.Tags.Where(t => tagIds.Contains(t.Id)).ToListAsync();
        package.Tags.Clear();
        package.Tags.AddRange(selected);
        await context.SaveChangesAsync();

        return OperationResult.Ok();
    }, new OperationResult(false));

    #endregion

    #region Tour Operations

    /// <summary>
    /// Sets the name of the stage that starts at a Своя гра theme (empty = none starts there). Writes only this field.
    /// </summary>
    /// <param name="packageId">The package the user may edit; the theme must be in it.</param>
    public async Task<OperationResult> SetTourStage(int packageId, int tourId, string? stage)
    {
        stage = ShvagerStages.Normalize(stage);
        if (stage?.Length > ShvagerStages.MaxLength)
            return OperationResult.Fail($"Назва етапу довша за {ShvagerStages.MaxLength} символів.");

        return await Write(packageId, async context =>
        {
            var tour = await context.Tours
                .Include(t => t.Package)
                .FirstOrDefaultAsync(t => t.Id == tourId && t.PackageId == packageId);
            if (tour == null)
                return OperationResult.Fail(await TourGone(context, packageId));

            if (stage != null && tour.Package.Type != PackageType.Shvager)
                return OperationResult.Fail("Етапи є лише у «Своїй грі».");

            tour.Stage = stage;
            await context.SaveChangesAsync();

            return OperationResult.Ok();
        }, new OperationResult(false));
    }

    /// <summary>
    /// Saves what was edited in the form of a tour (theme). Never its number, position or type: the tour may have been moved
    /// since the page loaded it. The first author of a Своя гра theme also becomes the author of its questions that have none.
    /// </summary>
    /// <param name="packageId">The package the user may edit; the tour must be in it.</param>
    /// <param name="loaded">The form as the page loaded or last saved it.</param>
    /// <param name="form">The form as it is now; only the fields that differ are written.</param>
    public Task<EditorsSaveResult> SaveTour(int packageId, int tourId, TourForm loaded, TourForm form) => Write(packageId, async context =>
    {
        var tour = await context.Tours
            .Include(t => t.Package)
            .Include(t => t.Editors)
            .FirstOrDefaultAsync(t => t.Id == tourId && t.PackageId == packageId);
        if (tour == null)
            return new EditorsSaveResult(false, [], await TourGone(context, packageId));

        form.CopyEdits(loaded, tour);

        List<Question> filled = [];
        if (!form.EditorIds.SequenceEqual(loaded.EditorIds))
        {
            var hadNoEditor = tour.Editors.Count == 0;
            await ReplaceAuthors(context, tour.Editors, form.EditorIds);

            if (hadNoEditor && tour.Editors.Count > 0 && tour.Package.Type == PackageType.Shvager)
            {
                filled = await context.Questions
                    .Include(q => q.Authors)
                    .Where(q => q.TourId == tourId && q.Authors.Count == 0)
                    .ToListAsync();
                foreach (var question in filled)
                {
                    question.Authors.AddRange(tour.Editors);
                }
            }
        }

        await context.SaveChangesAsync();

        return new EditorsSaveResult(true, [.. filled.Select(q => q.Id)]);
    }, new EditorsSaveResult(false, []));

    #endregion

    #region Question Operations

    /// <summary>
    /// Saves what was edited in the question editor. Never the position, the tour or the block: the question may have been
    /// moved since the page loaded it. Its number is written only when it was edited, and only while the package is a
    /// Що?Де?Коли? one with manual numbering: otherwise numbers follow from the positions, and the other edits are saved
    /// without it (<see cref="QuestionSaveResult.NumberRefused"/>).
    /// </summary>
    /// <param name="packageId">The package the user may edit; the question must be in it.</param>
    /// <param name="loaded">The form as the page loaded or last saved it.</param>
    /// <param name="form">The form as it is now; only the fields that differ are written.</param>
    public Task<QuestionSaveResult> SaveQuestion(int packageId, int questionId, QuestionForm loaded, QuestionForm form) => Write(packageId, async context =>
    {
        var question = await context.Questions
            .Include(q => q.Authors)
            .Include(q => q.Tour)
                .ThenInclude(t => t.Package)
            .FirstOrDefaultAsync(q => q.Id == questionId && q.Tour.PackageId == packageId);
        if (question == null)
            return new QuestionSaveResult(false, ErrorMessage: EditRefusals.QuestionGone);

        // What the database has now, not what the page believes: another tab may have changed the numbering
        var numberRefused = form.Number != loaded.Number
            && question.Tour.Package is not { Type: PackageType.Www, NumberingMode: QuestionNumberingMode.Manual };
        if (numberRefused)
        {
            form = form with { Number = loaded.Number };
        }

        form.CopyEdits(loaded, question);

        if (!form.AuthorIds.SequenceEqual(loaded.AuthorIds))
        {
            await ReplaceAuthors(context, question.Authors, form.AuthorIds);
        }

        await context.SaveChangesAsync();

        return new QuestionSaveResult(true, numberRefused);
    }, new QuestionSaveResult(false));

    /// <summary>
    /// Sets a file of a question, or removes it (null). The last one wins, whatever file the page knew about.
    /// </summary>
    /// <param name="packageId">The package the user may edit; the question must be in it.</param>
    public Task<MediaSaveResult> SetMedia(int packageId, int questionId, MediaTarget target, string? url) => Write(packageId, async context =>
    {
        var question = await context.Questions.FirstOrDefaultAsync(q => q.Id == questionId && q.Tour.PackageId == packageId);
        if (question == null)
            return new MediaSaveResult(false, null, EditRefusals.QuestionGone);

        var previous = target == MediaTarget.Handout ? question.HandoutUrl : question.CommentAttachmentUrl;
        if (target == MediaTarget.Handout)
            question.HandoutUrl = url;
        else
            question.CommentAttachmentUrl = url;
        await context.SaveChangesAsync();

        return new MediaSaveResult(true, previous);
    }, new MediaSaveResult(false, null));

    #endregion

    #region Block Operations

    /// <summary>
    /// Saves what was edited in the form of a block. Never its position or tour: the block may have been moved since the page
    /// loaded it, and blocks are unique by (tour, position), so an old position would even make the save fail.
    /// </summary>
    /// <param name="packageId">The package the user may edit; the block must be in it.</param>
    /// <param name="loaded">The form as the page loaded or last saved it.</param>
    /// <param name="form">The form as it is now; only the fields that differ are written.</param>
    public Task<OperationResult> SaveBlock(int packageId, int blockId, BlockForm loaded, BlockForm form) => Write(packageId, async context =>
    {
        var block = await context.Blocks
            .Include(b => b.Editors)
            .FirstOrDefaultAsync(b => b.Id == blockId && b.Tour.PackageId == packageId);
        if (block == null)
            return OperationResult.Fail(EditRefusals.BlockGone);

        form.CopyEdits(loaded, block);

        if (!form.EditorIds.SequenceEqual(loaded.EditorIds))
        {
            await ReplaceAuthors(context, block.Editors, form.EditorIds);
        }

        await context.SaveChangesAsync();

        return OperationResult.Ok();
    }, new OperationResult(false));

    #endregion

    #region Private Helpers

    /// <summary>
    /// Runs one write on a context of its own; an unexpected failure is logged and answered with <paramref name="failed"/>.
    /// The lists of the public filters are dropped after each one, whatever it wrote: reading them anew takes a millisecond.
    /// </summary>
    private async Task<T> Write<T>(int packageId, Func<QuestionsHubDbContext, Task<T>> write, T failed)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();
            var result = await write(context);
            packageLists.InvalidateCache();
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Saving an edit of package {PackageId} failed", packageId);
            return failed;
        }
    }

    private static async Task<string> TourGone(QuestionsHubDbContext context, int packageId) =>
        EditRefusals.TourGone(await context.Packages.Where(p => p.Id == packageId).Select(p => (PackageType?)p.Type).FirstOrDefaultAsync());

    /// <summary>Makes the list of a tracked entity hold these authors; an id that no longer exists is left out.</summary>
    private static async Task ReplaceAuthors(QuestionsHubDbContext context, List<Author> authors, IReadOnlyList<int> ids)
    {
        var selected = await context.Authors.Where(a => ids.Contains(a.Id)).ToListAsync();
        authors.Clear();
        authors.AddRange(selected);
    }

    #endregion
}
