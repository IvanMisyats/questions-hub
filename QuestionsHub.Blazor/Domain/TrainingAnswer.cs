using System.ComponentModel.DataAnnotations.Schema;

namespace QuestionsHub.Blazor.Domain;

/// <summary>Timer preset a training question was played with.</summary>
public enum TrainingTimer
{
    /// <summary>Що?Де?Коли? question: 60 s, then 10 s to write.</summary>
    Regular = 0,

    /// <summary>Що?Де?Коли? duplet: 30 + 30 s, then 10 s to write; two answer parts.</summary>
    Duplet = 1,

    /// <summary>Що?Де?Коли? blitz: 20 + 20 + 20 s, then 10 s to write; three answer parts.</summary>
    Blitz = 2,

    /// <summary>Своя гра question: 7 s to press «Відповідаю», then 10 s to type.</summary>
    Shvager = 3
}

/// <summary>
/// A user's locked answer to one question in training mode. Private to the user: only ever read with the
/// signed-in user's id. Written once (unique per user and question): the answer never changes after the
/// lock, only the verdict can. Every FK cascades.
/// </summary>
public class TrainingAnswer
{
    /// <summary>Taken (Своя гра: right, +value).</summary>
    public const int Correct = 1;

    /// <summary>Not taken (Що?Де?Коли?) or a pass (Своя гра: no press, 0 points).</summary>
    public const int NotTaken = 0;

    /// <summary>Своя гра: a wrong answer, −value.</summary>
    public const int Wrong = -1;

    /// <summary>Longest stored answer part; longer input is cut.</summary>
    public const int MaxPartLength = 500;

    /// <summary>Column length: three blitz parts and the two newlines between them.</summary>
    public const int MaxAnswerLength = 3 * MaxPartLength + 2;

    public int Id { get; set; }

    public required string UserId { get; set; }
    public ApplicationUser? User { get; set; }

    /// <summary>The question's package (denormalized: questions never move between packages).</summary>
    public int PackageId { get; set; }
    public Package Package { get; set; } = null!;

    public int QuestionId { get; set; }
    public Question Question { get; set; } = null!;

    /// <summary>The typed answer; duplet/blitz parts joined with a newline. Empty for a blank answer or a pass.</summary>
    public required string Answer { get; set; }

    /// <summary>
    /// The verdict in the <c>ResultsByQuestionJson</c> encoding: <see cref="Correct"/>, <see cref="NotTaken"/>
    /// or (Своя гра) <see cref="Wrong"/>. Starts as <see cref="SystemOutcome"/>; the user may override it.
    /// </summary>
    public int Outcome { get; set; }

    /// <summary>What the system judged at the lock. <c>Outcome != SystemOutcome</c> means the user overrode it.</summary>
    public int SystemOutcome { get; set; }

    public TrainingTimer Timer { get; set; }

    /// <summary>When the answer was locked (UTC).</summary>
    public DateTime AnsweredAt { get; set; }

    /// <summary>The answer split back into its duplet/blitz parts.</summary>
    [NotMapped]
    public IReadOnlyList<string> Parts => Answer.Split('\n');
}
