using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure.Search;

/// <summary>
/// Parses user search queries and builds PostgreSQL tsquery expressions with prefix matching support.
/// </summary>
public static partial class SearchQueryParser
{
    /// <summary>
    /// Minimum term length for prefix matching. Shorter terms are ignored.
    /// </summary>
    private const int MinTermLength = 2;

    /// <summary>
    /// Characters that split a term into adjacent parts: a space (in a phrase) and the apostrophes.
    /// An apostrophe would close the quotes that each part stands in; the adjacency operator in its place
    /// mirrors how PostgreSQL's text parser tokenizes the word.
    /// </summary>
    private static readonly char[] TermSeparators = [' ', '\'', '\u02BC'];

    /// <summary>
    /// Builds a pre-normalized tsquery string with :* prefix operator on each term.
    /// Each term is normalized (lowercase, accent-stripped, ґ→г) to match the SearchVector,
    /// so the result can be passed directly to to_tsquery('simple', ...) without qh_normalize.
    /// Supports AND (default), OR, and negation (-word).
    /// Quoted phrases are included as phrase matches (&lt;-&gt;) without prefix.
    /// </summary>
    /// <param name="query">Search query with apostrophes already unified to U+02BC</param>
    /// <returns>
    /// A pre-normalized tsquery string suitable for to_tsquery('simple', ...), or null if no valid terms.
    /// Example: "'сепул':* &amp; 'антарктида':*" or "'амундсен':* | 'скотт':*"
    /// </returns>
    public static string? BuildPrefixTsquery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return null;

        var tokens = Tokenize(query);
        if (tokens.Count == 0)
            return null;

        var sb = new StringBuilder();
        var nextOperator = "&"; // default is AND

        foreach (var token in tokens)
        {
            if (token.Type == TokenType.Or)
            {
                nextOperator = "|";
                continue;
            }

            if (token.Text.Length < MinTermLength)
                continue;

            // Only apostrophes or stress marks: nothing is left of the term, and it gets no operator
            var term = BuildTerm(token.Text);
            if (term == null)
                continue;

            var isNegation = token.Type == TokenType.Negation;
            if (sb.Length > 0)
                sb.Append(CultureInfo.InvariantCulture, $" {(isNegation ? "&" : nextOperator)} ");
            if (isNegation)
                sb.Append('!');
            sb.Append(term);
            nextOperator = "&";
        }

        return sb.Length == 0 ? null : sb.ToString();
    }

    /// <summary>
    /// Shortens a long run of minus signs in a query for websearch_to_tsquery to one or two.
    /// PostgreSQL reads every minus before a word as one more negation and fails with "tsquery stack too small"
    /// when more than 32 operators wait for their operand, which a pasted line of dashes is enough for.
    /// Two negations cancel each other out, so an odd run means the same as "-" and an even one as "--".
    /// </summary>
    public static string ShortenNegations(string query) =>
        LongNegationRegex().Replace(query, match => match.Value.Count(c => c == '-') % 2 == 0 ? "--" : "-");

    /// <summary>
    /// 31 or more minus signs where PostgreSQL expects a word, with nothing but spaces and the punctuation it skips
    /// there between them. An AND and an OR may already be waiting, so 30 is the longest run that always fits.
    /// Inside a word minus signs are not operators, and the run is left alone.
    /// </summary>
    [GeneratedRegex(@"(?<![^\s""!&|()])-(?:[\s!&|()]*-){30,}")]
    private static partial Regex LongNegationRegex();

    /// <summary>
    /// The most "OR"s and excluded words that a search uses, counted together. Every match is ranked by each of them, so the
    /// time grows with their number, while a required word only narrows the search.
    /// </summary>
    internal const int MaxOperators = 15;

    /// <summary>
    /// Keeps the first <see cref="MaxOperators"/> operators of a query: later alternatives are left out as a whole, of later
    /// excluded words only the exclusion. An alternative, or an excluded word in one, that repeats is left out too and
    /// doesn't count. When there is nothing to leave out, the query comes back exactly as it was.
    /// </summary>
    public static string LimitOperators(string query)
    {
        var kept = new List<string>();
        var seen = new HashSet<string>();
        var left = MaxOperators;
        var shortened = false;

        foreach (var alternative in Alternatives(query))
        {
            // The "OR" before it
            var available = kept.Count == 0 ? left : left - 1;
            if (available < 0)
            {
                shortened = true;
                break;
            }

            var terms = new List<string>();
            var excluded = new HashSet<string>();
            foreach (var term in alternative)
            {
                if (IsExcluded(term))
                {
                    if (available == 0 || !excluded.Add(TextNormalizer.NormalizeForFts(term)))
                    {
                        shortened = true;
                        continue;
                    }
                    available--;
                }
                terms.Add(term);
            }

            var text = string.Join(' ', terms);
            if (terms.Count == 0 || !seen.Add(TextNormalizer.NormalizeForFts(text)))
            {
                shortened = true;
                continue;
            }

            kept.Add(text);
            left = available;
        }

        return shortened ? string.Join(" OR ", kept) : query;
    }

    /// <summary>The words and phrases of a query between its "OR"s; an excluded one is together with its minus.</summary>
    private static List<List<string>> Alternatives(string query)
    {
        var alternatives = new List<List<string>>();
        var current = new List<string>();
        var minus = "";

        foreach (Match match in TermRegex().Matches(query))
        {
            if (match.Groups["or"].Success)
            {
                Close();
            }
            else if (TextNormalizer.RemoveAccents(match.Value).All(c => c == '-'))
            {
                // A minus on its own excludes the word or phrase after it
                minus += match.Value;
            }
            else
            {
                current.Add(minus.Length > 0 ? $"{minus} {match.Value}" : match.Value);
                minus = "";
            }
        }
        Close();

        return alternatives;

        void Close()
        {
            if (current.Count > 0)
                alternatives.Add(current);
            current = [];
            minus = "";
        }
    }

    private static bool IsExcluded(string term) => TextNormalizer.RemoveAccents(term).StartsWith('-');

    /// <summary>
    /// A phrase in quotes (the last one may be open), an "OR" or a word. As websearch_to_tsquery reads them: a word ends at
    /// !&amp;|() too, and an "OR" at anything that can't continue a word. Where it depends on the place whether PostgreSQL
    /// takes "or" for an operator, it counts as one.
    /// </summary>
    [GeneratedRegex(@"""[^""]*""?|(?<or>\p{Mn}*o\p{Mn}*r\p{Mn}*(?![a-z0-9_-]))|[^\s""!&|()]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TermRegex();

    /// <summary>
    /// Builds the tsquery of a word or a phrase: its parts adjacent to each other (part1 &lt;-&gt; part2),
    /// with the :* prefix operator on the last one. Both are split at spaces and at apostrophes.
    /// Returns null when no part has anything left to search for.
    /// </summary>
    private static string? BuildTerm(string text)
    {
        var parts = text.Split(TermSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizePart)
            .Where(part => part.Length > 0)
            .Select(part => $"'{part}'")
            .ToList();

        return parts.Count switch
        {
            0 => null,
            1 => $"{parts[0]}:*",
            _ => $"({string.Join(" <-> ", parts)}:*)"
        };
    }

    /// <summary>
    /// Tokenizes the search query into words, phrases, operators, and negations.
    /// </summary>
    internal static List<SearchToken> Tokenize(string query)
    {
        var tokens = new List<SearchToken>();
        var i = 0;

        while (i < query.Length)
        {
            // Skip whitespace
            if (char.IsWhiteSpace(query[i]))
            {
                i++;
                continue;
            }

            // Quoted phrase
            if (query[i] == '"')
            {
                var end = query.IndexOf('"', i + 1);
                if (end > i + 1)
                {
                    var phrase = query[(i + 1)..end].Trim();
                    if (phrase.Length >= MinTermLength)
                        tokens.Add(new SearchToken(TokenType.Phrase, phrase));
                    i = end + 1;
                }
                else
                {
                    // Unclosed quote — treat rest as a phrase
                    var phrase = query[(i + 1)..].Trim();
                    if (phrase.Length >= MinTermLength)
                        tokens.Add(new SearchToken(TokenType.Phrase, phrase));
                    break;
                }
                continue;
            }

            // Extract word
            var wordStart = i;
            while (i < query.Length && !char.IsWhiteSpace(query[i]) && query[i] != '"')
                i++;

            var word = query[wordStart..i];

            // Check for OR operator
            if (word.Equals("OR", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add(new SearchToken(TokenType.Or, word));
                continue;
            }

            // Check for negation
            if (word.StartsWith('-') && word.Length > 1)
            {
                tokens.Add(new SearchToken(TokenType.Negation, word[1..]));
                continue;
            }

            if (word.Length >= MinTermLength)
                tokens.Add(new SearchToken(TokenType.Word, word));
        }

        // Remove trailing OR (invalid)
        while (tokens.Count > 0 && tokens[^1].Type == TokenType.Or)
            tokens.RemoveAt(tokens.Count - 1);

        // Remove leading OR (invalid)
        while (tokens.Count > 0 && tokens[0].Type == TokenType.Or)
            tokens.RemoveAt(0);

        return tokens;
    }

    /// <summary>
    /// FTS-normalizes a term part (lowercase, no accents, ґ→г) to match the SearchVector: mirrors the relevant
    /// parts of PostgreSQL's qh_normalize for individual words. The result goes between quotes in the tsquery,
    /// so it has no backslash at the end, which would escape the closing quote.
    /// </summary>
    private static string NormalizePart(string part)
    {
        part = TextNormalizer.RemoveAccents(part);
        part = part.ToLowerInvariant();
        part = part.Replace('ґ', 'г');
        return part.TrimEnd('\\');
    }

    internal enum TokenType { Word, Phrase, Or, Negation }

    internal record SearchToken(TokenType Type, string Text);
}
