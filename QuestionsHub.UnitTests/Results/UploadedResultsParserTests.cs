using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Results;
using Xunit;

namespace QuestionsHub.UnitTests.Results;

public class UploadedResultsParserTests
{
    /// <summary>Every field used: 2 tours of 2 regular questions plus a warm-up one; the sums and the order agree.</summary>
    private const string Full = """
        {
          "format": "qh-results/1",
          "title": " Клубна ліга, етап 3, перша ліга ",
          "sourceUrl": "https://example.org/results/stage-3",
          "provenance": "Архівна копія сайту клубу",
          "played": { "from": "2004-01-17", "to": "2004-01-18" },
          "tiebreakLabel": "Рейтинг",
          "questions": [
            { "name": "0", "kind": "warmup" },
            { "name": "1", "kind": "regular" }, { "name": "2", "kind": "regular" },
            { "name": "3", "kind": "regular" }, { "name": "4", "kind": "regular" }
          ],
          "teams": [
            { "name": "Команда А", "town": "Львів", "points": 3, "position": 1, "tiebreak": 312.5, "tourPoints": [2, 1], "answers": [1, 1, 1, 0, 1] },
            { "name": "Команда Б", "points": 2, "position": 2, "tiebreak": 200, "tourPoints": [1, 1], "answers": [0, 1, 0, 1, 0] },
            { "name": "Команда В", "points": 2, "position": 3, "tiebreak": 100 }
          ],
          "notes": ["У джерелі не вказано міста двох команд."]
        }
        """;

    private const string Minimal = """
        { "format": "qh-results/1", "title": "Кубок", "teams": [
          { "name": "Команда А", "points": 3 }, { "name": "Команда Б", "points": 2 }, { "name": "Команда В", "points": 1 } ] }
        """;

    private static PlatformResults Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return UploadedResultsParser.Parse(document.RootElement);
    }

    /// <summary>A valid JSON with one change made to it.</summary>
    private static PlatformResults Parse(string json, Action<JsonObject> change)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        change(root);
        return Parse(root.ToJsonString());
    }

    private static JsonObject Team(JsonObject root, int index) => root["teams"]![index]!.AsObject();

    /// <summary>N teams ordered by points: «К1» with N points … «КN» with 1.</summary>
    private static JsonArray Teams(int count) =>
        new(Enumerable.Range(1, count).Select(i => (JsonNode)new JsonObject { ["name"] = $"К{i}", ["points"] = count - i + 1 }).ToArray());

    #region Accepted

    [Fact]
    public void Full_IsReadIntoPlatformResults()
    {
        var results = Parse(Full);

        results.Title.Should().Be("Клубна ліга, етап 3, перша ліга", "strings are trimmed");
        results.DisplayUrl.Should().Be("https://example.org/results/stage-3");
        results.Provenance.Should().Be("Архівна копія сайту клубу");
        results.TiebreakLabel.Should().Be("Рейтинг");
        results.Dates.Should().Be(new TournamentDates(new DateOnly(2004, 1, 17), new DateOnly(2004, 1, 18)));
        results.TourSizes.Should().BeEmpty();
        results.Questions.Should().HaveCount(5);
        results.Questions[0].Should().Be(new PlatformQuestion("0", PlatformQuestionKind.Warmup));
        results.Questions[4].Should().Be(new PlatformQuestion("4", PlatformQuestionKind.Regular));
        results.Warnings.Should().Equal("У джерелі не вказано міста двох команд.");
        JsonNode.DeepEquals(JsonNode.Parse(results.RawPayload), JsonNode.Parse(Full)).Should().BeTrue("the JSON is kept as it was sent");

        results.Teams.Should().HaveCount(3);
        var first = results.Teams[0];
        (first.Name, first.Town, first.Points, first.Position, first.Tiebreak).Should().Be(("Команда А", "Львів", 3m, 1m, 312.5m));
        first.TourPoints.Should().Equal(2, 1);
        first.Answers.Should().Equal(PlatformAnswerState.Correct, PlatformAnswerState.Correct, PlatformAnswerState.Correct,
            PlatformAnswerState.Wrong, PlatformAnswerState.Correct);
        first.ExternalTeamId.Should().BeNull();
        var last = results.Teams[2];
        last.Town.Should().BeNull();
        last.TourPoints.Should().BeNull();
        last.Answers.Should().BeNull();
    }

    [Fact]
    public void Minimal_NeedsOnlyFormatTitleAndTeams()
    {
        var results = Parse(Minimal);

        results.Warnings.Should().BeEmpty();
        results.Questions.Should().BeEmpty();
        results.Dates.Should().BeNull();
        (results.DisplayUrl, results.Provenance, results.TiebreakLabel).Should().Be((null, null, null));
        results.Teams.Should().OnlyContain(t => t.Position == null && t.Tiebreak == null && t.TourPoints == null && t.Answers == null);
    }

    [Fact]
    public void Null_MeansAbsent_ForEveryOptionalField()
    {
        var results = Parse(Minimal, root =>
        {
            foreach (var name in new[] { "sourceUrl", "provenance", "played", "tiebreakLabel", "questions", "notes" })
                root[name] = null;
            foreach (var name in new[] { "town", "position", "tiebreak", "tourPoints", "answers" })
                Team(root, 0)[name] = null;
        });

        results.Warnings.Should().BeEmpty();
        results.Teams.Should().HaveCount(3);
    }

    [Fact]
    public void BlankOptionalStrings_AreAbsent()
    {
        var results = Parse(Minimal, root =>
        {
            root["sourceUrl"] = "";
            root["provenance"] = "  ";
            Team(root, 0)["town"] = "";
        });

        results.DisplayUrl.Should().BeNull();
        results.Provenance.Should().BeNull();
        results.Teams[0].Town.Should().BeNull();
    }

    [Theory]
    [InlineData("""{ "from": "2004-01-17" }""")]
    [InlineData("""{ "from": "2004-01-17", "to": null }""")]
    [InlineData("""{ "from": "2004-01-17", "to": "2004-01-17" }""")]
    public void OneDayTournament_HasNoEndDate(string played)
    {
        Parse(Minimal, root => root["played"] = JsonNode.Parse(played)).Dates
            .Should().Be(new TournamentDates(new DateOnly(2004, 1, 17), null));
    }

    [Fact]
    public void Answers_MapToStates_AndNullIsExcluded()
    {
        var results = Parse(Full, root => Team(root, 1)["answers"] = JsonNode.Parse("[null, 1, null, 1, 0]"));

        results.Teams[1].Answers.Should().Equal(PlatformAnswerState.Excluded, PlatformAnswerState.Correct,
            PlatformAnswerState.Excluded, PlatformAnswerState.Correct, PlatformAnswerState.Wrong);
    }

    [Fact]
    public void Shootout_IsAQuestionKind()
    {
        Parse(Full, root => root["questions"]![4]!["kind"] = "shootout").Questions[4].Kind.Should().Be(PlatformQuestionKind.Shootout);
    }

    [Fact]
    public void LimitsThemselves_AreAccepted()
    {
        var results = Parse(Minimal, root =>
        {
            root["title"] = new string('т', 500);
            root["provenance"] = new string('п', 1000);
            root["tiebreakLabel"] = new string('р', 30);
            root["sourceUrl"] = "https://example.org/" + new string('a', 1980);
            root["notes"] = new JsonArray(Enumerable.Range(0, 20).Select(_ => (JsonNode)new string('н', 500)).ToArray());
            root["teams"] = Teams(1000);
            var team = Team(root, 0);
            team["name"] = new string('к', 200);
            team["town"] = new string('м', 200);
            team["points"] = 1000;
            team["tiebreak"] = -1000000;
        });

        results.Teams[0].Points.Should().Be(1000);
        results.Teams[0].Tiebreak.Should().Be(-1000000);
        results.Teams[0].Name.Should().HaveLength(200);
    }

    [Fact]
    public void InvisibleCharacters_InsideText_AreKept()
    {
        var name = "Ко\u00adманда 👨\u200d👩";

        Parse(Minimal, root => Team(root, 0)["name"] = name).Teams[0].Name.Should().Be(name);
    }

    [Fact]
    public void PlayedToday_IsAccepted()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        Parse(Minimal, root => root["played"] = new JsonObject { ["from"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }).Dates!.From.Should().Be(today);
    }

    [Fact]
    public void SameName_MayOccurTwice()
    {
        Parse(Minimal, root => Team(root, 1)["name"] = "Команда А").Teams.Should().HaveCount(3);
    }

    [Fact]
    public void Decimals_AreKept()
    {
        var results = Parse(Full, root =>
        {
            root["teams"]!.AsArray().RemoveAt(2);
            Team(root, 0)["position"] = 1.5;
            Team(root, 1)["position"] = 1.5;
            Team(root, 1)["tiebreak"] = 0.1234m;
        });

        results.Teams[1].Position.Should().Be(1.5m);
        results.Teams[1].Tiebreak.Should().Be(0.1234m);
    }

    #endregion

    #region Refused

    /// <summary>One property of the full JSON replaced by a raw JSON value; the message must start with the path.</summary>
    [Theory]
    [InlineData("format", "\"qh-results/2\"", "format: must be \"qh-results/1\"")]
    [InlineData("format", null, "format: is required")]
    [InlineData("format", "1", "format: must be a string")]
    [InlineData("title", null, "title: is required")]
    [InlineData("title", "null", "title: is required")]
    [InlineData("title", "\"  \"", "title: must not be empty")]
    [InlineData("title", "[]", "title: must be a string")]
    [InlineData("title", "\"а\\u0000б\"", "title: must not contain control characters*")]
    [InlineData("title", "\"а\\nб\"", "title: must not contain control characters*")]
    [InlineData("title", "\"а\\u2028б\"", "title: must not contain control characters*")]
    [InlineData("title", "\"а\\u202eб\"", "title: must not contain control characters*")]
    [InlineData("title", "\"а\\u2066б\"", "title: must not contain control characters*")]
    [InlineData("title", "\" \\u200b\\u00ad \"", "title: must not be empty")]
    [InlineData("sourceUrl", "\"https://example.org/\\u202e\"", "sourceUrl: must not contain control characters*")]
    [InlineData("sourceUrl", "\"javascript:alert(1)\"", "sourceUrl: must be an absolute http(s) URL")]
    [InlineData("sourceUrl", "\"/results\"", "sourceUrl: must be an absolute http(s) URL")]
    [InlineData("sourceUrl", "\"example.org\"", "sourceUrl: must be an absolute http(s) URL")]
    [InlineData("sourceUrl", "\"ftp://example.org/x\"", "sourceUrl: must be an absolute http(s) URL")]
    [InlineData("played", "\"2004-01-17\"", "played: must be an object")]
    [InlineData("played", "{}", "played.from: is required")]
    [InlineData("played", "{\"from\":\"17.01.2004\"}", "played.from: must be a date in yyyy-MM-dd format")]
    [InlineData("played", "{\"from\":\"2004-02-30\"}", "played.from: must be a date in yyyy-MM-dd format")]
    [InlineData("played", "{\"from\":\"2004-01-17\",\"to\":\"2004-01-16\"}", "played.to: must not be before \"from\"")]
    [InlineData("played", "{\"from\":\"0204-01-17\"}", "played.from: must be from 1970-01-01 to today")]
    [InlineData("played", "{\"from\":\"2004-01-17\",\"to\":\"2999-01-17\"}", "played.to: must be from 1970-01-01 to today")]
    [InlineData("played", "{\"from\":\"2004-01-17\",\"till\":null}", "played.till: unknown property*")]
    [InlineData("questions", "[]", "questions: must have 1 to 500 entries, got 0")]
    [InlineData("questions", "{}", "questions: must be an array")]
    [InlineData("questions", "[1]", "questions[0]: must be an object")]
    [InlineData("questions", "[{\"name\":\"1\"}]", "questions[0].kind: is required")]
    [InlineData("questions", "[{\"kind\":\"regular\"}]", "questions[0].name: is required")]
    [InlineData("questions", "[{\"name\":1,\"kind\":\"regular\"}]", "questions[0].name: must be a string")]
    [InlineData("questions", "[{\"name\":\"1\",\"kind\":\"Regular\"}]", "questions[0].kind: must be \"regular\", \"warmup\" or \"shootout\"")]
    [InlineData("teams", null, "teams: is required")]
    [InlineData("teams", "[]", "teams: must have 1 to 5000 entries, got 0")]
    [InlineData("teams", "[[]]", "teams[0]: must be an object")]
    [InlineData("notes", "\"примітка\"", "notes: must be an array")]
    [InlineData("notes", "[\"\"]", "notes[0]: must not be empty")]
    [InlineData("notes", "[1]", "notes[0]: must be a string")]
    [InlineData("captains", "[]", "captains: unknown property. Allowed: format, title,*")]
    [InlineData("Title", "\"Назва\"", "Title: unknown property*")]
    public void RootProperty_Refused(string name, string? value, string message)
    {
        AssertRefused(Full, root => Set(root, name, value), message);
    }

    [Theory]
    [InlineData("name", null, "teams[1].name: is required")]
    [InlineData("name", "\" \"", "teams[1].name: must not be empty")]
    [InlineData("name", "49", "teams[1].name: must be a string")]
    [InlineData("town", "{}", "teams[1].town: must be a string")]
    [InlineData("points", null, "teams[1].points: is required")]
    [InlineData("points", "null", "teams[1].points: is required")]
    [InlineData("points", "\"24\"", "teams[1].points: must be a number from 0 to 1000")]
    [InlineData("points", "-1", "teams[1].points: must be a number from 0 to 1000")]
    [InlineData("points", "1000.5", "teams[1].points: must be a number from 0 to 1000")]
    [InlineData("points", "1e400", "teams[1].points: must be a number from 0 to 1000")]
    [InlineData("points", "1e-20000", "teams[1].points: must be written without an exponent*")]
    [InlineData("points", "0.0000000000000000000000000000000000000001", "teams[1].points: must be written without an exponent*")]
    [InlineData("position", "0", "teams[1].position: must be a number above 0")]
    [InlineData("position", "\"2–4\"", "teams[1].position: must be a number above 0")]
    [InlineData("tiebreak", "1000001", "teams[1].tiebreak: must be a number from -1000000 to 1000000 with at most 4 decimals")]
    [InlineData("tiebreak", "-1000001", "teams[1].tiebreak: must be a number from -1000000 to 1000000 with at most 4 decimals")]
    [InlineData("tiebreak", "0.12345", "teams[1].tiebreak: must be a number from -1000000 to 1000000 with at most 4 decimals")]
    [InlineData("tourPoints", "5", "teams[1].tourPoints: must be an array")]
    [InlineData("tourPoints", "[1, 0.5]", "teams[1].tourPoints[1]: must be a whole number from 0 to 1000")]
    [InlineData("tourPoints", "[-1, 3]", "teams[1].tourPoints[0]: must be a whole number from 0 to 1000")]
    [InlineData("tourPoints", "[null, 2]", "teams[1].tourPoints[0]: must be a whole number from 0 to 1000")]
    [InlineData("tourPoints", "[1, 1001]", "teams[1].tourPoints[1]: must be a whole number from 0 to 1000")]
    [InlineData("answers", "[1, 1, 0, 1]", "teams[1].answers: must have one value per question (5), got 4")]
    [InlineData("answers", "[1, 1, 0, 1, 2]", "teams[1].answers[4]: must be 1 (correct), 0 (wrong) or null (no data)")]
    [InlineData("answers", "[true, 1, 0, 1, 0]", "teams[1].answers[0]: must be 1 (correct), 0 (wrong) or null (no data)")]
    [InlineData("captain", "\"Хтось\"", "teams[1].captain: unknown property. Allowed: name, town, points,*")]
    public void TeamProperty_Refused(string name, string? value, string message)
    {
        AssertRefused(Full, root => Set(Team(root, 1), name, value), message);
    }

    [Theory]
    [InlineData("title", 501, "title: must be at most 500 characters")]
    [InlineData("provenance", 1001, "provenance: must be at most 1000 characters")]
    [InlineData("tiebreakLabel", 31, "tiebreakLabel: must be at most 30 characters")]
    public void LongRootText_Refused(string name, int length, string message)
    {
        AssertRefused(Full, root => root[name] = new string('я', length), message);
    }

    [Fact]
    public void OtherValuesOverTheLimits_AreRefused()
    {
        AssertRefused(Full, r => r["sourceUrl"] = "https://example.org/" + new string('a', 1981), "sourceUrl: must be at most 2000 characters");
        AssertRefused(Full, r => Team(r, 2)["name"] = new string('я', 201), "teams[2].name: must be at most 200 characters");
        AssertRefused(Full, r => Team(r, 2)["town"] = new string('я', 201), "teams[2].town: must be at most 200 characters");
        AssertRefused(Full, r => r["questions"]![1]!["name"] = new string('1', 51), "questions[1].name: must be at most 50 characters");
        AssertRefused(Full, r => r["notes"] = new JsonArray(new string('я', 501)), "notes[0]: must be at most 500 characters");
        AssertRefused(Full, r => r["notes"] = new JsonArray(Enumerable.Range(0, 21).Select(_ => (JsonNode)"н").ToArray()),
            "notes: must have at most 20 entries, got 21");
        AssertRefused(Minimal, r => r["teams"] = Teams(5001), "teams: must have 1 to 5000 entries, got 5001");
        AssertRefused(Full, r => r["questions"] = new JsonArray(Enumerable.Range(0, 501)
            .Select(i => (JsonNode)new JsonObject { ["name"] = $"{i}", ["kind"] = "regular" }).ToArray()),
            "questions: must have 1 to 500 entries, got 501");
    }

    [Fact]
    public void QuestionsAndAnswers_NeedEachOther()
    {
        AssertRefused(Full, root => root.Remove("questions"), "teams[0].answers: needs the top-level \"questions\"");
        AssertRefused(Full, root =>
        {
            foreach (var team in root["teams"]!.AsArray())
                team!.AsObject().Remove("answers");
        }, "questions: given, but no team has \"answers\"");
    }

    [Fact]
    public void RepeatedProperty_IsRefused()
    {
        var repeatedInTeam = () => Parse("""{ "format": "qh-results/1", "title": "Кубок", "teams": [{ "name": "А", "points": 1, "points": 2 }] }""");
        var repeatedInRoot = () => Parse("""{ "format": "qh-results/1", "title": "Кубок", "title": "Кубок", "teams": [{ "name": "А", "points": 1 }] }""");

        repeatedInTeam.Should().Throw<ResultsLoadException>().WithMessage("teams[0].points: is repeated");
        repeatedInRoot.Should().Throw<ResultsLoadException>().WithMessage("title: is repeated");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"{}\"")]
    public void NotAnObject_IsRefused(string json)
    {
        var act = () => Parse(json);

        act.Should().Throw<ResultsLoadException>().WithMessage("results: must be a JSON object in the qh-results/1 format*");
    }

    [Fact]
    public void BrokenSurrogates_AreRefused_NotACrash()
    {
        var name = () => Parse("""{ "\ud800": 1 }""");
        var value = () => Parse("""{ "format": "qh-results/1", "title": "а\ud800б", "teams": [{ "name": "А", "points": 1 }] }""");

        name.Should().Throw<ResultsLoadException>().WithMessage("property names: must be valid Unicode text");
        value.Should().Throw<ResultsLoadException>().WithMessage("title: must be valid Unicode text");
    }

    private static void Set(JsonObject target, string name, string? rawValue)
    {
        target.Remove(name);
        if (rawValue != null)
            target[name] = JsonNode.Parse(rawValue);
    }

    private static void AssertRefused(string json, Action<JsonObject> change, string message)
    {
        var act = () => Parse(json, change);
        act.Should().Throw<ResultsLoadException>().Which.Message.Should().Match(message);
    }

    #endregion

    #region Warnings

    [Fact]
    public void TourSums_ThatDontAddUp_AreAWarning()
    {
        var results = Parse(Full, root => Team(root, 1)["tourPoints"] = JsonNode.Parse("[1, 0]"));

        results.Warnings.Should().HaveCount(2, "the note stays").And.Contain("Сума за турами не збігається із загальною кількістю очок: «Команда Б».");
        results.Teams[1].TourPoints.Should().Equal(1, 0);
    }

    [Fact]
    public void Answers_ThatDontAddUp_AreAWarning_AndTheWarmupDoesntCount()
    {
        var results = Parse(Full, root => Team(root, 1)["answers"] = JsonNode.Parse("[1, 1, 0, 0, 0]"));

        results.Warnings.Should().HaveCount(2)
            .And.Contain("Кількість правильних відповідей не збігається із загальною кількістю очок: «Команда Б».");
    }

    [Fact]
    public void Sums_AreNotChecked_WithAShootout()
    {
        var results = Parse(Full, root =>
        {
            root["questions"]![4]!["kind"] = "shootout";
            Team(root, 0)["tourPoints"] = JsonNode.Parse("[0, 0]");
            Team(root, 0)["answers"] = JsonNode.Parse("[0, 0, 0, 0, 0]");
        });

        results.Warnings.Should().ContainSingle("only the note");
    }

    [Fact]
    public void AnswerSum_IsNotChecked_ForATeamWithAMissingAnswer()
    {
        var results = Parse(Full, root => Team(root, 0)["answers"] = JsonNode.Parse("[1, null, 0, 0, 0]"));

        results.Warnings.Should().ContainSingle("only the note");
    }

    [Fact]
    public void AnswerSum_IsChecked_WhenOnlyAWarmupAnswerIsMissing()
    {
        var results = Parse(Full, root => Team(root, 0)["answers"] = JsonNode.Parse("[null, 1, 0, 0, 0]"));

        results.Warnings.Should().Contain("Кількість правильних відповідей не збігається із загальною кількістю очок: «Команда А».");
    }

    [Fact]
    public void Places_AgainstThePoints_AreAWarning()
    {
        var results = Parse(Minimal, root =>
        {
            Team(root, 0)["position"] = 1;
            Team(root, 1)["position"] = 3;
            Team(root, 2)["position"] = 2;
        });

        results.Warnings.Should().Equal("Місця з джерела суперечать порядку за очками: «Команда В». Показано місця з джерела.");
        results.Teams[1].Position.Should().Be(3, "the source's place is kept");
    }

    [Fact]
    public void Places_AgainstTheTiebreak_AreAWarning()
    {
        var results = Parse(Full, root =>
        {
            Team(root, 1)["position"] = 3;
            Team(root, 2)["position"] = 2;
        });

        results.Warnings.Should().Contain("Місця з джерела суперечать порядку за очками й додатковим показником: «Команда В». Показано місця з джерела.");
    }

    [Theory]
    [InlineData(2, 3, false)]
    [InlineData(3, 2, true)]
    public void Places_AreComparedByTheTiebreak_NotByTheOrderInTheFile(int higher, int lower, bool warned)
    {
        var results = Parse(Full, root =>
        {
            // Listed the other way round: В (tie-break 100) before Б (200)
            var teams = root["teams"]!.AsArray();
            var second = teams[1]!;
            teams.RemoveAt(1);
            teams.Add(second);
            second["position"] = higher;
            Team(root, 1)["position"] = lower;
        });

        results.Teams.Select(t => t.Name).Should().Equal("Команда А", "Команда В", "Команда Б");
        results.Warnings.Any(w => w.StartsWith("Місця з джерела суперечать", StringComparison.Ordinal)).Should().Be(warned);
    }

    [Fact]
    public void OnePlace_ForDifferentPoints_IsAWarning()
    {
        var results = Parse(Minimal, root =>
        {
            foreach (var team in root["teams"]!.AsArray())
                team!["position"] = 2;
        });

        results.Warnings.Should().ContainSingle().Which.Should().Contain("«Команда Б», «Команда В»");
    }

    [Theory]
    [InlineData(1, 2.5, 2.5)] // a shared place, averaged
    [InlineData(1, 2, 2)] // a shared place, as some sources print it
    [InlineData(1, 3, 2)] // settled by something the table doesn't hold
    public void EqualTeams_MayShareAPlaceOrNot(double first, double second, double third)
    {
        var results = Parse(Minimal, root =>
        {
            Team(root, 2)["points"] = 2;
            Team(root, 0)["position"] = first;
            Team(root, 1)["position"] = second;
            Team(root, 2)["position"] = third;
        });

        results.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void PlaceOfSomeTeams_IsAWarning()
    {
        var results = Parse(Minimal, root => Team(root, 2)["position"] = 1);

        results.Warnings.Should().Equal(
            "Місце вказано не для всіх команд, тому місця з джерела не використано. Без місця: «Команда А», «Команда Б».");
    }

    [Fact]
    public void TiebreakOfSomeTeams_IsAWarning_AndIsNotCompared()
    {
        var results = Parse(Full, root =>
        {
            Team(root, 0).Remove("tiebreak");
            Team(root, 1)["position"] = 3;
            Team(root, 2)["position"] = 2;
        });

        results.Warnings.Should().HaveCount(2).And.Contain(
            "Додатковий показник вказано не для всіх команд, тому для порядку його не використано. Без показника: «Команда А».");
    }

    [Fact]
    public void Warning_NamesFiveTeams_ThenTheirNumber()
    {
        var results = Parse(Minimal, root =>
        {
            root["teams"] = Teams(9);
            Team(root, 0)["position"] = 1;
            Team(root, 1)["position"] = 2;
        });

        results.Warnings.Should().ContainSingle().Which.Should().EndWith("Без місця: «К3», «К4», «К5», «К6», «К7» та ще 2.");
    }

    #endregion
}
