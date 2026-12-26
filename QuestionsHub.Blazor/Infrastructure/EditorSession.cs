using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Results;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>Reads what the database has now for the package of an <see cref="EditorSession"/>.</summary>
/// <param name="Package">The whole package, sorted; null when it is gone.</param>
/// <param name="PlayDates">Both null when the package is gone.</param>
public sealed record EditorReads(
    Func<Task<Package?>> Package,
    Func<Task<List<ResultsSourceInfo>>> Sources,
    Func<Task<(DateOnly? From, DateOnly? To)>> PlayDates)
{
    public static EditorReads Of(int packageId, IDbContextFactory<QuestionsHubDbContext> database, PackageResultsService results) => new(
        async () =>
        {
            await using var context = await database.CreateDbContextAsync();
            return await PackageGraph.LoadSorted(context, context.Packages.AsNoTracking(), packageId);
        },
        () => results.GetSourcesForPackage(packageId),
        async () =>
        {
            await using var context = await database.CreateDbContextAsync();
            var dates = await context.Packages.Where(p => p.Id == packageId).Select(p => new { p.PlayedFrom, p.PlayedTo }).FirstOrDefaultAsync();
            return (dates?.PlayedFrom, dates?.PlayedTo);
        });
}

/// <summary>
/// One open tab of the package editor: the package as the tab shows it, what was edited there and isn't saved yet, the question
/// open in the dialog, and what the page says about the last action. The page creates it and passes it to all its parts. None of
/// them keeps the package, or anything of it, for itself: a structural change replaces it as a whole.
/// <para>
/// All of it runs in the circuit's synchronization context, so two actions can meet only where one of them waits.
/// </para>
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The semaphore holds nothing to release, and a save may still wait for it after the page was closed.")]
public sealed class EditorSession
{
    private readonly EditorReads _reads;
    private readonly PackageManagementService _saves;
    private readonly ILogger _logger;

    /// <summary>The package card as it was loaded or last saved: the difference from it is what the user has edited.</summary>
    private PackageCard _savedCard;
    /// <summary>The same for the forms of the tours, blocks and questions.</summary>
    private readonly LoadedForms _loadedForms = new();
    /// <summary>Held while a form is saved or the package is read again, so that neither works with data the other has just replaced.</summary>
    private readonly SemaphoreSlim _formsLock = new(1, 1);
    /// <summary>The changes of the structure that can happen only once and are running now.</summary>
    private readonly HashSet<object> _underWay = [];
    private int? _openQuestionId;

    public EditorSession(Package package, List<ResultsSourceInfo> sources, EditorReads reads, PackageManagementService saves, ILogger logger)
    {
        (_reads, _saves, _logger) = (reads, saves, logger);
        (Package, Sources) = (package, sources);
        _savedCard = PackageCard.Of(package);
        _loadedForms.Load(package);
    }

    /// <summary>The page has to be rendered now, in the middle of an action: at its end it is rendered anyway.</summary>
    public event Action? Changed;

    public void Render() => Changed?.Invoke();

    /// <summary>Another object after each structural change: ask for it again after every wait.</summary>
    public Package Package { get; private set; }

    public bool IsShvager => Package.Type == PackageType.Shvager;

    public IReadOnlyList<ResultsSourceInfo> Sources { get; private set; }

    /// <summary>
    /// The results belong to the questions in their order, so <see cref="PackageStructureService"/> refuses to change the
    /// structure; the page offers nothing that would.
    /// </summary>
    public bool HasResults => Sources.Count > 0;

    #region What the page says

    /// <summary>What the page is doing or has done, in its header.</summary>
    public string? SaveStatus { get; set; }

    public bool IsSaving { get; set; }

    /// <summary>The package is being published, archived or returned to the drafts. Something else may be saved meanwhile.</summary>
    public bool IsChangingStatus { get; set; }

    /// <summary>Why something the user did changed nothing: shown until they close it or change something else.</summary>
    public string? Refusal { get; set; }

    /// <summary>
    /// The key of the lists of the tour types and of the numbering. A new one makes them anew: after a refusal the browser would
    /// go on showing what the user chose, because for the page nothing has changed.
    /// </summary>
    public Guid SelectsKey { get; private set; } = Guid.NewGuid();

    /// <summary>Shows at once what the page is going to wait for.</summary>
    public void ShowProgress(string text)
    {
        SaveStatus = text;
        Render();
    }

    public void ShowSaved(bool success, string? error) => SaveStatus = Saved(success, error);

    /// <summary>
    /// What to say after a save. When the tour, block or question is gone, that is shown like a refusal; its form stays open, so
    /// that the text isn't lost.
    /// </summary>
    private string Saved(bool success, string? error)
    {
        if (error != null)
            Refusal = $"{error} Нічого не збережено: скопіюйте потрібний текст і оновіть сторінку.";
        return success ? "Збережено" : "Помилка збереження";
    }

    #endregion

    #region The open question

    /// <summary>The question open in the dialog, with its tour, as the package has them now; null = the dialog is closed.</summary>
    public (Tour Tour, Question Question)? OpenedQuestion => _openQuestionId is { } id ? FindQuestion(id) : null;

    public void OpenQuestion(int id) => _openQuestionId = id;

    public void CloseQuestion() => _openQuestionId = null;

    /// <summary>A question of the package with its tour; null when it isn't there.</summary>
    public (Tour Tour, Question Question)? FindQuestion(int id)
    {
        foreach (var tour in Package.Tours)
        {
            if (tour.Questions.FirstOrDefault(q => q.Id == id) is { } question)
                return (tour, question);
        }
        return null;
    }

    #endregion

    #region Structure

    /// <summary>
    /// Runs a change of the structure and reads the package again, after a refusal too: the page may be older than the database.
    /// Close a dialog before: its tour, block or question is replaced.
    /// </summary>
    /// <param name="change">Gets the id of the package.</param>
    /// <param name="once">
    /// For what can happen only once, like deleting this tour: while it runs, a second click on the same button does nothing.
    /// </param>
    public async Task<StructureResult> ChangeStructure(
        string progress, string? done, Func<int, Task<StructureResult>> change, object? once = null)
    {
        if (once != null && !_underWay.Add(once))
            return new StructureResult(null, []);

        try
        {
            Refusal = null;
            ShowProgress(progress);

            var result = await change(Package.Id);
            try
            {
                await ReadAgain();
                // Another action may have been refused meanwhile: its message stays
                Refusal = result.Refusal ?? Refusal;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Reading package {PackageId} again in the editor failed", Package.Id);
                Refusal = $"{result.Refusal} Не вдалося прочитати пакет знову. Оновіть сторінку.".TrimStart();
            }

            if (!result.Success)
                SelectsKey = Guid.NewGuid();
            SaveStatus = result.Success ? done : null;
            return result;
        }
        finally
        {
            if (once != null)
                _underWay.Remove(once);
        }
    }

    /// <summary>Whether a change that can happen only once is running now.</summary>
    public bool IsUnderWay(object once) => _underWay.Contains(once);

    /// <summary>Adds a question and opens it, unless the package couldn't be read again: then the page doesn't have it.</summary>
    /// <param name="add">Gets the id of the package.</param>
    public async Task AddQuestion(Func<int, Task<StructureResult>> add)
    {
        var result = await ChangeStructure("Додавання запитання...", "Запитання додано", add);
        if (result.Created is [var id] && FindQuestion(id) != null)
            OpenQuestion(id);
    }

    /// <summary>
    /// Reads the package and its results again. What was edited in the package card and isn't saved yet stays on the page. Both
    /// are replaced at once, after the last wait, so the page never has the new ones without being rendered with them.
    /// </summary>
    private async Task ReadAgain()
    {
        await _formsLock.WaitAsync();
        try
        {
            var read = await _reads.Package();
            var sources = await _reads.Sources();

            if (read is { } package)
            {
                _savedCard = PackageCard.MoveEdits(Package, _savedCard, package);
                _loadedForms.Load(package);
                Package = package;
                if (OpenedQuestion == null)
                    CloseQuestion();
            }
            Sources = sources;
        }
        finally
        {
            _formsLock.Release();
        }
    }

    #endregion

    #region Forms

    // Each saves what was edited in its form since it was loaded or last saved. After a failure the edits stay unsaved ones, so
    // the next field that loses focus saves them too. The texts are shown as they are saved: trimmed.

    public async Task SaveCard()
    {
        await _formsLock.WaitAsync();
        try
        {
            var card = PackageCard.Of(Package);
            Package.Title = card.Title;
            Package.Description = card.Description;
            Package.Preamble = card.Preamble;
            if (card == _savedCard) return;

            IsSaving = true;
            ShowProgress("Збереження...");

            var result = await _saves.SavePackageCard(Package.Id, _savedCard, card);
            if (result.Success)
                _savedCard = card;
            ShowSaved(result.Success, result.ErrorMessage);
        }
        finally
        {
            IsSaving = false;
            _formsLock.Release();
        }
    }

    public async Task SaveTour(Tour tour)
    {
        await _formsLock.WaitAsync();
        try
        {
            ShowProgress(IsShvager ? "Збереження теми..." : "Збереження туру...");

            var loaded = _loadedForms.Of(tour);
            var form = TourForm.Of(tour);
            form.CopyEdits(loaded, tour);
            var editors = tour.Editors.ToList();

            var result = await _saves.SaveTour(Package.Id, tour.Id, loaded, form);
            if (result.Success)
            {
                _loadedForms.Set(tour, form);
                ShowAuthors(tour.Questions, result.FilledQuestionIds, editors);
            }
            ShowSaved(result.Success, result.ErrorMessage);
        }
        finally
        {
            _formsLock.Release();
        }
    }

    public async Task SaveBlock(Block block)
    {
        await _formsLock.WaitAsync();
        try
        {
            ShowProgress("Збереження блоку...");

            var loaded = _loadedForms.Of(block);
            var form = BlockForm.Of(block);
            form.CopyEdits(loaded, block);

            var result = await _saves.SaveBlock(Package.Id, block.Id, loaded, form);
            if (result.Success)
                _loadedForms.Set(block, form);
            ShowSaved(result.Success, result.ErrorMessage);
        }
        finally
        {
            _formsLock.Release();
        }
    }

    /// <returns>Whether nothing is left to save, and what the dialog says about it.</returns>
    public async Task<(bool Success, string Status)> SaveQuestion(Question question)
    {
        await _formsLock.WaitAsync();
        try
        {
            var loaded = _loadedForms.Of(question);
            var form = QuestionForm.Of(question);
            form.CopyEdits(loaded, question);

            var result = await _saves.SaveQuestion(Package.Id, question.Id, loaded, form);
            if (result.NumberRefused)
            {
                form = form with { Number = loaded.Number };
                question.Number = loaded.Number;
            }

            if (result.Success)
                _loadedForms.Set(question, form);

            return (result.Success, result.NumberRefused
                ? "Збережено, крім номера: нумерація пакета вже автоматична. Оновіть сторінку."
                : Saved(result.Success, result.ErrorMessage));
        }
        finally
        {
            _formsLock.Release();
        }
    }

    /// <summary>Shows the editors as the authors of the questions that got them, also in the open question.</summary>
    public void ShowAuthors(IEnumerable<Question> questions, IReadOnlyList<int> filledIds, List<Author> authors)
    {
        foreach (var question in questions.Where(q => q.Authors.Count == 0 && filledIds.Contains(q.Id)))
        {
            question.Authors.AddRange(authors);
            _loadedForms.SetAuthors(question);
        }
    }

    #endregion

    #region Results

    /// <summary>
    /// Reads the results sources again, after they were changed or loaded. A load fills empty play dates from the tournament: shows
    /// them, unless the user has edited the dates.
    /// </summary>
    public async Task RefreshSources()
    {
        Sources = await _reads.Sources();

        await _formsLock.WaitAsync();
        try
        {
            if (!PlayDatesAreEmpty()) return;

            var (from, to) = await _reads.PlayDates();
            // Asked again: the user may have entered a date while the database was read
            if (from == null || !PlayDatesAreEmpty()) return;

            (Package.PlayedFrom, Package.PlayedTo) = (from, to);
            _savedCard = _savedCard with { PlayedFrom = from, PlayedTo = to };
        }
        finally
        {
            _formsLock.Release();
        }
    }

    /// <summary>Both play dates are empty, and were when the card was loaded or last saved.</summary>
    private bool PlayDatesAreEmpty() =>
        Package is { PlayedFrom: null, PlayedTo: null } && _savedCard is { PlayedFrom: null, PlayedTo: null };

    #endregion
}
