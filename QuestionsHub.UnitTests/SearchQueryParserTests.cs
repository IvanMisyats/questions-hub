using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Search;
using Xunit;

namespace QuestionsHub.UnitTests;

public class SearchQueryParserTests
{
    [Fact]
    public void BuildPrefixTsquery_SingleWord_ReturnsPrefixTsquery()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("сепул");

        result.Should().Be("'сепул':*");
    }

    [Fact]
    public void BuildPrefixTsquery_MultipleWords_JoinsWithAnd()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("Амундсен Антарктида");

        result.Should().Be("'амундсен':* & 'антарктида':*");
    }

    [Fact]
    public void BuildPrefixTsquery_OrOperator_JoinsWithOr()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("Амундсен OR Скотт");

        result.Should().Be("'амундсен':* | 'скотт':*");
    }

    [Fact]
    public void BuildPrefixTsquery_OrOperator_CaseInsensitive()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("кіт or собака");

        result.Should().Be("'кіт':* | 'собака':*");
    }

    [Fact]
    public void BuildPrefixTsquery_Negation_ProducesNotOperator()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("-Скотт Амундсен");

        result.Should().Be("!'скотт':* & 'амундсен':*");
    }

    [Fact]
    public void BuildPrefixTsquery_NegationAfterWord_ProducesAndNot()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("Амундсен -Скотт");

        result.Should().Be("'амундсен':* & !'скотт':*");
    }

    [Fact]
    public void BuildPrefixTsquery_QuotedPhrase_UsesPhraseOperator()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("\"Південний полюс\"");

        result.Should().Be("('" + "Південний".ToLowerInvariant() + "' <-> 'полюс':*)");
    }

    [Fact]
    public void BuildPrefixTsquery_QuotedPhraseWithOtherWords_CombinesPhraseAndWord()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("\"Південний полюс\" Амундсен");

        result.Should().Be("('" + "Південний".ToLowerInvariant() + "' <-> 'полюс':*) & 'амундсен':*");
    }

    [Fact]
    public void BuildPrefixTsquery_SingleWordPhrase_TreatsAsPrefix()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("\"Амундсен\"");

        result.Should().Be("'амундсен':*");
    }

    [Fact]
    public void BuildPrefixTsquery_ShortTerms_SkipsTermsShorterThan2Chars()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("я і ти");

        // "я" and "і" are 1 char, skipped. "ти" is 2 chars, kept.
        result.Should().Be("'ти':*");
    }

    [Fact]
    public void BuildPrefixTsquery_AllShortTerms_ReturnsNull()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("я і");

        result.Should().BeNull();
    }

    [Fact]
    public void BuildPrefixTsquery_Null_ReturnsNull()
    {
        var result = SearchQueryParser.BuildPrefixTsquery(null);

        result.Should().BeNull();
    }

    [Fact]
    public void BuildPrefixTsquery_EmptyString_ReturnsNull()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("");

        result.Should().BeNull();
    }

    [Fact]
    public void BuildPrefixTsquery_WhitespaceOnly_ReturnsNull()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("   ");

        result.Should().BeNull();
    }

    [Fact]
    public void BuildPrefixTsquery_TrailingOr_IgnoresTrailingOr()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("Амундсен OR");

        result.Should().Be("'амундсен':*");
    }

    [Fact]
    public void BuildPrefixTsquery_LeadingOr_IgnoresLeadingOr()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("OR Амундсен");

        result.Should().Be("'амундсен':*");
    }

    [Fact]
    public void BuildPrefixTsquery_MultipleOrOperators_ChainsOrCorrectly()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("кіт OR собака OR риба");

        result.Should().Be("'кіт':* | 'собака':* | 'риба':*");
    }

    [Fact]
    public void BuildPrefixTsquery_MixedAndOr_MixesOperatorsCorrectly()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("Амундсен Скотт OR Нансен");

        result.Should().Be("'амундсен':* & 'скотт':* | 'нансен':*");
    }

    [Fact]
    public void BuildPrefixTsquery_AsciiApostropheInWord_SplitsWithAdjacency()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("O'Brien");

        result.Should().Be("('o' <-> 'brien':*)");
    }

    [Fact]
    public void BuildPrefixTsquery_UkrainianApostropheInWord_SplitsWithAdjacency()
    {
        // U+02BC — the normalized Ukrainian apostrophe
        var result = SearchQueryParser.BuildPrefixTsquery("п\u02BCяний");

        result.Should().Be("('п' <-> 'яний':*)");
    }

    [Fact]
    public void BuildPrefixTsquery_ApostropheInQuotedPhrase_FlattensAdjacency()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("\"п\u02BCяний кіт\"");

        result.Should().Be("('п' <-> 'яний' <-> 'кіт':*)");
    }

    [Fact]
    public void BuildPrefixTsquery_NegationWithApostrophe_SplitsWithAdjacency()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("-O'Brien");

        result.Should().Be("!('o' <-> 'brien':*)");
    }

    [Fact]
    public void BuildPrefixTsquery_ApostropheAtEdge_IgnoresEmptyParts()
    {
        // Leading apostrophe — first part is empty, should be skipped
        var result = SearchQueryParser.BuildPrefixTsquery("'книга");

        result.Should().Be("'книга':*");
    }

    [Fact]
    public void BuildPrefixTsquery_UnclosedQuote_TreatsRestAsPhrase()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("\"Південний полюс");

        result.Should().Be("('" + "Південний".ToLowerInvariant() + "' <-> 'полюс':*)");
    }

    [Fact]
    public void BuildPrefixTsquery_ExtraWhitespace_HandlesGracefully()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("  Амундсен   Скотт  ");

        result.Should().Be("'амундсен':* & 'скотт':*");
    }

    [Fact]
    public void BuildPrefixTsquery_NegationOnly_ProducesNegation()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("-Скотт");

        result.Should().Be("!'скотт':*");
    }

    [Fact]
    public void BuildPrefixTsquery_ShortNegation_SkipsIt()
    {
        // "-а" has text "а" which is 1 char, should be skipped
        var result = SearchQueryParser.BuildPrefixTsquery("-а книга");

        result.Should().Be("'книга':*");
    }

    [Fact]
    public void BuildPrefixTsquery_AccentedInput_StripsStressMarks()
    {
        // Stress mark (combining acute U+0301) should be removed
        var result = SearchQueryParser.BuildPrefixTsquery("Ру\u0301прехт");

        result.Should().Be("'рупрехт':*");
    }

    [Fact]
    public void BuildPrefixTsquery_PreservesDistinctCyrillicLetters()
    {
        // й, ї are distinct letters — NOT decomposed
        var result = SearchQueryParser.BuildPrefixTsquery("п\u02BCяний");

        result.Should().Be("('п' <-> 'яний':*)");
    }

    [Fact]
    public void BuildPrefixTsquery_UkrainianGe_NormalizesToHe()
    {
        var result = SearchQueryParser.BuildPrefixTsquery("Ґаджет");

        result.Should().Be("'гаджет':*");
    }

    [Theory]
    [InlineData("''")]
    [InlineData("-''")]
    [InlineData("'' OR ''")]
    [InlineData("\"' '\"")]
    [InlineData("\u02BC\u02BC")]
    [InlineData("\u0301\u0301")] // stress marks without letters
    [InlineData("-\u0301\u0301")]
    [InlineData("\"\u0301 \u0301\"")]
    [InlineData("\u0301'\u0301")]
    [InlineData("\\\\")]
    [InlineData("'\\")]
    [InlineData("OR")]
    [InlineData("--")]
    [InlineData("2 + 2")]
    public void BuildPrefixTsquery_NothingToSearchFor_ReturnsNull(string query)
    {
        var result = SearchQueryParser.BuildPrefixTsquery(query);

        result.Should().BeNull();
    }

    [Theory]
    [InlineData("книга ''", "'книга':*")]
    [InlineData("'' книга", "'книга':*")]
    [InlineData("книга -''", "'книга':*")]
    [InlineData("книга OR ''", "'книга':*")]
    [InlineData("'' OR книга", "'книга':*")]
    [InlineData("\u0301\u0301 книга", "'книга':*")]
    [InlineData("книга'\u0301", "'книга':*")]
    [InlineData("\"\u0301\u0301 нова книга\"", "('нова' <-> 'книга':*)")]
    [InlineData("\"нова \u0301\u0301 книга\"", "('нова' <-> 'книга':*)")]
    [InlineData("нова '' книга", "'нова':* & 'книга':*")]
    [InlineData("нова OR '' книга", "'нова':* | 'книга':*")]
    [InlineData("нова OR -книга", "'нова':* & !'книга':*")]
    public void BuildPrefixTsquery_EmptyTerm_IsSkippedAsIfNotThere(string query, string expected)
    {
        var result = SearchQueryParser.BuildPrefixTsquery(query);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData(@"книга\", "'книга':*")]
    [InlineData(@"книга\\", "'книга':*")]
    [InlineData(@"-книга\", "!'книга':*")]
    [InlineData(@"книга\'яблуко\", "('книга' <-> 'яблуко':*)")]
    [InlineData("\"нова\\ книга\\\"", "('нова' <-> 'книга':*)")]
    [InlineData("книга\\\u0301", "'книга':*")] // the backslash is the last character once the mark is removed
    public void BuildPrefixTsquery_BackslashAtTheEnd_DoesNotEscapeTheQuote(string query, string expected)
    {
        var result = SearchQueryParser.BuildPrefixTsquery(query);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData(31, "-")]
    [InlineData(32, "--")]
    [InlineData(33, "-")]
    [InlineData(1000, "--")]
    public void ShortenNegations_LongRun_KeepsWhetherItIsOdd(int count, string expected)
    {
        var run = new string('-', count);

        SearchQueryParser.ShortenNegations(run).Should().Be(expected);
        SearchQueryParser.ShortenNegations($"книга {run}яблуко").Should().Be($"книга {expected}яблуко");
        SearchQueryParser.ShortenNegations($"\"книга\"{run} яблуко").Should().Be($"\"книга\"{expected} яблуко");
        SearchQueryParser.ShortenNegations($"книга!{run}яблуко").Should().Be($"книга!{expected}яблуко");
        SearchQueryParser.ShortenNegations(string.Join(" !(|)&\n", run.ToCharArray())).Should().Be(expected);
    }

    [Fact]
    public void ShortenNegations_ShortRunsAndRunsInsideAWord_StayAsTheyAre()
    {
        var run = new string('-', 30);

        foreach (var query in new[] { "", "-", "--книга", "книга - яблуко", run, $"книга {run} яблуко", $"книга{run}--яблуко" })
            SearchQueryParser.ShortenNegations(query).Should().Be(query);
    }

    private static string[] Words(int count) => [.. Enumerable.Range(0, count).Select(i => $"слово{(char)('а' + i / 26)}{(char)('а' + i % 26)}")];

    /// <summary>Within the limit nothing is rewritten: not the spaces, the punctuation or an operator that means nothing.</summary>
    [Fact]
    public void LimitOperators_OrdinaryQueries_StayExactlyAsTheyAre()
    {
        string[] queries =
        [
            "", " ", "OR", "-", "OR OR", "- -", "книга", "  книга   яблуко\n", "книга OR яблуко", "книга or яблуко -груша", "книга - яблуко",
            "\"синя книга\" -\"біле яблуко\"", "\"незакрита фраза", "книга|(яблуко)&!груша", "орел ORел -OR", "книга книга", "OR книга OR", "кни\u0301га OR яблуко",
            string.Join(' ', Words(100)), string.Join(" OR ", Words(16)), "книга -" + string.Join(" -", Words(15)),
            string.Join(" OR ", Words(6)) + " -" + string.Join(" -", Words(10)),
        ];

        foreach (var query in queries)
            SearchQueryParser.LimitOperators(query).Should().Be(query);
    }

    [Fact]
    public void LimitOperators_LaterAlternatives_AreLeftOutAsAWhole()
    {
        var first = string.Join(" OR ", Words(16));

        SearchQueryParser.LimitOperators($"{first} OR книга").Should().Be(first);
        SearchQueryParser.LimitOperators($"{first} OR книга яблуко -груша OR \"ще одна\"").Should().Be(first);
        SearchQueryParser.LimitOperators($"{first} яблуко OR книга").Should().Be($"{first} яблуко", "a required word belongs to its alternative");
    }

    [Fact]
    public void LimitOperators_OfLaterExcludedWords_OnlyTheExclusionIsLeftOut()
    {
        var excluded = "-" + string.Join(" -", Words(15));

        SearchQueryParser.LimitOperators($"книга {excluded} -груша яблуко").Should().Be($"книга {excluded} яблуко");
        SearchQueryParser.LimitOperators($"книга {excluded} OR яблуко").Should().Be($"книга {excluded}", "both kinds count together");
    }

    [Theory]
    [InlineData("книга OR Книга OR яблуко", "книга OR яблуко")]
    [InlineData("книга OR кни\u0301га", "книга")]
    [InlineData("синя книга OR яблуко OR синя книга", "синя книга OR яблуко")]
    [InlineData("книга -яблуко -Яблуко -груша", "книга -яблуко -груша")]
    [InlineData("книга - яблуко - яблуко", "книга - яблуко")]
    [InlineData("\"синя книга\" OR \"синя книга\"", "\"синя книга\"")]
    [InlineData("книга -груша OR яблуко -груша OR книга", "книга -груша OR яблуко -груша OR книга")] // no alternative repeats
    public void LimitOperators_WhatRepeats_IsLeftOut(string query, string expected) =>
        SearchQueryParser.LimitOperators(query).Should().Be(expected);

    [Fact]
    public void LimitOperators_WhatRepeats_DoesNotCount()
    {
        var repeated = string.Concat(Enumerable.Repeat("книга OR ", 100));

        SearchQueryParser.LimitOperators(repeated + "яблуко").Should().Be("книга OR яблуко");
        SearchQueryParser.LimitOperators(string.Concat(Enumerable.Repeat("-книга ", 100)) + "-яблуко").Should().Be("-книга -яблуко");
    }

    [Fact]
    public void Tokenize_SimpleWords_ReturnsWordTokens()
    {
        var tokens = SearchQueryParser.Tokenize("hello world");

        tokens.Should().HaveCount(2);
        tokens[0].Type.Should().Be(SearchQueryParser.TokenType.Word);
        tokens[0].Text.Should().Be("hello");
        tokens[1].Type.Should().Be(SearchQueryParser.TokenType.Word);
        tokens[1].Text.Should().Be("world");
    }

    [Fact]
    public void Tokenize_QuotedPhrase_ReturnsPhraseToken()
    {
        var tokens = SearchQueryParser.Tokenize("\"exact phrase\"");

        tokens.Should().HaveCount(1);
        tokens[0].Type.Should().Be(SearchQueryParser.TokenType.Phrase);
        tokens[0].Text.Should().Be("exact phrase");
    }

    [Fact]
    public void Tokenize_OrOperator_ReturnsOrToken()
    {
        var tokens = SearchQueryParser.Tokenize("cat OR dog");

        tokens.Should().HaveCount(3);
        tokens[1].Type.Should().Be(SearchQueryParser.TokenType.Or);
    }

    [Fact]
    public void Tokenize_Negation_ReturnsNegationToken()
    {
        var tokens = SearchQueryParser.Tokenize("-excluded");

        tokens.Should().HaveCount(1);
        tokens[0].Type.Should().Be(SearchQueryParser.TokenType.Negation);
        tokens[0].Text.Should().Be("excluded");
    }

    [Fact]
    public void Tokenize_BareDash_SkippedAsShort()
    {
        // Just "-" alone — it's a negation with empty text, which is skipped
        var tokens = SearchQueryParser.Tokenize("- word");

        // "-" is treated as negation with empty text "" (length < 2, skipped by BuildPrefixTsquery)
        // But Tokenize itself uses Length > 1 for the word check before becoming negation
        // "-" has length 1 after removing '-', which means word.Length > 1 fails
        // So it would be treated as a regular word of length 1 (skipped by min length)
        tokens.Should().HaveCount(1);
        tokens[0].Text.Should().Be("word");
    }
}
