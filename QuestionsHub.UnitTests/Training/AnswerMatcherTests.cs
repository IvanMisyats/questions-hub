using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Training;
using Xunit;

namespace QuestionsHub.UnitTests.Training;

public class AnswerMatcherTests
{
    private static bool MatchesOne(string typed, string answer, string? accepted = null, string? rejected = null) =>
        AnswerMatcher.Matches([typed], answer, accepted, rejected);

    #region Normalisation

    [Theory]
    [InlineData("Дорога з жовтої цегли", "дорога з жовтої цегли.")]
    [InlineData("«Кобзар»", "Кобзар")]
    [InlineData("  кобзар  ", "Кобзар")]
    [InlineData("Нью Йорк", "Нью-Йорк")]
    [InlineData("нью—йорк", "Нью-Йорк")]
    [InlineData("пять", "п'ять")]
    [InlineData("п’ять", "пʼять")]
    [InlineData("Гори", "Го́ри")]               // stress mark (U+0301) in the stored answer
    [InlineData("гудзик", "ґудзик")]
    [InlineData("елка", "ёлка")]
    [InlineData("Ейфелева вежа!", "Ейфелева   вежа")]
    public void Matches_AnswerAfterNormalisation(string typed, string answer) =>
        MatchesOne(typed, answer).Should().BeTrue();

    [Theory]
    [InlineData("чаи", "чай")]                  // й and ї survive the stress-mark removal
    [InlineData("киів", "Київ")]
    [InlineData("дорога", "дорога з жовтої цегли")]
    [InlineData("дорога з жовтої цегли ", "дорога з жовтої")]
    public void DoesNotMatch_DifferentWords(string typed, string answer) =>
        MatchesOne(typed, answer).Should().BeFalse();

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    public void EmptyAnswer_NeverMatches(string typed)
    {
        MatchesOne(typed, "Відповідь").Should().BeFalse();
        MatchesOne(typed, "...").Should().BeFalse("an answer of punctuation only must not approve a blank");
    }

    #endregion

    #region Optional parts in brackets

    [Theory]
    [InlineData("Олександр Сергійович Пушкін")]
    [InlineData("Олександр Пушкін")]
    public void SquareBrackets_AreOptional(string typed) =>
        MatchesOne(typed, "Олександр [Сергійович] Пушкін").Should().BeTrue();

    [Fact]
    public void RoundBrackets_ArePartOfTheAnswer()
    {
        // Round brackets usually clarify — «шапка» alone may be exactly what the editors reject
        MatchesOne("Шапка Мономаха", "Шапка (Мономаха)").Should().BeTrue();
        MatchesOne("Шапка", "Шапка (Мономаха)").Should().BeFalse();
    }

    #endregion

    #region Незалік

    [Fact]
    public void Rejected_NeverApproved_EvenWhenItMatchesAnOptionalForm() =>
        MatchesOne("Пушкін", "[Олександр] Пушкін", rejected: "Пушкін").Should().BeFalse();

    [Fact]
    public void Rejected_SplitLikeAccepted_OtherAnswersStillApproved()
    {
        MatchesOne("цегла", "жовта цегла", "цегла; жовта цегла", "цегла; камінь").Should().BeFalse();
        MatchesOne("жовта цегла", "жовта цегла", "цегла; жовта цегла", "цегла; камінь").Should().BeTrue();
    }

    [Fact]
    public void Duplet_NumberedRejected_AppliesToItsPart()
    {
        const string answer = "1. Кирило. 2. Мефодій.";
        AnswerMatcher.Matches(["Кирило", "Мефодій"], answer, "1. Костянтин", "1. Кирило").Should().BeFalse();
        AnswerMatcher.Matches(["Костянтин", "Мефодій"], answer, "1. Костянтин", "1. Кирило").Should().BeTrue();
    }

    [Fact]
    public void Duplet_MalformedNumberedRejected_NeverApproves() =>
        AnswerMatcher.Matches(["Кирило", "Мефодій"], "1. Кирило. 2. Мефодій.", null, "1. Філософ. 1. Костянтин").Should().BeFalse();

    [Fact]
    public void Duplet_UnnumberedRejected_AppliesToEveryPart() =>
        AnswerMatcher.Matches(["Кирило", "Мефодій"], "1. Кирило. 2. Мефодій.", null, "Мефодій").Should().BeFalse();

    #endregion

    #region Symbols

    [Theory]
    [InlineData("C", "C++")]
    [InlineData("C#", "C++")]
    [InlineData("40", "−40")]
    [InlineData("40", "-40 градусів")]
    [InlineData("50", "50%")]
    [InlineData("40", "− 40")]          // a sign written apart from its number
    [InlineData("40", "Мінус — 40")]    // unsure: the sign is kept, a miss is the cheap error
    public void MeaningfulSymbols_AreKept(string typed, string answer) =>
        MatchesOne(typed, answer).Should().BeFalse();

    [Theory]
    [InlineData("c++", "C++")]
    [InlineData("-40", "−40")]
    [InlineData("–40", "-40")]
    [InlineData("1941 1945", "1941-1945")]
    [InlineData("від -5 до 5", "Від −5 до 5")]
    [InlineData("-40", "− 40")]
    [InlineData("1941-1945", "1941 – 1945")]
    [InlineData("Нью-Йорк 1", "Нью Йорк 1")]
    public void MeaningfulSymbols_MatchThemselves(string typed, string answer) =>
        MatchesOne(typed, answer).Should().BeTrue();

    #endregion

    #region Залік

    [Theory]
    [InlineData("думаєте")]
    [InlineData("мислите")]
    [InlineData("Замислите.")]
    public void AcceptedVariants_SplitOnSemicolons(string typed) =>
        MatchesOne(typed, "мислите", "думаєте; мислите; замислите.").Should().BeTrue();

    [Fact]
    public void AcceptedVariants_SplitOnLineBreaks() =>
        MatchesOne("варіант два", "варіант один", "варіант три\nваріант два").Should().BeTrue();

    [Fact]
    public void AcceptedVariant_WithAComma_IsOneVariant()
    {
        // A comma split would approve «дорога» — the costly kind of mistake
        MatchesOne("дорога", "дорога з жовтої цегли", "дорога, вимощена жовтою цеглою").Should().BeFalse();
        MatchesOne("дорога вимощена жовтою цеглою", "дорога з жовтої цегли", "дорога, вимощена жовтою цеглою").Should().BeTrue();
    }

    [Fact]
    public void DescriptiveAccepted_ApprovesNothingByItself() =>
        MatchesOne("жовта цегла", "дорога з жовтої цегли", "за згадкою жовтої цегли").Should().BeFalse();

    [Fact]
    public void NoAccepted_OnlyTheAnswerMatches()
    {
        MatchesOne("Кобзар", "Кобзар", null).Should().BeTrue();
        MatchesOne("Кобзар", "Кобзар", "").Should().BeTrue();
        MatchesOne("Заповіт", "Кобзар", null).Should().BeFalse();
    }

    #endregion

    #region Duplets and blitzes

    private const string BlitzAnswer = "1. Бурлеск. 2. Балаган. 3. Буфонада.";

    [Fact]
    public void Blitz_EveryPartMatches_Approves() =>
        AnswerMatcher.Matches(["бурлеск", "Балаган", "буфонада"], BlitzAnswer, null).Should().BeTrue();

    [Fact]
    public void Blitz_OnePartWrong_DoesNotApprove() =>
        AnswerMatcher.Matches(["бурлеск", "Балаган", "фарс"], BlitzAnswer, null).Should().BeFalse();

    [Fact]
    public void Blitz_OnePartEmpty_DoesNotApprove() =>
        AnswerMatcher.Matches(["бурлеск", "", "буфонада"], BlitzAnswer, null).Should().BeFalse();

    [Fact]
    public void Blitz_PartsInWrongOrder_DoNotApprove() =>
        AnswerMatcher.Matches(["балаган", "бурлеск", "буфонада"], BlitzAnswer, null).Should().BeFalse();

    [Fact]
    public void Blitz_NumberedAccepted_AppliesToItsPart() =>
        AnswerMatcher.Matches(["бурлеск", "балаган", "буфонатто"], BlitzAnswer, "3. Буфонатто.").Should().BeTrue();

    [Fact]
    public void Duplet_NumberedAccepted_WithVariantsPerPart()
    {
        const string answer = "1. Кирило. 2. Мефодій.";
        const string accepted = "1. Костянтин; Костянтин Філософ. 2. Михаїл";

        AnswerMatcher.Matches(["Костянтин Філософ", "Михаїл"], answer, accepted).Should().BeTrue();
        AnswerMatcher.Matches(["Кирило", "Мефодій"], answer, accepted).Should().BeTrue();
        AnswerMatcher.Matches(["Михаїл", "Мефодій"], answer, accepted).Should().BeFalse("a part's Залік is not another part's");
    }

    [Fact]
    public void Duplet_UnnumberedAccepted_IsIgnored() =>
        AnswerMatcher.Matches(["Мефодій", "Кирило"], "1. Кирило. 2. Мефодій.", "у будь-якому порядку").Should().BeFalse();

    [Theory]
    [InlineData("Кирило і Мефодій")]                    // not split into parts at all
    [InlineData("1. Кирило. 2. Мефодій. 3. Климент.")]  // more parts than the preset
    [InlineData("1.Кирило 2.Мефодій")]                  // markers without a space are not markers
    [InlineData("2. Мефодій. 1. Кирило.")]              // out of order
    [InlineData("Відповідь: 1. Кирило. 2. Мефодій.")]   // doesn't start with the first marker
    public void Duplet_AnswerWithoutACleanSplit_NeverApproves(string answer) =>
        AnswerMatcher.Matches(["Кирило", "Мефодій"], answer, null).Should().BeFalse();

    [Fact]
    public void Duplet_YearInAPart_IsNotAMarker() =>
        AnswerMatcher.Matches(["1990", "Мефодій"], "1. 1990. 2. Мефодій.", null).Should().BeTrue();

    [Fact]
    public void Duplet_AcceptedOutOfRange_IsIgnored() =>
        AnswerMatcher.Matches(["Кирило", "Климент"], "1. Кирило. 2. Мефодій.", "3. Климент").Should().BeFalse();

    #endregion
}
