using System.Globalization;
using System.Security.Claims;
using AngleSharp.Dom;
using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Components;
using QuestionsHub.Blazor.Components.PackageEditor;
using QuestionsHub.Blazor.Components.Pages;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.IntegrationTests.Infrastructure;

/// <summary>
/// A browser tab with the package editor open: the real page over the app's services and database, without a browser. Its
/// methods are what a user does there. No script runs, so a drag sends what <c>sortable-interop.js</c> would. Two tabs of one
/// package learn of each other's changes only when they read the package again.
/// </summary>
public sealed class EditorTab : IAsyncDisposable
{
    private readonly BunitContext _context = new();
    private readonly AsyncServiceScope _scope;

    public IRenderedComponent<ManagePackageDetail> Page { get; }

    static EditorTab() => BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(30);

    private EditorTab(AsyncServiceScope scope, int packageId)
    {
        _scope = scope;
        _context.JSInterop.Mode = JSRuntimeMode.Loose;
        _context.Services.AddFallbackServiceProvider(scope.ServiceProvider);
        Page = _context.Render<ManagePackageDetail>(parameters => parameters.Add(p => p.Id, packageId));
    }

    /// <summary>Opens the editor as the seeded admin.</summary>
    public static async Task<EditorTab> Open(QuestionsHubAppFactory factory, int packageId)
    {
        var tab = new EditorTab(SignedInScope(factory, await TestData.AdminId(factory), "Admin"), packageId);
        await tab.Page.WaitForStateAsync(() => tab.Page.FindAll("[role=status]").Count == 0);
        return tab;
    }

    /// <summary>Services for a page that this user has open, as in their circuit.</summary>
    public static AsyncServiceScope SignedInScope(QuestionsHubAppFactory factory, string userId, string role)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ClaimTypes.Role, role)], "test"));
        var scope = factory.Services.CreateAsyncScope();
        ((IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(user)));
        return scope;
    }

    /// <summary>The message in the page's header.</summary>
    public string? Status => TextOf(".container > .d-flex.mb-4 span.text-muted");

    /// <summary>Why the last thing the user did changed nothing; null = it wasn't refused.</summary>
    public string? Refusal => TextOf("[data-refusal]");

    /// <summary>The message under the question editor.</summary>
    public string? DialogStatus => TextOf(".modal-footer > span");

    /// <summary>The title of the open dialog, e.g. «Запитання 5 (Тур 2)»; null when none is open.</summary>
    public string? Dialog => TextOf(".modal-title") is { } title ? Squeezed(title) : null;

    /// <summary>The text of the open question.</summary>
    public IElement QuestionText => Page.FindAll(".modal-body textarea")[2];

    /// <summary>The field of the open question beside this label.</summary>
    public IElement QuestionField(string label) => Page.FindAll(".modal-body label").First(l => l.TextContent.TrimEnd(' ', '*') == label)
        .ParentElement!.NextElementSibling!.QuerySelector("input, textarea")!;

    /// <summary>The labels and fields of the open question that are marked because they must be filled in.</summary>
    public IEnumerable<string> MarkedAsEmpty => Page.FindAll(".modal-body label.text-danger, .modal-body .field-required-empty, .modal-body .author-selector-required-empty")
        .Select(e => e.LocalName == "label" ? e.TextContent.TrimEnd(' ', '*') : e.ClassList.Contains("author-selector-required-empty") ? "authors" : "field");

    /// <summary>The authors of the open question.</summary>
    public IEnumerable<int> QuestionAuthors => Page.FindComponents<AuthorSelector>()[^1].Instance.SelectedAuthors.Select(a => a.Id);

    /// <summary>The texts of the dialog that asks something, without the spaces between its elements.</summary>
    public string DialogBody => Squeezed(Page.Find(".modal-body"));

    /// <summary>The ids of the tours, blocks and questions, in the order of the page.</summary>
    public IEnumerable<string> Items => Page.FindAll(".accordion-item, .block-item, .list-group-item[data-question-id]")
        .Select(e => e.GetAttribute("data-question-id") is { } question ? $"question {question}"
            : e.GetAttribute("data-block-id") is { } block ? $"block {block}" : $"tour {e.GetAttribute("data-tour-id")}");

    /// <summary>What the row of a question in its tour or block says: the number and the text.</summary>
    public string Row(int questionId) => Squeezed(Page.Find($"[data-question-id='{questionId}'] .badge")) + " " + Squeezed(Page.Find($"[data-question-id='{questionId}'] > div"));

    /// <summary>Types into a field and leaves it.</summary>
    /// <param name="field">Finds the field, twice: the page is rendered in between.</param>
    public static async Task Edit(Func<IElement> field, string value)
    {
        await field().ChangeAsync(value);
        await field().BlurAsync(new FocusEventArgs());
    }

    /// <summary>Types into a field of the page and leaves it.</summary>
    public Task Edit(string css, string value) => Edit(() => Page.Find(css), value);

    #region Results

    /// <summary>What each results source says about its state.</summary>
    public IEnumerable<string> Sources => Page.FindAll(".border.rounded.p-2.px-3 div.small.mt-1").Select(Squeezed);

    /// <summary>Why a results source wasn't added, loaded or deleted.</summary>
    public string? SourcesError => TextOf(".card-body > .alert-danger");

    /// <summary>What the page says above the structure of a package with results; null = nothing.</summary>
    public string? StructureNote => TextOf("[data-structure-note]");

    /// <summary>
    /// What in the card of the tours changes the structure and can be used now: the buttons by their texts, «type» for the type
    /// of a tour, and the drag handles.
    /// </summary>
    public IEnumerable<string> StructureControls => Page.Find("[data-structure]")
        .QuerySelectorAll("button:not(.accordion-button), select, [class*='-drag-handle']")
        .Where(e => !e.HasAttribute("disabled") && e.TextContent.Trim() != "Додати нового автора")
        .Select(e => e.LocalName switch { "select" => "type", "span" => e.ClassList[0], _ => e.TextContent.Trim() });

    /// <summary>Attaches a link that the site can only show, so nothing is loaded.</summary>
    public Task AttachResults() => AttachResults("https://example.com/results");

    public async Task AttachResults(string url)
    {
        await Page.Find("input[type=url]").ChangeAsync(url);
        await Click(".input-group button", text => text == "Додати");
    }

    public async Task DeleteResults()
    {
        await Page.Find("button[title='Видалити джерело']").ClickAsync(new MouseEventArgs());
        (await Confirm()).Should().BeTrue("deleting results asks first");
    }

    #endregion

    #region Publication

    /// <summary>The status in the header of the package card.</summary>
    public string? StatusBadge => TextOf(".card-header .badge:last-child");

    /// <summary>The message next to the status buttons.</summary>
    public string? PublicationMessage => TextOf(".card-footer [role=status]");

    /// <summary>The status buttons that can be used now.</summary>
    public IEnumerable<string> StatusButtons => Page.FindAll(".card-footer button").Where(b => !b.HasAttribute("disabled")).Select(b => b.TextContent.Trim());

    public Task ClickStatus(string button) => Click(".card-footer button", text => text == button);

    #endregion

    #region Tours

    /// <summary>The chosen type of each tour of a ЩДК package.</summary>
    public IEnumerable<string?> TourTypes => Page.FindAll(".accordion-body select option[selected]").Select(o => o.GetAttribute("value"));

    public Task AddTour() => Click(".card-header button", text => text is "Додати тур" or "Додати тему");
    public Task AddWarmup() => Click(".card-header button", text => text == "Додати розминку");
    public Task SetTourType(int tourId, TourType type) => Page.Find($"#tour-{tourId} select").ChangeAsync(type.ToString());

    /// <summary>Deletes the tour, confirming when the page asks.</summary>
    /// <returns>Whether it asked.</returns>
    public async Task<bool> DeleteTour(int tourId)
    {
        await Click($"#tour-{tourId} button", text => text == "Видалити");
        return await Confirm();
    }

    private readonly Dictionary<string, int> _sortableCallsSeen = [];

    /// <summary>
    /// The lists that the page has asked the drag script to make sortable since the last time this was called, like "Tours toursAccordion", in no
    /// particular order. Waits until there are this many, because the page asks a moment after it was rendered.
    /// </summary>
    public async Task<IReadOnlyList<string>> MadeSortable(int count)
    {
        var calls = await Page.InvokeAsync(Calls);
        for (var i = 0; i < 100 && calls.Count < count; i++)
        {
            await Task.Delay(50);
            calls = await Page.InvokeAsync(Calls);
        }

        foreach (var (method, _) in calls)
            _sortableCallsSeen[method] = _sortableCallsSeen.GetValueOrDefault(method) + 1;
        return calls.ConvertAll(c => $"{c.Method["sortableInterop.init".Length..^"Sortable".Length]} {c.List}");

        // Only where the page runs: it may be asking right now
        List<(string Method, object? List)> Calls() => _context.JSInterop.Invocations
            .Where(i => i.Identifier.StartsWith("sortableInterop.init", StringComparison.Ordinal))
            .GroupBy(i => i.Identifier, i => i.Arguments[0])
            .SelectMany(g => g.Skip(_sortableCallsSeen.GetValueOrDefault(g.Key)).Select(list => (g.Key, list)))
            .ToList();
    }

    /// <summary>Drags a tour right after another one; null = to the top.</summary>
    public Task MoveTour(int tourId, int? after) => Page.InvokeAsync(() => Page.FindComponent<TourList>().Instance.OnTourMoved(tourId, after));

    #endregion

    #region Questions

    /// <summary>Opens a question in the dialog.</summary>
    public Task Open(int questionId) => Page.Find($"[data-question-id='{questionId}'] > div").ClickAsync(new MouseEventArgs());
    public Task CloseDialog() => Click(".modal-footer button", text => text == "Закрити");
    public Task CreateNext() => Click(".modal-header button", text => text == "Створити наступне");

    public Task AddQuestionToTour(int tourId) => Click($"#tour-{tourId} button", text => text == "Додати запитання");
    public Task AddQuestionToBlock(int blockId) => Click($".block-item[data-block-id='{blockId}'] button", text => text == "+ Додати запитання");

    public async Task DeleteQuestion(int questionId)
    {
        await Click($"[data-question-id='{questionId}'] button", text => text == "×");
        (await Confirm()).Should().BeTrue("deleting a question asks first");
    }

    /// <summary>Drags a question into a block, or among the questions outside blocks, right after another one; null = to the top.</summary>
    public Task MoveQuestion(int questionId, int toTourId, int? toBlockId, int? after) =>
        Page.InvokeAsync(() => Page.FindComponent<TourList>().Instance.OnQuestionMoved(questionId, toTourId, toBlockId, after));

    #endregion

    #region Blocks

    /// <summary>Opens the blocks that are closed, so that their questions are on the page.</summary>
    public async Task OpenBlocks()
    {
        foreach (var id in Page.FindAll(".block-item").Where(b => b.QuerySelector(".card-body") == null).Select(b => Id(b, "data-block-id")).ToList())
            await Page.Find($".block-item[data-block-id='{id}'] strong").ClickAsync(new MouseEventArgs());
    }

    public Task Split(int tourId) => Click($"#tour-{tourId} button", text => text.Contains("Розділити на 2 блоки"));
    public Task AddBlock(int tourId) => Click($"#tour-{tourId} button", text => text == "+ Додати блок");

    /// <summary>Deletes the block, confirming when the page asks.</summary>
    /// <returns>Whether it asked.</returns>
    public async Task<bool> DeleteBlock(int blockId)
    {
        await Click($".block-item[data-block-id='{blockId}'] > .card-header button", text => text == "×");
        return await Confirm();
    }

    /// <summary>Drags a block into a tour, right after another block; null = to the top.</summary>
    public Task MoveBlock(int blockId, int toTourId, int? after) =>
        Page.InvokeAsync(() => Page.FindComponent<TourList>().Instance.OnBlockMoved(blockId, toTourId, after));

    #endregion

    #region The package

    public Task SetNumberingMode(QuestionNumberingMode mode) => Page.Find("#packageNumberingMode").ChangeAsync(mode.ToString());
    public Task SetSharedEditors(bool value) => Page.Find("#sharedEditors").ChangeAsync(value);

    /// <summary>The package editors the page shows, when they are shared.</summary>
    public IRenderedComponent<AuthorSelector> PackageEditors => Page.FindComponents<AuthorSelector>()[0];

    public Task SetPackageEditors(params Author[] authors) => Choose(PackageEditors, authors);

    /// <summary>Chooses authors in one of the page's selectors, counted from the top.</summary>
    public Task SetAuthors(Index selector, params Author[] authors) => Choose(Page.FindComponents<AuthorSelector>()[selector], authors);

    private Task Choose(IRenderedComponent<AuthorSelector> selector, Author[] authors) => Page.InvokeAsync(() =>
    {
        selector.Instance.SelectedAuthors.Clear();
        selector.Instance.SelectedAuthors.AddRange(authors);
        return selector.Instance.OnSelectionChanged.InvokeAsync();
    });

    public Task SetTags(params Tag[] tags)
    {
        var selector = Page.FindComponent<TagSelector>();
        return Page.InvokeAsync(() =>
        {
            selector.Instance.SelectedTags.Clear();
            selector.Instance.SelectedTags.AddRange(tags);
            return selector.Instance.OnSelectionChanged.InvokeAsync();
        });
    }

    #endregion

    #region Media of the open question

    /// <summary>The selectors of the open question's files: the handout first, then the illustration of the comment.</summary>
    public IReadOnlyList<IRenderedComponent<InputFile>> FileInputs => Page.FindComponents<InputFile>();

    public Task Upload(int input, IBrowserFile file)
    {
        var target = FileInputs[input];
        return Page.InvokeAsync(() => target.Instance.OnChange.InvokeAsync(new InputFileChangeEventArgs([file])));
    }

    #endregion

    /// <summary>Clicks the first button there whose text fits.</summary>
    public Task Click(string css, Predicate<string> text) =>
        Page.FindAll(css).First(b => text(b.TextContent.Trim())).ClickAsync(new MouseEventArgs());

    private async Task<bool> Confirm()
    {
        if (Page.FindAll(".modal-footer .btn-danger") is not [var confirm, ..])
            return false;
        await confirm.ClickAsync(new MouseEventArgs());
        return true;
    }

    private string? TextOf(string css) => Page.FindAll(css) is [var element, ..] ? element.TextContent.Trim() : null;

    private static string Squeezed(IElement element) => Squeezed(element.TextContent);
    private static string Squeezed(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static int Id(IElement element, string attribute) =>
        int.Parse(element.GetAttribute(attribute)!, CultureInfo.InvariantCulture);

    public async ValueTask DisposeAsync()
    {
        await _context.DisposeAsync();
        await _scope.DisposeAsync();
    }
}
