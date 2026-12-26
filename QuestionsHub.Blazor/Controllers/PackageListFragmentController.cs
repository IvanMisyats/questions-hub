using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using QuestionsHub.Blazor.Components;
using QuestionsHub.Blazor.Infrastructure;

namespace QuestionsHub.Blazor.Controllers;

/// <summary>
/// The package list of the home page as an HTML fragment for <c>home-filters.js</c>.
/// Not an <c>[ApiController]</c>: <c>MapControllers().WithStaticAssets()</c> passes those over, and without it
/// <c>@Assets["icons.svg"]</c> in the component is not the fingerprinted address that the page uses.
/// </summary>
public class PackageListFragmentController : ControllerBase
{
    /// <summary>
    /// The same component as on the page, for the same query string (see <see cref="PackageListQuery"/>)
    /// and with the rights of the signed-in user.
    /// </summary>
    [HttpGet("/api/packages/list")]
    public IResult GetList() =>
        new RazorComponentResult<PackageList>(new { Filter = PackageListQuery.Parse(Request.Query) })
        {
            PreventStreamingRendering = true
        };
}
