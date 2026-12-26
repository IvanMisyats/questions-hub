using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Training;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// TrainingService: locking an answer and judging it, the verdict of the player, the order and the score of a session, who may train.
/// Concurrent locks and cascades: <see cref="TrainingPostgresTests"/>.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class TrainingServicePostgresTests
{
    private readonly PostgresContexts _dbFactory;
    private readonly MutableTimeProvider _clock = new(new DateTimeOffset(2026, 12, 15, 20, 0, 0, TimeSpan.Zero));
    private readonly TrainingService _service;

    public TrainingServicePostgresTests(PostgresFixture database)
    {
        _dbFactory = database.EmptyDatabase("someone-else");
        _service = new TrainingService(_dbFactory, _clock);
    }

    #region Lock — ЩДК

    [SkippableFact]
    public async Task Lock_MatchingAnswer_StoredAsTaken_BySystem()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();

        var result = await _service.Lock(user, pkg.Q1, ["  кобзар "], TrainingTimer.Regular, pressed: false);

        result.Should().Be(LockResult.Locked);
        var answer = (await LoadAnswers()).Single();
        answer.UserId.Should().Be(user.UserId);
        answer.PackageId.Should().Be(pkg.PackageId);
        answer.QuestionId.Should().Be(pkg.Q1);
        answer.Answer.Should().Be("кобзар");
        answer.Outcome.Should().Be(TrainingAnswer.Correct);
        answer.SystemOutcome.Should().Be(TrainingAnswer.Correct);
        answer.Timer.Should().Be(TrainingTimer.Regular);
        answer.AnsweredAt.Should().Be(_clock.Now.UtcDateTime);
    }

    [SkippableFact]
    public async Task Lock_OtherAnswer_NotTaken()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();

        await _service.Lock(user, pkg.Q1, ["Заповіт"], TrainingTimer.Regular, false);

        var answer = (await LoadAnswers()).Single();
        answer.Outcome.Should().Be(TrainingAnswer.NotTaken);
        answer.SystemOutcome.Should().Be(TrainingAnswer.NotTaken);
    }

    [SkippableFact]
    public async Task Lock_Blank_StoredEmpty_NotTaken()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();

        (await _service.Lock(user, pkg.Q1, [null], TrainingTimer.Regular, false)).Should().Be(LockResult.Locked);

        var answer = (await LoadAnswers()).Single();
        answer.Answer.Should().BeEmpty();
        answer.Outcome.Should().Be(TrainingAnswer.NotTaken);
    }

    [SkippableFact]
    public async Task Lock_Twice_FirstWriteWins()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();

        await _service.Lock(user, pkg.Q1, ["Заповіт"], TrainingTimer.Regular, false);
        var second = await _service.Lock(user, pkg.Q1, ["Кобзар"], TrainingTimer.Regular, false);

        second.Should().Be(LockResult.AlreadyLocked);
        var answer = (await LoadAnswers()).Single();
        answer.Answer.Should().Be("Заповіт");
        answer.Outcome.Should().Be(TrainingAnswer.NotTaken);
    }

    [SkippableFact]
    public async Task Lock_SameQuestion_TwoUsers_EachKeepsTheirOwn()
    {
        var first = await CreateUser();
        var second = await CreateUser();
        var pkg = await CreateWwwPackage();

        await _service.Lock(first, pkg.Q1, ["Кобзар"], TrainingTimer.Regular, false);
        (await _service.Lock(second, pkg.Q1, ["Заповіт"], TrainingTimer.Regular, false)).Should().Be(LockResult.Locked);

        (await LoadAnswers()).Should().HaveCount(2);
    }

    [SkippableFact]
    public async Task Lock_Duplet_JoinsPartsAndJudgesEachPart()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();

        await _service.Lock(user, pkg.Duplet, ["Кирило", "Мефодій", "ignored third part"], TrainingTimer.Duplet, false);

        var answer = (await LoadAnswers()).Single();
        answer.Answer.Should().Be("Кирило\nМефодій");
        answer.Parts.Should().Equal("Кирило", "Мефодій");
        answer.Timer.Should().Be(TrainingTimer.Duplet);
        answer.Outcome.Should().Be(TrainingAnswer.Correct);
    }

    [SkippableFact]
    public async Task Lock_Duplet_Blank_KeepsOneLinePerPart()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();

        await _service.Lock(user, pkg.Duplet, [null, " "], TrainingTimer.Duplet, false);

        var answer = (await LoadAnswers()).Single();
        answer.Answer.Should().Be("\n");
        answer.Parts.Should().Equal("", "");
        answer.Outcome.Should().Be(TrainingAnswer.NotTaken);
    }

    [SkippableFact]
    public async Task Lock_Rejected_NotTaken()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();

        await _service.Lock(user, pkg.Q2, ["Гайдамаки"], TrainingTimer.Regular, false);
        await _service.Lock(user, pkg.Q1, ["Заповіт"], TrainingTimer.Regular, false);

        var answers = await LoadAnswers();
        answers.Single(a => a.QuestionId == pkg.Q2).Outcome.Should().Be(TrainingAnswer.Correct);
        answers.Single(a => a.QuestionId == pkg.Q1).Outcome.Should().Be(TrainingAnswer.NotTaken, "«Заповіт» is a Незалік");
    }

    [SkippableFact]
    public async Task Lock_CutNeverSplitsASurrogatePair_AndNulBecomesASpace()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();
        var emojiAtTheCut = new string('я', TrainingAnswer.MaxPartLength - 1) + "😀" + "хвіст";

        await _service.Lock(user, pkg.Duplet, ["a\0b", emojiAtTheCut], TrainingTimer.Duplet, false);

        var answer = (await LoadAnswers()).Single();
        answer.Parts[0].Should().Be("a b");
        answer.Parts[1].Should().HaveLength(TrainingAnswer.MaxPartLength - 1);
        answer.Parts[1].Any(char.IsSurrogate).Should().BeFalse("a lone surrogate fails the UTF-8 insert");
    }

    [SkippableFact]
    public async Task Lock_Duplet_MissingPart_PaddedAndNotTaken()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();

        await _service.Lock(user, pkg.Duplet, ["Кирило"], TrainingTimer.Duplet, false);

        var answer = (await LoadAnswers()).Single();
        answer.Parts.Should().Equal("Кирило", "");
        answer.Outcome.Should().Be(TrainingAnswer.NotTaken);
    }

    [SkippableFact]
    public async Task Lock_CleansParts_OneLineAndCapped()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();
        var tooLong = new string('я', TrainingAnswer.MaxPartLength + 50);

        await _service.Lock(user, pkg.Duplet, ["Ки\r\nрило", tooLong], TrainingTimer.Duplet, false);

        var answer = (await LoadAnswers()).Single();
        answer.Parts[0].Should().Be("Ки  рило");
        answer.Parts[1].Should().HaveLength(TrainingAnswer.MaxPartLength);
        answer.Answer.Length.Should().BeLessThanOrEqualTo(TrainingAnswer.MaxAnswerLength);
    }

    [SkippableFact]
    public async Task Lock_TimerTheGameTypeDoesNotOffer_StoredAsItsDefault()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();

        await _service.Lock(user, pkg.Q1, ["Кобзар"], TrainingTimer.Shvager, pressed: false);

        var answer = (await LoadAnswers()).Single();
        answer.Timer.Should().Be(TrainingTimer.Regular);
        answer.Outcome.Should().Be(TrainingAnswer.Correct, "pressed means nothing for ЩДК");
    }

    [SkippableFact]
    public async Task Lock_AndVerdict_UnderAnotherPackage_NotFound()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();
        var other = await CreateWwwPackage();

        (await _service.Lock(user, pkg.Q1, ["Кобзар"], TrainingTimer.Regular, false, packageId: other.PackageId))
            .Should().Be(LockResult.NotFound);
        (await LoadAnswers()).Should().BeEmpty();

        await _service.Lock(user, pkg.Q1, ["Кобзар"], TrainingTimer.Regular, false, packageId: pkg.PackageId);
        (await _service.SetVerdict(user, pkg.Q1, correct: false, packageId: other.PackageId)).Should().BeFalse();
        (await LoadAnswers()).Single().Outcome.Should().Be(TrainingAnswer.Correct);
    }

    [SkippableFact]
    public async Task Lock_UnknownQuestion_NotFound()
    {
        var user = await CreateUser();
        (await _service.Lock(user, 12345, ["x"], TrainingTimer.Regular, false)).Should().Be(LockResult.NotFound);
        (await LoadAnswers()).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Lock_PackageTheUserCannotView_NotFound()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage(status: PackageStatus.Draft, ownerId: "someone-else");

        (await _service.Lock(user, pkg.Q1, ["Кобзар"], TrainingTimer.Regular, false)).Should().Be(LockResult.NotFound);
        (await LoadAnswers()).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Lock_OwnDraft_Allowed()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage(status: PackageStatus.Draft, ownerId: user.UserId);

        (await _service.Lock(user, pkg.Q1, ["Кобзар"], TrainingTimer.Regular, false)).Should().Be(LockResult.Locked);
    }

    [SkippableFact]
    public async Task Lock_AnonymousOrUnverified_NotFound()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();
        var anonymous = new PackageAccessContext(false, false, false, null);
        var unverified = user with { HasVerifiedEmail = false };

        (await _service.Lock(anonymous, pkg.Q1, ["Кобзар"], TrainingTimer.Regular, false)).Should().Be(LockResult.NotFound);
        (await _service.Lock(unverified, pkg.Q1, ["Кобзар"], TrainingTimer.Regular, false)).Should().Be(LockResult.NotFound);
        (await LoadAnswers()).Should().BeEmpty();
    }

    #endregion

    #region Lock — Своя гра

    [SkippableFact]
    public async Task Lock_Shvager_NotPressed_IsAPass_WhateverWasTyped()
    {
        var user = await CreateUser();
        var pkg = await CreateShvagerPackage();

        await _service.Lock(user, pkg.Q10, ["крашанки"], TrainingTimer.Shvager, pressed: false);

        var answer = (await LoadAnswers()).Single();
        answer.Answer.Should().BeEmpty();
        answer.Outcome.Should().Be(TrainingAnswer.NotTaken);
        answer.SystemOutcome.Should().Be(TrainingAnswer.NotTaken);
        answer.Timer.Should().Be(TrainingTimer.Shvager);
    }

    [SkippableTheory]
    [InlineData("Крашанки", TrainingAnswer.Correct)]
    [InlineData("писанки", TrainingAnswer.Wrong)]
    [InlineData("", TrainingAnswer.Wrong)]
    public async Task Lock_Shvager_Pressed_RightOrWrong(string typed, int expected)
    {
        var user = await CreateUser();
        var pkg = await CreateShvagerPackage();

        await _service.Lock(user, pkg.Q10, [typed], TrainingTimer.Regular, pressed: true);

        var answer = (await LoadAnswers()).Single();
        answer.Outcome.Should().Be(expected);
        answer.Timer.Should().Be(TrainingTimer.Shvager);
    }

    [SkippableFact]
    public async Task Lock_Shvager_ReserveTheme_NotFound()
    {
        var user = await CreateUser();
        var pkg = await CreateShvagerPackage();

        (await _service.Lock(user, pkg.Reserve, ["x"], TrainingTimer.Shvager, true)).Should().Be(LockResult.NotFound);
    }

    #endregion

    #region Verdict

    [SkippableFact]
    public async Task SetVerdict_Www_OverridesBothWays_SystemOutcomeKept()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();
        await _service.Lock(user, pkg.Q1, ["Кобзар Шевченка"], TrainingTimer.Regular, false);

        (await _service.SetVerdict(user, pkg.Q1, correct: true)).Should().BeTrue();
        var overridden = (await LoadAnswers()).Single();
        overridden.Outcome.Should().Be(TrainingAnswer.Correct);
        overridden.SystemOutcome.Should().Be(TrainingAnswer.NotTaken);
        overridden.Answer.Should().Be("Кобзар Шевченка");

        await _service.SetVerdict(user, pkg.Q1, correct: false);
        (await LoadAnswers()).Single().Outcome.Should().Be(TrainingAnswer.NotTaken);
    }

    [SkippableFact]
    public async Task SetVerdict_Shvager_WrongBecomesRight_AndBack()
    {
        var user = await CreateUser();
        var pkg = await CreateShvagerPackage();
        await _service.Lock(user, pkg.Q10, ["крашанка"], TrainingTimer.Shvager, pressed: true);

        await _service.SetVerdict(user, pkg.Q10, correct: true);
        (await LoadAnswers()).Single().Outcome.Should().Be(TrainingAnswer.Correct);

        await _service.SetVerdict(user, pkg.Q10, correct: false);
        (await LoadAnswers()).Single().Outcome.Should().Be(TrainingAnswer.Wrong);
    }

    [SkippableFact]
    public async Task SetVerdict_Shvager_PassStaysAPass()
    {
        var user = await CreateUser();
        var pkg = await CreateShvagerPackage();
        await _service.Lock(user, pkg.Q10, [""], TrainingTimer.Shvager, pressed: false);

        (await _service.SetVerdict(user, pkg.Q10, correct: true)).Should().BeTrue();
        (await LoadAnswers()).Single().Outcome.Should().Be(TrainingAnswer.NotTaken);
    }

    [SkippableFact]
    public async Task SetVerdict_NoAnswer_OrSomeoneElses_False()
    {
        var owner = await CreateUser();
        var other = await CreateUser();
        var pkg = await CreateWwwPackage();
        await _service.Lock(owner, pkg.Q1, ["Заповіт"], TrainingTimer.Regular, false);

        (await _service.SetVerdict(other, pkg.Q1, correct: true)).Should().BeFalse();
        (await _service.SetVerdict(owner, pkg.Q2, correct: true)).Should().BeFalse();
        (await LoadAnswers()).Single().Outcome.Should().Be(TrainingAnswer.NotTaken);
    }

    [SkippableFact]
    public async Task SetVerdict_PackageNoLongerVisible_False()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();
        await _service.Lock(user, pkg.Q1, ["Заповіт"], TrainingTimer.Regular, false);
        await SetStatus(pkg.PackageId, PackageStatus.Draft);

        (await _service.SetVerdict(user, pkg.Q1, correct: true)).Should().BeFalse();
        (await LoadAnswers()).Single().Outcome.Should().Be(TrainingAnswer.NotTaken);
    }

    #endregion

    #region Session

    [SkippableFact]
    public async Task GetOutcomes_TheUsersOwnVerdictsInThatPackage()
    {
        var user = await CreateUser();
        var other = await CreateUser();
        var pkg = await CreateWwwPackage();
        await _service.Lock(user, pkg.Q1, ["Кобзар"], TrainingTimer.Regular, false);
        await _service.Lock(user, pkg.Q2, ["ні"], TrainingTimer.Regular, false);
        await _service.Lock(other, pkg.Duplet, ["x"], TrainingTimer.Regular, false);

        var outcomes = await _service.GetOutcomes(user, pkg.PackageId);

        outcomes.Should().BeEquivalentTo(new Dictionary<int, int>
        {
            [pkg.Q1] = TrainingAnswer.Correct,
            [pkg.Q2] = TrainingAnswer.NotTaken
        });
        (await _service.GetOutcomes(user with { HasVerifiedEmail = false }, pkg.PackageId)).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task HasStarted_OnlyAfterTheUsersOwnLockInThatPackage()
    {
        var user = await CreateUser();
        var other = await CreateUser();
        var pkg = await CreateWwwPackage();
        var second = await CreateWwwPackage();

        (await _service.HasStarted(user, pkg.PackageId)).Should().BeFalse();

        await _service.Lock(other, pkg.Q1, ["x"], TrainingTimer.Regular, false);
        (await _service.HasStarted(user, pkg.PackageId)).Should().BeFalse("another user's answer is theirs");

        await _service.Lock(user, pkg.Q1, ["x"], TrainingTimer.Regular, false);
        (await _service.HasStarted(user, pkg.PackageId)).Should().BeTrue();
        (await _service.HasStarted(user, second.PackageId)).Should().BeFalse();
        (await _service.HasStarted(user with { HasVerifiedEmail = false }, pkg.PackageId)).Should().BeFalse();
        (await _service.HasStarted(new PackageAccessContext(false, false, false, null), pkg.PackageId)).Should().BeFalse();
    }

    [SkippableFact]
    public async Task GetSession_OrderAnswersAndScore_OnlyTheUsersOwn()
    {
        var user = await CreateUser();
        var other = await CreateUser();
        var pkg = await CreateWwwPackage();
        await _service.Lock(user, pkg.Warmup, ["x"], TrainingTimer.Regular, false);
        await _service.Lock(user, pkg.Q1, ["Кобзар"], TrainingTimer.Regular, false);
        await _service.Lock(other, pkg.Q2, ["Гайдамаки"], TrainingTimer.Regular, false);

        var session = await _service.GetSession(user, pkg.PackageId);

        session.Should().NotBeNull();
        session!.Title.Should().Be("Пакет");
        session.Type.Should().Be(PackageType.Www);
        session.Order.Select(q => q.QuestionId).Should().Equal(pkg.Warmup, pkg.Q1, pkg.Q2, pkg.Duplet);
        session.Tours.Select(t => t.Number).Should().Equal("0", "1");
        session.Answers.Keys.Should().BeEquivalentTo([pkg.Warmup, pkg.Q1]);
        session.ResumeAt!.QuestionId.Should().Be(pkg.Q2, "another user's answer doesn't count");
        session.Score.Should().Be(new TrainingScore(Total: 3, Played: 1, Taken: 1, PlusPoints: 0, Minuses: 0, MinusPoints: 0));
    }

    [SkippableFact]
    public async Task ResumeAt_FreshRun_StartsWithTheWarmup()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();

        var session = await _service.GetSession(user, pkg.PackageId);

        session!.ResumeAt!.QuestionId.Should().Be(pkg.Warmup);
        session.Score.Finished.Should().BeFalse();
    }

    [SkippableFact]
    public async Task ResumeAt_SkippedWarmup_ContinuesAfterTheLastPlayed()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();
        await _service.Lock(user, pkg.Q1, ["x"], TrainingTimer.Regular, false);

        var session = await _service.GetSession(user, pkg.PackageId);

        session!.ResumeAt!.QuestionId.Should().Be(pkg.Q2, "the skipped warm-up isn't forced back");
    }

    [SkippableFact]
    public async Task ResumeAt_JumpedAhead_ReturnsToTheFirstSkippedScoredQuestion()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();
        await _service.Lock(user, pkg.Duplet, ["x"], TrainingTimer.Regular, false);

        var session = await _service.GetSession(user, pkg.PackageId);

        session!.ResumeAt!.QuestionId.Should().Be(pkg.Q1);
    }

    [SkippableFact]
    public async Task ResumeAt_AllScoredPlayed_NullAndFinished_EvenWithTheWarmupSkipped()
    {
        var user = await CreateUser();
        var pkg = await CreateWwwPackage();
        foreach (var id in new[] { pkg.Q1, pkg.Q2, pkg.Duplet })
            await _service.Lock(user, id, ["x"], TrainingTimer.Regular, false);

        var session = await _service.GetSession(user, pkg.PackageId);

        session!.ResumeAt.Should().BeNull();
        session.Score.Finished.Should().BeTrue();
        session.IsUnplayed(session.Order[0]).Should().BeTrue("the warm-up is still there to play");
    }

    [SkippableFact]
    public async Task GetSession_TourWithBlocks_FollowsThePackagePage()
    {
        var user = await CreateUser();
        int packageId, inSecondBlock, inFirstBlock, outsideBlocks;
        using (var context = _dbFactory.CreateDbContext())
        {
            var first = new Block { OrderIndex = 0 };
            var second = new Block { OrderIndex = 1 };
            var orphan = new Question { Number = "1", Text = "т", Answer = "в", OrderIndex = 0 };
            var b2 = new Question { Number = "2", Text = "т", Answer = "в", OrderIndex = 1, Block = second };
            var b1 = new Question { Number = "3", Text = "т", Answer = "в", OrderIndex = 2, Block = first };
            var package = new Package
            {
                Title = "Блоки",
                Status = PackageStatus.Published,
                Tours = [new Tour { Number = "1", Blocks = [first, second], Questions = [orphan, b2, b1] }]
            };
            context.Packages.Add(package);
            await context.SaveChangesAsync();
            (packageId, inSecondBlock, inFirstBlock, outsideBlocks) = (package.Id, b2.Id, b1.Id, orphan.Id);
        }

        var session = await _service.GetSession(user, packageId);

        session!.Order.Select(q => q.QuestionId).Should().Equal(inFirstBlock, inSecondBlock, outsideBlocks);
    }

    [SkippableFact]
    public async Task GetSession_Shvager_ToursOnlyThoseWithOfferedQuestions()
    {
        var user = await CreateUser();
        var pkg = await CreateShvagerPackage();

        var session = await _service.GetSession(user, pkg.PackageId);

        session!.Tours.Select(t => t.Title).Should().Equal("Жереб");
    }

    [SkippableFact]
    public async Task GetSession_Stages_AStageWithoutAnOfferedFirstTheme_StartsAtItsFirstOfferedOne()
    {
        var user = await CreateUser();
        Question Scored(string text) => new() { Number = "10", Text = text, Answer = "так" };
        Question Reserve(string text) => new() { Number = "10-30", Text = text, Answer = "так" };
        int packageId;
        using (var context = _dbFactory.CreateDbContext())
        {
            var package = new Package
            {
                Title = "Своя гра", Type = PackageType.Shvager, Status = PackageStatus.Published,
                Tours =
                [
                    new Tour { Number = "1", Title = "А", Stage = "Етап 1", OrderIndex = 0, Questions = [Scored("а")] },
                    new Tour { Number = "2", Title = "Запас", Stage = "Етап 2", OrderIndex = 1, Questions = [Reserve("б")] },
                    new Tour { Number = "3", Title = "В", OrderIndex = 2, Questions = [Scored("в")] },
                    new Tour { Number = "4", Title = "Г", OrderIndex = 3, Questions = [Scored("г")] },
                    new Tour { Number = "5", Title = "Запас 2", Stage = "Запасні", OrderIndex = 4, Questions = [Reserve("ґ")] }
                ]
            };
            context.Packages.Add(package);
            await context.SaveChangesAsync();
            packageId = package.Id;
        }

        var session = await _service.GetSession(user, packageId);

        session!.Tours.Select(t => (t.Title, t.Stage)).Should().Equal(("А", "Етап 1"), ("В", "Етап 2"), ("Г", null));
    }

    [SkippableFact]
    public async Task GetSession_Invisible_OrCannotTrain_Null()
    {
        var user = await CreateUser();
        var hidden = await CreateWwwPackage(status: PackageStatus.Draft, ownerId: "someone-else");
        var visible = await CreateWwwPackage();

        (await _service.GetSession(user, hidden.PackageId)).Should().BeNull();
        (await _service.GetSession(user, 9999)).Should().BeNull();
        (await _service.GetSession(user with { HasVerifiedEmail = false }, visible.PackageId)).Should().BeNull();
        (await _service.GetSession(new PackageAccessContext(false, false, false, null), visible.PackageId)).Should().BeNull();
    }

    [SkippableFact]
    public async Task GetSession_Shvager_LeavesReserveThemeOut_ScoresValues()
    {
        var user = await CreateUser();
        var pkg = await CreateShvagerPackage();
        await _service.Lock(user, pkg.Q10, ["Крашанки"], TrainingTimer.Shvager, true);
        await _service.Lock(user, pkg.Q20, ["ні"], TrainingTimer.Shvager, true);

        var session = await _service.GetSession(user, pkg.PackageId);

        session!.Order.Select(q => q.QuestionId).Should().Equal(pkg.Q10, pkg.Q20);
        session.Score.Should().Be(new TrainingScore(Total: 2, Played: 2, Taken: 1, PlusPoints: 10, Minuses: 1, MinusPoints: 20));
        session.Score.Points.Should().Be(-10);
    }

    #endregion

    #region Helpers

    private sealed record WwwPackage(int PackageId, int Warmup, int Q1, int Q2, int Duplet);

    private sealed record ShvagerPackage(int PackageId, int Q10, int Q20, int Reserve);

    private async Task<PackageAccessContext> CreateUser()
    {
        using var context = _dbFactory.CreateDbContext();
        var user = new ApplicationUser
        {
            FirstName = "Ірина",
            LastName = "Тестова",
            UserName = Guid.NewGuid().ToString(),
            EmailConfirmed = true
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();
        return new PackageAccessContext(IsAdmin: false, IsEditor: false, HasVerifiedEmail: true, UserId: user.Id);
    }

    private async Task<WwwPackage> CreateWwwPackage(PackageStatus status = PackageStatus.Published, string? ownerId = null)
    {
        using var context = _dbFactory.CreateDbContext();
        var warmup = new Question { Number = "0", Text = "Розминка", Answer = "Розминка" };
        var q1 = new Question { Number = "1", Text = "Збірка поезій", Answer = "Кобзар", RejectedAnswers = "Заповіт", OrderIndex = 0 };
        var q2 = new Question { Number = "2", Text = "Поема", Answer = "Гайдамаки", OrderIndex = 1 };
        var duplet = new Question
        {
            Number = "3",
            Text = "Дуплет. Двоє братів.",
            Answer = "1. Кирило. 2. Мефодій.",
            OrderIndex = 2
        };
        var package = new Package
        {
            Title = "Пакет",
            Type = PackageType.Www,
            Status = status,
            OwnerId = ownerId,
            Tours =
            [
                new Tour { Number = "1", OrderIndex = 1, Questions = [q1, q2, duplet] },
                new Tour { Number = "0", OrderIndex = 0, Type = TourType.Warmup, Questions = [warmup] }
            ]
        };
        context.Packages.Add(package);
        await context.SaveChangesAsync();
        return new WwwPackage(package.Id, warmup.Id, q1.Id, q2.Id, duplet.Id);
    }

    private async Task<ShvagerPackage> CreateShvagerPackage()
    {
        using var context = _dbFactory.CreateDbContext();
        var q10 = new Question { Number = "10", Text = "Ці предмети", Answer = "крашанки", OrderIndex = 0 };
        var q20 = new Question { Number = "20", Text = "Друге", Answer = "так", OrderIndex = 1 };
        var reserve = new Question { Number = "10-30", Text = "Запасне", Answer = "запас", OrderIndex = 0 };
        var package = new Package
        {
            Title = "Своя гра",
            Type = PackageType.Shvager,
            Status = PackageStatus.Published,
            Tours =
            [
                new Tour { Number = "1", Title = "Жереб", OrderIndex = 0, Questions = [q10, q20] },
                new Tour { Number = "2", Title = "Запас", OrderIndex = 1, Questions = [reserve] }
            ]
        };
        context.Packages.Add(package);
        await context.SaveChangesAsync();
        return new ShvagerPackage(package.Id, q10.Id, q20.Id, reserve.Id);
    }

    private async Task SetStatus(int packageId, PackageStatus status)
    {
        using var context = _dbFactory.CreateDbContext();
        var package = await context.Packages.SingleAsync(p => p.Id == packageId);
        package.Status = status;
        await context.SaveChangesAsync();
    }

    private async Task<List<TrainingAnswer>> LoadAnswers()
    {
        using var context = _dbFactory.CreateDbContext();
        return await context.TrainingAnswers.AsNoTracking().ToListAsync();
    }

    #endregion
}
