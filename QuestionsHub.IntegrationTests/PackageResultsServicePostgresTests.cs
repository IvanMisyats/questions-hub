using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;
using QuestionsHub.IntegrationTests.Infrastructure;
using QuestionsHub.UnitTests.Results;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// Results sources of a package: attaching, loading from every platform, uploaded tables, deleting, and the statistics of the
/// questions after each. The platforms answer with recorded responses. Faults of the database: <see cref="UploadedResultsPostgresTests"/>.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PackageResultsServicePostgresTests(PostgresFixture database)
{
    private readonly PostgresContexts _dbFactory = database.EmptyDatabase();

    #region Helpers

    private PackageResultsService CreateService(FakeResultsHandler handler)
    {
        var httpFactory = new FakeHttpClientFactory(handler);
        var options = Options.Create(new ResultsOptions());
        return new PackageResultsService(
            _dbFactory,
            new RatingResultsClient(httpFactory, options),
            new OpenQuizResultsClient(httpFactory, options),
            new GoogleSheetsResultsClient(httpFactory, options),
            options,
            NullLogger<PackageResultsService>.Instance);
    }

    private async Task<int> SeedWwwPackage(params (TourType Type, string Number, int QuestionCount)[] tours)
    {
        await using var db = _dbFactory.CreateDbContext();
        var package = new Package { Title = "Пакет", Type = PackageType.Www };
        foreach (var (type, number, count) in tours)
        {
            var tour = new Tour { Number = number, Type = type, OrderIndex = package.Tours.Count };
            for (var i = 0; i < count; i++)
            {
                tour.Questions.Add(new Question
                {
                    OrderIndex = i,
                    Number = (i + 1).ToString(CultureInfo.InvariantCulture),
                    Text = "текст",
                    Answer = "відповідь"
                });
            }

            package.Tours.Add(tour);
        }

        db.Packages.Add(package);
        await db.SaveChangesAsync();
        return package.Id;
    }

    /// <summary>Package question ids in stats-mapping order (regular tours and their questions by position).</summary>
    private async Task<List<int>> GetRegularQuestionIds(int packageId)
    {
        await using var db = _dbFactory.CreateDbContext();
        var tours = await db.Tours
            .Include(t => t.Questions)
            .Where(t => t.PackageId == packageId && t.Type == TourType.Regular)
            .ToListAsync();
        return tours
            .OrderBy(t => t.OrderIndex)
            .SelectMany(t => t.Questions.OrderBy(q => q.OrderIndex))
            .Select(q => q.Id)
            .ToList();
    }

    private async Task<Dictionary<int, QuestionStat>> GetStats(int packageId)
    {
        await using var db = _dbFactory.CreateDbContext();
        var questionIds = await db.Questions
            .Where(q => q.Tour.PackageId == packageId)
            .Select(q => q.Id)
            .ToListAsync();
        return await db.QuestionStats
            .Where(s => questionIds.Contains(s.QuestionId))
            .ToDictionaryAsync(s => s.QuestionId);
    }

    private static FakeResultsHandler HandlerForRating13097()
    {
        return new FakeResultsHandler()
            .Add("/tournaments/13097/results", ResultsFixtures.Read("rating_results_13097.json"))
            .Add("/tournaments/13097", ResultsFixtures.Read("rating_tournament_13097.json"));
    }

    /// <summary>Synthetic small Rating tournament: one tour, 3 questions, given team masks.</summary>
    private static FakeResultsHandler AddSyntheticRating(FakeResultsHandler handler, int tournamentId, params (string Name, string Mask)[] teams)
    {
        var teamsJson = string.Join(",", teams.Select((t, i) =>
            $$"""{"team":{"id":{{i + 1}},"name":"{{t.Name}}","town":null},"mask":"{{t.Mask}}","questionsTotal":{{t.Mask.Count(c => c == '1')}},"position":{{i + 1}}.0}"""));
        return handler
            .Add($"/tournaments/{tournamentId}/results", $"[{teamsJson}]")
            .Add($"/tournaments/{tournamentId}", $$"""{"id":{{tournamentId}},"questionQty":{"1":3},"hideResultsTo":"2000-01-01T00:00:00+00:00"}""");
    }

    #endregion

    #region AttachSource

    [SkippableFact]
    public async Task AttachSource_RatingUrl_DetectsPlatformAndCreatesSource()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var service = CreateService(new FakeResultsHandler());

        var source = await service.AttachSource(packageId, "https://rating.chgk.info/tournament/13097");

        source.Id.Should().BePositive();
        source.Platform.Should().Be(ResultsPlatform.Rating);
        source.ExternalId.Should().Be("13097");
        source.LoadedAt.Should().BeNull();
        source.DisplayUrl.Should().Be("https://rating.chgk.info/tournament/13097");
        source.CreatedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    }

    [SkippableTheory]
    [InlineData("https://rating.chgk.info/tournament/13097/statistics")]
    [InlineData("https://rating.chgk.info/tournament/13097/tours")]
    [InlineData("https://rating.chgk.info/tournament/13097")]
    [InlineData("13097")]
    public async Task AttachSource_SameTournamentDifferentUrlForms_RejectedAsDuplicate(string secondUrl)
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var service = CreateService(new FakeResultsHandler());
        await service.AttachSource(packageId, "https://rating.chgk.info/tournament/13097");

        var act = () => service.AttachSource(packageId, secondUrl);

        await act.Should().ThrowAsync<ResultsLoadException>().WithMessage("*вже додано*");
    }

    [SkippableTheory]
    [InlineData("not a url")]
    [InlineData("https://www.open-quiz.com/results.html?quiz=25795")] // OpenQuiz host but no token — error, not «Other»
    public async Task AttachSource_InvalidUrl_Throws(string url)
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var service = CreateService(new FakeResultsHandler());

        var act = () => service.AttachSource(packageId, url);

        await act.Should().ThrowAsync<ResultsLoadException>();
    }

    [SkippableFact]
    public async Task AttachSource_RatingLinkOnShvagerPackage_Throws()
    {
        int packageId;
        await using (var db = _dbFactory.CreateDbContext())
        {
            var package = new Package { Title = "Своя гра", Type = PackageType.Shvager };
            db.Packages.Add(package);
            await db.SaveChangesAsync();
            packageId = package.Id;
        }

        var service = CreateService(new FakeResultsHandler());

        var act = () => service.AttachSource(packageId, "13097");

        await act.Should().ThrowAsync<ResultsLoadException>().WithMessage("*Що?Де?Коли?*");
    }

    [SkippableFact]
    public async Task AttachSource_OtherPlatform_SetsDisplayUrlImmediately()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var service = CreateService(new FakeResultsHandler());

        var source = await service.AttachSource(packageId, "https://docs.google.com/document/d/abc");

        source.DisplayUrl.Should().Be("https://docs.google.com/document/d/abc");
        source.ExternalId.Should().BeNull();
    }

    #endregion

    #region LoadSource

    [SkippableFact]
    public async Task LoadSource_Rating13097_LoadsTeamsAndComputesStats()
    {
        var packageId = await SeedWwwPackage(
            (TourType.Regular, "1", 12), (TourType.Regular, "2", 12), (TourType.Regular, "3", 12));
        var service = CreateService(HandlerForRating13097());
        var source = await service.AttachSource(packageId, "13097");

        var loaded = await service.LoadSource(source.Id);

        loaded.LoadedAt.Should().NotBeNull();
        loaded.LoadError.Should().BeNull();
        loaded.TeamsCount.Should().Be(17);
        loaded.StatsMapped.Should().BeTrue();
        loaded.RawPayload.Should().NotBeNullOrEmpty();
        loaded.DisplayUrl.Should().Be("https://rating.chgk.info/tournament/13097");

        var questionIds = await GetRegularQuestionIds(packageId);
        var stats = await GetStats(packageId);
        stats.Should().HaveCount(36);
        stats[questionIds[10]].Should().Match<QuestionStat>(s => s.CorrectCount == 14 && s.TotalTeams == 17); // Q11
        stats[questionIds[5]].Should().Match<QuestionStat>(s => s.CorrectCount == 0 && s.TotalTeams == 17);   // Q6

        await using var db = _dbFactory.CreateDbContext();
        (await db.TeamResults.CountAsync(t => t.ResultsSourceId == source.Id)).Should().Be(17);
    }

    /// <summary>
    /// Mapping stats onto the question layout must not interleave with an agent changeset changing it:
    /// the slow fetch happens first, then the layout is read and written under the package write lock.
    /// </summary>
    [SkippableFact]
    public async Task LoadSource_FetchesOutsideTheLock_ButMapsAndWritesUnderIt()
    {
        var packageId = await SeedWwwPackage(
            (TourType.Regular, "1", 12), (TourType.Regular, "2", 12), (TourType.Regular, "3", 12));
        var handler = HandlerForRating13097();
        var service = CreateService(handler);
        var source = await service.AttachSource(packageId, "13097");

        Task<ResultsSource> load;
        using (await PackageWriteLocks.Acquire(packageId))
        {
            load = service.LoadSource(source.Id);
            await Task.Delay(300);

            handler.RequestedUrls.Should().NotBeEmpty("the platform fetch does not wait for the lock");
            load.IsCompleted.Should().BeFalse("mapping and writing wait for the package write lock");
        }

        (await load).StatsMapped.Should().BeTrue();
    }

    [SkippableFact]
    public async Task LoadSource_QuestionCountMismatch_LoadsStandingsWithoutStats()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 12), (TourType.Regular, "2", 12));
        var service = CreateService(HandlerForRating13097());
        var source = await service.AttachSource(packageId, "13097");

        var loaded = await service.LoadSource(source.Id);

        loaded.TeamsCount.Should().Be(17);
        loaded.StatsMapped.Should().BeFalse();
        loaded.WarningsJson.Should().Contain("не збігається");

        (await GetStats(packageId)).Should().BeEmpty();
        await using var db = _dbFactory.CreateDbContext();
        var teams = await db.TeamResults.Where(t => t.ResultsSourceId == source.Id).ToListAsync();
        teams.Should().HaveCount(17);
        teams.Should().OnlyContain(t => t.ResultsByQuestionJson == null);
    }

    [SkippableFact]
    public async Task LoadSource_FailedReload_KeepsPreviousResults()
    {
        var packageId = await SeedWwwPackage(
            (TourType.Regular, "1", 12), (TourType.Regular, "2", 12), (TourType.Regular, "3", 12));
        var okService = CreateService(HandlerForRating13097());
        var source = await okService.AttachSource(packageId, "13097");
        await okService.LoadSource(source.Id);
        var loadedAt = (await okService.GetSourcesForPackage(packageId)).Single().LoadedAt;

        var failingService = CreateService(new FakeResultsHandler()); // every request → 404
        var reloaded = await failingService.LoadSource(source.Id);

        reloaded.LoadError.Should().NotBeNullOrEmpty();
        reloaded.LoadedAt.Should().Be(loadedAt); // unchanged

        var questionIds = await GetRegularQuestionIds(packageId);
        var stats = await GetStats(packageId);
        stats[questionIds[10]].CorrectCount.Should().Be(14); // old stats intact
        await using var db = _dbFactory.CreateDbContext();
        (await db.TeamResults.CountAsync(t => t.ResultsSourceId == source.Id)).Should().Be(17);
    }

    [SkippableFact]
    public async Task LoadSource_EmbargoedTournament_StoresEmbargoDateAndNoResults()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 36));
        var handler = new FakeResultsHandler()
            .Add("/tournaments/99999/results", ResultsFixtures.Read("rating_results_embargoed.json"))
            .Add("/tournaments/99999", ResultsFixtures.Read("rating_tournament_embargoed.json"));
        var service = CreateService(handler);
        var source = await service.AttachSource(packageId, "99999");

        var loaded = await service.LoadSource(source.Id);

        loaded.LoadError.Should().Contain("приховано");
        loaded.ResultsAvailableAfter.Should().Be(new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        loaded.LoadedAt.Should().BeNull();
        loaded.TeamsCount.Should().BeNull();

        await using var db = _dbFactory.CreateDbContext();
        (await db.TeamResults.CountAsync(t => t.ResultsSourceId == source.Id)).Should().Be(0);
    }

    [SkippableFact]
    public async Task LoadSource_TwoSources_StatsSummed_ReloadAndDeleteStayConsistent()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var handler = new FakeResultsHandler();
        AddSyntheticRating(handler, 101, ("Перша", "110"), ("Друга", "010"));
        AddSyntheticRating(handler, 102, ("Третя", "101"));
        var service = CreateService(handler);

        var source1 = await service.AttachSource(packageId, "101");
        var source2 = await service.AttachSource(packageId, "102");
        await service.LoadSource(source1.Id);
        await service.LoadSource(source2.Id);

        var questionIds = await GetRegularQuestionIds(packageId);
        var stats = await GetStats(packageId);
        stats[questionIds[0]].Should().Match<QuestionStat>(s => s.CorrectCount == 2 && s.TotalTeams == 3);
        stats[questionIds[1]].Should().Match<QuestionStat>(s => s.CorrectCount == 2 && s.TotalTeams == 3);
        stats[questionIds[2]].Should().Match<QuestionStat>(s => s.CorrectCount == 1 && s.TotalTeams == 3);

        // Reloading source 1 must not corrupt source 2's contribution (full re-aggregation)
        await service.LoadSource(source1.Id);
        stats = await GetStats(packageId);
        stats[questionIds[0]].Should().Match<QuestionStat>(s => s.CorrectCount == 2 && s.TotalTeams == 3);
        stats[questionIds[2]].Should().Match<QuestionStat>(s => s.CorrectCount == 1 && s.TotalTeams == 3);

        // Deleting source 2 re-aggregates down to source 1 alone
        await service.DeleteSource(source2.Id);
        stats = await GetStats(packageId);
        stats[questionIds[0]].Should().Match<QuestionStat>(s => s.CorrectCount == 1 && s.TotalTeams == 2);
        stats[questionIds[1]].Should().Match<QuestionStat>(s => s.CorrectCount == 2 && s.TotalTeams == 2);
        stats[questionIds[2]].Should().Match<QuestionStat>(s => s.CorrectCount == 0 && s.TotalTeams == 2);
    }

    [SkippableFact]
    public async Task LoadSource_OpenQuizWithShootout_MapsShootoutWithOwnDenominator()
    {
        var packageId = await SeedWwwPackage(
            (TourType.Regular, "1", 12), (TourType.Regular, "2", 12), (TourType.Regular, "3", 12),
            (TourType.Regular, "4", 12), (TourType.Regular, "5", 12), (TourType.Shootout, "П", 5));
        var handler = new FakeResultsHandler()
            .Add("/static/25795-TOKEN/results.json", ResultsFixtures.Read("openquiz_results_25795.json"));
        var service = CreateService(handler);
        var source = await service.AttachSource(packageId,
            "https://www.open-quiz.com/results.html?who=res&quiz=25795&token=TOKEN");

        var loaded = await service.LoadSource(source.Id);

        loaded.TeamsCount.Should().Be(44);
        loaded.StatsMapped.Should().BeTrue();

        var regularIds = await GetRegularQuestionIds(packageId);
        var stats = await GetStats(packageId);
        stats[regularIds[0]].Should().Match<QuestionStat>(s => s.CorrectCount == 42 && s.TotalTeams == 44); // Q1

        await using var db = _dbFactory.CreateDbContext();
        var shootoutIds = await db.Questions
            .Where(q => q.Tour.PackageId == packageId && q.Tour.Type == TourType.Shootout)
            .OrderBy(q => q.OrderIndex)
            .Select(q => q.Id)
            .ToListAsync();
        stats[shootoutIds[0]].Should().Match<QuestionStat>(s => s.CorrectCount == 2 && s.TotalTeams == 2); // "101"
        stats[shootoutIds[3]].Should().Match<QuestionStat>(s => s.CorrectCount == 0 && s.TotalTeams == 2); // "104"
    }

    [SkippableFact]
    public async Task LoadSource_OtherPlatform_Throws()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var service = CreateService(new FakeResultsHandler());
        var source = await service.AttachSource(packageId, "https://example.com/results");

        var act = () => service.LoadSource(source.Id);

        await act.Should().ThrowAsync<ResultsLoadException>().WithMessage("*не завантажується*");
    }

    [SkippableFact]
    public async Task LoadSource_Failure_StoresErrorDetail_ClearedOnSuccessfulReload()
    {
        var packageId = await SeedWwwPackage(
            (TourType.Regular, "1", 12), (TourType.Regular, "2", 12), (TourType.Regular, "3", 12));
        // HTTP 200 with an HTML body → ResultsLoadException with a JsonException inside
        var brokenHandler = new FakeResultsHandler()
            .Add("/tournaments/13097", "<html>maintenance</html>");
        var brokenService = CreateService(brokenHandler);
        var source = await brokenService.AttachSource(packageId, "13097");

        var failed = await brokenService.LoadSource(source.Id);

        failed.LoadError.Should().Contain("некоректні дані");
        failed.LoadErrorDetail.Should().Contain("System.Text.Json");

        var okService = CreateService(HandlerForRating13097());
        var reloaded = await okService.LoadSource(source.Id);

        reloaded.LoadError.Should().BeNull();
        reloaded.LoadErrorDetail.Should().BeNull();
    }

    [SkippableFact]
    public async Task LoadSource_CorruptStoredTeamJson_RecomputeSkipsRowInsteadOfCrashing()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var handler = new FakeResultsHandler();
        AddSyntheticRating(handler, 101, ("Перша", "110"), ("Друга", "010"));
        AddSyntheticRating(handler, 102, ("Третя", "101"));
        var service = CreateService(handler);
        var source1 = await service.AttachSource(packageId, "101");
        await service.LoadSource(source1.Id);

        await using (var db = _dbFactory.CreateDbContext())
        {
            var row = await db.TeamResults.FirstAsync(t => t.Name == "Перша");
            row.ResultsByQuestionJson = "[\"not a dictionary\"]"; // the column is jsonb, so it is JSON at least
            await db.SaveChangesAsync();
        }

        var source2 = await service.AttachSource(packageId, "102");
        var loaded = await service.LoadSource(source2.Id);

        loaded.LoadError.Should().BeNull();
        var questionIds = await GetRegularQuestionIds(packageId);
        var stats = await GetStats(packageId);
        // «Перша» (110, corrupted) drops out; «Друга» (010) + «Третя» (101) remain
        stats[questionIds[0]].Should().Match<QuestionStat>(s => s.CorrectCount == 1 && s.TotalTeams == 2);
        stats[questionIds[1]].Should().Match<QuestionStat>(s => s.CorrectCount == 1 && s.TotalTeams == 2);
        stats[questionIds[2]].Should().Match<QuestionStat>(s => s.CorrectCount == 1 && s.TotalTeams == 2);
    }

    #endregion

    #region Play dates

    private async Task SetPlayedDates(int packageId, DateOnly? from, DateOnly? to)
    {
        await using var db = _dbFactory.CreateDbContext();
        var package = await db.Packages.FirstAsync(p => p.Id == packageId);
        package.PlayedFrom = from;
        package.PlayedTo = to;
        await db.SaveChangesAsync();
    }

    private async Task<(DateOnly? From, DateOnly? To)> GetPlayedDates(int packageId)
    {
        await using var db = _dbFactory.CreateDbContext();
        var package = await db.Packages.AsNoTracking().FirstAsync(p => p.Id == packageId);
        return (package.PlayedFrom, package.PlayedTo);
    }

    [SkippableFact]
    public async Task LoadSource_PackageWithoutDates_FillsThemFromTournament()
    {
        var packageId = await SeedWwwPackage(
            (TourType.Regular, "1", 12), (TourType.Regular, "2", 12), (TourType.Regular, "3", 12));
        var service = CreateService(HandlerForRating13097());
        var source = await service.AttachSource(packageId, "13097");

        var loaded = await service.LoadSource(source.Id);

        (await GetPlayedDates(packageId)).Should().Be((new DateOnly(2026, 5, 21), new DateOnly(2026, 5, 28)));
        loaded.PlayDatesFilled.Should().BeTrue();
        (await service.LoadSource(source.Id)).PlayDatesFilled.Should().BeFalse("they are filled already");
    }

    [SkippableTheory]
    [InlineData("2026-01-10", null)]
    [InlineData("2026-01-10", "2026-01-12")]
    [InlineData(null, "2026-01-12")]
    public async Task LoadSource_PackageWithDates_KeepsThem(string? from, string? to)
    {
        var packageId = await SeedWwwPackage(
            (TourType.Regular, "1", 12), (TourType.Regular, "2", 12), (TourType.Regular, "3", 12));
        DateOnly? fromDate = from == null ? null : DateOnly.Parse(from, CultureInfo.InvariantCulture);
        DateOnly? toDate = to == null ? null : DateOnly.Parse(to, CultureInfo.InvariantCulture);
        await SetPlayedDates(packageId, fromDate, toDate);
        var service = CreateService(HandlerForRating13097());
        var source = await service.AttachSource(packageId, "13097");

        var loaded = await service.LoadSource(source.Id);

        (await GetPlayedDates(packageId)).Should().Be((fromDate, toDate));
        loaded.PlayDatesFilled.Should().BeFalse();
    }

    [SkippableFact]
    public async Task LoadSource_SecondTournament_DoesNotChangeDatesFilledByFirst()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        const string results = """[{"team":{"id":1,"name":"А","town":null},"mask":"101","questionsTotal":2,"position":1.0}]""";
        var handler = new FakeResultsHandler()
            .Add("/tournaments/1/results", results)
            .Add("/tournaments/1", """{"id":1,"questionQty":{"1":3},"dateStart":"2024-06-01T09:00:00+00:00","dateEnd":"2024-06-01T18:00:00+00:00"}""")
            .Add("/tournaments/2/results", results)
            .Add("/tournaments/2", """{"id":2,"questionQty":{"1":3},"dateStart":"2024-07-01T09:00:00+00:00","dateEnd":"2024-07-02T18:00:00+00:00"}""");
        var service = CreateService(handler);

        await service.LoadSource((await service.AttachSource(packageId, "1")).Id);
        await service.LoadSource((await service.AttachSource(packageId, "2")).Id);

        (await GetPlayedDates(packageId)).Should().Be((new DateOnly(2024, 6, 1), (DateOnly?)null));
    }

    [SkippableFact]
    public async Task LoadSource_EmbargoedTournament_StillFillsDates()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var handler = new FakeResultsHandler()
            .Add("/tournaments/1/results", """[{"team":{"id":1,"name":"А","town":null},"mask":null,"questionsTotal":null,"position":null}]""")
            .Add("/tournaments/1", """{"id":1,"questionQty":{"1":3},"hideResultsTo":"2099-01-01T00:00:00+00:00","dateStart":"2024-06-01T09:00:00+00:00","dateEnd":"2024-06-03T18:00:00+00:00"}""");
        var service = CreateService(handler);
        var source = await service.AttachSource(packageId, "1");

        var loaded = await service.LoadSource(source.Id);

        loaded.LoadError.Should().Contain("приховано");
        (await GetPlayedDates(packageId)).Should().Be((new DateOnly(2024, 6, 1), new DateOnly(2024, 6, 3)));
        loaded.PlayDatesFilled.Should().BeTrue();
    }

    [SkippableFact]
    public async Task LoadSource_NoResultsYet_StillFillsDates()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var handler = new FakeResultsHandler()
            .Add("/tournaments/1/results", "[]")
            .Add("/tournaments/1", """{"id":1,"questionQty":{"1":3},"dateStart":"2024-06-01T09:00:00+00:00","dateEnd":"2024-06-01T18:00:00+00:00"}""");
        var service = CreateService(handler);
        var source = await service.AttachSource(packageId, "1");

        var loaded = await service.LoadSource(source.Id);

        loaded.LoadError.Should().Contain("немає результатів");
        (await GetPlayedDates(packageId)).Should().Be((new DateOnly(2024, 6, 1), (DateOnly?)null));
    }

    #endregion

    #region DeleteSource

    [SkippableFact]
    public async Task DeleteSource_RemovesTeamResultsAndStats()
    {
        var packageId = await SeedWwwPackage(
            (TourType.Regular, "1", 12), (TourType.Regular, "2", 12), (TourType.Regular, "3", 12));
        var service = CreateService(HandlerForRating13097());
        var source = await service.AttachSource(packageId, "13097");
        await service.LoadSource(source.Id);

        await service.DeleteSource(source.Id);

        (await service.GetSourcesForPackage(packageId)).Should().BeEmpty();
        (await GetStats(packageId)).Should().BeEmpty();
        await using var db = _dbFactory.CreateDbContext();
        (await db.TeamResults.CountAsync()).Should().Be(0);
    }

    /// <summary>A double click, or two people: the second one finds nothing to delete.</summary>
    [SkippableFact]
    public async Task DeleteSource_TwiceAtOnce_DeletesOnce()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var service = CreateService(AddSyntheticRating(new FakeResultsHandler(), 101, ("Перша", "110")));
        var source = await service.AttachSource(packageId, "101");
        await service.LoadSource(source.Id);

        Task[] deletes;
        using (await PackageWriteLocks.Acquire(packageId))
        {
            deletes = [service.DeleteSource(source.Id), service.DeleteSource(source.Id)];
            await Task.Delay(300);
            deletes.Should().OnlyContain(d => !d.IsCompleted, "a delete waits for the package write lock");
        }

        await Task.WhenAll(deletes);
        (await service.GetSourcesForPackage(packageId)).Should().BeEmpty();
        (await GetStats(packageId)).Should().BeEmpty();
    }

    #endregion

    #region Своя гра (Google Sheets)

    private const string SheetLink = "https://docs.google.com/spreadsheets/d/0123456789abcdefghijABCDEFGHIJ0123456789_-xy/edit#gid=286846599";

    /// <summary>A Своя гра package whose themes and question texts are those of the fixture tab.</summary>
    private async Task<int> SeedShvagerPackageFor(string fixture, Action<List<Tour>>? mutate = null)
    {
        var package = ShvagerPackages.For(ShvagerSheetParser.Parse(ResultsFixtures.Read(fixture)), mutate);
        foreach (var question in package.Tours.SelectMany(t => t.Questions))
        {
            question.Id = 0;
        }

        await using var db = _dbFactory.CreateDbContext();
        db.Packages.Add(package);
        await db.SaveChangesAsync();
        return package.Id;
    }

    private static FakeResultsHandler SheetHandler(string fixture) =>
        new FakeResultsHandler().Add("/export?format=csv&gid=286846599", ResultsFixtures.Read(fixture));

    /// <summary>Question ids in theme order (tours by OrderIndex, questions by OrderIndex).</summary>
    private async Task<List<int>> GetShvagerQuestionIds(int packageId)
    {
        await using var db = _dbFactory.CreateDbContext();
        var tours = await db.Tours.Include(t => t.Questions).Where(t => t.PackageId == packageId).ToListAsync();
        return tours.OrderBy(t => t.OrderIndex).SelectMany(t => t.Questions.OrderBy(q => q.OrderIndex)).Select(q => q.Id).ToList();
    }

    [SkippableFact]
    public async Task AttachSource_SheetsTabLinkOnShvager_IsLoadable_WithCanonicalDisplayUrl()
    {
        var packageId = await SeedShvagerPackageFor("shvager_osin2026_kolo1.csv");

        var source = await CreateService(new FakeResultsHandler()).AttachSource(packageId, SheetLink);

        source.Platform.Should().Be(ResultsPlatform.GoogleSheets);
        source.ExternalId.Should().Be("0123456789abcdefghijABCDEFGHIJ0123456789_-xy:286846599");
        source.DisplayUrl.Should().Be("https://docs.google.com/spreadsheets/d/0123456789abcdefghijABCDEFGHIJ0123456789_-xy/edit#gid=286846599");
    }

    [SkippableFact]
    public async Task AttachSource_SheetsLinkOnWww_StaysAPlainLink_AndOtherLinksWorkForShvager()
    {
        var wwwId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var shvagerId = await SeedShvagerPackageFor("shvager_osin2026_kolo1.csv");
        var service = CreateService(new FakeResultsHandler());

        (await service.AttachSource(wwwId, SheetLink)).Platform.Should().Be(ResultsPlatform.Other);
        (await service.AttachSource(shvagerId, "https://example.com/results")).Platform.Should().Be(ResultsPlatform.Other);
        await FluentActions.Awaiting(() => service.AttachSource(shvagerId, "https://www.open-quiz.com/results.html?who=res&quiz=1&token=abc"))
            .Should().ThrowAsync<ResultsLoadException>().WithMessage("*Google Таблиці*");
    }

    [SkippableFact]
    public async Task LoadSource_ShvagerTab_StoresPlayersByBattle_AndBattleStats()
    {
        var packageId = await SeedShvagerPackageFor("shvager_osin2026_kolo1.csv");
        var service = CreateService(SheetHandler("shvager_osin2026_kolo1.csv"));
        var attached = await service.AttachSource(packageId, SheetLink);

        var source = await service.LoadSource(attached.Id);

        source.LoadError.Should().BeNull();
        source.LoadedAt.Should().NotBeNull();
        source.TeamsCount.Should().Be(104);
        source.BattlesCount.Should().Be(26);
        source.StatsMapped.Should().BeTrue();
        source.WarningsJson.Should().Contain("Незвичні позначки");
        JsonSerializer.Deserialize<string>(source.RawPayload!).Should().StartWith(",,кільк. плюсів");

        var ids = await GetShvagerQuestionIds(packageId);
        var stats = await GetStats(packageId);
        stats.Should().HaveCount(40).And.OnlyContain(s => s.Value.TotalTeams == 26 && s.Value.WrongCount != null);
        stats[ids[0]].Should().BeEquivalentTo(new { CorrectCount = 25, TotalTeams = 26, WrongCount = 4 });
        stats[ids[^1]].Should().BeEquivalentTo(new { CorrectCount = 0, TotalTeams = 26, WrongCount = 4 });

        await using var db = _dbFactory.CreateDbContext();
        var rows = await db.TeamResults.OrderBy(t => t.Id).ToListAsync();
        rows.Should().HaveCount(104);
        rows.Sum(r => r.Points).Should().Be(7500);
        rows[0].Should().BeEquivalentTo(new { Name = "Гравець 1", BattleNumber = 1, BattleLabel = "Ліга А, червоний", Division = "А", Position = (decimal?)null });
        rows.Select(r => r.BattleNumber).Distinct().Should().HaveCount(26);
        ResultsJson.ParseResultsByQuestion(rows[0].ResultsByQuestionJson)!.Should().HaveCount(40);
    }

    [SkippableFact]
    public async Task LoadSource_ShvagerTab_UnplayedBattleSlotIsNotStored()
    {
        var packageId = await SeedShvagerPackageFor("shvager_osin2026_kolo3.csv");
        var service = CreateService(SheetHandler("shvager_osin2026_kolo3.csv"));

        var source = await service.LoadSource((await service.AttachSource(packageId, SheetLink)).Id);

        source.TeamsCount.Should().Be(102);
        source.BattlesCount.Should().Be(26);
    }

    [SkippableFact]
    public async Task LoadSource_TabOfAnotherRound_FailsAndKeepsThePreviousResults()
    {
        var packageId = await SeedShvagerPackageFor("shvager_osin2026_kolo1.csv");
        var source = await CreateService(SheetHandler("shvager_osin2026_kolo1.csv"))
            .LoadSource((await CreateService(new FakeResultsHandler()).AttachSource(packageId, SheetLink)).Id);
        var before = await GetStats(packageId);

        var reloaded = await CreateService(SheetHandler("shvager_osin2026_kolo3.csv")).LoadSource(source.Id);

        reloaded.LoadError.Should().Contain("не відповідає пакету");
        reloaded.TeamsCount.Should().Be(104);
        (await GetStats(packageId)).Should().BeEquivalentTo(before);
        await using var db = _dbFactory.CreateDbContext();
        (await db.TeamResults.CountAsync()).Should().Be(104);
    }

    [SkippableFact]
    public async Task LoadSource_GridTabOfAnotherEdition_StoresOnlyTheSharedQuestions()
    {
        // The package has the tab's themes in reverse order; theme 1 lost its question for 10 and has the one for 20 at 50
        var packageId = await SeedShvagerPackageFor("shvager_grid_text_in_b.csv", tours =>
        {
            var q = tours[0].Questions;
            (q[1].Text, q[4].Text) = (q[4].Text, q[1].Text);
            q[0].Text = "Запитання іншої редакції туру, якого таблиця не має";
            tours.ForEach(t => t.OrderIndex = -t.OrderIndex);
        });
        var sheet = ShvagerSheetParser.Parse(ResultsFixtures.Read("shvager_grid_text_in_b.csv"));
        var service = CreateService(SheetHandler("shvager_grid_text_in_b.csv"));

        var source = await service.LoadSource((await service.AttachSource(packageId, SheetLink)).Id);

        source.LoadError.Should().BeNull();
        source.StatsMapped.Should().BeTrue();
        source.BattlesCount.Should().Be(sheet.Battles.Count);
        JsonSerializer.Deserialize<List<string>>(source.WarningsJson!).Should().HaveCount(2)
            .And.Contain(w => w.Contains("немає в пакеті: 1 (тема 1: 10)")).And.Contain(w => w.Contains("іншим номіналом, ніж у пакеті: 2"));

        // The sheet's theme 1 is the package's last one
        var ids = (await GetShvagerQuestionIds(packageId)).TakeLast(5).ToList();
        var stats = await GetStats(packageId);
        stats.Should().HaveCount(39).And.NotContainKey(ids[0]);
        stats[ids[4]].CorrectCount.Should().Be(sheet.Themes[0].Questions[1].Marks.Count(m => m == ShvagerMark.Correct));
        stats[ids[1]].CorrectCount.Should().Be(sheet.Themes[0].Questions[4].Marks.Count(m => m == ShvagerMark.Correct));

        await using var db = _dbFactory.CreateDbContext();
        var rows = await db.TeamResults.OrderBy(t => t.Id).ToListAsync();
        rows.Select(r => r.Points).Should().Equal(
            sheet.Players.Select((_, p) => (decimal)sheet.Questions.Sum(q => q.Value * (int)q.Marks[p])), "points come from everything played, at the sheet's values");
        ResultsJson.ParseResultsByQuestion(rows[0].ResultsByQuestionJson)!.Should().HaveCount(39);
    }

    [SkippableFact]
    public async Task LoadSource_TwoTabsOfOnePackage_EachAddsItsOwnQuestions()
    {
        const string secondGid = "286846600";
        var second = ShvagerPackages.For(ShvagerSheetParser.Parse(ResultsFixtures.Read("shvager_grid_text_in_a.csv")));
        var packageId = await SeedShvagerPackageFor("shvager_grid_text_in_b.csv", tours =>
        {
            foreach (var tour in second.Tours)
            {
                tour.Id = 0;
                tour.OrderIndex += 8;
                tours.Add(tour);
            }
        });
        var service = CreateService(SheetHandler("shvager_grid_text_in_b.csv")
            .Add($"/export?format=csv&gid={secondGid}", ResultsFixtures.Read("shvager_grid_text_in_a.csv")));

        var first = await service.LoadSource((await service.AttachSource(packageId, SheetLink)).Id);
        (await GetStats(packageId)).Should().HaveCount(40);
        var other = await service.LoadSource((await service.AttachSource(packageId, SheetLink.Replace("286846599", secondGid))).Id);

        other.LoadError.Should().BeNull();
        var ids = await GetShvagerQuestionIds(packageId);
        var stats = await GetStats(packageId);
        stats.Should().HaveCount(80);
        ids.Take(40).Should().OnlyContain(id => stats[id].TotalTeams == first.BattlesCount);
        ids.Skip(40).Should().OnlyContain(id => stats[id].TotalTeams == other.BattlesCount);
    }

    [SkippableFact]
    public async Task LoadSource_EmptyTab_StoresTheParserMessage()
    {
        var packageId = await SeedShvagerPackageFor("shvager_osin2026_kolo1.csv");
        var service = CreateService(SheetHandler("shvager_osin2026_final.csv"));

        var source = await service.LoadSource((await service.AttachSource(packageId, SheetLink)).Id);

        source.LoadedAt.Should().BeNull();
        source.LoadError.Should().Contain("немає запитань");
    }

    [SkippableFact]
    public async Task DeleteSource_Shvager_RemovesPlayersAndStats()
    {
        var packageId = await SeedShvagerPackageFor("shvager_osin2026_kolo1.csv");
        var service = CreateService(SheetHandler("shvager_osin2026_kolo1.csv"));
        var source = await service.LoadSource((await service.AttachSource(packageId, SheetLink)).Id);

        await service.DeleteSource(source.Id);

        (await GetStats(packageId)).Should().BeEmpty();
        await using var db = _dbFactory.CreateDbContext();
        (await db.TeamResults.CountAsync()).Should().Be(0);
    }

    #endregion

    #region Uploaded results

    /// <summary>Two leagues' worth of variety: tour sums, a tie-break, places, answers to 4 questions (tours of 2).</summary>
    private const string Upload = """
        {
          "format": "qh-results/1", "title": "Кубок, перша ліга", "sourceUrl": "https://example.org/cup", "provenance": "Архів клубу",
          "played": { "from": "2004-01-17", "to": "2004-01-18" }, "tiebreakLabel": "Рейтинг",
          "questions": [
            { "name": "1", "kind": "regular" }, { "name": "2", "kind": "regular" },
            { "name": "3", "kind": "regular" }, { "name": "4", "kind": "regular" } ],
          "teams": [
            { "name": "Команда А", "town": "Львів", "points": 3, "position": 1, "tiebreak": 312.5, "tourPoints": [2, 1], "answers": [1, 1, 1, 0] },
            { "name": "Команда Б", "points": 1, "position": 2, "tiebreak": 200, "tourPoints": [1, 0], "answers": [1, 0, 0, null] } ]
        }
        """;

    /// <summary>The fewest fields: standings only, nothing optional.</summary>
    private const string BareUpload = """
        { "format": "qh-results/1", "title": "Кубок, друга ліга", "teams": [ { "name": "Команда В", "points": 2 } ] }
        """;

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private PackageResultsService UploadService() => CreateService(new FakeResultsHandler());

    private Task<int> SeedTwoTours() => SeedWwwPackage((TourType.Regular, "1", 2), (TourType.Regular, "2", 2));

    private async Task<List<TeamResult>> GetTeams(int sourceId)
    {
        await using var db = _dbFactory.CreateDbContext();
        return await db.TeamResults.Where(t => t.ResultsSourceId == sourceId).OrderByDescending(t => t.Points).ToListAsync();
    }

    private async Task<ResultsSource> GetSource(int sourceId)
    {
        await using var db = _dbFactory.CreateDbContext();
        return await db.ResultsSources.AsNoTracking().SingleAsync(s => s.Id == sourceId);
    }

    /// <summary>What a load writes about a team, without the row's id.</summary>
    private static object Content(TeamResult t) =>
        new { t.Name, t.Town, t.Points, t.Position, t.Tiebreak, t.ResultsByTourJson, t.ResultsByQuestionJson, t.ExternalTeamId };

    [SkippableFact]
    public async Task AttachingTheLinkAnUploadCites_IsRefusedAsADuplicate()
    {
        // Both sources would list every team twice: the upload has to go first
        var packageId = await SeedTwoTours();
        var service = UploadService();
        const string link = "https://rating.chgk.info/tournament/13097";
        var upload = await service.UploadSource(packageId, Json(Upload.Replace("https://example.org/cup", link)));

        var attach = () => service.AttachSource(packageId, link);

        await attach.Should().ThrowAsync<ResultsLoadException>().WithMessage("Це джерело вже додано до пакету.");
        await service.DeleteSource(upload.Id);
        (await service.AttachSource(packageId, link)).Platform.Should().Be(ResultsPlatform.Rating);
    }

    [SkippableFact]
    public async Task UploadSource_StoresTheTable_AndMapsTheAnswers()
    {
        var packageId = await SeedTwoTours();

        var source = await UploadService().UploadSource(packageId, Json(Upload));

        source.Platform.Should().Be(ResultsPlatform.Upload);
        (source.Url, source.DisplayUrl, source.ExternalId).Should().Be(("https://example.org/cup", "https://example.org/cup", null));
        (source.Title, source.TiebreakLabel, source.Provenance).Should().Be(("Кубок, перша ліга", "Рейтинг", "Архів клубу"));
        source.LoadedAt.Should().NotBeNull();
        source.LoadError.Should().BeNull();
        source.WarningsJson.Should().BeNull();
        (source.TeamsCount, source.BattlesCount, source.StatsMapped).Should().Be((2, null, true));
        JsonElement.DeepEquals(Json(source.RawPayload!), Json(Upload)).Should().BeTrue();

        var questions = await GetRegularQuestionIds(packageId);
        var teams = await GetTeams(source.Id);
        var first = teams[0];
        (first.Name, first.Town, first.Points, first.Position, first.Tiebreak).Should().Be(("Команда А", "Львів", 3m, 1m, 312.5m));
        ResultsJson.ParseResultsByTour(first.ResultsByTourJson).Should().Equal(2, 1);
        ResultsJson.ParseResultsByQuestion(first.ResultsByQuestionJson).Should().Equal(new Dictionary<int, int>
            { [questions[0]] = 1, [questions[1]] = 1, [questions[2]] = 1, [questions[3]] = 0 });
        ResultsJson.ParseResultsByQuestion(teams[1].ResultsByQuestionJson).Should().NotContainKey(questions[3], "null means no data");

        var stats = await GetStats(packageId);
        (stats[questions[0]].CorrectCount, stats[questions[0]].TotalTeams).Should().Be((2, 2));
        (stats[questions[3]].CorrectCount, stats[questions[3]].TotalTeams).Should().Be((0, 1));

        var info = (await UploadService().GetSourcesForPackage(packageId)).Single();
        (info.TiebreakLabel, info.Provenance).Should().Be(("Рейтинг", "Архів клубу"));
    }

    [SkippableFact]
    public async Task UploadSource_WithoutQuestions_IsStandingsOnly_WithoutAMismatchWarning()
    {
        var packageId = await SeedTwoTours();

        var source = await UploadService().UploadSource(packageId, Json(BareUpload));

        (source.Url, source.DisplayUrl).Should().Be(("", null));
        source.WarningsJson.Should().BeNull();
        source.StatsMapped.Should().BeFalse();
        (await GetStats(packageId)).Should().BeEmpty();
        var team = (await GetTeams(source.Id)).Single();
        (team.Position, team.Tiebreak, team.ResultsByTourJson, team.ResultsByQuestionJson).Should().Be((null, null, null, null));
    }

    [SkippableFact]
    public async Task UploadSource_AnotherNumberOfQuestions_IsStandingsOnly_WithTheMappersWarning()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 2), (TourType.Regular, "2", 3));

        var source = await UploadService().UploadSource(packageId, Json(Upload));

        source.StatsMapped.Should().BeFalse();
        source.TeamsCount.Should().Be(2);
        source.WarningsJson.Should().Contain("Кількість запитань на платформі (4) не збігається з кількістю запитань у пакеті (5)");
        (await GetTeams(source.Id)).Should().OnlyContain(t => t.ResultsByQuestionJson == null && t.ResultsByTourJson != null);
    }

    [SkippableFact]
    public async Task UploadSource_TourSumsOfAnotherLength_AreDroppedForEveryTeam_WithAWarning()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 2), (TourType.Regular, "2", 2), (TourType.Warmup, "0", 2));
        var json = Upload.Replace("\"tourPoints\": [1, 0]", "\"tourPoints\": [1, 0, 0]");

        var source = await UploadService().UploadSource(packageId, Json(json));

        (await GetTeams(source.Id)).Should().OnlyContain(t => t.ResultsByTourJson == null);
        JsonSerializer.Deserialize<List<string>>(source.WarningsJson!).Should().Equal(
            "Кількість сум за турами не збігається з кількістю основних турів у пакеті (2) — суми за турами не збережено. Команди: «Команда Б».");
    }

    [SkippableFact]
    public async Task UploadSource_KeepsTheTablesOwnContradictions_WithWarnings()
    {
        var packageId = await SeedTwoTours();
        var json = Upload.Replace("\"points\": 1,", "\"points\": 2,");

        var source = await UploadService().UploadSource(packageId, Json(json));

        var warnings = JsonSerializer.Deserialize<List<string>>(source.WarningsJson!)!;
        warnings.Should().ContainSingle(w => w.StartsWith("Сума за турами не збігається"));
        ResultsJson.ParseResultsByTour((await GetTeams(source.Id))[1].ResultsByTourJson).Should().Equal(1, 0);
        (await GetTeams(source.Id))[1].Points.Should().Be(2);
    }

    [SkippableFact]
    public async Task UploadSource_Refused_StoresNothing()
    {
        var www = await SeedTwoTours();
        int shvager;
        await using (var db = _dbFactory.CreateDbContext())
        {
            var package = new Package { Title = "Своя гра", Type = PackageType.Shvager };
            db.Packages.Add(package);
            await db.SaveChangesAsync();
            shvager = package.Id;
        }

        var service = UploadService();
        var malformed = () => service.UploadSource(www, Json(Upload.Replace("\"points\": 3", "\"score\": 3")));
        var wrongGame = () => service.UploadSource(shvager, Json(Upload));
        var noPackage = () => service.UploadSource(9999, Json(Upload));

        await malformed.Should().ThrowAsync<ResultsLoadException>().WithMessage("teams[0].score: unknown property*");
        await wrongGame.Should().ThrowAsync<ResultsLoadException>().WithMessage("*лише до пакета «Що?Де?Коли?»*");
        await noPackage.Should().ThrowAsync<ResultsLoadException>().WithMessage("Пакет не знайдено.");
        await using var check = _dbFactory.CreateDbContext();
        (await check.ResultsSources.AnyAsync()).Should().BeFalse();
        (await check.Packages.SingleAsync(p => p.Id == www)).PlayedFrom.Should().BeNull();
    }

    [SkippableFact]
    public async Task UploadSource_ATitleThePackageHas_IsRefused_ButASharedSourceUrlIsFine()
    {
        var packageId = await SeedTwoTours();
        var otherPackage = await SeedTwoTours();
        var service = UploadService();
        await service.UploadSource(packageId, Json(Upload));

        var again = () => service.UploadSource(packageId, Json(BareUpload.Replace("друга", "перша")));

        await again.Should().ThrowAsync<ResultsLoadException>().WithMessage("Результати з такою назвою вже завантажено — замініть їх.");
        await service.UploadSource(packageId, Json(Upload.Replace("перша", "друга")));
        await service.UploadSource(otherPackage, Json(Upload));
        (await service.GetSourcesForPackage(packageId)).Select(s => s.Title).Should().Equal("Кубок, перша ліга", "Кубок, друга ліга");
    }

    [SkippableFact]
    public async Task UploadSource_TitleOfAnotherPlatformsSource_IsNotADuplicate()
    {
        var packageId = await SeedTwoTours();
        await using (var db = _dbFactory.CreateDbContext())
        {
            db.ResultsSources.Add(new ResultsSource
                { PackageId = packageId, Platform = ResultsPlatform.Rating, Url = "https://rating.chgk.info/tournament/1", Title = "Кубок, перша ліга" });
            await db.SaveChangesAsync();
        }

        (await UploadService().UploadSource(packageId, Json(Upload))).LoadedAt.Should().NotBeNull();
    }

    [SkippableFact]
    public async Task ReplaceUpload_KeepsTheId_AndNothingOfTheOldContent()
    {
        var packageId = await SeedTwoTours();
        var service = UploadService();
        var source = await service.UploadSource(packageId, Json(Upload));

        var replaced = await service.ReplaceUpload(source.Id, Json(BareUpload));

        replaced.Id.Should().Be(source.Id);
        replaced.CreatedAt.Should().Be(source.CreatedAt);
        (replaced.Url, replaced.DisplayUrl, replaced.TiebreakLabel, replaced.Provenance, replaced.WarningsJson).Should().Be(("", null, null, null, null));
        replaced.Title.Should().Be("Кубок, друга ліга");
        JsonElement.DeepEquals(Json(replaced.RawPayload!), Json(BareUpload)).Should().BeTrue();
        (replaced.TeamsCount, replaced.StatsMapped).Should().Be((1, false));
        (await GetTeams(source.Id)).Select(t => t.Name).Should().Equal("Команда В");
        (await GetStats(packageId)).Should().BeEmpty("the statistics came from the old content only");
    }

    [SkippableFact]
    public async Task ReplaceUpload_MayKeepItsTitle_ButNotTakeAnotherUploads()
    {
        var packageId = await SeedTwoTours();
        var service = UploadService();
        var first = await service.UploadSource(packageId, Json(Upload));
        var second = await service.UploadSource(packageId, Json(BareUpload));

        await service.ReplaceUpload(first.Id, Json(Upload));
        var taken = () => service.ReplaceUpload(second.Id, Json(Upload));

        await taken.Should().ThrowAsync<ResultsLoadException>().WithMessage("Результати з такою назвою вже завантажено*");
        (await GetSource(second.Id)).Title.Should().Be("Кубок, друга ліга");
    }

    [SkippableFact]
    public async Task ReplaceUpload_Refused_ChangesNothing()
    {
        var packageId = await SeedTwoTours();
        var service = UploadService();
        var source = await service.UploadSource(packageId, Json(Upload));
        var rows = (await GetTeams(source.Id)).Select(t => t.Id).ToList();

        var malformed = () => service.ReplaceUpload(source.Id, Json("""{ "format": "qh-results/1", "title": "Кубок", "teams": [] }"""));

        await malformed.Should().ThrowAsync<ResultsLoadException>().WithMessage("teams: must have*");
        var after = await GetSource(source.Id);
        after.Should().BeEquivalentTo(source, o => o.Excluding(s => s.TeamResults).Excluding(s => s.PlayDatesFilled).Excluding(s => s.Package));
        (await GetTeams(source.Id)).Select(t => t.Id).Should().Equal(rows);
        (await GetStats(packageId)).Should().HaveCount(4);
    }

    [SkippableFact]
    public async Task ReplaceUpload_OfAnotherPlatformsSource_IsRefused()
    {
        var packageId = await SeedTwoTours();
        var service = UploadService();
        var link = await service.AttachSource(packageId, "https://example.com/results");

        var act = () => service.ReplaceUpload(link.Id, Json(Upload));

        await act.Should().ThrowAsync<ResultsLoadException>().WithMessage("Джерело результатів не знайдено.");
        (await GetSource(link.Id)).Platform.Should().Be(ResultsPlatform.Other);
    }

    [SkippableFact]
    public async Task ReloadOfAnUpload_GivesTheSameRows_WithoutAnyRequest()
    {
        var packageId = await SeedTwoTours();
        var service = UploadService(); // any request to a platform fails
        var source = await service.UploadSource(packageId, Json(Upload));
        var before = (await GetTeams(source.Id)).Select(Content).ToList();

        var reloaded = await service.LoadSource(source.Id);

        reloaded.LoadError.Should().BeNull();
        reloaded.LoadedAt.Should().BeOnOrAfter(source.LoadedAt!.Value);
        (await GetTeams(source.Id)).Select(Content).Should().BeEquivalentTo(before);
        reloaded.Should().BeEquivalentTo(source, o => o.Excluding(s => s.LoadedAt).Excluding(s => s.PlayDatesFilled).Excluding(s => s.LastAttemptAt)
            .Excluding(s => s.TeamResults).Excluding(s => s.Package));
    }

    [SkippableFact]
    public async Task ReloadOfAnUpload_RemapsOntoTheChangedPackage()
    {
        var packageId = await SeedTwoTours();
        var service = UploadService();
        var source = await service.UploadSource(packageId, Json(Upload));
        await using (var db = _dbFactory.CreateDbContext())
        {
            db.Tours.Add(new Tour { PackageId = packageId, Number = "3", Type = TourType.Regular, OrderIndex = 2,
                Questions = [new Question { Number = "5", Text = "текст", Answer = "відповідь" }] });
            await db.SaveChangesAsync();
        }

        var reloaded = await service.LoadSource(source.Id);

        reloaded.LoadError.Should().BeNull();
        JsonSerializer.Deserialize<List<string>>(reloaded.WarningsJson!).Should().HaveCount(2)
            .And.Contain(w => w.Contains("Кількість запитань на платформі (4)"))
            .And.Contain(w => w.Contains("(3) — суми за турами не збережено"));
        (await GetTeams(source.Id)).Should().OnlyContain(t => t.ResultsByTourJson == null && t.ResultsByQuestionJson == null);
        (await GetStats(packageId)).Should().BeEmpty();
    }

    [SkippableFact]
    public async Task ReloadOfAnUpload_ThatNoLongerParses_KeepsTheRows_AndSaysWhy()
    {
        var packageId = await SeedTwoTours();
        var service = UploadService();
        var source = await service.UploadSource(packageId, Json(Upload));
        await using (var db = _dbFactory.CreateDbContext())
        {
            (await db.ResultsSources.SingleAsync(s => s.Id == source.Id)).RawPayload = Upload.Replace("qh-results/1", "qh-results/0");
            await db.SaveChangesAsync();
        }

        var reloaded = await service.LoadSource(source.Id);

        reloaded.LoadError.Should().StartWith("Збережені результати не відповідають формату — замініть їх.").And.Contain("format: must be");
        reloaded.LoadedAt.Should().Be(source.LoadedAt);
        (await GetTeams(source.Id)).Should().HaveCount(2);
        (await GetStats(packageId)).Should().HaveCount(4);
    }

    [SkippableFact]
    public async Task Upload_SharesTheStatistics_WithOtherSources_AndDeleteTakesOnlyItsOwn()
    {
        var packageId = await SeedWwwPackage((TourType.Regular, "1", 3));
        var questions = await GetRegularQuestionIds(packageId);
        var service = CreateService(AddSyntheticRating(new FakeResultsHandler(), 500, ("Команда Г", "110")));
        var rating = await service.AttachSource(packageId, "500");
        await service.LoadSource(rating.Id);
        var upload = await service.UploadSource(packageId, Json("""
            { "format": "qh-results/1", "title": "Кубок",
              "questions": [{ "name": "1", "kind": "regular" }, { "name": "2", "kind": "regular" }, { "name": "3", "kind": "regular" }],
              "teams": [{ "name": "Команда А", "points": 1, "answers": [1, 0, 0] }] }
            """));

        var stats = await GetStats(packageId);
        questions.Select(q => (stats[q].CorrectCount, stats[q].TotalTeams)).Should().Equal((2, 2), (1, 2), (0, 2));

        await service.DeleteSource(upload.Id);
        stats = await GetStats(packageId);
        questions.Select(q => (stats[q].CorrectCount, stats[q].TotalTeams)).Should().Equal((1, 1), (1, 1), (0, 1));
        (await GetTeams(upload.Id)).Should().BeEmpty();
    }

    [SkippableTheory]
    [InlineData(null, null, "2004-01-17", "2004-01-18")]
    [InlineData("2004-02-01", null, "2004-02-01", null)]
    [InlineData(null, "2004-02-01", null, "2004-02-01")]
    public async Task Upload_FillsPlayDates_OnlyWhenBothAreEmpty(string? from, string? to, string? expectedFrom, string? expectedTo)
    {
        static DateOnly? Date(string? text) => text == null ? null : DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var packageId = await SeedTwoTours();
        await using (var db = _dbFactory.CreateDbContext())
        {
            var package = await db.Packages.SingleAsync(p => p.Id == packageId);
            (package.PlayedFrom, package.PlayedTo) = (Date(from), Date(to));
            await db.SaveChangesAsync();
        }

        var source = await UploadService().UploadSource(packageId, Json(Upload));
        var replaced = await UploadService().ReplaceUpload(source.Id, Json(Upload.Replace("2004-01-17", "2004-01-10")));

        source.PlayDatesFilled.Should().Be(from == null && to == null);
        replaced.PlayDatesFilled.Should().BeFalse("the upload already set them, or they were set before it");

        await using var check = _dbFactory.CreateDbContext();
        var after = await check.Packages.SingleAsync(p => p.Id == packageId);
        (after.PlayedFrom, after.PlayedTo).Should().Be((Date(expectedFrom), Date(expectedTo)));
    }

    #endregion
}
