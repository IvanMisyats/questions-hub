using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Training;
using Xunit;

namespace QuestionsHub.UnitTests.Training;

/// <summary>Timer presets, the order of play and the score.</summary>
public class TrainingRulesTests
{
    #region Timer presets

    [Theory]
    [InlineData("Дуплет. Два запитання по 30 секунд.", TrainingTimer.Duplet)]
    [InlineData("Увага, дуплет! Перше запитання…", TrainingTimer.Duplet)]
    [InlineData("ДУПЛЕТ. Перше…", TrainingTimer.Duplet)]
    [InlineData("Бліц. Три запитання по 20 секунд.", TrainingTimer.Blitz)]
    [InlineData("Увага, бліц.", TrainingTimer.Blitz)]
    [InlineData("Блиц. Три вопроса по 20 секунд.", TrainingTimer.Blitz)]
    [InlineData("Звичайне запитання про героїню роману.", TrainingTimer.Regular)]
    [InlineData("У шаховому бліці переміг…", TrainingTimer.Regular)]          // inflected: a mention, not a preset
    [InlineData("Увага, тетрабліц. Чотири запитання.", TrainingTimer.Regular)] // four parts: no preset
    [InlineData("Дуплетом у футболі називають…", TrainingTimer.Regular)]
    [InlineData("Бліц-криг у 1940 році…", TrainingTimer.Regular)]               // hyphenated: another word
    [InlineData("Бліц-турнір з шахів…", TrainingTimer.Regular)]
    [InlineData("", TrainingTimer.Regular)]
    [InlineData(null, TrainingTimer.Regular)]
    public void Detect_Www(string? text, TrainingTimer expected) =>
        TrainingTimers.Detect(PackageType.Www, text).Should().Be(expected);

    [Fact]
    public void Detect_MentionBeyondTheOpening_DoesNotCount()
    {
        var text = new string('а', 70) + " дуплет";
        TrainingTimers.Detect(PackageType.Www, text).Should().Be(TrainingTimer.Regular);
    }

    [Fact]
    public void Detect_AnInflectedWordRunningPastTheOpening_IsNotAPreset()
    {
        // «дуплет» ends exactly at the window's edge, but the word is «дуплетом»
        var text = new string('а', 53) + " дуплетом у футболі";
        TrainingTimers.Detect(PackageType.Www, text).Should().Be(TrainingTimer.Regular);
    }

    [Fact]
    public void Detect_Shvager_AlwaysItsOwnTimer() =>
        TrainingTimers.Detect(PackageType.Shvager, "Дуплет. …").Should().Be(TrainingTimer.Shvager);

    [Theory]
    [InlineData(PackageType.Www, TrainingTimer.Blitz, TrainingTimer.Blitz)]
    [InlineData(PackageType.Www, TrainingTimer.Shvager, TrainingTimer.Regular)]
    [InlineData(PackageType.Www, (TrainingTimer)42, TrainingTimer.Regular)]
    [InlineData(PackageType.Shvager, TrainingTimer.Duplet, TrainingTimer.Shvager)]
    [InlineData(PackageType.Shvager, TrainingTimer.Shvager, TrainingTimer.Shvager)]
    public void Sanitize_KeepsOnlyWhatTheGameTypeOffers(PackageType type, TrainingTimer requested, TrainingTimer expected) =>
        TrainingTimers.Sanitize(type, requested).Should().Be(expected);

    [Fact]
    public void PhaseSeconds_AsInAnOfficialGame_WritingTimeOnceAtTheEnd()
    {
        TrainingTimers.PhaseSeconds(TrainingTimer.Regular).Should().Equal(60, 10);
        TrainingTimers.PhaseSeconds(TrainingTimer.Duplet).Should().Equal(30, 30, 10);
        TrainingTimers.PhaseSeconds(TrainingTimer.Blitz).Should().Equal(20, 20, 20, 10);
        TrainingTimers.PhaseSeconds(TrainingTimer.Shvager).Should().Equal(7, 10);
    }

    [Theory]
    [InlineData(TrainingTimer.Regular)]
    [InlineData(TrainingTimer.Duplet)]
    [InlineData(TrainingTimer.Blitz)]
    public void PhaseSeconds_OneDiscussionPhasePerAnswerField(TrainingTimer timer) =>
        (TrainingTimers.PhaseSeconds(timer).Count - 1).Should().Be(TrainingTimers.PartCount(timer),
            "training.js derives the number of answer fields from the phases");

    [Theory]
    [InlineData(TrainingTimer.Regular, "60 с, 10 с на запис")]
    [InlineData(TrainingTimer.Duplet, "30 + 30 с, 10 с на запис")]
    [InlineData(TrainingTimer.Blitz, "20 + 20 + 20 с, 10 с на запис")]
    [InlineData(TrainingTimer.Shvager, "7 с, щоб натиснути «Відповідаю», 10 с на відповідь")]
    public void Labels_Hint(TrainingTimer timer, string expected) =>
        QuestionsHub.Blazor.Utils.TrainingTimerLabels.Hint(timer).Should().Be(expected);

    [Theory]
    [InlineData(TrainingTimer.Regular, 60)]
    [InlineData(TrainingTimer.Duplet, 60)]
    [InlineData(TrainingTimer.Blitz, 60)]
    [InlineData(TrainingTimer.Shvager, 7)]
    public void Labels_FirstSeconds_TheWholeMinuteForEveryWwwPreset(TrainingTimer timer, int expected) =>
        QuestionsHub.Blazor.Utils.TrainingTimerLabels.FirstSeconds(timer).Should().Be(expected);

    [Theory]
    [InlineData(-50, "−50")]
    [InlineData(0, "0")]
    [InlineData(120, "120")]
    public void Labels_Points_RealMinusSign(int points, string expected) =>
        QuestionsHub.Blazor.Utils.TrainingTimerLabels.Points(points).Should().Be(expected);

    [Theory]
    [InlineData(30, "+30")]
    [InlineData(-30, "−30")]
    [InlineData(0, "0")]
    public void Labels_Signed(int points, string expected) =>
        QuestionsHub.Blazor.Utils.TrainingTimerLabels.Signed(points).Should().Be(expected);

    [Theory]
    [InlineData(TrainingTimer.Regular, 1)]
    [InlineData(TrainingTimer.Duplet, 2)]
    [InlineData(TrainingTimer.Blitz, 3)]
    [InlineData(TrainingTimer.Shvager, 1)]
    public void PartCount(TrainingTimer timer, int expected) =>
        TrainingTimers.PartCount(timer).Should().Be(expected);

    #endregion

    #region Order of play

    private static Tour Tour(int id, string number, TourType type, int orderIndex, params (int Id, string Number)[] questions) => new()
    {
        Id = id,
        Number = number,
        Type = type,
        OrderIndex = orderIndex,
        Questions = questions
            .Select((q, i) => new Question { Id = q.Id, Number = q.Number, OrderIndex = i, Text = "", Answer = "" })
            .Reverse() // stored order must not matter
            .ToList()
    };

    [Fact]
    public void Order_Www_WarmupFirst_ShootoutLast_OnlyRegularScored()
    {
        var tours = new[]
        {
            Tour(3, "П", TourType.Shootout, 0, (31, "1")),
            Tour(2, "2", TourType.Regular, 1, (21, "3"), (22, "4")),
            Tour(1, "1", TourType.Regular, 2, (11, "1"), (12, "2")),
            Tour(0, "0", TourType.Warmup, 3, (1, "0"))
        };

        var order = TrainingOrder.Build(PackageType.Www, tours);

        order.Select(q => q.QuestionId).Should().Equal(1, 11, 12, 21, 22, 31);
        order.Where(q => q.Scored).Select(q => q.QuestionId).Should().Equal(11, 12, 21, 22);
        order.Should().OnlyContain(q => q.Value == null);
        order.Single(q => q.QuestionId == 21).TourId.Should().Be(2);
    }

    [Fact]
    public void Order_Shvager_ThemesByPosition_OnlyPlayableThemes_ValuesFromNumbers()
    {
        var tours = new[]
        {
            Tour(2, "2", TourType.Regular, 1, (21, "10"), (22, "20")),
            Tour(9, "3", TourType.Regular, 2, (91, "10-30"), (92, "40-50")),
            Tour(8, "4", TourType.Regular, 3, (81, "10"), (82, "0")),
            Tour(1, "1", TourType.Regular, 0, (11, "10"), (12, "20"), (13, "30"), (14, "40"), (15, "50"))
        };

        var order = TrainingOrder.Build(PackageType.Shvager, tours);

        order.Select(q => q.QuestionId).Should().Equal(11, 12, 13, 14, 15, 21, 22);
        order.Should().OnlyContain(q => q.Scored);
        order.Select(q => q.Value).Should().Equal(10, 20, 30, 40, 50, 10, 20);
    }

    [Theory]
    [InlineData(true, "10", "20", "30", "40", "50")]
    [InlineData(true, "10", "20", "30", "40")]          // short of five: still played
    [InlineData(true, " 100", "200")]
    [InlineData(false, "10-30", "40-50")]               // reserve theme
    [InlineData(false, "10", "20", "30-40")]            // mixed reserve theme
    [InlineData(false, "10", "20", "0")]                // a placeholder value: unfinished
    [InlineData(false, "10", "")]
    [InlineData(false)]                                 // empty theme
    public void IsPlayableTheme(bool expected, params string[] values) =>
        TrainingOrder.IsPlayableTheme(values).Should().Be(expected);

    #endregion

    #region Score

    [Fact]
    public void Score_Www_CountsTakenScoredQuestions_FinishedWithoutWarmupAndShootout()
    {
        var order = new[]
        {
            new TrainingQuestion(1, "0", 0, Scored: false, null),
            new TrainingQuestion(11, "1", 1, Scored: true, null),
            new TrainingQuestion(12, "2", 1, Scored: true, null),
            new TrainingQuestion(31, "1", 3, Scored: false, null)
        };

        var partial = TrainingScore.Compute(order, new Dictionary<int, int> { [1] = 1, [11] = 1 });
        partial.Should().Be(new TrainingScore(Total: 2, Played: 1, Taken: 1, PlusPoints: 0, Minuses: 0, MinusPoints: 0));
        partial.Finished.Should().BeFalse();

        var finished = TrainingScore.Compute(order, new Dictionary<int, int> { [11] = 1, [12] = 0 });
        finished.Played.Should().Be(2);
        finished.Taken.Should().Be(1);
        finished.Finished.Should().BeTrue("the unscored warm-up and shoot-out don't keep a run open");
    }

    [Fact]
    public void Score_Shvager_SumsPlusesAndMinuses()
    {
        var order = new[]
        {
            new TrainingQuestion(1, "10", 1, true, 10),
            new TrainingQuestion(2, "20", 1, true, 20),
            new TrainingQuestion(3, "30", 1, true, 30),
            new TrainingQuestion(4, "40", 1, true, 40),
            new TrainingQuestion(5, "50", 1, true, 50)
        };

        var score = TrainingScore.Compute(order, new Dictionary<int, int>
        {
            [1] = TrainingAnswer.Correct,
            [2] = TrainingAnswer.Wrong,
            [3] = TrainingAnswer.NotTaken,
            [5] = TrainingAnswer.Correct
        });

        score.Should().Be(new TrainingScore(Total: 5, Played: 4, Taken: 2, PlusPoints: 60, Minuses: 1, MinusPoints: 20));
        score.Points.Should().Be(40);
    }

    [Fact]
    public void Score_NothingToScore_NeverFinished()
    {
        var order = new[] { new TrainingQuestion(1, "0", 0, Scored: false, null) };
        TrainingScore.Compute(order, new Dictionary<int, int> { [1] = 1 }).Finished.Should().BeFalse();
        TrainingScore.Compute([], new Dictionary<int, int>()).Finished.Should().BeFalse();
    }

    [Fact]
    public void Score_AnswersOutsideTheOrder_AreIgnored()
    {
        var order = new[] { new TrainingQuestion(1, "1", 1, true, null) };
        var score = TrainingScore.Compute(order, new Dictionary<int, int> { [99] = 1 });
        score.Played.Should().Be(0);
        score.Taken.Should().Be(0);
    }

    #endregion
}
