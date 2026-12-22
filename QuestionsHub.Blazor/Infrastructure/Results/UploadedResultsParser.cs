using System.Globalization;
using System.Text.Json;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure.Results;

/// <summary>
/// Parses the canonical results JSON «qh-results/1» (docs/API.md → "Uploading results"): one standings table of a
/// ЩДК tournament that an agent converted from whatever format the source had. The JSON is untrusted. Anything
/// malformed — an unknown, repeated or missing property, a wrong type, a value outside its limits — is refused with a
/// <see cref="ResultsLoadException"/> whose message starts with the path, in English because agents read it. A
/// table that merely disagrees with itself is accepted with a warning (uk-UA): old tables do contain errors.
/// A reload parses the stored JSON again, so the rules of version 1 may only get looser; a stricter rule needs a new
/// version of the format.
/// </summary>
public static class UploadedResultsParser
{
    public const string Format = "qh-results/1";

    public const int MaxTitle = 500;
    public const int MaxUrl = 2000;
    public const int MaxProvenance = 1000;
    public const int MaxTiebreakLabel = 30;
    public const int MaxQuestions = 500;
    public const int MaxQuestionName = 50;
    public const int MaxTeams = 5000;
    public const int MaxTeamName = 200;
    public const int MaxTown = 200;
    public const int MaxPoints = 1000;
    public const int MaxTiebreak = 1_000_000;
    public const int MaxNotes = 20;
    public const int MaxNote = 500;

    /// <summary>The dates may end up on the package, so a mistyped year is refused rather than published.</summary>
    private static readonly DateOnly EarliestDate = new(1970, 1, 1);

    /// <summary>
    /// Longest accepted number, as written. Exponents are refused too: «1e-20000» parses as the decimal 0, but
    /// jsonb keeps the number as sent and fails to store it.
    /// </summary>
    private const int MaxNumberText = 30;

    internal static readonly string[] RootFields =
        ["format", "title", "sourceUrl", "provenance", "played", "tiebreakLabel", "questions", "teams", "notes"];

    internal static readonly string[] TeamFields = ["name", "town", "points", "position", "tiebreak", "tourPoints", "answers"];

    /// <summary>Teams a warning names before «та ще N».</summary>
    private const int MaxNamedTeams = 5;

    public static PlatformResults Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            throw new ResultsLoadException($"results: must be a JSON object in the {Format} format (not a string holding JSON)");
        }

        var root = new Fields(json, "", RootFields);
        if (root.Text("format", required: true, 100) != Format)
        {
            throw Refuse("format", $"must be \"{Format}\"");
        }

        var title = root.Text("title", required: true, MaxTitle);
        var sourceUrl = ParseSourceUrl(root.Text("sourceUrl", required: false, MaxUrl));
        var provenance = root.Text("provenance", required: false, MaxProvenance);
        var played = ParsePlayed(root);
        var tiebreakLabel = root.Text("tiebreakLabel", required: false, MaxTiebreakLabel);
        var questions = ParseQuestions(root);
        var teams = ParseTeams(root, questions);
        if (questions != null && teams.All(t => t.Answers == null))
        {
            throw Refuse("questions", "given, but no team has \"answers\"");
        }

        var notes = root.Array("notes", required: false, 0, MaxNotes)?
            .Select((note, i) => ReadText(note, $"notes[{i}]", MaxNote) ?? throw Refuse($"notes[{i}]", "must not be empty"))
            .ToList() ?? [];

        var warnings = Contradictions(questions ?? [], teams);
        warnings.AddRange(notes);

        return new PlatformResults
        {
            Questions = questions ?? [],
            Teams = teams,
            TourSizes = [],
            DisplayUrl = sourceUrl,
            Title = title,
            Dates = played,
            TiebreakLabel = tiebreakLabel,
            Provenance = provenance,
            RawPayload = json.GetRawText(),
            Warnings = warnings
        };
    }

    private static string? ParseSourceUrl(string? url)
    {
        if (url == null)
        {
            return null;
        }

        try
        {
            // The page renders it as a link: only absolute http(s), never «javascript:»
            return ResultsUrlParser.Parse(ResultsPlatform.Other, url).Url;
        }
        catch (ResultsLoadException)
        {
            throw Refuse("sourceUrl", "must be an absolute http(s) URL");
        }
    }

    private static TournamentDates? ParsePlayed(Fields root)
    {
        if (root.Object("played", "from", "to") is not { } played)
        {
            return null;
        }

        // Tomorrow: the day may already have begun east of UTC
        var latest = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var from = played.Date("from", EarliestDate, latest) ?? throw played.Refuse("from", "is required");
        var to = played.Date("to", EarliestDate, latest);
        if (to < from)
        {
            throw played.Refuse("to", "must not be before \"from\"");
        }

        // Null for a one-day tournament, like Package.PlayedTo
        return new TournamentDates(from, to == from ? null : to);
    }

    private static List<PlatformQuestion>? ParseQuestions(Fields root) =>
        root.Array("questions", required: false, 1, MaxQuestions)?
            .Select((element, i) =>
            {
                var question = new Fields(element, $"questions[{i}]", "name", "kind");
                return new PlatformQuestion(
                    question.Text("name", required: true, MaxQuestionName)!,
                    question.Text("kind", required: true, 100) switch
                    {
                        "regular" => PlatformQuestionKind.Regular,
                        "warmup" => PlatformQuestionKind.Warmup,
                        "shootout" => PlatformQuestionKind.Shootout,
                        _ => throw question.Refuse("kind", "must be \"regular\", \"warmup\" or \"shootout\"")
                    });
            })
            .ToList();

    private static List<PlatformTeam> ParseTeams(Fields root, List<PlatformQuestion>? questions) =>
        root.Array("teams", required: true, 1, MaxTeams)!
            .Select((element, i) =>
            {
                var team = new Fields(element, $"teams[{i}]", TeamFields);
                return new PlatformTeam
                {
                    Name = team.Text("name", required: true, MaxTeamName)!,
                    Town = team.Text("town", required: false, MaxTown),
                    Points = team.Number("points", v => v is >= 0 and <= MaxPoints, $"must be a number from 0 to {MaxPoints}")
                             ?? throw team.Refuse("points", "is required"),
                    Position = team.Number("position", v => v > 0, "must be a number above 0"),
                    Tiebreak = team.Number("tiebreak", v => Math.Abs(v) <= MaxTiebreak && decimal.Round(v, 4) == v,
                        $"must be a number from -{MaxTiebreak} to {MaxTiebreak} with at most 4 decimals"),
                    TourPoints = ParseTourPoints(team),
                    Answers = ParseAnswers(team, questions)
                };
            })
            .ToList();

    private static List<int>? ParseTourPoints(Fields team) =>
        team.Array("tourPoints", required: false, 0, MaxQuestions)?
            .Select((element, i) => (int)ReadNumber(element, $"{team.Path("tourPoints")}[{i}]",
                v => v is >= 0 and <= MaxPoints && decimal.Truncate(v) == v, $"must be a whole number from 0 to {MaxPoints}"))
            .ToList();

    private static List<PlatformAnswerState>? ParseAnswers(Fields team, List<PlatformQuestion>? questions)
    {
        if (team.Array("answers", required: false, 0, int.MaxValue) is not { } answers)
        {
            return null;
        }

        if (questions == null)
        {
            throw team.Refuse("answers", "needs the top-level \"questions\"");
        }

        if (answers.Count != questions.Count)
        {
            throw team.Refuse("answers", $"must have one value per question ({questions.Count}), got {answers.Count}");
        }

        const string rule = "must be 1 (correct), 0 (wrong) or null (no data)";
        return answers
            .Select((element, i) => element.ValueKind == JsonValueKind.Null
                ? PlatformAnswerState.Excluded
                : ReadNumber(element, $"{team.Path("answers")}[{i}]", v => v is 0 or 1, rule) == 1
                    ? PlatformAnswerState.Correct
                    : PlatformAnswerState.Wrong)
            .ToList();
    }

    /// <summary>Where the table disagrees with itself: one line per kind, naming the first teams.</summary>
    private static List<string> Contradictions(List<PlatformQuestion> questions, List<PlatformTeam> teams)
    {
        var warnings = new List<string>();

        // Sources differ in whether the total includes the shoot-out, so sums prove nothing then
        if (questions.All(q => q.Kind != PlatformQuestionKind.Shootout))
        {
            AddFor(teams.Where(t => t.TourPoints != null && t.TourPoints.Sum() != t.Points),
                names => $"Сума за турами не збігається із загальною кількістю очок: {names}.");

            var regular = Enumerable.Range(0, questions.Count).Where(i => questions[i].Kind == PlatformQuestionKind.Regular).ToList();
            AddFor(teams.Where(t => t.Answers != null
                                    && regular.All(i => t.Answers[i] != PlatformAnswerState.Excluded)
                                    && regular.Count(i => t.Answers[i] == PlatformAnswerState.Correct) != t.Points),
                names => $"Кількість правильних відповідей не збігається із загальною кількістю очок: {names}.");
        }

        var withoutPosition = teams.Where(t => t.Position == null).ToList();
        var withoutTiebreak = teams.Where(t => t.Tiebreak == null).ToList();
        if (withoutPosition.Count == 0)
        {
            AddFor(MisplacedTeams(teams, byTiebreak: withoutTiebreak.Count == 0),
                names => $"Місця з джерела суперечать порядку за очками{(withoutTiebreak.Count == 0 ? " й додатковим показником" : "")}: {names}. Показано місця з джерела.");
        }
        else if (withoutPosition.Count < teams.Count)
        {
            AddFor(withoutPosition, names => $"Місце вказано не для всіх команд, тому місця з джерела не використано. Без місця: {names}.");
        }

        if (withoutTiebreak.Count > 0 && withoutTiebreak.Count < teams.Count)
        {
            AddFor(withoutTiebreak, names => $"Додатковий показник вказано не для всіх команд, тому для порядку його не використано. Без показника: {names}.");
        }

        return warnings;

        void AddFor(IEnumerable<PlatformTeam> found, Func<string, string> message)
        {
            if (NameTeams(found.ToList()) is { } names)
            {
                warnings.Add(message(names));
            }
        }
    }

    /// <summary>
    /// Teams whose place isn't below every place of the teams just above them by points (then by the tie-break).
    /// Comparing neighbouring groups is enough: if each group is below the previous one, the whole table is in order.
    /// </summary>
    private static IEnumerable<PlatformTeam> MisplacedTeams(List<PlatformTeam> teams, bool byTiebreak)
    {
        decimal? lowestAbove = null;
        foreach (var group in teams
                     .GroupBy(t => (t.Points, Tiebreak: byTiebreak ? t.Tiebreak : null))
                     .OrderByDescending(g => g.Key.Points)
                     .ThenByDescending(g => g.Key.Tiebreak))
        {
            foreach (var team in group.Where(t => t.Position <= lowestAbove))
            {
                yield return team;
            }

            lowestAbove = group.Max(t => t.Position);
        }
    }

    /// <summary>«А», «Б» та ще 3 — or null when there is no team to name.</summary>
    internal static string? NameTeams(IReadOnlyList<PlatformTeam> teams)
    {
        if (teams.Count == 0)
        {
            return null;
        }

        var names = string.Join(", ", teams.Take(MaxNamedTeams).Select(t => $"«{t.Name}»"));
        return teams.Count > MaxNamedTeams ? $"{names} та ще {teams.Count - MaxNamedTeams}" : names;
    }

    private static ResultsLoadException Refuse(string path, string rule) => new($"{path}: {rule}");

    /// <summary>A trimmed string, or null when it is blank.</summary>
    private static string? ReadText(JsonElement element, string path, int maxLength)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw Refuse(path, "must be a string");
        }

        var text = Unicode(element.GetString, path).Trim();
        if (text.Length > maxLength)
        {
            throw Refuse(path, $"must be at most {maxLength} characters");
        }

        // jsonb rejects \u0000; line breaks and direction overrides would garble a table cell
        if (text.Any(c => char.IsControl(c) || IsLineSeparatorOrDirectionOverride(c)))
        {
            throw Refuse(path, "must not contain control characters (line breaks, tabs, direction overrides)");
        }

        // Other invisible characters stay (soft hyphens copied from HTML, joiners inside emoji), but aren't text by themselves
        return text.All(c => char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) ? null : text;
    }

    private static bool IsLineSeparatorOrDirectionOverride(char c) =>
        c is '\u2028' or '\u2029' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    private static decimal ReadNumber(JsonElement element, string path, Func<decimal, bool> valid, string rule)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDecimal(out var value) || !valid(value))
        {
            throw Refuse(path, rule);
        }

        var text = element.GetRawText();
        return text.Length <= MaxNumberText && !text.Contains('e', StringComparison.OrdinalIgnoreCase)
            ? value
            : throw Refuse(path, $"must be written without an exponent, in at most {MaxNumberText} characters");
    }

    /// <summary>System.Text.Json accepts an escaped lone surrogate while parsing and throws only when the text is read.</summary>
    private static string Unicode(Func<string?> read, string path)
    {
        try
        {
            return read()!;
        }
        catch (InvalidOperationException)
        {
            throw Refuse(path, "must be valid Unicode text");
        }
    }

    /// <summary>The properties of one JSON object, checked against the allowed names; null counts as absent.</summary>
    private sealed class Fields
    {
        private readonly string _path;
        private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

        public Fields(JsonElement element, string path, params string[] allowed)
        {
            _path = path;
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw UploadedResultsParser.Refuse(path, "must be an object");
            }

            foreach (var property in element.EnumerateObject())
            {
                var name = Unicode(() => property.Name, path.Length == 0 ? "property names" : path);
                if (!allowed.Contains(name, StringComparer.Ordinal))
                {
                    throw Refuse(name.Length <= 50 ? name : "(a long name)", $"unknown property. Allowed: {string.Join(", ", allowed)}");
                }

                if (!_values.TryAdd(name, property.Value))
                {
                    throw Refuse(name, "is repeated");
                }
            }
        }

        public string Path(string name) => _path.Length == 0 ? name : $"{_path}.{name}";

        public ResultsLoadException Refuse(string name, string rule) => UploadedResultsParser.Refuse(Path(name), rule);

        public string? Text(string name, bool required, int maxLength)
        {
            var text = Find(name, required) is { } element ? ReadText(element, Path(name), maxLength) : null;
            return text != null || !required ? text : throw Refuse(name, "must not be empty");
        }

        public decimal? Number(string name, Func<decimal, bool> valid, string rule) =>
            Find(name, required: false) is { } element ? ReadNumber(element, Path(name), valid, rule) : null;

        public DateOnly? Date(string name, DateOnly earliest, DateOnly latest)
        {
            if (Text(name, required: false, 100) is not { } text)
            {
                return null;
            }

            if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                throw Refuse(name, "must be a date in yyyy-MM-dd format");
            }

            return date >= earliest && date <= latest
                ? date
                : throw Refuse(name, $"must be from {earliest:yyyy-MM-dd} to today");
        }

        public Fields? Object(string name, params string[] allowed) =>
            Find(name, required: false) is { } element ? new Fields(element, Path(name), allowed) : null;

        public List<JsonElement>? Array(string name, bool required, int min, int max)
        {
            if (Find(name, required) is not { } element)
            {
                return null;
            }

            if (element.ValueKind != JsonValueKind.Array)
            {
                throw Refuse(name, "must be an array");
            }

            var length = element.GetArrayLength();
            return length >= min && length <= max
                ? element.EnumerateArray().ToList()
                : throw Refuse(name, min > 0 ? $"must have {min} to {max} entries, got {length}" : $"must have at most {max} entries, got {length}");
        }

        private JsonElement? Find(string name, bool required)
        {
            if (_values.TryGetValue(name, out var element) && element.ValueKind != JsonValueKind.Null)
            {
                return element;
            }

            return required ? throw Refuse(name, "is required") : null;
        }
    }
}
