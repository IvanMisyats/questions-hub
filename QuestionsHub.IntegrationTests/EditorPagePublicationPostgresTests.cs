using System.Globalization;
using System.Net;
using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>The status buttons under the package card: publishing with its warnings, the archive, the drafts, the date.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class EditorPagePublicationPostgresTests(PostgresFixture database) : EditorPageTest(database)
{
    private const string Ready = "1[a1]";
    private const string WithWarnings = "1[a1] 2[] 3[]";
    private const string NotPosted = "Пакет опубліковано без повідомлення в Telegram, бо він відкритий не для всіх.";

    private readonly TelegramStub _telegram = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        _telegram.Register(services);
    }

    private Task<Package> Saved(Package package) => Read(db => db.Packages.AsNoTracking().SingleAsync(p => p.Id == package.Id));

    /// <summary>The page shows the status everywhere, and the database has it.</summary>
    private async Task Is(PackageStatus status, Package package, EditorTab tab)
    {
        var (badge, buttons) = status switch
        {
            PackageStatus.Draft => ("Чернетка", new[] { "Архівувати", "Опублікувати" }),
            PackageStatus.Published => ("Опубліковано", ["У чернетки", "Архівувати"]),
            _ => ("Архів", ["У чернетки", "Опублікувати"])
        };
        tab.StatusBadge.Should().Be(badge);
        tab.StatusButtons.Should().Equal(buttons);
        tab.Page.FindAll("#packagePublicationDate").Should().HaveCount(status == PackageStatus.Published ? 1 : 0);
        (await Saved(package)).Status.Should().Be(status);
    }

    [SkippableFact]
    public async Task Publishing_ShowsTheStatusAndTheDate_AndPostsOnce()
    {
        var (package, tab) = await Open(Ready);
        await using var _ = tab;
        await Is(PackageStatus.Draft, package, tab);

        await tab.ClickStatus("Опублікувати");

        await Is(PackageStatus.Published, package, tab);
        (tab.Status, tab.PublicationMessage, tab.Dialog).Should().Be(("Опубліковано", null, null));
        var date = (await Saved(package)).PublicationDate;
        tab.Page.Find("#packagePublicationDate").GetAttribute("value").Should().Be(date!.Value.ToLocalTime().ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture));
        _telegram.Messages.Should().ContainSingle();
    }

    [SkippableTheory]
    [InlineData(PackageAccessLevel.All, true)]
    [InlineData(PackageAccessLevel.RegisteredOnly, false)]
    [InlineData(PackageAccessLevel.EditorsOnly, false)]
    public async Task OnlyAPackageOpenToEveryone_IsPosted(PackageAccessLevel level, bool posted)
    {
        var (package, tab) = await Open(Ready, p => p.AccessLevel = level);
        await using var _ = tab;

        await tab.ClickStatus("Опублікувати");

        await Is(PackageStatus.Published, package, tab);
        tab.Status.Should().Be("Опубліковано");
        tab.PublicationMessage.Should().Be(posted ? null : NotPosted);
        _telegram.Messages.Should().HaveCount(posted ? 1 : 0);
    }

    /// <summary>The level that counts is the one in the database, not the one an old tab shows.</summary>
    [SkippableTheory]
    [InlineData(PackageAccessLevel.All, PackageAccessLevel.EditorsOnly, false)]
    [InlineData(PackageAccessLevel.EditorsOnly, PackageAccessLevel.All, true)]
    public async Task AnOldTab_PostsByTheLevelThePackageHasNow(PackageAccessLevel shown, PackageAccessLevel now, bool posted)
    {
        var (package, tab) = await Open(Ready, p => p.AccessLevel = shown);
        await using var _ = tab;
        await Read(db => db.Packages.Where(p => p.Id == package.Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.AccessLevel, now)));

        await tab.ClickStatus("Опублікувати");

        tab.PublicationMessage.Should().Be(posted ? null : NotPosted);
        _telegram.Messages.Should().HaveCount(posted ? 1 : 0);
        (await Saved(package)).AccessLevel.Should().Be(now);
    }

    [SkippableFact]
    public async Task Warnings_AreShownFirst()
    {
        var (package, tab) = await Open(WithWarnings);
        await using var _ = tab;

        await tab.ClickStatus("Опублікувати");
        tab.Dialog.Should().Be("Публікація з зауваженнями");
        tab.Page.FindAll(".modal-body li").Select(w => w.TextContent.Trim()).Should().Equal("Тур 2: немає запитань", "Тур 3: немає запитань");
        await tab.Click(".modal-footer button", text => text == "Скасувати");
        tab.Dialog.Should().BeNull();
        tab.Status.Should().BeNull();
        await Is(PackageStatus.Draft, package, tab);

        await tab.ClickStatus("Опублікувати");
        await tab.Page.Find(".modal-header .btn-close").ClickAsync(new MouseEventArgs());
        await Is(PackageStatus.Draft, package, tab);
        _telegram.Messages.Should().BeEmpty();

        await tab.ClickStatus("Опублікувати");
        await tab.Click(".modal-footer button", text => text == "Опублікувати все одно");
        tab.Dialog.Should().BeNull();
        tab.Status.Should().Be("Опубліковано");
        await Is(PackageStatus.Published, package, tab);
        _telegram.Messages.Should().ContainSingle();
    }

    [SkippableFact]
    public async Task APublishedPackage_IsArchived_ReturnedToTheDrafts_AndPublishedAgain()
    {
        var (package, tab) = await Open(Ready);
        await using var _ = tab;
        await tab.ClickStatus("Опублікувати");
        await tab.Page.Find("#packagePublicationDate").ChangeAsync("2024-05-06T07:08");
        tab.Status.Should().Be("Збережено");
        var date = new DateTime(2024, 5, 6, 7, 8, 0, DateTimeKind.Local).ToUniversalTime();
        (await Saved(package)).PublicationDate.Should().Be(date);

        await tab.ClickStatus("Архівувати");
        await Is(PackageStatus.Archived, package, tab);
        tab.Status.Should().Be("Збережено");
        tab.Page.Find(".card-footer").TextContent.Should().Contain("В архіві — пакет прихований зі списків").And.Contain("(дата публікації: 06.05.2024 07:08)");

        await tab.ClickStatus("У чернетки");
        await Is(PackageStatus.Draft, package, tab);
        tab.Page.Find(".card-footer").TextContent.Should().Contain("Чернетка — пакет не опубліковано").And.Contain("(дата публікації: 06.05.2024 07:08)");

        await tab.ClickStatus("Архівувати");
        await tab.ClickStatus("Опублікувати");
        await Is(PackageStatus.Published, package, tab);
    }

    [SkippableFact]
    public async Task APackage_PublishedInAnotherTab()
    {
        var (package, old) = await Open(Ready);
        await using var _ = old;
        await using (var other = await OpenTab(package))
            await other.ClickStatus("Опублікувати");
        var date = (await Saved(package)).PublicationDate;

        await old.ClickStatus("Опублікувати");

        await Is(PackageStatus.Published, package, old);
        old.PublicationMessage.Should().StartWith("Пакет уже було опубліковано (в іншій вкладці або агентом).");
        old.Status.Should().BeNull();
        (await Saved(package)).PublicationDate.Should().Be(date);
        _telegram.Messages.Should().ContainSingle();
        await old.ClickStatus("У чернетки");
        old.PublicationMessage.Should().BeNull("another change was made since");
    }

    [SkippableFact]
    public async Task APackage_DeletedMeanwhile()
    {
        var (package, tab) = await Open(Ready);
        await using var _ = tab;
        await Read(db => db.Packages.Where(p => p.Id == package.Id).ExecuteDeleteAsync());

        await tab.ClickStatus("Опублікувати");
        tab.PublicationMessage.Should().Be("Пакет видалено, або ви більше не можете його редагувати.");
        await tab.ClickStatus("Архівувати");
        tab.PublicationMessage.Should().Be("Не вдалося змінити статус пакета. Спробуйте ще раз.");
        (tab.StatusBadge, tab.Status).Should().Be(("Чернетка", null));
        _telegram.Messages.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task TheChannel_RefusesTheMessage()
    {
        _telegram.Answer = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var (package, tab) = await Open(Ready);
        await using var _ = tab;

        await tab.ClickStatus("Опублікувати");

        await Is(PackageStatus.Published, package, tab);
        tab.PublicationMessage.Should().Be("Пакет опубліковано, але Telegram не підтвердив повідомлення. Перевірте канал.");
    }

    [SkippableFact]
    public async Task WhileThePackageIsBeingPublished_TheButtonsWait_AndTheRestOfThePageWorks()
    {
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _telegram.Answer = _ =>
        {
            asked.TrySetResult();
            return answer.Task;
        };
        var (package, tab) = await Open(Ready);
        await using var _ = tab;

        var publishing = tab.ClickStatus("Опублікувати");
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        (tab.Status, tab.StatusBadge).Should().Be(("Публікація...", "Чернетка"));
        tab.StatusButtons.Should().BeEmpty();
        await tab.ClickStatus("Опублікувати"); // A click that was on its way when the button was disabled
        await tab.Edit("#packageTitle", "Нова назва");
        answer.SetResult(new HttpResponseMessage(HttpStatusCode.OK));
        await publishing;

        await Is(PackageStatus.Published, package, tab);
        (await Saved(package)).Title.Should().Be("Нова назва");
        _telegram.Messages.Should().ContainSingle();
    }
}
