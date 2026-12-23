using System.Globalization;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// Service for managing package structure: tours, blocks, and questions.
/// Handles reordering, adding, and deleting entities with proper renumbering.
/// </summary>
public class PackageManagementService(
    IDbContextFactory<QuestionsHubDbContext> dbContextFactory,
    PackageRenumberingService renumberingService)
{
    #region Result Types

    /// <summary>
    /// Result of a package management operation.
    /// </summary>
    public record OperationResult(bool Success, string? ErrorMessage = null)
    {
        public static OperationResult Ok() => new(true);
        public static OperationResult Fail(string error) => new(false, error);
    }

    /// <summary>
    /// Result of creating a new entity.
    /// </summary>
    public record CreateResult<T>(bool Success, T? Entity, string? ErrorMessage = null);

    /// <summary>
    /// Factory methods for CreateResult.
    /// </summary>
    public static class CreateResult
    {
        public static CreateResult<T> Ok<T>(T entity) => new(true, entity);
        public static CreateResult<T> Fail<T>(string error) => new(false, default, error);
    }

    /// <summary>
    /// DTO for question order information.
    /// </summary>
    public record QuestionOrderItem(int QuestionId, int? BlockId);

    #endregion

    #region Package Operations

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
    private async Task<OperationResult> UpdatePackage(int packageId, Action<Package> change)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            var package = await context.Packages.FindAsync(packageId);
            if (package == null)
                return OperationResult.Fail("Package not found");

            change(package);
            await context.SaveChangesAsync();

            return OperationResult.Ok();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail(ex.Message);
        }
    }

    #endregion

    #region Tour Operations

    /// <summary>
    /// Moves a tour of the package right after another one; null = to the front. Only this move is applied, to the order
    /// the database has now: a page opened before someone else's change doesn't undo it. In a Своя гра package the names of
    /// the stages stay in their places (<see cref="ShvagerStages.AfterMove"/>).
    /// </summary>
    /// <param name="packageId">The package the user may edit. The tour ids come from the browser: both must be in it.</param>
    public async Task<OperationResult> MoveTour(int packageId, int tourId, int? afterTourId)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            var tours = await ToursInOrder(context, packageId);
            var tour = tours.FirstOrDefault(t => t.Id == tourId);
            if (tour == null)
                return OperationResult.Fail("Tour not found");

            var reordered = tours.Where(t => t != tour).ToList();
            var previous = reordered.FindIndex(t => t.Id == afterTourId);
            if (afterTourId != null && previous < 0)
                return OperationResult.Fail("The tour to put it after is not in the package");

            reordered.Insert(previous + 1, tour);
            for (var i = 0; i < reordered.Count; i++)
            {
                reordered[i].OrderIndex = i;
            }

            foreach (var (theme, stage) in ShvagerStages.AfterMove(tours, reordered, tour))
            {
                theme.Stage = stage;
            }

            await context.SaveChangesAsync();
            await renumberingService.RenumberPackage(packageId);

            return OperationResult.Ok();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Sets the name of the stage that starts at a Своя гра theme (empty = none starts there). Writes only this field.
    /// </summary>
    public async Task<OperationResult> SetTourStage(int tourId, string? stage)
    {
        try
        {
            stage = ShvagerStages.Normalize(stage);
            if (stage?.Length > ShvagerStages.MaxLength)
                return OperationResult.Fail($"The stage name is longer than {ShvagerStages.MaxLength} characters");

            await using var context = await dbContextFactory.CreateDbContextAsync();

            var tour = await context.Tours
                .Include(t => t.Package)
                .FirstOrDefaultAsync(t => t.Id == tourId);
            if (tour == null)
                return OperationResult.Fail("Tour not found");

            if (stage != null && tour.Package.Type != PackageType.Shvager)
                return OperationResult.Fail("Only Svoya Gra packages have stages");

            tour.Stage = stage;
            await context.SaveChangesAsync();

            return OperationResult.Ok();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Creates a new tour in a package.
    /// </summary>
    public async Task<CreateResult<Tour>> CreateTour(int packageId)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            var existingTours = await context.Tours
                .Where(t => t.PackageId == packageId)
                .ToListAsync();

            var maxOrderIndex = existingTours.Count > 0
                ? existingTours.Max(t => t.OrderIndex)
                : -1;
            var newOrderIndex = maxOrderIndex + 1;

            var mainTourCount = existingTours.Count(t => t.Type == TourType.Regular);
            var newNumber = (mainTourCount + 1).ToString(CultureInfo.InvariantCulture);

            var tour = new Tour
            {
                PackageId = packageId,
                Number = newNumber,
                OrderIndex = newOrderIndex,
                Type = TourType.Regular,
                Editors = [],
                Questions = [],
                Blocks = []
            };

            context.Tours.Add(tour);
            await context.SaveChangesAsync();

            return CreateResult.Ok(tour);
        }
        catch (Exception ex)
        {
            return CreateResult.Fail<Tour>(ex.Message);
        }
    }

    /// <summary>
    /// Deletes a tour and all its questions. In a Своя гра package a stage that started at the theme starts at its next
    /// theme (<see cref="ShvagerStages.Heir"/>).
    /// </summary>
    public async Task<OperationResult> DeleteTour(int tourId)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            var tour = await context.Tours
                .Include(t => t.Questions)
                .FirstOrDefaultAsync(t => t.Id == tourId);

            if (tour == null)
                return OperationResult.Fail("Tour not found");

            if (ShvagerStages.Heir(await ToursInOrder(context, tour.PackageId), tour) is { } heir)
            {
                heir.Stage = tour.Stage;
            }

            var questionCount = tour.Questions.Count;
            var packageId = tour.PackageId;

            var package = await context.Packages.FindAsync(packageId);
            if (package != null)
            {
                package.TotalQuestions -= questionCount;
            }

            context.Tours.Remove(tour);
            await context.SaveChangesAsync();

            await renumberingService.RenumberPackage(packageId);

            return OperationResult.Ok();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Sets the tour type (Regular, Warmup, or Shootout).
    /// Ensures at most one warmup and one shootout per package.
    /// Warmup is moved to first position, shootout to last.
    /// </summary>
    public async Task<OperationResult> SetTourType(int tourId, TourType newType)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            var tour = await context.Tours.FindAsync(tourId);
            if (tour == null)
                return OperationResult.Fail("Tour not found");

            var packageId = tour.PackageId;

            // Special tour types are a Що?Де?Коли? concept; Своя гра themes are always Regular
            if (newType != TourType.Regular)
            {
                var packageType = await context.Packages
                    .Where(p => p.Id == packageId)
                    .Select(p => p.Type)
                    .FirstAsync();

                if (packageType == PackageType.Shvager)
                    return OperationResult.Fail("Special tour types are not supported in Svoya Gra packages");
            }

            var allTours = await context.Tours
                .Where(t => t.PackageId == packageId)
                .ToListAsync();

            // Clear the same type from other tours (at most one warmup, one shootout)
            if (newType != TourType.Regular)
            {
                foreach (var t in allTours.Where(t => t.Type == newType && t.Id != tourId))
                {
                    t.Type = TourType.Regular;
                }
            }

            tour.Type = newType;

            // Reorder: warmup first, regular in middle, shootout last
            var warmup = allTours.FirstOrDefault(t => t.Type == TourType.Warmup);
            var shootout = allTours.FirstOrDefault(t => t.Type == TourType.Shootout);
            var regularTours = allTours
                .Where(t => t.Type == TourType.Regular)
                .OrderBy(t => t.OrderIndex)
                .ToList();

            var orderedTours = new List<Tour>();
            if (warmup != null) orderedTours.Add(warmup);
            orderedTours.AddRange(regularTours);
            if (shootout != null) orderedTours.Add(shootout);

            for (int i = 0; i < orderedTours.Count; i++)
            {
                orderedTours[i].OrderIndex = i;
            }

            await context.SaveChangesAsync();
            await renumberingService.RenumberPackage(packageId);

            return OperationResult.Ok();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail(ex.Message);
        }
    }

    #endregion

    #region Question Operations

    /// <summary>
    /// Creates a new question in a tour.
    /// </summary>
    public async Task<CreateResult<Question>> CreateQuestion(int tourId, int? blockId = null, List<Author>? authors = null)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            var tour = await context.Tours
                .Include(t => t.Questions)
                .FirstOrDefaultAsync(t => t.Id == tourId);

            if (tour == null)
                return CreateResult.Fail<Question>("Tour not found");

            var newOrderIndex = tour.Questions.Count;

            var question = new Question
            {
                TourId = tourId,
                BlockId = blockId,
                OrderIndex = newOrderIndex,
                Number = "0", // Temporary, will be set by renumbering
                Text = "",
                Answer = ""
            };

            context.Questions.Add(question);

            // Handle authors
            if (authors != null && authors.Count > 0)
            {
                foreach (var author in authors)
                {
                    var dbAuthor = await context.Authors.FindAsync(author.Id);
                    if (dbAuthor != null)
                    {
                        question.Authors.Add(dbAuthor);
                    }
                }
            }

            var package = await context.Packages.FindAsync(tour.PackageId);
            if (package != null)
            {
                package.TotalQuestions++;
            }

            await context.SaveChangesAsync();
            await renumberingService.RenumberPackage(tour.PackageId);

            // Reload from a fresh context to get the updated number after renumbering
            await using var reloadContext = await dbContextFactory.CreateDbContextAsync();
            var reloadedQuestion = await reloadContext.Questions
                .Include(q => q.Authors)
                .FirstOrDefaultAsync(q => q.Id == question.Id);

            return CreateResult.Ok(reloadedQuestion!);
        }
        catch (Exception ex)
        {
            return CreateResult.Fail<Question>(ex.Message);
        }
    }

    /// <summary>
    /// Deletes a question.
    /// </summary>
    public async Task<OperationResult> DeleteQuestion(int questionId)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            var question = await context.Questions
                .Include(q => q.Tour)
                .FirstOrDefaultAsync(q => q.Id == questionId);

            if (question == null)
                return OperationResult.Fail("Question not found");

            var packageId = question.Tour.PackageId;

            var package = await context.Packages.FindAsync(packageId);
            if (package != null)
            {
                package.TotalQuestions--;
            }

            context.Questions.Remove(question);
            await context.SaveChangesAsync();

            await renumberingService.RenumberPackage(packageId);

            return OperationResult.Ok();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Moves a question to a new position, potentially across tours or blocks.
    /// </summary>
    public async Task<OperationResult> MoveQuestion(
        int questionId,
        int fromTourId,
        int toTourId,
        int newIndex,
        int? fromBlockId = null,
        int? toBlockId = null)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            var question = await context.Questions.FindAsync(questionId);
            if (question == null)
                return OperationResult.Fail("Question not found");

            var fromTour = await context.Tours
                .Include(t => t.Questions)
                .FirstOrDefaultAsync(t => t.Id == fromTourId);

            if (fromTour == null)
                return OperationResult.Fail("Source tour not found");

            var toTour = fromTourId == toTourId
                ? fromTour
                : await context.Tours
                    .Include(t => t.Questions)
                    .FirstOrDefaultAsync(t => t.Id == toTourId);

            if (toTour == null)
                return OperationResult.Fail("Target tour not found");

            var isSameTour = fromTourId == toTourId;
            var isSameBlock = fromBlockId == toBlockId;

            if (isSameTour && isSameBlock)
            {
                ReorderWithinSameContainer(fromTour.Questions, question, newIndex, fromBlockId);
            }
            else
            {
                MoveToNewContainer(fromTour, toTour, question, newIndex, fromBlockId, toBlockId);
            }

            await context.SaveChangesAsync();
            await renumberingService.RenumberPackage(fromTour.PackageId);

            return OperationResult.Ok();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Reorders questions within tours based on the provided order.
    /// Supports moving questions between tours.
    /// </summary>
    public async Task<OperationResult> ReorderQuestions(
        int packageId,
        int toTourId,
        List<QuestionOrderItem> toTourOrder,
        int? fromTourId = null,
        List<QuestionOrderItem>? fromTourOrder = null)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            // Get all questions for the package
            var packageTours = await context.Tours
                .Where(t => t.PackageId == packageId)
                .Include(t => t.Questions)
                .ToListAsync();

            var toTour = packageTours.FirstOrDefault(t => t.Id == toTourId);
            if (toTour == null)
                return OperationResult.Fail("Target tour not found");

            // Process target tour order
            ApplyQuestionOrder(packageTours, toTour, toTourOrder);

            // Process source tour if different
            if (fromTourId.HasValue && fromTourId.Value != toTourId && fromTourOrder != null)
            {
                var fromTour = packageTours.FirstOrDefault(t => t.Id == fromTourId.Value);
                if (fromTour != null)
                {
                    ApplyQuestionOrder(packageTours, fromTour, fromTourOrder);
                }
            }

            await context.SaveChangesAsync();
            await renumberingService.RenumberPackage(packageId);

            return OperationResult.Ok();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail(ex.Message);
        }
    }

    #endregion

    #region Block Operations

    /// <summary>
    /// Splits a tour's questions evenly into the specified number of blocks.
    /// First block gets ceiling(n/blockCount), remaining blocks get floor shares.
    /// </summary>
    public async Task<CreateResult<List<Block>>> SplitTourIntoBlocks(int tourId, int blockCount = 2)
    {
        if (blockCount < 2)
            return CreateResult.Fail<List<Block>>("Block count must be at least 2");

        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            var tour = await context.Tours
                .Include(t => t.Questions)
                .Include(t => t.Blocks)
                .Include(t => t.Package)
                .FirstOrDefaultAsync(t => t.Id == tourId);

            if (tour == null)
                return CreateResult.Fail<List<Block>>("Tour not found");

            if (tour.Package.Type == PackageType.Shvager)
                return CreateResult.Fail<List<Block>>("Blocks are not supported in Svoya Gra packages");

            if (tour.Blocks.Count > 0)
                return CreateResult.Fail<List<Block>>("Tour already has blocks");

            // Create blocks
            var blocks = new List<Block>();
            for (int i = 0; i < blockCount; i++)
            {
                var block = new Block
                {
                    TourId = tourId,
                    OrderIndex = i,
                    Editors = [],
                    Questions = []
                };
                context.Blocks.Add(block);
                blocks.Add(block);
            }

            await context.SaveChangesAsync();

            // Distribute questions evenly
            var questions = tour.Questions
                .OrderBy(q => q.OrderIndex)
                .ToList();

            if (questions.Count > 0)
            {
                var baseSize = questions.Count / blockCount;
                var remainder = questions.Count % blockCount;
                var offset = 0;

                for (int b = 0; b < blockCount; b++)
                {
                    var size = baseSize + (b < remainder ? 1 : 0);
                    for (int i = 0; i < size; i++)
                    {
                        questions[offset + i].BlockId = blocks[b].Id;
                        questions[offset + i].OrderIndex = i;
                    }
                    offset += size;
                }

                await context.SaveChangesAsync();
            }

            return CreateResult.Ok(blocks);
        }
        catch (Exception ex)
        {
            return CreateResult.Fail<List<Block>>(ex.Message);
        }
    }

    /// <summary>
    /// Reorders blocks within a tour: the listed blocks first, in the given order, then any the list leaves
    /// out, in their current order (unknown ids are ignored). Blocks are unique by (tour, position), so a
    /// reorder saved in one step is a cycle EF refuses; <see cref="PackageGraph.Save"/> saves it in two steps,
    /// inside one transaction here.
    /// </summary>
    public async Task<OperationResult> ReorderBlocks(int tourId, int[] blockIds)
    {
        try
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();

            // EnableRetryOnFailure forbids a bare user-initiated transaction; Clear() keeps a retry clean.
            var strategy = context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                context.ChangeTracker.Clear();
                await using var transaction = await context.Database.BeginTransactionAsync();

                var blocks = await context.Blocks
                    .Where(b => b.TourId == tourId)
                    .ToListAsync();

                int Rank(Block block)
                {
                    var index = Array.IndexOf(blockIds, block.Id);
                    return index >= 0 ? index : int.MaxValue;
                }

                var ordered = blocks.OrderBy(Rank).ThenBy(b => b.OrderIndex).ToList();
                for (var i = 0; i < ordered.Count; i++)
                {
                    ordered[i].OrderIndex = i;
                }

                await PackageGraph.Save(context, CancellationToken.None);
                await transaction.CommitAsync();
            });

            return OperationResult.Ok();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail(ex.Message);
        }
    }

    #endregion

    #region Private Helpers

    private static Task<List<Tour>> ToursInOrder(QuestionsHubDbContext context, int packageId) =>
        context.Tours
            .Where(t => t.PackageId == packageId)
            .OrderBy(t => t.OrderIndex)
            .ThenBy(t => t.Id)
            .ToListAsync();

    private static void ReorderWithinSameContainer(
        ICollection<Question> tourQuestions,
        Question question,
        int newIndex,
        int? blockId)
    {
        var questions = tourQuestions
            .Where(q => q.BlockId == blockId)
            .OrderBy(q => q.OrderIndex)
            .ToList();

        var oldIndex = questions.IndexOf(question);
        if (oldIndex < 0 || oldIndex == newIndex)
            return;

        questions.RemoveAt(oldIndex);

        if (newIndex > questions.Count)
            newIndex = questions.Count;

        questions.Insert(newIndex, question);

        for (int i = 0; i < questions.Count; i++)
        {
            questions[i].OrderIndex = i;
        }
    }

    private static void MoveToNewContainer(
        Tour fromTour,
        Tour toTour,
        Question question,
        int newIndex,
        int? fromBlockId,
        int? toBlockId)
    {
        var isSameTour = fromTour.Id == toTour.Id;

        if (!isSameTour)
        {
            question.TourId = toTour.Id;
        }

        question.BlockId = toBlockId;

        // Reindex source container (excluding moved question)
        var sourceQuestions = fromTour.Questions
            .Where(q => q.BlockId == fromBlockId && q.Id != question.Id)
            .OrderBy(q => q.OrderIndex)
            .ToList();

        for (int i = 0; i < sourceQuestions.Count; i++)
        {
            sourceQuestions[i].OrderIndex = i;
        }

        // Reindex target container (insert moved question at new position)
        var targetQuestions = toTour.Questions
            .Where(q => q.BlockId == toBlockId && q.Id != question.Id)
            .OrderBy(q => q.OrderIndex)
            .ToList();

        if (newIndex > targetQuestions.Count)
            newIndex = targetQuestions.Count;

        targetQuestions.Insert(newIndex, question);

        for (int i = 0; i < targetQuestions.Count; i++)
        {
            targetQuestions[i].OrderIndex = i;
        }
    }

    private static void ApplyQuestionOrder(
        List<Tour> allTours,
        Tour targetTour,
        List<QuestionOrderItem> order)
    {
        for (int i = 0; i < order.Count; i++)
        {
            var item = order[i];

            // Try to find the question in the target tour first
            var question = targetTour.Questions.FirstOrDefault(q => q.Id == item.QuestionId);

            // If not found, search in other tours (question is being moved)
            if (question == null)
            {
                foreach (var otherTour in allTours.Where(t => t.Id != targetTour.Id))
                {
                    question = otherTour.Questions.FirstOrDefault(q => q.Id == item.QuestionId);
                    if (question != null)
                    {
                        // Move question to target tour
                        question.TourId = targetTour.Id;
                        break;
                    }
                }
            }

            if (question != null)
            {
                question.OrderIndex = i;
                question.BlockId = item.BlockId;
            }
        }
    }

    #endregion
}
