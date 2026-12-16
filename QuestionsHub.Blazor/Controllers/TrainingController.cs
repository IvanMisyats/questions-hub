using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Favorites;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;
using QuestionsHub.Blazor.Infrastructure.Training;

namespace QuestionsHub.Blazor.Controllers;

/// <summary>
/// The training page's two forms (<c>Components/Pages/TrainingPage.razor</c>): lock an answer, change a verdict. Plain HTML
/// form posts with the page's antiforgery token, answered by a redirect back to the question page, which then renders
/// the locked state. The site cookie only, with a verified e-mail (the Обране policy); agent tokens and API keys are
/// never accepted. Every access rule lives in <see cref="TrainingService"/>: the lock reveals the answer, so it checks
/// the package's visibility itself rather than trusting the page.
/// </summary>
[Route("package/{packageId:int}/training/{questionId:int}")]
[Authorize(Policy = FavoritePolicies.SignedInBrowser)]
[ClientRateLimit(RateLimitBudgets.UserTraining)]
public class TrainingController(TrainingService training) : Controller
{
    /// <param name="part">The answer fields, in order (one, or the parts of a duplet or blitz).</param>
    /// <param name="timer">The preset the question was played with.</param>
    /// <param name="pressed">Своя гра: «Відповідаю» was pressed in time; otherwise the lock is a pass.</param>
    [HttpPost("answer")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Answer(
        int packageId, int questionId,
        [FromForm] string?[]? part, [FromForm] TrainingTimer timer, [FromForm] bool pressed)
    {
        var result = await training.Lock(User.ToAccessContext(), questionId, part ?? [], timer, pressed, packageId);
        return result == LockResult.NotFound ? NotFound() : BackToQuestion(packageId, questionId);
    }

    /// <param name="correct">The user's verdict: «зараховано» (Своя гра: right) or not.</param>
    [HttpPost("verdict")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Verdict(int packageId, int questionId, [FromForm] bool correct)
    {
        var found = await training.SetVerdict(User.ToAccessContext(), questionId, correct, packageId);
        return found ? BackToQuestion(packageId, questionId) : NotFound();
    }

    /// <summary>
    /// A GET on a form's URL: the login page sends the browser here after a session expired mid-question (its return
    /// URL is the post's). Back to the question, where <c>training.js</c> shows the kept answer, ready to hand in.
    /// </summary>
    [HttpGet("answer")]
    [HttpGet("verdict")]
    [AllowAnonymous]
    public IActionResult BackAfterLogin(int packageId, int questionId) =>
        LocalRedirect($"/package/{packageId}/training/{questionId}");

    /// <summary>303: the browser follows with a GET, and a reload of the result page never re-posts the form.</summary>
    private StatusCodeResult BackToQuestion(int packageId, int questionId)
    {
        Response.Headers.Location = $"/package/{packageId}/training/{questionId}#answer";
        return StatusCode(StatusCodes.Status303SeeOther);
    }
}
