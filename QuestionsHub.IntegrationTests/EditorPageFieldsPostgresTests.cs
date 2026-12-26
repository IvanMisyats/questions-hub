using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>What the package editor saves besides the structure and the forms: numbering, editors, tags, files.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class EditorPageFieldsPostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private Task<List<string>> Numbers(Package package) => Read(db => db.Questions
        .Where(q => q.Tour.PackageId == package.Id).OrderBy(q => q.Tour.OrderIndex).ThenBy(q => q.OrderIndex).Select(q => q.Number).ToListAsync());

    private Task<Package> Saved(Package package) => Read(db => db.Packages.AsNoTracking()
        .Include(p => p.PackageEditors).Include(p => p.Tags).Include(p => p.Tours).ThenInclude(t => t.Questions).ThenInclude(q => q.Authors)
        .AsSplitQuery().SingleAsync(p => p.Id == package.Id));

    private static Dictionary<string, int[]> AuthorsOf(Package package) =>
        package.Tours.SelectMany(t => t.Questions).ToDictionary(q => q.Text, q => q.Authors.Select(a => a.Id).Order().ToArray());

    [SkippableFact]
    public async Task NumberingMode_RenumbersThePackage()
    {
        var (package, tab) = await Open("0[w1] 1[a1 a2] 2[b1] П[s1]");
        await using var _ = tab;
        IEnumerable<string> Shown() => tab.Page.FindAll("[data-question-id] .badge").Select(b => b.TextContent);

        await tab.SetNumberingMode(QuestionNumberingMode.PerTour);
        tab.Status.Should().Be("Режим нумерації змінено");
        (await Numbers(package)).Should().Equal("1", "1", "2", "1", "1").And.Equal(Shown());

        await tab.SetNumberingMode(QuestionNumberingMode.Manual);
        (await Numbers(package)).Should().Equal("1", "1", "2", "1", "1").And.Equal(Shown());

        await tab.SetNumberingMode(QuestionNumberingMode.Global);
        (await Numbers(package)).Should().Equal("1", "1", "2", "3", "4").And.Equal(Shown());
        (await Saved(package)).NumberingMode.Should().Be(QuestionNumberingMode.Global);
    }

    [SkippableFact]
    public async Task SharedEditors_StartWithTheEditorsInUse()
    {
        var (tour, block, unused) = (NewAuthor("tour"), NewAuthor("block"), NewAuthor("unused"));
        var (package, tab) = await Open("1[a1] 2[Б1(b1)] 3[]", p =>
        {
            p.Tours[0].Editors = [tour];
            p.Tours[1].Editors = [unused]; // Its blocks have the editors
            p.Tours[1].Blocks[0].Editors = [block, tour];
        });
        await using var _ = tab;

        await tab.SetSharedEditors(true);
        tab.Status.Should().Be("Збережено");
        tab.PackageEditors.Instance.SelectedAuthors.Select(a => a.Id).Should().BeEquivalentTo([tour.Id, block.Id]);
        var saved = await Saved(package);
        saved.SharedEditors.Should().BeTrue();
        saved.PackageEditors.Select(a => a.Id).Should().BeEquivalentTo([tour.Id, block.Id]);

        // The list stays when they are no longer shared, and isn't collected again
        await tab.SetPackageEditors(tour);
        await tab.SetSharedEditors(false);
        await tab.SetSharedEditors(true);
        saved = await Saved(package);
        saved.PackageEditors.Select(a => a.Id).Should().Equal(tour.Id);
    }

    [SkippableFact]
    public async Task PackageEditors_AreSaved_AndInAWwwPackageFillNothing()
    {
        var (first, second) = (NewAuthor("first"), NewAuthor("second"));
        var (package, tab) = await Open("1[a1]", p =>
        {
            p.SharedEditors = true;
            p.PackageEditors = [first];
            p.Tags = [new Tag { Name = Guid.NewGuid().ToString("N") }];
        });
        await using var _ = tab;
        await Read(async db =>
        {
            db.Authors.Add(second);
            return await db.SaveChangesAsync();
        });

        await tab.SetPackageEditors(first, second);
        tab.Status.Should().Be("Збережено");
        var saved = await Saved(package);
        saved.PackageEditors.Select(a => a.Id).Should().BeEquivalentTo([first.Id, second.Id]);
        AuthorsOf(saved)["a1"].Should().BeEmpty();

        await tab.SetPackageEditors();
        (await Saved(package)).PackageEditors.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task PackageEditors_OfAShvagerPackage_FillTheQuestionsNobodyIsTheAuthorOf()
    {
        var (package, theme, own) = (NewAuthor("package"), NewAuthor("theme"), NewAuthor("own"));
        var (seeded, tab) = await Open("1[a1 a2] 2[b1]", p =>
        {
            p.Type = PackageType.Shvager;
            p.SharedEditors = true;
            p.PackageEditors = [package];
            p.Tours[0].Questions[1].Authors = [own];
            p.Tours[1].Editors = [theme];
        });
        await using var _ = tab;

        await tab.SetPackageEditors(package);

        AuthorsOf(await Saved(seeded)).Should().BeEquivalentTo(new Dictionary<string, int[]>
        {
            ["a1"] = [package.Id],
            ["a2"] = [own.Id],
            ["b1"] = [] // The theme has an author of its own
        });
        await tab.Open(seeded.QuestionIds()["a1"]);
        tab.QuestionAuthors.Should().Equal(package.Id);
    }

    [SkippableFact]
    public async Task Tags_AreSaved()
    {
        var (first, second) = (new Tag { Name = Guid.NewGuid().ToString("N") }, new Tag { Name = Guid.NewGuid().ToString("N") });
        var (package, tab) = await Open("1[a1]", p => p.Tags = [first]);
        await using var _ = tab;
        await Read(async db =>
        {
            db.Tags.Add(second);
            return await db.SaveChangesAsync();
        });

        await tab.SetTags(second);
        tab.Status.Should().Be("Збережено");
        (await Saved(package)).Tags.Select(t => t.Id).Should().Equal(second.Id);
        await tab.SetTags();
        (await Saved(package)).Tags.Should().BeEmpty();
    }

    /// <summary>A small file as the browser sends it.</summary>
    private sealed class PictureFile(string name = "picture.png", Stream? content = null) : IBrowserFile
    {
        public string Name => name;
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Size => 4;
        public string ContentType => "image/png";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => content ?? new MemoryStream([1, 2, 3, 4]);
    }

    private bool FileExists(string? url)
    {
        var options = Factory.Services.GetRequiredService<IOptions<MediaUploadOptions>>().Value;
        return File.Exists(Path.Combine(options.UploadsPath, options.HandoutsFolder, Path.GetFileName(url!)));
    }

    [SkippableFact]
    public async Task Files_AreUploadedAndDeleted()
    {
        var (package, tab) = await Open("1[a1]");
        await using var _ = tab;
        await tab.Open(package.QuestionIds()["a1"]);
        Task<Question> Question() => Read(db => db.Questions.AsNoTracking().SingleAsync(q => q.Tour.PackageId == package.Id));

        await tab.Upload(0, new PictureFile());
        tab.DialogStatus.Should().Be("Медіа завантажено");
        var handout = (await Question()).HandoutUrl;
        FileExists(handout).Should().BeTrue();
        tab.Page.Find(".modal-body img").GetAttribute("src").Should().Be(handout);

        await tab.Upload(0, new PictureFile()); // The handout's selector is gone: this is the comment's
        var comment = (await Question()).CommentAttachmentUrl;
        FileExists(comment).Should().BeTrue();

        await tab.Page.FindAll(".modal-body .btn-danger")[0].ClickAsync(new MouseEventArgs());
        tab.DialogStatus.Should().Be("Медіа видалено");
        var question = await Question();
        (question.HandoutUrl, question.CommentAttachmentUrl).Should().Be((null, comment));
        FileExists(handout).Should().BeFalse();

        await tab.Upload(0, new PictureFile("table.exe"));
        tab.Page.Find(".modal-body .text-danger.small").TextContent.Should().Contain("Недозволений тип файлу");
        (await Question()).HandoutUrl.Should().BeNull();
    }

    /// <summary>The names of the files in the uploads folder.</summary>
    private string[] Files()
    {
        var options = Factory.Services.GetRequiredService<IOptions<MediaUploadOptions>>().Value;
        return [.. Directory.EnumerateFiles(Path.Combine(options.UploadsPath, options.HandoutsFolder)).Select(f => Path.GetFileName(f)!)];
    }

    /// <summary>The user opens the next question while a file is still being sent for this one.</summary>
    [SkippableFact]
    public async Task AFile_IsSavedToTheQuestionItWasChosenFor()
    {
        var (package, tab) = await Open("1[a1 a2]");
        await using var _ = tab;
        var questions = package.QuestionIds();
        await tab.Open(questions["a1"]);
        var content = new SlowStream();

        var upload = tab.Upload(0, new PictureFile(content: content));
        await tab.Click(".modal-header button", text => text == "Наступне");
        tab.Dialog.Should().Be("Запитання 2 (Тур 1)");
        content.Arrive.SetResult();
        await upload;

        tab.DialogStatus.Should().BeNull("the open question has no new file");
        tab.Page.FindAll(".modal-body img").Should().BeEmpty();
        var saved = (await Saved(package)).Tours[0].Questions.ToDictionary(q => q.Text, q => q.HandoutUrl);
        saved["a2"].Should().BeNull();
        FileExists(saved["a1"]).Should().BeTrue();
        await tab.Open(questions["a1"]);
        tab.Page.Find(".modal-body img").GetAttribute("src").Should().Be(saved["a1"]);
    }

    /// <summary>The user closes the dialog while a file is still being sent, and may open the same question again.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFile_ThatArrivesAfterTheDialogWasClosed(bool openAgain)
    {
        var (package, tab) = await Open("1[a1]");
        await using var _ = tab;
        var question = package.QuestionIds()["a1"];
        await tab.Open(question);
        var content = new SlowStream();

        var upload = tab.Upload(0, new PictureFile(content: content));
        bool Uploading() => tab.Page.FindAll(".modal-body .spinner-border").Count == 1 && tab.Page.FindAll(".modal-body input[type=file][disabled]").Count == 1;
        Uploading().Should().BeTrue();
        await tab.CloseDialog();
        if (openAgain)
        {
            await tab.Open(question);
            Uploading().Should().BeTrue("the file is still on its way");
        }
        content.Arrive.SetResult();
        await upload;

        (tab.Dialog, tab.DialogStatus, tab.Refusal).Should().Be(openAgain ? ("Запитання 1 (Тур 1)", "Медіа завантажено", null) : (null, null, null));
        if (!openAgain)
            await tab.Open(question);
        tab.Page.FindAll(".modal-body .spinner-border").Should().BeEmpty();
        tab.Page.Find(".modal-body img").GetAttribute("src").Should().Be((await Saved(package)).Tours[0].Questions[0].HandoutUrl).And.NotBeNull();
    }

    /// <summary>Two tabs set the same file: the last one wins, and no file is left behind.</summary>
    [SkippableFact]
    public async Task AFile_ReplacedInAnotherTab()
    {
        var (package, old) = await Open("1[a1]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var question = package.QuestionIds()["a1"];
        await old.Open(question);
        await other.Open(question);

        await other.Upload(0, new PictureFile());
        await old.Upload(0, new PictureFile());

        old.DialogStatus.Should().Be("Медіа завантажено");
        var url = (await Saved(package)).Tours[0].Questions[0].HandoutUrl;
        Files().Should().Equal(Path.GetFileName(url!));
        await other.Page.FindAll(".modal-body .btn-danger")[0].ClickAsync(new MouseEventArgs());
        (await Saved(package)).Tours[0].Questions[0].HandoutUrl.Should().BeNull();
        Files().Should().BeEmpty();
    }

    [SkippableFact]
    public async Task AFile_OfAQuestionThatIsGone()
    {
        var (package, old) = await Open("1[a1 a2]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var questions = package.QuestionIds();
        await old.Open(questions["a1"]);

        await other.DeleteQuestion(questions["a1"]);
        await old.Upload(0, new PictureFile());

        old.Page.Find(".modal-body .text-danger.small").TextContent.Should().Contain("Це запитання вже видалено");
        old.DialogStatus.Should().BeNull();
        Files().Should().BeEmpty("nobody uses the uploaded file");
    }

    [SkippableFact]
    public async Task AFile_ThatCantBeSaved_AfterTheUserLeftTheQuestion()
    {
        var (package, old) = await Open("1[a1 a2]");
        await using var _ = old;
        await using var other = await OpenTab(package);
        var questions = package.QuestionIds();
        await old.Open(questions["a1"]);
        var content = new SlowStream();

        var upload = old.Upload(0, new PictureFile(content: content));
        await old.Click(".modal-header button", text => text == "Наступне");
        await other.DeleteQuestion(questions["a1"]);
        content.Arrive.SetResult();
        await upload;

        old.Refusal.Should().Be("Файл запитання 1 не змінено. Це запитання вже видалено.");
        old.Dialog.Should().Be("Запитання 2 (Тур 1)");
        old.Page.FindAll(".modal-body .text-danger.small").Should().BeEmpty("the open question's file is fine");
        Files().Should().BeEmpty("nobody uses the uploaded file");
    }

    /// <summary>The text of a form stays on the page: it can't be saved any more, but it can be copied.</summary>
    [SkippableFact]
    public async Task AForm_OfWhatIsGone_KeepsItsText()
    {
        var (package, old) = await Open("1[a1] 2[Б1(b1) Б2(b2)]");
        await using var _ = old;
        await using var other = await OpenTab(package);

        await other.DeleteTour(package.TourIds()["1"]);
        await other.DeleteBlock(package.BlockIds()["Б1"]);

        async Task Write(string css, string gone)
        {
            await old.Page.Find(css).ChangeAsync("довгий текст");
            await old.Page.Find(css).BlurAsync(new FocusEventArgs());
            old.Status.Should().Be("Помилка збереження");
            old.Refusal.Should().StartWith(gone).And.EndWith("скопіюйте потрібний текст і оновіть сторінку.");
            old.Page.Find(css).GetAttribute("value").Should().Be("довгий текст");
        }

        await Write($"#tour-{package.TourIds()["1"]} textarea", "Цей тур уже видалено.");
        await Write($"[data-block-id='{package.BlockIds()["Б1"]}'] textarea", "Цей блок уже видалено.");
    }

    [SkippableFact]
    public async Task SharedEditors_ChosenInAnotherTab_AreShown()
    {
        var (first, second) = (NewAuthor("first"), NewAuthor("second"));
        var (package, old) = await Open("1[a1]", p =>
        {
            p.SharedEditors = true;
            p.PackageEditors = [first];
            p.Tours[0].Editors = [second];
        });
        await using var _ = old;
        await using var other = await OpenTab(package);

        await other.SetPackageEditors(second);
        await old.SetSharedEditors(false);
        await old.SetSharedEditors(true);

        old.PackageEditors.Instance.SelectedAuthors.Select(a => a.Id).Should().Equal(second.Id);
        (await Saved(package)).PackageEditors.Select(a => a.Id).Should().Equal(second.Id);
    }

    /// <summary>A file whose content arrives when the test says so.</summary>
    private sealed class SlowStream : MemoryStream
    {
        public TaskCompletionSource Arrive { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SlowStream() : base([1, 2, 3, 4])
        {
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Arrive.Task;
            return await base.ReadAsync(buffer, cancellationToken);
        }

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await Arrive.Task;
            await base.CopyToAsync(destination, bufferSize, cancellationToken);
        }
    }
}
