using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;
using MediaTarget = QuestionsHub.Blazor.Infrastructure.PackageManagementService.MediaTarget;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The writes of the editor outside its forms: the stage, editors, tags, files, a new package. Each works on what the database
/// has, whatever the page knew, and only in the page's package.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class EditorFieldWritesPostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private async Task<T> With<TService, T>(Func<TService, Task<T>> use) where TService : notnull
    {
        using var scope = Factory.Services.CreateScope();
        return await use(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private Task<T> Service<T>(Func<PackageManagementService, Task<T>> use) => With(use);

    private Task<Package> Saved(int packageId) => With<QuestionsHubDbContext, Package>(async db =>
        (await PackageGraph.LoadSnapshot(db, db.Packages.AsNoTracking(), packageId, CancellationToken.None))!);

    private Task Add(params object[] entities) => With<QuestionsHubDbContext, int>(db =>
    {
        db.AddRange(entities);
        return db.SaveChangesAsync();
    });

    private static Tag NewTag() => new() { Name = Guid.NewGuid().ToString("N") };

    [SkippableFact]
    public async Task SetTourStage()
    {
        var package = await PackageLayout.Seed(Factory, "1[a] 2[b]", p => p.Type = PackageType.Shvager);
        var other = await PackageLayout.Seed(Factory, "1[a]", p => p.Type = PackageType.Shvager);
        var www = await PackageLayout.Seed(Factory, "1[a]");
        var theme = package.TourIds()["2"];

        (await Service(s => s.SetTourStage(package.Id, theme, "  Коло   2 "))).Success.Should().BeTrue();
        (await Saved(package.Id)).Tours.Single(t => t.Id == theme).Stage.Should().Be("Коло 2");

        (await Service(s => s.SetTourStage(package.Id, other.TourIds()["1"], "Фінал"))).ErrorMessage.Should().Be("Цю тему вже видалено.");
        (await Saved(other.Id)).Tours[0].Stage.Should().BeNull();
        (await Service(s => s.SetTourStage(www.Id, www.TourIds()["1"], "Фінал"))).ErrorMessage.Should().Be("Етапи є лише у «Своїй грі».");
        (await Service(s => s.SetTourStage(package.Id, theme, new string('е', 101)))).ErrorMessage.Should().Be("Назва етапу довша за 100 символів.");
        (await Saved(package.Id)).Tours.Single(t => t.Id == theme).Stage.Should().Be("Коло 2");
    }

    [SkippableFact]
    public async Task SetSharedEditors_AnswersWithTheEditorsTheDatabaseHas()
    {
        var (tour, block, other) = (NewAuthor("tour"), NewAuthor("block"), NewAuthor("other"));
        var package = await PackageLayout.Seed(Factory, "1[a] 2[Б1(b)]", p =>
        {
            p.Tours[0].Editors = [tour];
            p.Tours[1].Editors = [other]; // Its blocks have the editors
            p.Tours[1].Blocks[0].Editors = [block, tour];
        });

        var result = await Service(s => s.SetSharedEditors(package.Id, true));
        result.PackageEditors.Select(a => a.Id).Should().BeEquivalentTo([tour.Id, block.Id]);
        (await Saved(package.Id)).PackageEditors.Select(a => a.Id).Should().BeEquivalentTo([tour.Id, block.Id]);

        // Another tab has set the editors; this one still shows none
        await Service(s => s.SetSharedEditors(package.Id, false));
        await Service(s => s.SetPackageEditors(package.Id, [other.Id]));
        result = await Service(s => s.SetSharedEditors(package.Id, true));
        result.PackageEditors.Select(a => a.Id).Should().Equal(other.Id);
        var saved = await Saved(package.Id);
        saved.SharedEditors.Should().BeTrue();
        saved.PackageEditors.Select(a => a.Id).Should().Equal(other.Id);
    }

    [SkippableFact]
    public async Task SetPackageEditors_FillsTheQuestionsTheDatabaseHas()
    {
        var (editor, theme, block, own) = (NewAuthor("editor"), NewAuthor("theme"), NewAuthor("block"), NewAuthor("own"));
        void Change(Package p)
        {
            p.Tours[0].Questions[1].Authors = [own];
            p.Tours[1].Editors = [theme];
            p.Tours[2].Blocks[0].Editors = [block];
        }
        const string layout = "1[a1 a2] 2[b1] 3[Б1(c1) Б2(c2) c3]";
        var package = await PackageLayout.Seed(Factory, layout, p =>
        {
            p.Type = PackageType.Shvager;
            Change(p);
        });
        await Add(editor);
        var questions = package.QuestionIds();

        var result = await Service(s => s.SetPackageEditors(package.Id, [editor.Id, 999999999]));

        result.Success.Should().BeTrue();
        result.FilledQuestionIds.Should().BeEquivalentTo([questions["a1"], questions["c2"], questions["c3"]]);
        var saved = await Saved(package.Id);
        saved.PackageEditors.Select(a => a.Id).Should().Equal(editor.Id);
        saved.Tours.SelectMany(t => t.Questions).Where(q => q.Authors.Any(a => a.Id == editor.Id)).Select(q => q.Id)
            .Should().BeEquivalentTo(result.FilledQuestionIds);
        saved.Tours.SelectMany(t => t.Questions).Single(q => q.Id == questions["a2"]).Authors.Select(a => a.Id).Should().Equal(own.Id);

        // Everybody has authors now; no editors fill nothing either
        (await Service(s => s.SetPackageEditors(package.Id, []))).FilledQuestionIds.Should().BeEmpty();
        (await Saved(package.Id)).PackageEditors.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task SetPackageEditors_InAWwwPackage_FillsNothing()
    {
        var editor = NewAuthor("editor");
        var package = await PackageLayout.Seed(Factory, "1[a]", p => p.PackageEditors = [editor]);

        (await Service(s => s.SetPackageEditors(package.Id, [editor.Id]))).FilledQuestionIds.Should().BeEmpty();

        (await Saved(package.Id)).Tours[0].Questions[0].Authors.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task SetTags_ReplacesTheList()
    {
        var (first, second) = (NewTag(), NewTag());
        var package = await PackageLayout.Seed(Factory, "1[a]", p => p.Tags = [first]);
        await Add(second);

        (await Service(s => s.SetTags(package.Id, [first.Id, second.Id, 999999999]))).Success.Should().BeTrue();
        (await Saved(package.Id)).Tags.Select(t => t.Id).Should().BeEquivalentTo([first.Id, second.Id]);

        await Service(s => s.SetTags(package.Id, [second.Id]));
        (await Saved(package.Id)).Tags.Select(t => t.Id).Should().Equal(second.Id);
    }

    [SkippableTheory]
    [InlineData(MediaTarget.Handout)]
    [InlineData(MediaTarget.Comment)]
    public async Task SetMedia_AnswersWithTheFileTheDatabaseHad(MediaTarget target)
    {
        var package = await PackageLayout.Seed(Factory, "1[a]", p =>
            (p.Tours[0].Questions[0].HandoutUrl, p.Tours[0].Questions[0].CommentAttachmentUrl) = ("/media/h.png", "/media/c.png"));
        var question = package.QuestionIds()["a"];
        var (previous, others) = target == MediaTarget.Handout ? ("/media/h.png", "/media/c.png") : ("/media/c.png", "/media/h.png");
        async Task<(string?, string?)> Urls()
        {
            var saved = (await Saved(package.Id)).Tours[0].Questions[0];
            return target == MediaTarget.Handout ? (saved.HandoutUrl, saved.CommentAttachmentUrl) : (saved.CommentAttachmentUrl, saved.HandoutUrl);
        }

        (await Service(s => s.SetMedia(package.Id, question, target, "/media/new.png")))
            .Should().Be(new PackageManagementService.MediaSaveResult(true, previous));
        (await Urls()).Should().Be(("/media/new.png", others));

        // A tab that still shows the first file
        (await Service(s => s.SetMedia(package.Id, question, target, null))).PreviousUrl.Should().Be("/media/new.png");
        (await Urls()).Should().Be((null, others));
    }

    [SkippableFact]
    public async Task SetMedia_ForAQuestionOfAnotherPackage_IsRefused()
    {
        var package = await PackageLayout.Seed(Factory, "1[a]");
        var other = await PackageLayout.Seed(Factory, "1[a]", p => p.Tours[0].Questions[0].HandoutUrl = "/media/h.png");

        (await Service(s => s.SetMedia(package.Id, other.QuestionIds()["a"], MediaTarget.Handout, null)))
            .Should().Be(new PackageManagementService.MediaSaveResult(false, null, "Це запитання вже видалено."));

        (await Saved(other.Id)).Tours[0].Questions[0].HandoutUrl.Should().Be("/media/h.png");
    }

    [SkippableFact]
    public async Task ADeletedPackage_IsRefused()
    {
        var package = await PackageLayout.Seed(Factory, "1[a]");
        await With<QuestionsHubDbContext, int>(db => db.Packages.Where(p => p.Id == package.Id).ExecuteDeleteAsync());
        const string gone = "Пакет уже видалено.";

        (await Service(s => s.SetSharedEditors(package.Id, true))).ErrorMessage.Should().Be(gone);
        (await Service(s => s.SetPackageEditors(package.Id, []))).ErrorMessage.Should().Be(gone);
        (await Service(s => s.SetTags(package.Id, []))).ErrorMessage.Should().Be(gone);
        (await Service(s => s.SetStatus(package.Id, PackageStatus.Archived))).ErrorMessage.Should().Be(gone);
        (await Service(s => s.SetTourStage(package.Id, package.TourIds()["1"], null))).ErrorMessage.Should().Be("Цей тур уже видалено.");
    }

    [SkippableTheory]
    [InlineData(PackageType.Www)]
    [InlineData(PackageType.Shvager)]
    public async Task CreatePackage_IsAnEmptyDraftOfItsOwner(PackageType type)
    {
        var owner = await TestData.AdminId(Factory);

        var package = await Saved(await Service(s => s.CreatePackage(type, owner)));

        (package.Title, package.Type, package.Status, package.OwnerId, package.TotalQuestions).Should().Be(("Новий пакет", type, PackageStatus.Draft, owner, 0));
        package.Tours.Should().BeEmpty();
    }
}
