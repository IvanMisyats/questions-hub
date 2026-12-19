using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.Api;
using QuestionsHub.Blazor.Infrastructure.RateLimiting;

namespace QuestionsHub.Blazor.Controllers.Api.Manage;

/// <summary>
/// Agent media upload: <c>PUT /api/v1/manage/packages/{packageId}/questions/{questionId}/media/{target}</c> with a
/// multipart <c>file</c> sets the question's Роздатка (<c>handout</c>) or Ілюстрація до коментаря (<c>comment</c>)
/// through a one-operation changeset (see docs/API.md, "Media upload").
/// </summary>
[ApiController]
[Route("api/v1/manage/packages/{packageId:int}/questions/{questionId:int}/media/{target}")]
[Authorize(Policy = AgentPolicies.Read)]
[EnableRateLimiting(RateLimitPolicies.IpManage)]
[ClientRateLimit(RateLimitBudgets.AgentRead)]
public sealed class ManageMediaController(AgentMediaService media) : ControllerBase
{
    /// <summary>The largest file (video, 50 MB) plus the form around it, like the import upload.</summary>
    public const long MaxBodyBytes = ManageImportsController.MaxBodyBytes;

    /// <summary>Limit of one text part (<c>expectedVersion</c>, <c>summary</c>), in characters.</summary>
    public const int MaxFieldLength = 4 * 1024;

    // RFC 2046 limit, as FormOptions.MultipartBoundaryLengthLimit.
    private const int MaxBoundaryLength = 70;

    private const string FormShapeError =
        "Provide exactly one file part named 'file', and optionally one 'expectedVersion' and one 'summary' field.";

    // The scope, rights and write-budget checks run in the service before the callback reads the body.
    [HttpPut]
    [RequestSizeLimit(MaxBodyBytes)]
    // No action parameters, not even the route ids or a CancellationToken: binding any of them would create MVC's
    // form value providers, which read the whole multipart body before the service's checks.
    public async Task<IActionResult> Upload()
    {
        var packageId = RouteInt("packageId");
        var questionId = RouteInt("questionId");
        var target = (string)RouteData.Values["target"]!;

        try
        {
            return Ok(await media.Upload(User, packageId, questionId, target, ReadUpload, HttpContext.RequestAborted));
        }
        catch (AgentMediaException ex)
        {
            if (ex.RetryAfterSeconds is { } seconds)
                Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            return ex.OperationIndex is { } operationIndex
                ? StatusCode(ex.StatusCode, new { error = ex.Message, operationIndex })
                : StatusCode(ex.StatusCode, new { error = ex.Message });
        }
    }

    // The :int route constraints guarantee the values parse with the styles they use (surrounding whitespace allowed).
    private int RouteInt(string name) =>
        int.Parse((string)RouteData.Values[name]!, NumberStyles.Integer, CultureInfo.InvariantCulture);

    private async Task<AgentMediaUpload> ReadUpload(CancellationToken ct)
    {
        if (Request.ContentLength > MaxBodyBytes)
            throw new BadHttpRequestException("Request body is too large.", StatusCodes.Status413PayloadTooLarge);
        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var contentType)
            || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new AgentMediaException(400, "Expected multipart/form-data.");

        var boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > MaxBoundaryLength)
            throw new AgentMediaException(400, "Malformed multipart form.");

        // Parsed section by section instead of with ReadFormAsync, which buffers a text part of any size
        // (FormOptions.ValueLengthLimit covers url-encoded forms only). The body is buffered as ReadFormAsync does
        // it (memory, then a temp file disposed with the response), so the file part can be read twice.
        Request.EnableBuffering(FormOptions.DefaultMemoryBufferThreshold, MaxBodyBytes);
        var reader = new MultipartReader(boundary, Request.Body) { BodyLengthLimit = MaxBodyBytes };
        FormFile? file = null;
        string? expectedVersion = null, summary = null;
        try
        {
            for (var section = await reader.ReadNextSectionAsync(ct); section != null; section = await reader.ReadNextSectionAsync(ct))
            {
                var disposition = section.GetContentDispositionHeader();
                if (disposition != null && disposition.IsFileDisposition())
                {
                    var part = new FileMultipartSection(section, disposition);
                    if (part.Name != "file" || file != null)
                        throw new AgentMediaException(400, FormShapeError);
                    await section.Body.DrainAsync(ct);
                    file = new FormFile(Request.Body, section.BaseStreamOffset!.Value, section.Body.Length, part.Name, part.FileName);
                }
                else if (disposition != null && disposition.IsFormDisposition())
                {
                    var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
                    if (string.Equals(name, "expectedVersion", StringComparison.OrdinalIgnoreCase) && expectedVersion == null)
                        expectedVersion = await ReadField(section, ct);
                    else if (string.Equals(name, "summary", StringComparison.OrdinalIgnoreCase) && summary == null)
                        summary = await ReadField(section, ct);
                    else
                        throw new AgentMediaException(400, FormShapeError);
                }
                else
                {
                    throw new AgentMediaException(400, FormShapeError);
                }
            }
        }
        catch (Exception ex) when (ApiErrorResponses.IsPayloadTooLarge(ex))
        {
            throw; // The JSON error middleware handles wrapped transport and multipart size failures.
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or BadHttpRequestException)
        {
            throw new AgentMediaException(400, "Malformed multipart form.");
        }

        if (file == null)
            throw new AgentMediaException(400, FormShapeError);
        return new AgentMediaUpload(file.FileName, file.Length, file.OpenReadStream, expectedVersion, summary);
    }

    /// <summary>A text part, read only up to the limit: a longer one is refused without buffering the rest.</summary>
    private static async Task<string> ReadField(MultipartSection section, CancellationToken ct)
    {
        using var text = new StreamReader(section.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var buffer = new char[MaxFieldLength + 1];
        var length = await text.ReadBlockAsync(buffer.AsMemory(), ct);
        if (length > MaxFieldLength)
            throw new AgentMediaException(400, $"The 'expectedVersion' and 'summary' fields are limited to {MaxFieldLength} characters.");
        return new string(buffer, 0, length);
    }
}
