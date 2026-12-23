using Microsoft.EntityFrameworkCore;
using Npgsql;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure.Training;

public enum LockResult
{
    /// <summary>The answer is stored and judged.</summary>
    Locked,

    /// <summary>The question was locked before (another tab, a double submit): nothing changed.</summary>
    AlreadyLocked,

    /// <summary>No such question, its package is not visible to the user, or training doesn't offer it.</summary>
    NotFound
}

/// <summary>A user's training of one package.</summary>
/// <param name="Tours">
/// The tours that hold offered questions, in display order, slim (no texts), for headings. The question list is built
/// from <paramref name="Order"/>: a tour's own question list also holds questions training doesn't offer. Their
/// <see cref="Tour.Stage"/> is the stage name to print before them, also when the stage's first theme isn't offered.
/// </param>
/// <param name="Order">The questions the training offers, in order of play.</param>
/// <param name="Answers">The user's locked answers by QuestionId — only for questions in <paramref name="Order"/>.</param>
/// <param name="BlockNumbers">«Блок N» numbers by block id, counted over all the package's tours like the package page.</param>
public sealed record TrainingSession(
    int PackageId,
    string Title,
    PackageType Type,
    IReadOnlyList<Tour> Tours,
    IReadOnlyList<TrainingQuestion> Order,
    IReadOnlyDictionary<int, TrainingAnswer> Answers,
    IReadOnlyDictionary<int, int> BlockNumbers)
{
    public TrainingScore Score => TrainingScore.Compute(Order, Answers.ToDictionary(a => a.Key, a => a.Value.Outcome));

    /// <summary>
    /// Where to continue: the next unplayed question after the last one played (warm-up first on a fresh run, the
    /// shoot-out after the last regular question), else the first unplayed scored one; null once the run is
    /// <see cref="TrainingScore.Finished"/>, so a skipped warm-up or shoot-out never keeps sending the user back.
    /// </summary>
    public TrainingQuestion? ResumeAt
    {
        get
        {
            if (Score.Finished)
                return null;

            var lastPlayed = -1;
            for (var i = 0; i < Order.Count; i++)
            {
                if (Answers.ContainsKey(Order[i].QuestionId))
                    lastPlayed = i;
            }

            return Order.Skip(lastPlayed + 1).FirstOrDefault(IsUnplayed)
                   ?? Order.FirstOrDefault(q => q.Scored && IsUnplayed(q));
        }
    }

    public bool IsUnplayed(TrainingQuestion question) => !Answers.ContainsKey(question.QuestionId);
}

/// <summary>
/// Training mode: a user plays a package alone, an answer locks once and is judged by <see cref="AnswerMatcher"/>, and
/// the user may override the verdict. Answers are private: every read and write is keyed by the signed-in user's id,
/// and only for packages the user can view.
/// </summary>
public class TrainingService(IDbContextFactory<QuestionsHubDbContext> dbContextFactory, TimeProvider timeProvider)
{
    /// <summary>Training needs a signed-in user with a verified e-mail (the same rule as Обране).</summary>
    public static bool CanTrain(PackageAccessContext access) =>
        !string.IsNullOrEmpty(access.UserId) && access.HasVerifiedEmail;

    /// <summary>
    /// Whether the user has locked any answer in the package (the package page's «Продовжити тренування»). Counts
    /// answers to questions training no longer offers too (a theme turned into a reserve one): one cheap indexed
    /// check is worth that rare overstatement.
    /// </summary>
    public async Task<bool> HasStarted(PackageAccessContext access, int packageId)
    {
        if (!CanTrain(access))
            return false;

        var userId = access.UserId!;
        await using var context = await dbContextFactory.CreateDbContextAsync();
        return await context.TrainingAnswers.AnyAsync(a => a.UserId == userId && a.PackageId == packageId);
    }

    /// <summary>
    /// The user's verdicts in the package by QuestionId — one indexed query, for a page that already holds the
    /// package's structure (the package page builds the order and the score itself). Empty when the user can't train.
    /// </summary>
    public async Task<Dictionary<int, int>> GetOutcomes(PackageAccessContext access, int packageId)
    {
        if (!CanTrain(access))
            return [];

        var userId = access.UserId!;
        await using var context = await dbContextFactory.CreateDbContextAsync();
        return await context.TrainingAnswers.AsNoTracking()
            .Where(a => a.UserId == userId && a.PackageId == packageId)
            .ToDictionaryAsync(a => a.QuestionId, a => a.Outcome);
    }

    /// <summary>The user's training of the package; null when the user can't train or can't view the package.</summary>
    public async Task<TrainingSession?> GetSession(PackageAccessContext access, int packageId)
    {
        if (!CanTrain(access))
            return null;

        await using var context = await dbContextFactory.CreateDbContextAsync();

        var package = await context.Packages.AsNoTracking()
            .Where(p => p.Id == packageId)
            .Where(access.GetViewFilter())
            .Select(p => new { p.Id, p.Title, p.Type })
            .FirstOrDefaultAsync();
        if (package == null)
            return null;

        var tours = await context.Tours.AsNoTracking()
            .Where(t => t.PackageId == packageId)
            .Select(t => new Tour
            {
                Id = t.Id,
                PackageId = t.PackageId,
                Number = t.Number,
                Title = t.Title,
                Stage = t.Stage,
                Type = t.Type,
                OrderIndex = t.OrderIndex,
                Blocks = t.Blocks.Select(b => new Block { Id = b.Id, OrderIndex = b.OrderIndex, Name = b.Name }).ToList(),
                Questions = t.Questions
                    .Select(q => new Question
                    {
                        Id = q.Id, Number = q.Number, OrderIndex = q.OrderIndex, TourId = q.TourId, BlockId = q.BlockId,
                        Text = "", Answer = ""
                    })
                    .ToList()
            })
            .ToListAsync();

        var order = TrainingOrder.Build(package.Type, tours);
        var offered = order.Select(q => q.QuestionId).ToHashSet();
        var offeredTours = order.Select(q => q.TourId).ToHashSet();

        var userId = access.UserId!;
        var answers = await context.TrainingAnswers.AsNoTracking()
            .Where(a => a.UserId == userId && a.PackageId == packageId)
            .ToListAsync();

        var toursInDisplayOrder = TourOrdering.ForDisplay(tours, package.Type);
        // A stage whose first theme isn't offered starts at its first offered one
        var offeredInOrder = ShvagerStages.WithHeadings(toursInDisplayOrder, t => offeredTours.Contains(t.Id)).ToList();
        foreach (var (tour, stage) in offeredInOrder)
            tour.Stage = stage;

        return new TrainingSession(
            package.Id,
            package.Title,
            package.Type,
            offeredInOrder.Select(t => t.Theme).ToList(),
            order,
            answers.Where(a => offered.Contains(a.QuestionId)).ToDictionary(a => a.QuestionId),
            PackageLabels.BlockNumbers(toursInDisplayOrder));
    }

    /// <summary>
    /// Locks the user's answer to a question and judges it. First write wins: a question already locked keeps its
    /// answer. Nothing is stored before the lock: the running timer and the draft live in the browser.
    /// </summary>
    /// <param name="parts">The typed parts; cut to the preset's part count and <see cref="TrainingAnswer.MaxPartLength"/>.</param>
    /// <param name="pressed">Своя гра: whether «Відповідаю» was pressed in time; false is a pass whatever was typed.</param>
    /// <param name="packageId">When given (the page's URL), the question must belong to that package.</param>
    public async Task<LockResult> Lock(
        PackageAccessContext access, int questionId, IReadOnlyList<string?> parts, TrainingTimer timer, bool pressed,
        int? packageId = null)
    {
        if (!CanTrain(access))
            return LockResult.NotFound;

        var userId = access.UserId!;
        await using var context = await dbContextFactory.CreateDbContextAsync();

        var question = await FindOfferedQuestion(context, access, questionId, packageId);
        if (question == null)
            return LockResult.NotFound;

        if (await context.TrainingAnswers.AnyAsync(a => a.QuestionId == questionId && a.UserId == userId))
            return LockResult.AlreadyLocked;

        var preset = TrainingTimers.Sanitize(question.PackageType, timer);
        var typed = Enumerable.Range(0, TrainingTimers.PartCount(preset))
            .Select(i => CleanPart(i < parts.Count ? parts[i] : null))
            .ToList();

        int outcome;
        if (question.PackageType == PackageType.Shvager && !pressed)
        {
            outcome = TrainingAnswer.NotTaken;
            typed = [""];
        }
        else
        {
            var matches = AnswerMatcher.Matches(typed, question.Answer, question.AcceptedAnswers, question.RejectedAnswers);
            outcome = matches ? TrainingAnswer.Correct
                : question.PackageType == PackageType.Shvager ? TrainingAnswer.Wrong
                : TrainingAnswer.NotTaken;
        }

        context.TrainingAnswers.Add(new TrainingAnswer
        {
            UserId = userId,
            PackageId = question.PackageId,
            QuestionId = questionId,
            // Always one line per part (a blank duplet is "\n"), so Parts matches the preset's fields
            Answer = string.Join('\n', typed),
            Outcome = outcome,
            SystemOutcome = outcome,
            Timer = preset,
            AnsweredAt = timeProvider.GetUtcNow().UtcDateTime
        });

        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A concurrent request (another tab, a double submit) locked it first
            return LockResult.AlreadyLocked;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            // The question was deleted after we looked it up
            return LockResult.NotFound;
        }

        return LockResult.Locked;
    }

    /// <summary>
    /// The user's verdict on their own locked answer: «зараховано» or not (Своя гра: right or wrong). A Своя гра pass
    /// stays a pass. False when there is no such answer, or training no longer offers the question (its package is no
    /// longer visible, its theme became a reserve one).
    /// </summary>
    /// <param name="packageId">When given (the page's URL), the question must belong to that package.</param>
    public async Task<bool> SetVerdict(PackageAccessContext access, int questionId, bool correct, int? packageId = null)
    {
        if (!CanTrain(access))
            return false;

        var userId = access.UserId!;
        await using var context = await dbContextFactory.CreateDbContextAsync();

        var answer = await context.TrainingAnswers
            .FirstOrDefaultAsync(a => a.QuestionId == questionId && a.UserId == userId);
        if (answer == null)
            return false;

        if (await FindOfferedQuestion(context, access, questionId, packageId) == null)
            return false;

        var isPass = answer.Timer == TrainingTimer.Shvager && answer.SystemOutcome == TrainingAnswer.NotTaken;
        if (isPass)
            return true;

        answer.Outcome = correct ? TrainingAnswer.Correct
            : answer.Timer == TrainingTimer.Shvager ? TrainingAnswer.Wrong
            : TrainingAnswer.NotTaken;
        await context.SaveChangesAsync();
        return true;
    }

    private sealed record OfferedQuestion(
        int PackageId, PackageType PackageType, string Answer, string? AcceptedAnswers, string? RejectedAnswers);

    /// <summary>The question, when it exists, its package is visible to the user, and training offers it.</summary>
    private static async Task<OfferedQuestion?> FindOfferedQuestion(
        QuestionsHubDbContext context, PackageAccessContext access, int questionId, int? packageId)
    {
        var question = await context.Questions.AsNoTracking()
            .Where(q => q.Id == questionId)
            .Select(q => new
            {
                q.TourId,
                q.Tour.PackageId,
                PackageType = q.Tour.Package.Type,
                q.Answer,
                q.AcceptedAnswers,
                q.RejectedAnswers
            })
            .FirstOrDefaultAsync();
        if (question == null || (packageId != null && question.PackageId != packageId))
            return null;

        var visible = await context.Packages
            .Where(p => p.Id == question.PackageId)
            .Where(access.GetViewFilter())
            .AnyAsync();
        if (!visible)
            return null;

        if (question.PackageType == PackageType.Shvager)
        {
            // The same rule as TrainingOrder: reserve and unfinished themes are not played
            var themeValues = await context.Questions.AsNoTracking()
                .Where(q => q.TourId == question.TourId)
                .Select(q => q.Number)
                .ToListAsync();
            if (!TrainingOrder.IsPlayableTheme(themeValues))
                return null;
        }

        return new OfferedQuestion(
            question.PackageId, question.PackageType, question.Answer, question.AcceptedAnswers, question.RejectedAnswers);
    }

    /// <summary>
    /// One line, trimmed, at most <see cref="TrainingAnswer.MaxPartLength"/> characters. Control characters (line
    /// breaks, NUL — which PostgreSQL text rejects) become spaces, and the cut never splits a surrogate pair (a lone
    /// surrogate fails the UTF-8 encoding of the insert).
    /// </summary>
    private static string CleanPart(string? part)
    {
        if (string.IsNullOrWhiteSpace(part))
            return "";

        var chars = part.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsControl(chars[i]))
                chars[i] = ' ';
        }

        var line = new string(chars).Trim();
        if (line.Length <= TrainingAnswer.MaxPartLength)
            return line;

        var cut = TrainingAnswer.MaxPartLength;
        if (char.IsHighSurrogate(line[cut - 1]))
            cut--;
        return line[..cut].TrimEnd();
    }
}
