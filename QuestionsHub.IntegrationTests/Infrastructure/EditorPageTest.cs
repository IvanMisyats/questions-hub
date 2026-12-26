using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Media;

namespace QuestionsHub.IntegrationTests.Infrastructure;

/// <summary>Base of the tests that work in the package editor.</summary>
public abstract class EditorPageTest(PostgresFixture database) : IDisposable
{
    private readonly string _uploads = Path.Combine(Path.GetTempPath(), "qh-editor-" + Guid.NewGuid().ToString("N"));
    private QuestionsHubAppFactory? _host;

    /// <summary>The app; the test is skipped without a database.</summary>
    protected QuestionsHubAppFactory Factory
    {
        get
        {
            database.SkipIfUnavailable();
            if (_host == null)
            {
                Directory.CreateDirectory(Path.Combine(_uploads, "handouts"));
                _host = new QuestionsHubAppFactory(database, configureServices: ConfigureServices);
            }
            return _host;
        }
    }

    /// <summary>Services of the app for this test; the base keeps its uploads in a folder of its own.</summary>
    protected virtual void ConfigureServices(IServiceCollection services) =>
        services.PostConfigure<MediaUploadOptions>(o => o.UploadsPath = _uploads);

    public void Dispose()
    {
        _host?.Dispose();
        if (Directory.Exists(_uploads))
            Directory.Delete(_uploads, true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Saves a package with this structure (<see cref="PackageLayout"/>) and opens it in a tab, with all its blocks open.</summary>
    protected async Task<(Package Package, EditorTab Tab)> Open(string layout, Action<Package>? change = null)
    {
        var package = await PackageLayout.Seed(Factory, layout, change);
        return (package, await OpenTab(package));
    }

    /// <summary>Opens the package in another tab, with all its blocks open.</summary>
    protected async Task<EditorTab> OpenTab(Package package)
    {
        var tab = await EditorTab.Open(Factory, package.Id);
        await tab.OpenBlocks();
        return tab;
    }

    /// <summary>The database has this structure, and the tab says this in its header.</summary>
    protected async Task Expect(Package package, EditorTab tab, string layout, string? status)
    {
        (await PackageLayout.Of(Factory, package.Id)).Should().Be(layout);
        tab.Status.Should().Be(status);
    }

    /// <summary>Reads from the database, past the page.</summary>
    protected async Task<T> Read<T>(Func<QuestionsHubDbContext, Task<T>> read)
    {
        using var scope = Factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>());
    }

    protected static Author NewAuthor(string name) => new() { FirstName = name, LastName = Guid.NewGuid().ToString("N")[..12] };
}
