using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// What each structural change of the editor does to the package the database has now, and when it is refused. A change comes
/// with the ids of the page it was made on; the page may be older than the package.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PackageStructurePostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private const string Start = "0[w1] 1[a1 a2 a3] 2[Б1(b1 b2) Б2(b3) Б3() b4] 3[] П[s1]";

    private async Task<StructureResult> Change(Func<PackageStructureService, Task<StructureResult>> change)
    {
        using var scope = Factory.Services.CreateScope();
        return await change(scope.ServiceProvider.GetRequiredService<PackageStructureService>());
    }

    private async Task Do(Package package, Func<PackageStructureService, Task<StructureResult>> change, string layout)
    {
        (await Change(change)).Refusal.Should().BeNull();
        (await PackageLayout.Of(Factory, package.Id)).Should().Be(layout);
    }

    /// <summary>The change is refused with this message (its beginning) and nothing changes.</summary>
    private async Task Refused(Package package, Func<PackageStructureService, Task<StructureResult>> change, string message)
    {
        var before = await PackageLayout.Of(Factory, package.Id);
        var result = await Change(change);
        result.Refusal.Should().StartWith(message);
        result.Created.Should().BeEmpty();
        (await PackageLayout.Of(Factory, package.Id)).Should().Be(before);
    }

    #region Tours

    [SkippableTheory]
    [InlineData("1", "2", "0[w1] 1[Б1(b1 b2) Б2(b3) Б3() b4] 2[a1 a2 a3] 3[] П[s1]")]
    [InlineData("3", "0", "0[w1] 1[] 2[a1 a2 a3] 3[Б1(b1 b2) Б2(b3) Б3() b4] П[s1]")]
    [InlineData("3", null, "0[w1] 1[] 2[a1 a2 a3] 3[Б1(b1 b2) Б2(b3) Б3() b4] П[s1]")]
    [InlineData("1", "П", "0[w1] 1[Б1(b1 b2) Б2(b3) Б3() b4] 2[] 3[a1 a2 a3] П[s1]")]
    [InlineData("0", "2", Start)]
    [InlineData("П", null, Start)]
    [InlineData("2", "1", Start)]
    public async Task MoveTour(string tour, string? after, string expected)
    {
        var package = await PackageLayout.Seed(Factory, Start);
        var tours = package.TourIds();

        await Do(package, s => s.MoveTour(package.Id, tours[tour], after == null ? null : tours[after]), expected);
    }

    /// <summary>Three stages: Відбір (themes 1–2), Півфінал (3), Фінал (4–5).</summary>
    [SkippableTheory]
    [InlineData("1", "2", "2:Відбір 1 3:Півфінал 4:Фінал 5")] // The name stays with the stage
    [InlineData("3", "4", "1:Відбір 2 4:Фінал 3:Півфінал 5")] // The only theme of a stage takes the name along
    [InlineData("5", null, "5:Відбір 1 2 3:Півфінал 4:Фінал")]
    [InlineData("4", "1", "1:Відбір 4 2 3:Півфінал 5:Фінал")]
    [InlineData("2", null, "2:Відбір 1 3:Півфінал 4:Фінал 5")] // Before the first theme
    [InlineData("5", "3", "1:Відбір 2 3:Півфінал 5 4:Фінал")] // Right before a stage: joins the previous one
    [InlineData("3", "2", "1:Відбір 2 3:Півфінал 4:Фінал 5")] // Where it was
    public async Task MoveTour_LeavesTheNamesOfStagesInTheirPlaces(string theme, string? after, string expected)
    {
        var package = await PackageLayout.Seed(Factory, "1[a] 2[b] 3[c] 4[d] 5[e]", p =>
        {
            p.Type = PackageType.Shvager;
            (p.Tours[0].Stage, p.Tours[2].Stage, p.Tours[3].Stage) = ("Відбір", "Півфінал", "Фінал");
            foreach (var tour in p.Tours)
                tour.Title = tour.Number;
        });
        var themes = package.TourIds();

        (await Change(s => s.MoveTour(package.Id, themes[theme], after == null ? null : themes[after]))).Refusal.Should().BeNull();

        var saved = await Read(db => db.Tours.Where(t => t.PackageId == package.Id).OrderBy(t => t.OrderIndex).Select(t => new { t.Title, t.Stage }).ToListAsync());
        string.Join(' ', saved.Select(t => t.Title + (t.Stage == null ? "" : ":" + t.Stage))).Should().Be(expected);
    }

    [SkippableFact]
    public async Task MoveTour_AppliesOnlyThisMove_ToTheOrderOfNow()
    {
        var package = await PackageLayout.Seed(Factory, "1[a] 2[b] 3[c] 4[d]");
        var tours = package.TourIds();

        // Another tab moved 4 to the front; this one still shows 1 2 3 4 and puts 1 after 2
        await Do(package, s => s.MoveTour(package.Id, tours["4"], null), "1[d] 2[a] 3[b] 4[c]");
        await Do(package, s => s.MoveTour(package.Id, tours["1"], tours["2"]), "1[d] 2[b] 3[a] 4[c]");
        await Do(package, s => s.DeleteTour(package.Id, tours["2"], [package.QuestionIds()["b"]]), "1[d] 2[a] 3[c]");
        await Refused(package, s => s.MoveTour(package.Id, tours["4"], tours["2"]), "Тур, після якого ви поставили цей, уже видалено");
        await Refused(package, s => s.MoveTour(package.Id, tours["2"], tours["4"]), "Цей тур уже видалено");
        await Refused(package, s => s.MoveTour(package.Id, tours["4"], tours["4"]), "Тур, після якого ви поставили цей, уже видалено");
    }

    [SkippableFact]
    public async Task AddTour()
    {
        var package = await PackageLayout.Seed(Factory, "1[a] П[s]");

        await Do(package, s => s.AddTour(package.Id), "1[a] 2[] П[s]");
        await Do(package, s => s.AddTour(package.Id, TourType.Warmup), "0[] 1[a] 2[] П[s]");
        await Refused(package, s => s.AddTour(package.Id, TourType.Warmup), "У пакеті вже є розминка");
        await Refused(package, s => s.AddTour(package.Id, TourType.Shootout), "У пакеті вже є перестрілка");

        var result = await Change(s => s.AddTour(package.Id));
        (await Read(db => db.Tours.Where(t => t.PackageId == package.Id && t.Number == "3").Select(t => t.Id).SingleAsync()))
            .Should().Be(result.Created.Should().ContainSingle().Subject);
    }

    [SkippableFact]
    public async Task AShvagerPackage_HasNoSpecialTours_Blocks_OrNumberingMode()
    {
        var package = await PackageLayout.Seed(Factory, "1[a] 2[b]", p => p.Type = PackageType.Shvager);
        var withBlock = await PackageLayout.Seed(Factory, "1[Б1(a)] 2[b]", p => p.Type = PackageType.Shvager);
        var theme = package.TourIds()["1"];

        await Refused(package, s => s.AddTour(package.Id, TourType.Warmup), "У «Своїй грі» немає розминок");
        await Refused(package, s => s.SetTourType(package.Id, theme, TourType.Shootout), "У «Своїй грі» немає розминок");
        await Refused(package, s => s.AddBlock(package.Id, theme), "У «Своїй грі» немає блоків");
        await Refused(package, s => s.SplitTourIntoBlocks(package.Id, theme), "У «Своїй грі» немає блоків");
        await Refused(withBlock, s => s.MoveBlock(withBlock.Id, withBlock.BlockIds()["Б1"], withBlock.TourIds()["2"], null), "У «Своїй грі» немає блоків");
        await Refused(package, s => s.SetNumberingMode(package.Id, QuestionNumberingMode.Manual), "У «Своїй грі» вартість");
        await Do(package, s => s.SetTourType(package.Id, theme, TourType.Regular), "1[a] 2[b]");
        await Do(package, s => s.AddTour(package.Id), "1[a] 2[b] 3[]");
        await Do(package, s => s.DeleteTour(package.Id, theme, [package.QuestionIds()["a"]]), "1[b] 2[]");
        await Refused(package, s => s.DeleteTour(package.Id, theme, []), "Цю тему вже видалено");
        await Refused(package, s => s.MoveTour(package.Id, package.TourIds()["2"], theme), "Тему, після якої ви поставили цю, вже видалено");
    }

    [SkippableFact]
    public async Task DeleteTour_WithAllThatIsInIt()
    {
        var package = await PackageLayout.Seed(Factory, Start);
        var (tours, questions) = (package.TourIds(), package.QuestionIds());
        int[] shown = [questions["b1"], questions["b2"], questions["b3"], questions["b4"]];

        await Do(package, s => s.DeleteTour(package.Id, tours["2"], shown), "0[w1] 1[a1 a2 a3] 2[] П[s1]");
        await Refused(package, s => s.DeleteTour(package.Id, tours["2"], shown), "Цей тур уже видалено");
        (await Read(db => db.Blocks.CountAsync(b => b.TourId == tours["2"]))).Should().Be(0);
    }

    /// <summary>The page asks before it deletes a tour, with the questions it knows; an empty one goes without a question.</summary>
    [SkippableFact]
    public async Task DeleteTour_KeepsQuestionsTheUserHasNotSeen()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1 a2] 2[]");
        var (tours, questions) = (package.TourIds(), package.QuestionIds());

        await Do(package, s => s.MoveQuestion(package.Id, questions["a2"], tours["2"], null, null), "1[a1] 2[a2]");
        await Refused(package, s => s.DeleteTour(package.Id, tours["2"], []), "У турі є запитання, яких на цій сторінці ще не було");
        // What has gone meanwhile doesn't matter
        await Do(package, s => s.DeleteTour(package.Id, tours["1"], [questions["a1"], questions["a2"]]), "1[a2]");
    }

    [SkippableFact]
    public async Task DeleteTour_HandsItsStageToTheNextThemeOfTheStage()
    {
        var package = await PackageLayout.Seed(Factory, "1[a] 2[b] 3[c]", p =>
        {
            p.Type = PackageType.Shvager;
            (p.Tours[0].Stage, p.Tours[2].Stage) = ("Відбір", "Фінал");
        });
        var (themes, questions) = (package.TourIds(), package.QuestionIds());
        Task<List<string?>> Stages() => Read(db => db.Tours.Where(t => t.PackageId == package.Id).OrderBy(t => t.OrderIndex).Select(t => t.Stage).ToListAsync());

        await Do(package, s => s.DeleteTour(package.Id, themes["1"], [questions["a"]]), "1[b] 2[c]");
        (await Stages()).Should().Equal("Відбір", "Фінал");
        await Do(package, s => s.DeleteTour(package.Id, themes["2"], [questions["b"]]), "1[c]");
        (await Stages()).Should().Equal("Фінал");
    }

    [SkippableFact]
    public async Task SetTourType_LeavesOneWarmupAndOneShootout()
    {
        var package = await PackageLayout.Seed(Factory, Start);
        var tours = package.TourIds();

        await Do(package, s => s.SetTourType(package.Id, tours["1"], TourType.Warmup), "0[a1 a2 a3] 1[w1] 2[Б1(b1 b2) Б2(b3) Б3() b4] 3[] П[s1]");
        await Do(package, s => s.SetTourType(package.Id, tours["1"], TourType.Shootout), "1[w1] 2[Б1(b1 b2) Б2(b3) Б3() b4] 3[] 4[s1] П[a1 a2 a3]");
        await Do(package, s => s.SetTourType(package.Id, tours["1"], TourType.Shootout), "1[w1] 2[Б1(b1 b2) Б2(b3) Б3() b4] 3[] 4[s1] П[a1 a2 a3]");
        await Do(package, s => s.SetTourType(package.Id, tours["1"], TourType.Regular), "1[w1] 2[Б1(b1 b2) Б2(b3) Б3() b4] 3[] 4[s1] 5[a1 a2 a3]");
    }

    #endregion

    #region Questions

    [SkippableTheory]
    [InlineData("a1", "1", null, "a3", "0[w1] 1[a2 a3 a1] 2[Б1(b1 b2) Б2(b3) Б3() b4] 3[] П[s1]")]
    [InlineData("a3", "1", null, null, "0[w1] 1[a3 a1 a2] 2[Б1(b1 b2) Б2(b3) Б3() b4] 3[] П[s1]")]
    [InlineData("a2", "1", null, "a1", Start)]
    [InlineData("a2", "3", null, null, "0[w1] 1[a1 a3] 2[Б1(b1 b2) Б2(b3) Б3() b4] 3[a2] П[s1]")]
    [InlineData("a2", "2", "Б1", "b1", "0[w1] 1[a1 a3] 2[Б1(b1 a2 b2) Б2(b3) Б3() b4] 3[] П[s1]")]
    [InlineData("a2", "2", "Б3", null, "0[w1] 1[a1 a3] 2[Б1(b1 b2) Б2(b3) Б3(a2) b4] 3[] П[s1]")]
    [InlineData("a2", "2", null, "b4", "0[w1] 1[a1 a3] 2[Б1(b1 b2) Б2(b3) Б3() b4 a2] 3[] П[s1]")]
    [InlineData("b1", "2", "Б2", null, "0[w1] 1[a1 a2 a3] 2[Б1(b2) Б2(b1 b3) Б3() b4] 3[] П[s1]")]
    [InlineData("b2", "2", "Б1", null, "0[w1] 1[a1 a2 a3] 2[Б1(b2 b1) Б2(b3) Б3() b4] 3[] П[s1]")]
    [InlineData("b3", "2", null, null, "0[w1] 1[a1 a2 a3] 2[Б1(b1 b2) Б2() Б3() b3 b4] 3[] П[s1]")]
    [InlineData("b4", "0", null, "w1", "0[w1 b4] 1[a1 a2 a3] 2[Б1(b1 b2) Б2(b3) Б3()] 3[] П[s1]")]
    [InlineData("w1", "П", null, "s1", "0[] 1[a1 a2 a3] 2[Б1(b1 b2) Б2(b3) Б3() b4] 3[] П[s1 w1]")]
    public async Task MoveQuestion(string question, string tour, string? block, string? after, string expected)
    {
        var package = await PackageLayout.Seed(Factory, Start);
        var (tours, blocks, questions) = (package.TourIds(), package.BlockIds(), package.QuestionIds());

        await Do(package, s => s.MoveQuestion(package.Id, questions[question], tours[tour],
            block == null ? null : blocks[block], after == null ? null : questions[after]), expected);
    }

    [SkippableFact]
    public async Task MoveQuestion_FromAnOldPage_LeavesWhatItDoesNotKnowWhereItIs()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1 a2 a3] 2[Б1(b1) Б2(b2)]");
        var (tours, blocks, questions) = (package.TourIds(), package.BlockIds(), package.QuestionIds());

        // Another tab added two questions and moved the block to the other tour; this one still shows the start
        await Do(package, s => s.AddQuestion(package.Id, tours["1"], null), "1[a1 a2 a3 new] 2[Б1(b1) Б2(b2)]");
        await Do(package, s => s.AddQuestion(package.Id, tours["2"], blocks["Б1"]), "1[a1 a2 a3 new] 2[Б1(b1 new) Б2(b2)]");
        await Do(package, s => s.MoveQuestion(package.Id, questions["a1"], tours["1"], null, questions["a3"]), "1[a2 a3 a1 new] 2[Б1(b1 new) Б2(b2)]");
        await Do(package, s => s.MoveQuestion(package.Id, questions["b2"], tours["2"], blocks["Б1"], questions["b1"]), "1[a2 a3 a1 new] 2[Б1(b1 b2 new) Б2()]");

        await Do(package, s => s.AddTour(package.Id), "1[a2 a3 a1 new] 2[Б1(b1 b2 new) Б2()] 3[]");
        var third = await Read(db => db.Tours.Where(t => t.PackageId == package.Id && t.Number == "3").Select(t => t.Id).SingleAsync());
        await Do(package, s => s.MoveBlock(package.Id, blocks["Б1"], third, null), "1[a2 a3 a1 new] 2[Б2()] 3[Б1(b1 b2 new)]");
        // Into the block, wherever it is now
        await Do(package, s => s.MoveQuestion(package.Id, questions["a2"], tours["2"], blocks["Б1"], null), "1[a3 a1 new] 2[Б2()] 3[Б1(a2 b1 b2 new)]");
    }

    [SkippableFact]
    public async Task MoveQuestion_IsRefused_WhenItsPlaceIsGone()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1 a2 a3] 2[Б1(b1) Б2(b2)] 3[c1]");
        var (tours, blocks, questions) = (package.TourIds(), package.BlockIds(), package.QuestionIds());

        await Do(package, s => s.MoveQuestion(package.Id, questions["b1"], tours["2"], blocks["Б2"], null), "1[a1 a2 a3] 2[Б1() Б2(b1 b2)] 3[c1]");
        const string previousGone = "Запитання, після якого ви поставили це, вже видалено або переміщено";
        await Refused(package, s => s.MoveQuestion(package.Id, questions["a1"], tours["2"], blocks["Б1"], questions["b1"]), previousGone);
        await Refused(package, s => s.MoveQuestion(package.Id, questions["a1"], tours["1"], null, questions["c1"]), previousGone);
        await Refused(package, s => s.MoveQuestion(package.Id, questions["a1"], tours["1"], null, questions["a1"]), previousGone);

        await Do(package, s => s.DeleteQuestion(package.Id, questions["a2"]), "1[a1 a3] 2[Б1() Б2(b1 b2)] 3[c1]");
        await Refused(package, s => s.MoveQuestion(package.Id, questions["a1"], tours["1"], null, questions["a2"]), previousGone);
        await Refused(package, s => s.MoveQuestion(package.Id, questions["a2"], tours["1"], null, null), "Це запитання вже видалено");

        await Do(package, s => s.DeleteBlock(package.Id, blocks["Б1"]), "1[a1 a3] 2[Б2(b1 b2)] 3[c1]");
        await Refused(package, s => s.MoveQuestion(package.Id, questions["a1"], tours["2"], blocks["Б1"], null), "Блок, до якого ви перетягнули запитання");
        await Do(package, s => s.DeleteTour(package.Id, tours["3"], [questions["c1"]]), "1[a1 a3] 2[Б2(b1 b2)]");
        await Refused(package, s => s.MoveQuestion(package.Id, questions["a1"], tours["3"], null, null), "Цей тур уже видалено");

        // The page showed the first tour without blocks, and never shows an empty list of questions outside them
        await Do(package, s => s.SplitTourIntoBlocks(package.Id, tours["1"]), "1[?(a1) ?(a3)] 2[Б2(b1 b2)]");
        await Refused(package, s => s.MoveQuestion(package.Id, questions["b1"], tours["1"], null, null), "Тур уже поділено на блоки");
        await Refused(package, s => s.MoveQuestion(package.Id, questions["b1"], tours["1"], null, questions["a1"]), previousGone);
    }

    [SkippableTheory]
    [InlineData(true, "tour")]
    [InlineData(false, "package")]
    public async Task AddQuestion_OutsideBlocks_TakesTheAuthorsOfTheTour_OrOfThePackage(bool tour, string expected)
    {
        var package = await PackageLayout.Seed(Factory, "1[Б1(b1) b2]", p =>
        {
            p.SharedEditors = true;
            p.PackageEditors = [NewAuthor("package")];
            p.Tours[0].Editors = tour ? [NewAuthor("tour")] : [];
            p.Tours[0].Blocks[0].Editors = [NewAuthor("block")];
        });

        var id = (await Change(s => s.AddQuestion(package.Id, package.TourIds()["1"], null))).Created.Single();

        (await PackageLayout.Of(Factory, package.Id)).Should().Be("1[Б1(b1) b2 new]");
        (await Read(db => db.Questions.Where(q => q.Id == id).SelectMany(q => q.Authors).Select(a => a.FirstName).ToListAsync())).Should().Equal(expected);
    }

    [SkippableTheory]
    [InlineData(true, true, true, "block")]
    [InlineData(false, true, true, "tour")]
    [InlineData(false, false, true, "package")]
    [InlineData(false, false, false, "")]
    public async Task AddQuestion_InABlock_TakesTheAuthorsOfTheNearestLevel(bool block, bool tour, bool shared, string expected)
    {
        var (ofPackage, ofTour, ofBlock) = (NewAuthor("package"), NewAuthor("tour"), NewAuthor("block"));
        var package = await PackageLayout.Seed(Factory, "1[Б1(b1) Б2()]", p =>
        {
            p.SharedEditors = shared;
            p.PackageEditors = [ofPackage];
            p.Tours[0].Editors = tour ? [ofTour] : [];
            p.Tours[0].Blocks[0].Editors = block ? [ofBlock] : [];
        });

        var result = await Change(s => s.AddQuestion(package.Id, package.TourIds()["1"], package.BlockIds()["Б1"]));

        (await PackageLayout.Of(Factory, package.Id)).Should().Be("1[Б1(b1 new) Б2()]");
        var id = result.Created.Should().ContainSingle().Subject;
        var question = await Read(db => db.Questions.Include(q => q.Authors).SingleAsync(q => q.Id == id));
        question.Number.Should().Be("2");
        question.Authors.Select(a => a.FirstName).Should().Equal(expected == "" ? [] : [expected]);
    }

    [SkippableFact]
    public async Task AddQuestion_AtTheEndOfItsPlace()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1] 2[Б1(b1) Б2(b2) b3]");
        var (tours, blocks) = (package.TourIds(), package.BlockIds());

        await Do(package, s => s.AddQuestion(package.Id, tours["1"], null), "1[a1 new] 2[Б1(b1) Б2(b2) b3]");
        await Do(package, s => s.AddQuestion(package.Id, tours["2"], null), "1[a1 new] 2[Б1(b1) Б2(b2) b3 new]");
        // The page showed the block in the second tour
        await Do(package, s => s.MoveBlock(package.Id, blocks["Б1"], tours["1"], null), "1[Б1(b1) a1 new] 2[Б2(b2) b3 new]");
        await Do(package, s => s.AddQuestion(package.Id, tours["2"], blocks["Б1"]), "1[Б1(b1 new) a1 new] 2[Б2(b2) b3 new]");
        await Do(package, s => s.DeleteBlock(package.Id, blocks["Б2"]), "1[Б1(b1 new) a1 new] 2[b2 b3 new]");
        await Refused(package, s => s.AddQuestion(package.Id, tours["2"], blocks["Б2"]), "Цей блок уже видалено");
    }

    #endregion

    #region Blocks

    [SkippableTheory]
    [InlineData("А1", "1", "А3", "1[А2(a2) А3(a3 a4) А1(a1)] 2[Б1(b1) Б2(b2) b3] 3[c1]")]
    [InlineData("А3", "1", null, "1[А3(a3 a4) А1(a1) А2(a2)] 2[Б1(b1) Б2(b2) b3] 3[c1]")]
    [InlineData("А2", "1", "А1", "1[А1(a1) А2(a2) А3(a3 a4)] 2[Б1(b1) Б2(b2) b3] 3[c1]")]
    [InlineData("А1", "2", null, "1[А2(a2) А3(a3 a4)] 2[А1(a1) Б1(b1) Б2(b2) b3] 3[c1]")] // The position of the other's first block
    [InlineData("А2", "2", "Б1", "1[А1(a1) А3(a3 a4)] 2[Б1(b1) А2(a2) Б2(b2) b3] 3[c1]")]
    [InlineData("А3", "2", "Б2", "1[А1(a1) А2(a2)] 2[Б1(b1) Б2(b2) А3(a3 a4) b3] 3[c1]")] // The same position there, a free one
    [InlineData("Б2", "1", "А1", "1[А1(a1) Б2(b2) А2(a2) А3(a3 a4)] 2[Б1(b1) b3] 3[c1]")]
    [InlineData("А3", "3", null, "1[А1(a1) А2(a2)] 2[Б1(b1) Б2(b2) b3] 3[А3(a3 a4) c1]")]
    public async Task MoveBlock(string block, string tour, string? after, string expected)
    {
        var package = await PackageLayout.Seed(Factory, "1[А1(a1) А2(a2) А3(a3 a4)] 2[Б1(b1) Б2(b2) b3] 3[c1]");
        var (tours, blocks) = (package.TourIds(), package.BlockIds());

        await Do(package, s => s.MoveBlock(package.Id, blocks[block], tours[tour], after == null ? null : blocks[after]), expected);
    }

    [SkippableFact]
    public async Task MoveBlock_FromAnOldPage()
    {
        var package = await PackageLayout.Seed(Factory, "1[А1(a1) А2(a2)] 2[Б1(b1) Б2(b2)]");
        var (tours, blocks, questions) = (package.TourIds(), package.BlockIds(), package.QuestionIds());

        // Added in another tab: a block, and a question in the block that moves
        await Do(package, s => s.AddBlock(package.Id, tours["2"]), "1[А1(a1) А2(a2)] 2[Б1(b1) Б2(b2) ?()]");
        await Do(package, s => s.AddQuestion(package.Id, tours["1"], blocks["А1"]), "1[А1(a1 new) А2(a2)] 2[Б1(b1) Б2(b2) ?()]");
        await Do(package, s => s.MoveBlock(package.Id, blocks["А1"], tours["2"], blocks["Б2"]), "1[А2(a2)] 2[Б1(b1) Б2(b2) А1(a1 new) ?()]");

        await Refused(package, s => s.MoveBlock(package.Id, blocks["А2"], tours["1"], blocks["А1"]), "Блок, після якого ви поставили цей, уже видалено або переміщено");
        await Do(package, s => s.DeleteBlock(package.Id, blocks["Б1"]), "1[А2(a2)] 2[Б2(b2) А1(a1 new) ?() b1]");
        await Refused(package, s => s.MoveBlock(package.Id, blocks["Б1"], tours["1"], null), "Цей блок уже видалено");
        await Do(package, s => s.DeleteTour(package.Id, tours["1"], [questions["a2"]]), "1[Б2(b2) А1(a1 new) ?() b1]");
        await Refused(package, s => s.MoveBlock(package.Id, blocks["А1"], tours["1"], null), "Тур, до якого ви перетягнули блок, уже видалено");
    }

    [SkippableFact]
    public async Task AddBlock_TheFirstTakesAllQuestions()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1 a2] 2[]");
        var tours = package.TourIds();

        await Do(package, s => s.AddBlock(package.Id, tours["1"]), "1[?(a1 a2)] 2[]");
        await Do(package, s => s.AddBlock(package.Id, tours["1"]), "1[?(a1 a2) ?()] 2[]");
        await Do(package, s => s.AddBlock(package.Id, tours["2"]), "1[?(a1 a2) ?()] 2[?()]");
        await Do(package, s => s.DeleteTour(package.Id, tours["2"], []), "1[?(a1 a2) ?()]");
        await Refused(package, s => s.AddBlock(package.Id, tours["2"]), "Цей тур уже видалено");
    }

    [SkippableFact]
    public async Task DeleteBlock_ItsQuestionsStayInTheTour()
    {
        var package = await PackageLayout.Seed(Factory, "1[Б1(b1 b2) Б2() Б3(b3) b4 b5]");
        var blocks = package.BlockIds();

        await Do(package, s => s.DeleteBlock(package.Id, blocks["Б1"]), "1[Б2() Б3(b3) b1 b2 b4 b5]");
        await Do(package, s => s.DeleteBlock(package.Id, blocks["Б2"]), "1[Б3(b3) b1 b2 b4 b5]");
        await Do(package, s => s.DeleteBlock(package.Id, blocks["Б3"]), "1[b3 b1 b2 b4 b5]");
        await Refused(package, s => s.DeleteBlock(package.Id, blocks["Б3"]), "Цей блок уже видалено");
    }

    [SkippableTheory]
    [InlineData("1[]", "1[?() ?()]")]
    [InlineData("1[a]", "1[?(a) ?()]")]
    [InlineData("1[a b c d]", "1[?(a b) ?(c d)]")]
    [InlineData("1[a b c d e]", "1[?(a b c) ?(d e)]")]
    public async Task SplitTourIntoBlocks(string start, string expected)
    {
        var package = await PackageLayout.Seed(Factory, start);
        var tour = package.TourIds()["1"];

        var result = await Change(s => s.SplitTourIntoBlocks(package.Id, tour));

        (await PackageLayout.Of(Factory, package.Id)).Should().Be(expected);
        (await Read(db => db.Blocks.Where(b => b.TourId == tour).OrderBy(b => b.OrderIndex).Select(b => b.Id).ToListAsync())).Should().Equal(result.Created);
        await Refused(package, s => s.SplitTourIntoBlocks(package.Id, tour), "Тур уже поділено на блоки");
    }

    #endregion

    /// <summary>Positions left by something else, duplicates and gaps, and wrong numbers. Items with the same position go by id.</summary>
    [SkippableFact]
    public async Task PositionsWithDuplicatesAndGaps_ArePutRight()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1 a2 a3 a4] 2[b1] 3[c1]");
        var (tours, questions) = (package.TourIds(), package.QuestionIds());
        await Read(db => db.Questions.Where(q => q.TourId == tours["1"]).ExecuteUpdateAsync(q => q.SetProperty(x => x.OrderIndex, x => x.OrderIndex < 2 ? 5 : 9)));
        await Read(db => db.Tours.Where(t => t.PackageId == package.Id).ExecuteUpdateAsync(t => t.SetProperty(x => x.OrderIndex, 7).SetProperty(x => x.Number, "?")));

        await Do(package, s => s.MoveQuestion(package.Id, questions["a4"], tours["1"], null, questions["a1"]), "1[a1 a4 a2 a3] 2[b1] 3[c1]");
        await Read(db => db.Tours.Where(t => t.PackageId == package.Id).ExecuteUpdateAsync(t => t.SetProperty(x => x.OrderIndex, 7)));
        await Do(package, s => s.MoveTour(package.Id, tours["3"], tours["1"]), "1[a1 a4 a2 a3] 2[c1] 3[b1]");
    }

    [SkippableFact]
    public async Task InAManuallyNumberedPackage_TheNumbersOfQuestionsStay()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1 a2] 2[b1]", p => p.NumberingMode = QuestionNumberingMode.Manual);
        var (tours, questions) = (package.TourIds(), package.QuestionIds());
        await Read(db => db.Questions.Where(q => q.Tour.PackageId == package.Id).ExecuteUpdateAsync(q => q.SetProperty(x => x.Number, x => x.Text + "!")));
        Task<List<string>> Numbers() => Read(db => db.Questions.Where(q => q.Tour.PackageId == package.Id)
            .OrderBy(q => q.Tour.OrderIndex).ThenBy(q => q.OrderIndex).Select(q => q.Number).ToListAsync());

        await Do(package, s => s.MoveQuestion(package.Id, questions["b1"], tours["1"], null, null), "1[b1 a1 a2] 2[]");
        await Do(package, s => s.AddQuestion(package.Id, tours["2"], null), "1[b1 a1 a2] 2[new]");
        (await Numbers()).Should().Equal("b1!", "a1!", "a2!", "0");
        await Do(package, s => s.SetNumberingMode(package.Id, QuestionNumberingMode.PerTour), "1[b1 a1 a2] 2[new]");
        (await Numbers()).Should().Equal("1", "2", "3", "1");
    }

    [SkippableFact]
    public async Task PinnedValues_OfAShvagerPackage_Stay()
    {
        var package = await PackageLayout.Seed(Factory, "1[a1 a2 a3]", p =>
        {
            p.Type = PackageType.Shvager;
            p.Tours[0].Questions[1].Number = "10-30";
        });
        var (themes, questions) = (package.TourIds(), package.QuestionIds());

        await Do(package, s => s.MoveQuestion(package.Id, questions["a1"], themes["1"], null, questions["a3"]), "1[a2 a3 a1]");

        (await Read(db => db.Questions.Where(q => q.Tour.PackageId == package.Id).OrderBy(q => q.OrderIndex).Select(q => q.Number).ToListAsync()))
            .Should().Equal("10-30", "20", "30");
    }
}
