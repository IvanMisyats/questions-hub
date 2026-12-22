namespace QuestionsHub.Blazor.Domain;

/// <summary>
/// Platform a tournament-results source comes from.
/// </summary>
public enum ResultsPlatform
{
    /// <summary>Arbitrary external link (Google Docs etc.). Never loaded — only opened in a new tab.</summary>
    Other = 0,

    /// <summary>rating.chgk.info — official rating site with a public API.</summary>
    Rating = 1,

    /// <summary>open-quiz.com — results come from the platform's static results.json.</summary>
    OpenQuiz = 2,

    /// <summary>
    /// One tab of a public Google Sheet (Своя гра only): per battle, the players' +/− marks on every question.
    /// The «Швагер-ліга» template or a similar grid of another tournament.
    /// </summary>
    GoogleSheets = 3,

    /// <summary>
    /// A standings table uploaded as canonical JSON through the agent API (ЩДК only). Nothing to fetch: the JSON is
    /// stored in <see cref="ResultsSource.RawPayload"/> and a reload parses it again.
    /// </summary>
    Upload = 4
}
