using System.Net;
using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Components.Pages;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>The list of an editor's packages is where a new package is created, and the only place on the site.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class ManagePackagesPageTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    [SkippableTheory]
    [InlineData("Пакет ЩДК", PackageType.Www)]
    [InlineData("Пакет Своєї гри", PackageType.Shvager)]
    public async Task ANewPackage_IsOneEmptyDraftOfTheUser_AndOpensInTheEditor(string button, PackageType type)
    {
        await using var factory = CreateFactory();
        var editor = await TestBrowser.CreateUser(factory, "Editor");
        await using var scope = EditorTab.SignedInScope(factory, editor.Id, "Editor");
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddFallbackServiceProvider(scope.ServiceProvider);
        var page = context.Render<ManagePackages>();
        await page.WaitForStateAsync(() => page.FindAll("[role=status]").Count == 0);

        await page.FindAll("button").Single(b => b.TextContent.Trim() == button).ClickAsync(new MouseEventArgs());

        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var package = await db.Packages.AsNoTracking().Include(p => p.Tours).SingleAsync(p => p.OwnerId == editor.Id);
        (package.Title, package.Type, package.Status, package.TotalQuestions, package.Tours.Count)
            .Should().Be(("Новий пакет", type, PackageStatus.Draft, 0, 0));
        context.Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/manage/package/{package.Id}");
    }

    /// <summary>The editor's address without a package is an address like any other that doesn't exist.</summary>
    [SkippableTheory]
    [InlineData(null)]
    [InlineData("Editor")]
    [InlineData("Admin")]
    public async Task TheEditor_WithoutAPackage_IsNotFound(string? role)
    {
        await using var factory = CreateFactory();
        using var browser = TestBrowser.Create(factory);
        if (role != null)
        {
            var user = await TestBrowser.CreateUser(factory, role);
            await TestBrowser.Login(browser, user.Email, user.Password);
        }
        async Task<int> Packages()
        {
            using var scope = factory.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().Packages.CountAsync();
        }
        var before = await Packages();
        using var unknown = await browser.GetAsync("/no-such-page");

        foreach (var url in new[] { "/manage/package", "/manage/package/", "/manage/package?type=Shvager", "/manage/package/new" })
        {
            using var response = await browser.GetAsync(url);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, url);
            (await response.Content.ReadAsStringAsync()).Should().Be(await unknown.Content.ReadAsStringAsync(), url);
        }
        (await Packages()).Should().Be(before);
    }
}
