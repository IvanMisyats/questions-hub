namespace QuestionsHub.Blazor.Domain;

/// <summary>
/// One team's result within a results source: standing (points, position) plus optional
/// per-question outcomes mapped to package questions. For a Своя гра source a row is one player
/// in one battle (<see cref="BattleNumber"/>), and <see cref="Points"/> are the player's game points (ІО).
/// </summary>
public class TeamResult
{
    public int Id { get; set; }

    public int ResultsSourceId { get; set; }
    public ResultsSource ResultsSource { get; set; } = null!;

    /// <summary>Team name at tournament time (player name, for Своя гра — never shown on public pages).</summary>
    public required string Name { get; set; }

    /// <summary>Team town, when the platform provides it.</summary>
    public string? Town { get; set; }

    /// <summary>Team id on the source platform.</summary>
    public int? ExternalTeamId { get; set; }

    /// <summary>Total points (correct-answer count for ЩДК; can be fractional on OpenQuiz; ІО for Своя гра).</summary>
    public decimal Points { get; set; }

    /// <summary>Source-reported position; fractional because tied teams share an averaged position. Null for Своя гра.</summary>
    public decimal? Position { get; set; }

    /// <summary>
    /// Uploaded results only: the source's value that orders teams with equal points (higher is better);
    /// <see cref="ResultsSource.TiebreakLabel"/> names it.
    /// </summary>
    public decimal? Tiebreak { get; set; }

    /// <summary>
    /// Uploaded results only: correct answers per tour as a jsonb array, in the display order of the package's
    /// regular tours. Used when the team has no per-question data.
    /// </summary>
    public string? ResultsByTourJson { get; set; }

    /// <summary>
    /// Per-question outcomes as a jsonb dict QuestionId → outcome. Key present = the team counts in
    /// that question's denominator. ЩДК: 1 = correct, 0 = not. Своя гра: 1 = correct, -1 = wrong,
    /// 0 = played without answering. Null when stats were not mapped for this source.
    /// </summary>
    public string? ResultsByQuestionJson { get; set; }

    /// <summary>Своя гра: 1-based battle number in the source's sheet order (players of one battle share it).</summary>
    public int? BattleNumber { get; set; }

    /// <summary>Своя гра: the battle's label as written in the sheet, e.g. «Ліга Б1, червоний».</summary>
    public string? BattleLabel { get; set; }

    /// <summary>
    /// Своя гра: the battle's division normalized from <see cref="BattleLabel"/> — «А» (strongest), «Б1»/«Б2»,
    /// «В1»–«В3» (weakest), «Фінал», «Плей-оф»; null when the label is not recognized. Stored, not shown yet.
    /// </summary>
    public string? Division { get; set; }
}
