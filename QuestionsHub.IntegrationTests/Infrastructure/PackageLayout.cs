using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;

namespace QuestionsHub.IntegrationTests.Infrastructure;

/// <summary>
/// The structure of a package in one line: tours by number (0 = the warmup, П = the shootout), questions by text, a block
/// with its questions in brackets, e.g. <c>0[w1] 1[a1 a2] 2[Б1(b1 b2) Б2() b3] П[s1]</c>.
/// </summary>
public static partial class PackageLayout
{
    /// <summary>Saves a ЩДК package with this structure, numbered.</summary>
    /// <param name="change">What else the package should have, applied before it is numbered and saved.</param>
    public static async Task<Package> Seed(QuestionsHubAppFactory factory, string layout, Action<Package>? change = null)
    {
        var package = new Package { Title = "Структура", NumberingMode = QuestionNumberingMode.Global };
        foreach (Match tourMatch in TourPattern().Matches(layout))
        {
            var number = tourMatch.Groups["number"].Value;
            var tour = new Tour
            {
                OrderIndex = package.Tours.Count,
                Number = number,
                Type = number switch { "0" => TourType.Warmup, "П" => TourType.Shootout, _ => TourType.Regular }
            };
            package.Tours.Add(tour);

            foreach (Match item in ItemPattern().Matches(tourMatch.Groups["content"].Value))
            {
                Block? block = null;
                if (item.Groups["block"].Success)
                {
                    block = new Block { OrderIndex = tour.Blocks.Count, Name = item.Groups["block"].Value };
                    tour.Blocks.Add(block);
                }

                foreach (var text in item.Groups["questions"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    tour.Questions.Add(new Question { OrderIndex = tour.Questions.Count, Number = "0", Text = text, Answer = "Відповідь", Block = block });
            }
        }

        change?.Invoke(package);
        package.TotalQuestions = package.Tours.Sum(t => t.Questions.Count);
        new PackageRenumberingService().RenumberPackageInMemory(package);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
            db.Packages.Add(package);
            await db.SaveChangesAsync();
        }
        (await Of(factory, package.Id)).Should().Be(layout);
        return package;
    }

    /// <summary>
    /// The structure of a package as its positions describe it; an empty question is «new». Fails unless the positions run
    /// 0..n-1, questions go through the whole tour in the order of display, the numbers follow from the positions, and the
    /// package knows how many questions it has.
    /// </summary>
    /// <param name="numbered">False for a package that keeps the numbers it was imported with.</param>
    public static async Task<string> Of(QuestionsHubAppFactory factory, int packageId, bool numbered = true)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var package = await db.Packages.AsNoTracking().WithEditableGraph().SingleAsync(p => p.Id == packageId);

        var tours = package.Tours.OrderBy(t => t.OrderIndex).ToList();
        tours.Select(t => t.OrderIndex).Should().Equal(Enumerable.Range(0, tours.Count), "tours have positions 0..n-1");
        var parts = tours.Select(tour =>
        {
            var blocks = tour.Blocks.OrderBy(b => b.OrderIndex).ToList();
            blocks.Select(b => b.OrderIndex).Should().Equal(Enumerable.Range(0, blocks.Count), $"blocks of tour {tour.Number}");

            string Questions(int? blockId) => string.Join(' ', tour.Questions.Where(q => q.BlockId == blockId)
                .OrderBy(q => q.OrderIndex).Select(q => q.Text == "" ? "new" : q.Text));

            var items = blocks.Select(b => $"{b.Name ?? "?"}({Questions(b.Id)})").Append(Questions(null)).Where(item => item != "").ToList();
            var shown = string.Join(' ', items);
            string.Join(' ', tour.Questions.OrderBy(q => q.OrderIndex).Select(q => q.Text == "" ? "new" : q.Text))
                .Should().Be(string.Join(' ', QuestionPattern().Matches(shown).Select(m => m.Value)), $"questions of tour {tour.Number} go block after block");
            tour.Questions.Select(q => q.OrderIndex).Order().Should().Equal(Enumerable.Range(0, tour.Questions.Count), $"questions of tour {tour.Number}");
            return $"{tour.Number}[{shown}]";
        }).ToList();

        package.TotalQuestions.Should().Be(tours.Sum(t => t.Questions.Count));
        if (numbered)
        {
            new PackageRenumberingService().RenumberPackageInMemory(package);
            db.ChangeTracker.HasChanges().Should().BeFalse("the package was left numbered");
        }
        return string.Join(' ', parts);
    }

    /// <summary>The ids of the questions by their texts.</summary>
    public static Dictionary<string, int> QuestionIds(this Package package) =>
        package.Tours.SelectMany(t => t.Questions).ToDictionary(q => q.Text, q => q.Id);

    /// <summary>The ids of the blocks by their names.</summary>
    public static Dictionary<string, int> BlockIds(this Package package) =>
        package.Tours.SelectMany(t => t.Blocks).ToDictionary(b => b.Name!, b => b.Id);

    /// <summary>The ids of the tours by their numbers.</summary>
    public static Dictionary<string, int> TourIds(this Package package) => package.Tours.ToDictionary(t => t.Number, t => t.Id);

    [GeneratedRegex(@"(?<number>\S+?)\[(?<content>[^\]]*)\]")]
    private static partial Regex TourPattern();

    [GeneratedRegex(@"(?<block>[^\s()]+)\((?<questions>[^)]*)\)|(?<questions>[^\s()]+)")]
    private static partial Regex ItemPattern();

    [GeneratedRegex(@"[^\s()]+(?![^\s()]*\()")]
    private static partial Regex QuestionPattern();
}
