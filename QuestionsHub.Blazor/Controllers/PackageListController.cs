using Microsoft.AspNetCore.Mvc;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;

namespace QuestionsHub.Blazor.Controllers;

/// <summary>
/// The editors for the home page's filter, as JSON (the list itself: <see cref="PackageListFragmentController"/>).
/// </summary>
[ApiController]
[Route("api/packages")]
public class PackageListController : ControllerBase
{
    private readonly PackageListService _packageListService;

    public PackageListController(PackageListService packageListService)
    {
        _packageListService = packageListService;
    }

    /// <summary>
    /// Gets editors for the filter dropdown: of the published packages open to the visitor.
    /// </summary>
    /// <param name="search">Optional search term to filter by name.</param>
    /// <param name="type">Optional game-type filter.</param>
    [HttpGet("editors")]
    public async Task<ActionResult<List<EditorFilterDto>>> GetEditors(
        [FromQuery] string? search = null,
        [FromQuery] PackageType? type = null)
    {
        var editors = await _packageListService.GetEditorsForFilter(User.ToAccessContext(), search, NormalizeType(type));
        return Ok(editors);
    }

    /// <summary>
    /// Coerces undefined enum values (e.g. ?type=7) to null. Undefined values would otherwise
    /// create unbounded per-value cache entries that no invalidation path covers.
    /// </summary>
    private static PackageType? NormalizeType(PackageType? type)
        => type.HasValue && Enum.IsDefined(type.Value) ? type : null;
}
