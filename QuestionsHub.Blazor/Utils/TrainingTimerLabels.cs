using System.Globalization;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Training;

namespace QuestionsHub.Blazor.Utils;

/// <summary>How the training pages name the timer presets and print a score.</summary>
public static class TrainingTimerLabels
{
    public static string Name(TrainingTimer timer) => timer switch
    {
        TrainingTimer.Duplet => "Дуплет",
        TrainingTimer.Blitz => "Бліц",
        TrainingTimer.Shvager => "Своя гра",
        _ => "Звичайне"
    };

    /// <summary>The preset's timing, for a tooltip: «30 + 30 с, 10 с на запис».</summary>
    public static string Hint(TrainingTimer timer)
    {
        var phases = TrainingTimers.PhaseSeconds(timer);
        return timer == TrainingTimer.Shvager
            ? $"{phases[0]} с, щоб натиснути «Відповідаю», {phases[1]} с на відповідь"
            : $"{string.Join(" + ", phases.Take(phases.Count - 1))} с, {phases[^1]} с на запис";
    }

    /// <summary>
    /// The countdown's first value, shown before «Старт»: ЩДК counts the whole minute of discussion down (a duplet
    /// 60 → 30, then 30 → 0), so 60 for every preset; Своя гра the 7 s to press «Відповідаю».
    /// </summary>
    public static int FirstSeconds(TrainingTimer timer)
    {
        var phases = TrainingTimers.PhaseSeconds(timer);
        return timer == TrainingTimer.Shvager ? phases[0] : phases.Take(phases.Count - 1).Sum();
    }

    /// <summary>A Своя гра total with a real minus sign, like the «−70» next to it: «−50», «0», «120».</summary>
    public static string Points(int points) =>
        points < 0 ? "−" + (-points).ToString(CultureInfo.InvariantCulture) : points.ToString(CultureInfo.InvariantCulture);

    /// <summary>«за 21 спільним запитанням», «за 39 спільними запитаннями» — the part after «за».</summary>
    public static string CommonQuestions(int count) =>
        count.ToString(CultureInfo.InvariantCulture) + (count % 10 == 1 && count % 100 != 11 ? " спільним запитанням" : " спільними запитаннями");

    /// <summary>Points with their sign, as a Своя гра mark reads: «+30», «−30», «0».</summary>
    public static string WithSign(int points) => points > 0 ? "+" + Points(points) : Points(points);
}
