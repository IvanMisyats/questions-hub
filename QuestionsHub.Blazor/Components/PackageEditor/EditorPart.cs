using Microsoft.AspNetCore.Components;
using QuestionsHub.Blazor.Infrastructure;

namespace QuestionsHub.Blazor.Components.PackageEditor;

/// <summary>
/// A part of the package editor's page. An event in it is handled as an event of the page, so each one renders the page with
/// everything on it: what is typed or done in one part shows in all the others. So no part asks to be rendered itself; in the
/// middle of an action <see cref="EditorSession.Render"/> does it.
/// </summary>
public abstract class EditorPart : ComponentBase, IHandleEvent
{
    [CascadingParameter]
    public required IHandleEvent Page { get; set; }

    /// <summary>
    /// What the page shows. Because it can change inside, Blazor renders the part whenever it renders the page.
    /// </summary>
    [Parameter, EditorRequired]
    public required EditorSession Session { get; set; }

    Task IHandleEvent.HandleEventAsync(EventCallbackWorkItem item, object? arg) => Page.HandleEventAsync(item, arg);
}
