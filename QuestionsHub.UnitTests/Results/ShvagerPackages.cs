using System.Globalization;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;

namespace QuestionsHub.UnitTests.Results;

/// <summary>Packages that match a fixture tab: the same themes and question texts. Also compiled into the integration tests.</summary>
internal static class ShvagerPackages
{
    /// <summary>
    /// A Своя гра package built from the sheet itself: tour per theme, question per row (ids = 100·tour + value/10),
    /// with the question part of the text only — as the site stores it.
    /// </summary>
    internal static Package For(ShvagerSheet sheet, Action<List<Tour>>? mutate = null)
    {
        var tours = sheet.Themes
            .Select((theme, t) => new Tour
            {
                OrderIndex = t,
                Number = (t + 1).ToString(CultureInfo.InvariantCulture),
                Title = theme.Title,
                Questions = theme.Questions
                    .Select((q, i) => new Question
                    {
                        Id = (t + 1) * 100 + q.Value / 10,
                        OrderIndex = i,
                        Number = q.Value.ToString(CultureInfo.InvariantCulture),
                        Text = QuestionPart(q.Text),
                        Answer = "a"
                    })
                    .ToList()
            })
            .ToList();
        mutate?.Invoke(tours);
        return new Package { Title = "Пакет", Type = PackageType.Shvager, Tours = tours };
    }

    private static string QuestionPart(string sheetText)
    {
        var text = sheetText.Split("\nВідповідь")[0];
        return text.Length > 4 && char.IsAsciiDigit(text[0]) ? text[4..] : text;
    }
}
