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
    /// One tab of a public Google Sheet in the «Швагер-ліга» results template (Своя гра only):
    /// per battle, the players' +/− marks on every question.
    /// </summary>
    GoogleSheets = 3
}
