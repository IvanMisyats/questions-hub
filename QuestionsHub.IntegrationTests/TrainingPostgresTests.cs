using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Training;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// Training answers on a real PostgreSQL: the first-write-wins unique index under concurrency, the cascades through
/// the app's delete paths (which don't load the graph), and SQL translation of the service queries.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class TrainingPostgresTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    private static async Task<(Package Package, List<Question> Questions, PackageAccessContext Admin)> Seed(QuestionsHubAppFactory factory)
    {
        var package = await TestData.CreatePackage(factory, ownerId: null, status: PackageStatus.Published);
        var questions = package.Tours.OrderBy(t => t.OrderIndex)
            .SelectMany(t => t.Questions.OrderBy(q => q.OrderIndex))
            .ToList();
        var admin = new PackageAccessContext(IsAdmin: true, IsEditor: false, HasVerifiedEmail: true, UserId: await TestData.AdminId(factory));
        return (package, questions, admin);
    }

    private static async Task LockAll(QuestionsHubAppFactory factory, PackageAccessContext user, IEnumerable<Question> questions)
    {
        using var scope = factory.Services.CreateScope();
        var training = scope.ServiceProvider.GetRequiredService<TrainingService>();
        foreach (var question in questions)
            (await training.Lock(user, question.Id, [question.Answer], TrainingTimer.Regular, false)).Should().Be(LockResult.Locked);
    }

    private static async Task<List<TrainingAnswer>> AnswersOf(QuestionsHubAppFactory factory, int packageId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        return await db.TrainingAnswers.AsNoTracking().Where(a => a.PackageId == packageId).ToListAsync();
    }

    [SkippableFact]
    public async Task Lock_Concurrently_FirstWriteWins_OneRow()
    {
        await using var factory = CreateFactory();
        var (package, questions, admin) = await Seed(factory);
        var question = questions[0];

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            using var scope = factory.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<TrainingService>()
                .Lock(admin, question.Id, [$"відповідь {i}"], TrainingTimer.Regular, false);
        }));

        results.Count(r => r == LockResult.Locked).Should().Be(1);
        results.Should().OnlyContain(r => r == LockResult.Locked || r == LockResult.AlreadyLocked);
        (await AnswersOf(factory, package.Id)).Should().ContainSingle();
    }

    [SkippableFact]
    public async Task Database_RejectsASecondAnswerToTheSameQuestion()
    {
        await using var factory = CreateFactory();
        var (package, questions, admin) = await Seed(factory);
        await LockAll(factory, admin, questions.Take(1));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        db.TrainingAnswers.Add(new TrainingAnswer
        {
            UserId = admin.UserId!,
            PackageId = package.Id,
            QuestionId = questions[0].Id,
            Answer = "друга спроба",
            AnsweredAt = DateTime.UtcNow
        });

        var act = () => db.SaveChangesAsync();
        (await act.Should().ThrowAsync<DbUpdateException>())
            .Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.ConstraintName.Should().Be("IX_TrainingAnswers_QuestionId_UserId");
    }

    [SkippableFact]
    public async Task DeleteQuestion_CascadesOnlyItsAnswer()
    {
        await using var factory = CreateFactory();
        var (package, questions, admin) = await Seed(factory);
        await LockAll(factory, admin, questions);

        using (var scope = factory.Services.CreateScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<PackageStructureService>().DeleteQuestion(package.Id, questions[0].Id);
            result.Refusal.Should().BeNull();
        }

        var left = await AnswersOf(factory, package.Id);
        left.Should().HaveCount(questions.Count - 1).And.NotContain(a => a.QuestionId == questions[0].Id);
    }

    [SkippableFact]
    public async Task DeleteTour_CascadesItsQuestionsAnswers()
    {
        await using var factory = CreateFactory();
        var (package, questions, admin) = await Seed(factory);
        await LockAll(factory, admin, questions);
        var tour2 = package.Tours.Single(t => t.OrderIndex == 1);

        using (var scope = factory.Services.CreateScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<PackageStructureService>().DeleteTour(package.Id, tour2.Id, [.. tour2.Questions.Select(q => q.Id)]);
            result.Refusal.Should().BeNull();
        }

        var left = await AnswersOf(factory, package.Id);
        left.Select(a => a.QuestionId).Should().BeEquivalentTo(questions.Where(q => q.TourId != tour2.Id).Select(q => q.Id));
    }

    [SkippableFact]
    public async Task DeletePackage_CascadesEveryAnswer()
    {
        await using var factory = CreateFactory();
        var (package, questions, admin) = await Seed(factory);
        await LockAll(factory, admin, questions);

        // Same EF delete as PackageService.DeletePackage: tours and questions tracked, the rest left to the cascades
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            var tracked = await db.Packages
                .Include(p => p.Tours).ThenInclude(t => t.Questions)
                .SingleAsync(p => p.Id == package.Id);
            db.Packages.Remove(tracked);
            await db.SaveChangesAsync();
        }

        (await AnswersOf(factory, package.Id)).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task DeleteUser_CascadesTheirAnswers()
    {
        await using var factory = CreateFactory();
        var (package, questions, _) = await Seed(factory);

        string userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            var user = new ApplicationUser
            {
                FirstName = "Тимчасовий",
                LastName = "Гравець",
                UserName = $"trainee-{Guid.NewGuid():N}@example.com",
                Email = $"trainee-{Guid.NewGuid():N}@example.com",
                EmailConfirmed = true
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            userId = user.Id;
        }

        await LockAll(factory, new PackageAccessContext(false, false, true, userId), questions);
        (await AnswersOf(factory, package.Id)).Should().HaveCount(questions.Count);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            await db.Users.Where(u => u.Id == userId).ExecuteDeleteAsync();
        }

        (await AnswersOf(factory, package.Id)).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task SessionLockAndVerdict_TranslateToSql()
    {
        await using var factory = CreateFactory();
        var (package, questions, admin) = await Seed(factory);

        using var scope = factory.Services.CreateScope();
        var training = scope.ServiceProvider.GetRequiredService<TrainingService>();

        (await training.Lock(admin, questions[0].Id, ["відповідь 1"], TrainingTimer.Regular, false)).Should().Be(LockResult.Locked);
        (await training.Lock(admin, questions[1].Id, ["щось інше"], TrainingTimer.Duplet, false)).Should().Be(LockResult.Locked);
        (await training.SetVerdict(admin, questions[1].Id, correct: true)).Should().BeTrue();

        var session = await training.GetSession(admin, package.Id);

        session.Should().NotBeNull();
        session!.Order.Select(q => q.QuestionId).Should().Equal(questions.Select(q => q.Id));
        session.Answers.Should().HaveCount(2);
        session.Answers[questions[0].Id].Outcome.Should().Be(TrainingAnswer.Correct);
        session.Answers[questions[1].Id].Outcome.Should().Be(TrainingAnswer.Correct);
        session.Answers[questions[1].Id].SystemOutcome.Should().Be(TrainingAnswer.NotTaken);
        session.Answers[questions[1].Id].Parts.Should().Equal("щось інше", "");
        session.Score.Should().Be(new TrainingScore(Total: 3, Played: 2, Taken: 2, PlusPoints: 0, Minuses: 0, MinusPoints: 0));
        session.ResumeAt!.QuestionId.Should().Be(questions[2].Id);
    }
}
