using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure.Training;

/// <summary>One package in «Мої тренування».</summary>
/// <param name="Comparison">ЩДК with loaded results: the place among the teams (as on the results page); otherwise null.</param>
/// <param name="HasResults">The package has loaded tournament results to compare with (the results page's default view).</param>
public sealed record TrainingOverviewItem(
    int PackageId,
    string Title,
    PackageType Type,
    DateTime LastPlayedAt,
    TrainingScore Score,
    TrainingComparisonResult? Comparison,
    bool HasResults = false);

/// <summary>A page of «Мої тренування» and the number of packages on all pages.</summary>
public sealed record TrainingOverviewPage(IReadOnlyList<TrainingOverviewItem> Items, int TotalCount);

/// <summary>
/// «Мої тренування»: the user's trainings, most recently played first, a page at a time. The place among the
/// tournament teams is computed when the page opens (no stored copy to go stale), which is why the list is paged.
/// Only the user's own answers are read, and only packages the user can still view are listed.
/// </summary>
public class TrainingOverviewService(IDbContextFactory<QuestionsHubDbContext> dbContextFactory)
{
    public const int PageSize = 20;

    public async Task<TrainingOverviewPage> GetPage(PackageAccessContext access, int page)
    {
        if (!TrainingService.CanTrain(access))
            return new TrainingOverviewPage([], 0);

        var userId = access.UserId!;
        await using var context = await dbContextFactory.CreateDbContextAsync();

        var visible = context.Packages.Where(access.GetViewFilter());
        var perPackage = context.TrainingAnswers.AsNoTracking()
            .Where(a => a.UserId == userId && visible.Any(p => p.Id == a.PackageId))
            .GroupBy(a => a.PackageId)
            .Select(g => new { PackageId = g.Key, LastPlayedAt = g.Max(a => a.AnsweredAt) });

        var total = await perPackage.CountAsync();
        var pageCount = Math.Max(1, (int)Math.Ceiling((double)total / PageSize));
        var rows = await perPackage
            .OrderByDescending(x => x.LastPlayedAt)
            .ThenByDescending(x => x.PackageId)
            .Skip((Math.Clamp(page, 1, pageCount) - 1) * PageSize)
            .Take(PageSize)
            .ToListAsync();
        if (rows.Count == 0)
            return new TrainingOverviewPage([], total);

        var ids = rows.Select(r => r.PackageId).ToList();
        var packages = await context.Packages.AsNoTracking()
            .Where(p => ids.Contains(p.Id))
            .Select(p => new { p.Id, p.Title, p.Type })
            .ToDictionaryAsync(p => p.Id);

        // A package deleted between the two queries (its answers cascaded with it) simply drops out
        rows = rows.Where(r => packages.ContainsKey(r.PackageId)).ToList();
        ids = rows.Select(r => r.PackageId).ToList();

        var tours = await context.Tours.AsNoTracking()
            .Where(t => ids.Contains(t.PackageId))
            .Select(t => new Tour
            {
                Id = t.Id,
                PackageId = t.PackageId,
                Number = t.Number,
                Type = t.Type,
                OrderIndex = t.OrderIndex,
                Blocks = t.Blocks.Select(b => new Block { Id = b.Id, OrderIndex = b.OrderIndex }).ToList(),
                Questions = t.Questions
                    .Select(q => new Question
                    {
                        Id = q.Id, Number = q.Number, OrderIndex = q.OrderIndex, BlockId = q.BlockId, Text = "", Answer = ""
                    })
                    .ToList()
            })
            .ToListAsync();
        var toursByPackage = tours.ToLookup(t => t.PackageId);

        var answers = await context.TrainingAnswers.AsNoTracking()
            .Where(a => a.UserId == userId && ids.Contains(a.PackageId))
            .Select(a => new { a.PackageId, a.QuestionId, a.Outcome })
            .ToListAsync();
        var answersByPackage = answers.ToLookup(a => a.PackageId);

        // ЩДК tournament rows, all loaded sources of each package (the results page's default view)
        var wwwIds = ids.Where(id => packages[id].Type == PackageType.Www).ToList();
        var teams = await context.TeamResults.AsNoTracking()
            .Where(t => wwwIds.Contains(t.ResultsSource.PackageId)
                        && t.ResultsSource.LoadedAt != null && t.ResultsSource.TeamsCount > 0)
            .Select(t => new
            {
                t.ResultsSource.PackageId,
                Team = new TeamResult { Name = t.Name, Points = t.Points, ResultsByQuestionJson = t.ResultsByQuestionJson }
            })
            .ToListAsync();
        var teamsByPackage = teams.ToLookup(t => t.PackageId, t => t.Team);

        // Своя гра: statistics only, compared on the results page; here just whether there is something to compare with
        var shvagerIds = ids.Where(id => packages[id].Type == PackageType.Shvager).ToList();
        var shvagerWithResults = (await context.ResultsSources.AsNoTracking()
                .Where(s => shvagerIds.Contains(s.PackageId) && s.LoadedAt != null && s.TeamsCount > 0)
                .Select(s => s.PackageId)
                .Distinct()
                .ToListAsync())
            .ToHashSet();

        var items = rows.Select(row =>
        {
            var package = packages[row.PackageId];
            var packageTours = toursByPackage[row.PackageId].ToList();
            var order = TrainingOrder.Build(package.Type, packageTours);
            var outcomes = answersByPackage[row.PackageId].ToDictionary(a => a.QuestionId, a => a.Outcome);
            var score = TrainingScore.Compute(order, outcomes);

            TrainingComparisonResult? comparison = null;
            var packageTeams = teamsByPackage[row.PackageId].ToList();
            if (package.Type == PackageType.Www && packageTeams.Count > 0)
            {
                var ordered = TourOrdering.OrderWww(packageTours);
                var regular = ordered.Where(t => t.Type == TourType.Regular).ToList();
                var shootout = ordered.Where(t => t.Type == TourType.Shootout).ToList();
                var scored = order.Where(q => q.Scored).Select(q => q.QuestionId).ToHashSet();
                comparison = TrainingComparison.Build(
                    regular,
                    packageTeams,
                    StandingsBuilder.Build(regular, shootout, packageTeams),
                    outcomes.Where(o => scored.Contains(o.Key)).ToDictionary(o => o.Key, o => o.Value),
                    score.Finished);
            }

            return new TrainingOverviewItem(row.PackageId, package.Title, package.Type, row.LastPlayedAt, score, comparison,
                HasResults: comparison != null || shvagerWithResults.Contains(row.PackageId));
        }).ToList();

        return new TrainingOverviewPage(items, total);
    }
}
