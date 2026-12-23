using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using QuestionsHub.Blazor.Controllers;
using QuestionsHub.Blazor.Controllers.Api.Manage;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;

namespace QuestionsHub.Blazor.Infrastructure.AgentApi.Mcp;

/// <summary>
/// MCP tools at <c>/mcp</c> (Streamable HTTP, stateless). The endpoint authorizes with the personal
/// access token scheme like the REST agent API; every tool acts as the token's user and calls the same
/// services, so rules, rights and limits are identical. Errors are tool errors with the API's message.
/// The server describes itself (<see cref="AgentApiReference"/>): instructions on connect, the operation
/// list in <c>apply_changeset</c>, and the full contract from docs/API.md through <c>get_api_reference</c>.
/// </summary>
[McpServerToolType]
public sealed class AgentMcpTools(
    IHttpContextAccessor httpContextAccessor,
    AgentPackageReader reader,
    PackageChangesetService changesets,
    AgentResultsService results,
    AgentImportService imports,
    AgentPackageDeleter deleter,
    AgentPackagePublisher publisher)
{
    private ClaimsPrincipal Agent =>
        httpContextAccessor.HttpContext?.User ?? throw new McpException("No request context.");

    private const string ResultsDescription = "Що?Де?Коли? packages take rating.chgk.info tournaments (https://rating.chgk.info/tournament/{id}) or OpenQuiz results/audience links; per-question statistics map positionally, and differing question counts degrade to standings-only with a warning. Своя гра packages take one tab of a public results Google Sheet (https://docs.google.com/spreadsheets/d/{id}/edit#gid={tab} — the gid is required) with question cards in rows and players in columns, grouped by battle, marked 1 / -1: the «Швагер-ліга» template or a similar grid of another tournament. Statistics are per battle (taken / played / wrong answers, teamsCount = players, battlesCount = battles). Themes and questions are paired by their text, so their order and values may differ; questions the package doesn't have get no statistics and are listed in warnings, and a tab with fewer than half of its themes in the package fails with loadError. Attach every tab (league, round) as its own source. Any other link is kept as a plain link. Loading is synchronous. Attaching results sets hasResults and blocks structural changesets. Failed loads remain attached with loadError (and resultsAvailableAfter for an embargo).";

    [McpServerTool(Name = "list_results_sources", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Lists the package's tournament results sources, oldest first. " + ResultsDescription)]
    public Task<ManageResultsSourcesResponse> ListResultsSources(int packageId, CancellationToken ct = default) =>
        ResultsCall(() => results.List(Agent, packageId, ct));

    [McpServerTool(Name = "attach_results_source", Destructive = false, Idempotent = false, UseStructuredContent = true)]
    [Description("Attaches a results URL and immediately loads its results. Requires readWrite scope. " + ResultsDescription)]
    public Task<ManageResultsSourceDto> AttachResultsSource(int packageId, string url, CancellationToken ct = default) =>
        ResultsCall(() => results.Attach(Agent, packageId, url, ct), write: true);

    /// <summary>The service, where a tool argument is named «results».</summary>
    private AgentResultsService Results => results;

    /// <summary>What an agent needs before it reads the reference; a test keeps the field names in step with the parser.</summary>
    internal const string UploadDescription = "For a table in any format the site can't load itself (a web page, Word, Excel): convert it to the canonical JSON «qh-results/1» and pass it as 'results', a JSON object. ЩДК packages only. One upload is one standings table; two leagues are two uploads. "
        + "Required: format \"qh-results/1\"; title (the tournament and the standings, unique among the package's uploads); teams, each with name and points (the total of correct answers). "
        + "Optional per team: town, position (a shared place is the average: 2–4 → 3), tiebreak (orders equal points, higher is better), tourPoints (correct answers per regular tour), answers (one value per entry of 'questions': 1 correct, 0 wrong, null no data). "
        + "Optional at the top: sourceUrl, provenance, played {from, to}, tiebreakLabel, questions [{name, kind: regular | warmup | shootout}] in play order (only together with answers), notes. "
        + "No captains or players. Unknown properties are refused, with the path in the error. A table that disagrees with the package or with itself is stored: check 'warnings'. Limits and rules: get_api_reference, \"Uploading results\".";

    [McpServerTool(Name = "upload_results", Destructive = false, Idempotent = false, UseStructuredContent = true)]
    [Description("Uploads a results table as a new source of the package. Show the user how you mapped the columns first. Requires readWrite scope. " + UploadDescription)]
    public Task<ManageResultsSourceDto> UploadResults(int packageId,
        [Description(ResultsArgumentDescription)] JsonElement results, CancellationToken ct = default) =>
        ResultsCall(() => Results.Upload(Agent, packageId, results, ct), write: true);

    [McpServerTool(Name = "replace_uploaded_results", Destructive = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Replaces the whole content of an uploaded source (platform 'upload'), keeping its id: send the complete JSON, not only the changes. Requires readWrite scope. " + UploadDescription)]
    public Task<ManageResultsSourceDto> ReplaceUploadedResults(int packageId, int sourceId,
        [Description(ResultsArgumentDescription)] JsonElement results, CancellationToken ct = default) =>
        ResultsCall(() => Results.ReplaceUpload(Agent, packageId, sourceId, results, ct), write: true);

    private const string ResultsArgumentDescription = "The qh-results/1 JSON object itself, not a string holding it.";

    /// <summary>
    /// 'results' is bound as raw JSON, so the parser sees it as sent and answers like the REST API. The schema generated
    /// for raw JSON has no type, and a client may then send an object as a string: declare it.
    /// </summary>
    internal static void DeclareResultsAsObject(Tool tool)
    {
        if (tool.Name is not ("upload_results" or "replace_uploaded_results"))
            return;

        var schema = JsonNode.Parse(tool.InputSchema.GetRawText())!;
        schema["properties"]!["results"]!["type"] = "object";
        tool.InputSchema = JsonSerializer.SerializeToElement(schema);
    }

    [McpServerTool(Name = "reload_results_source", Destructive = true, Idempotent = false, UseStructuredContent = true)]
    [Description("Refetches and replaces a source's results synchronously (an uploaded table: maps the stored JSON onto the package again, e.g. after its tours changed); Other links cannot be loaded. Requires readWrite scope. " + ResultsDescription)]
    public Task<ManageResultsSourceDto> ReloadResultsSource(int packageId, int sourceId, CancellationToken ct = default) =>
        ResultsCall(() => results.Reload(Agent, packageId, sourceId, ct), write: true);

    [McpServerTool(Name = "delete_results_source", Destructive = true, Idempotent = true)]
    [Description("Deletes a results source and recomputes package statistics. An uploaded table can't be fetched again: keep its JSON. Requires readWrite scope. Removing all sources unblocks structural changesets.")]
    public Task<string> DeleteResultsSource(int packageId, int sourceId, CancellationToken ct = default) =>
        ResultsCall(async () =>
        {
            await results.Delete(Agent, packageId, sourceId, ct);
            return "Results source deleted.";
        }, write: true);

    private async Task<T> ResultsCall<T>(Func<Task<T>> action, bool write = false)
    {
        if (write && Agent.FindFirst(AgentClaims.Scope)?.Value != nameof(TokenScope.ReadWrite))
            throw new McpException("The token's scope does not allow changes (read-only token).");
        try
        {
            return await action();
        }
        catch (AgentResultsException ex)
        {
            if (ex.StatusCode == StatusCodes.Status429TooManyRequests && httpContextAccessor.HttpContext?.Response is { HasStarted: false } response)
                response.Headers.RetryAfter = "60";
            throw new McpException(ex.Message);
        }
    }

    private const string ImportsDescription = "Imports are uploaded with REST, not through MCP: POST /api/v1/manage/imports with multipart 'file' (.docx or .qhub, ≤ 50 MiB) and 'gameType' (www or shvager), the same Bearer token — see get_api_reference. Needs a token without a package list. The upload is not idempotent: after a lost response, check list_imports before uploading again.";

    [McpServerTool(Name = "list_imports", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("The user's latest 20 import jobs, newest first: status (queued, running, retrying, succeeded, failed), warnings and packageId. " + ImportsDescription)]
    public Task<ManageImportsResponse> ListImports(CancellationToken ct = default) =>
        ImportCall(() => imports.List(Agent, ct));

    [McpServerTool(Name = "get_import", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("One import job: status (queued, running, retrying, succeeded, failed), currentStep, progress, nextRetryAt, errorMessage, the parser's warnings (Ukrainian) and, once succeeded, packageId — a Draft owned by the user: compare get_package with the source and fix it with changesets. Poll every few seconds until succeeded or failed. " + ImportsDescription)]
    public Task<ManageImportJobDto> GetImport(
        [Description("The jobId from the upload response or list_imports.")] string jobId,
        CancellationToken ct = default) =>
        Guid.TryParse(jobId, out var id)
            ? ImportCall(() => imports.Get(Agent, id, ct))
            : throw new McpException("'jobId' must be a UUID.");

    private static async Task<T> ImportCall<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (AgentImportException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    /// <summary>Every operation with its properties; a test keeps it in step with the parser's operation list.</summary>
    internal const string ApplyChangesetDescription = """
        Applies (or, with dryRun true — the default — previews) an ordered list of operations to a package, atomically: all or nothing.
        Each operation is an object with "op" and its properties ('?' = optional). 'set' is an object of fields, each replacing the field's whole value: an absent field stays unchanged, null clears an optional one.
        'authors' / 'editors' are arrays of {"id": n} or {"firstName": "…", "lastName": "…"}; they and 'tags' REPLACE the whole list (send the existing entries too when adding one; [] clears). Positions are 0-based within the tour (or block); omitted = append.
        - updatePackage: set {title, description, preamble, playedFrom, playedTo (yyyy-MM-dd)}
        - setPackageEditors: authors | setSharedEditors: value (bool) | setNumberingMode: mode (global, perTour, manual) | setTags: tags (names)
        - updateTour: tourId, set {title (Своя гра theme name), stage (Своя гра: name of the stage that starts at this theme, e.g. «Етап 2»; null = none starts here), preamble, comment} | setTourEditors: tourId, authors | setTourType: tourId, type (regular, warmup, shootout)
        - updateBlock: blockId, set {name, preamble} | setBlockEditors: blockId, authors
        - updateQuestion: questionId, set {text, answer, acceptedAnswers, rejectedAnswers, comment, source, handoutText, hostInstructions, answerForm, number (manual numbering only), handoutUrl, commentAttachmentUrl}
          Media (handoutUrl, commentAttachmentUrl): null removes the file; otherwise the URL of a media file already used in this package (to move, copy or swap it). A new file is uploaded over REST (PUT …/questions/{questionId}/media/handout|comment).
        - setQuestionAuthors: questionId, authors
        - addQuestion: tourId, blockId? (required in a tour with blocks), position?, set? (updateQuestion's fields), authors? | deleteQuestion: questionId | moveQuestion: questionId, tourId, blockId?, position?
        - addTour: position?, type?, set?, editors?, questions? (array of {set?, authors?}) | deleteTour: tourId | moveTour: tourId, position
        - addBlock: tourId, position? (among the tour's blocks), set? {name, preamble}, editors?, questionIds? (a tour's first block takes all its questions: omit it; otherwise the existing questions of this tour the block takes) | deleteBlock: blockId (only an empty block, or the tour's only block: its questions return to the tour) | moveBlock: blockId, position
        Example: [{ "op": "updateQuestion", "questionId": 501, "set": { "answer": "Київ", "acceptedAnswers": "Києв", "comment": null } }]
        Workflow: get_package → preview with expectedVersion = its version → check the diff → apply with dryRun false, the same expectedVersion and a new requestId (a UUID; reuse it only to retry the very same request).
        Needs a readWrite token; every applied changeset is recorded in the package history. Rules, limits, the response and errors: get_api_reference.
        """;

    [McpServerTool(Name = "get_api_reference", ReadOnly = true, Idempotent = true)]
    [Description("The complete Agent API reference (markdown): package model and field glossary, every changeset operation with its fields and rules, limits, the response format and errors. Read it before building a non-trivial changeset.")]
    public static string GetApiReference() => AgentApiReference.Text;

    [McpServerTool(Name = "get_qhub_format", ReadOnly = true, Idempotent = true)]
    [Description("The .qhub package format (markdown) with the JSON Schema of package.json. Read it before converting a document into a .qhub to import — e.g. when the site's DOCX parser cannot read a layout.")]
    public static string GetQhubFormat() => QhubFormatReference.Text;

    [McpServerTool(Name = "whoami", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Who the token acts as (user, roles) and what it may do (scope 'read' or 'readWrite', expiry, package list or null = all editable packages).")]
    public AgentMeResponse WhoAmI() => ManageMeController.Describe(Agent);

    [McpServerTool(Name = "list_packages", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Packages the token can edit (drafts included), newest first. Page size up to 50. 'search' finds packages by part of the title — e.g. whether a package is already on the site before importing it.")]
    public async Task<ManagePackageListResponse> ListPackages(
        [Description("Optional filter: draft, published or archived.")] string? status = null,
        [Description("Optional: part of the title, case-insensitive.")] string? search = null,
        [Description("1-based page.")] int page = 1,
        [Description("Packages per page (1–50).")] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (!AgentPackageReader.TryParseStatus(status, out var statusFilter))
            throw new McpException(AgentPackageReader.InvalidStatusError);

        return await reader.ListPackages(Agent, statusFilter, search, page, pageSize, ct);
    }

    [McpServerTool(Name = "get_package", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("The full editable tree of a package: tours (themes), blocks and questions with ids, orderIndex and all fields, plus 'version' to pass as expectedVersion when applying a changeset, and 'hasResults' (structural changes are refused when true).")]
    public async Task<ManagePackageDto> GetPackage(int packageId, CancellationToken ct = default)
    {
        try
        {
            return await reader.GetPackage(Agent, packageId, ct) ?? throw new McpException("Package not found.");
        }
        catch (AgentApiBusyException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "search_authors", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Authors matching the text (up to 20), to reference them by id in a changeset: every word must start the first or the last name, so a full name ('Олена Коваленко') or a prefix ('Ковал') works.")]
    public async Task<List<ManageAuthorDto>> SearchAuthors(string search, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(search) ? throw new McpException("'search' is required.") : await reader.SearchAuthors(search, ct);

    [McpServerTool(Name = "search_tags", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Tags matching the text (up to 20).")]
    public async Task<List<ManageTagDto>> SearchTags(string search, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(search) ? throw new McpException("'search' is required.") : await reader.SearchTags(search, ct);

    // Idempotent: a preview changes nothing, and an apply retried with the same requestId replays.
    [McpServerTool(Name = "apply_changeset", Destructive = true, Idempotent = true, UseStructuredContent = true)]
    [Description(ApplyChangesetDescription)]
    public async Task<ChangesetResponse> ApplyChangeset(
        RequestContext<CallToolRequestParams> request,
        [Description("Package id (from list_packages).")] int packageId,
        [Description("The operations, applied in order: each an object with \"op\" and the properties listed in this tool's description.")] McpChangesetOperation?[] operations,
        [Description("true = preview only (default); false = apply.")] bool dryRun = true,
        [Description("UUID, required when applying; reuse it to retry the same request safely.")] string? requestId = null,
        [Description("The package 'version' the changeset was built against; the call fails if the package changed since.")] string? expectedVersion = null,
        [Description("Short description shown in the package history.")] string? summary = null,
        CancellationToken ct = default)
    {
        var agent = Agent;
        if (agent.FindFirst(AgentClaims.Scope)?.Value != nameof(TokenScope.ReadWrite))
            throw new McpException("The token's scope does not allow changes (read-only token).");

        Guid? id = null;
        if (requestId != null)
        {
            if (!Guid.TryParse(requestId, out var parsed))
                throw new McpException("'requestId' must be a UUID.");
            id = parsed;
        }

        // 'operations' is typed only for the input schema. The parser gets the JSON exactly as sent —
        // duplicate keys and property-name casing intact — so validation and replay match the REST API.
        var operationsJson = default(JsonElement);
        if (request.Params?.Arguments is not { } arguments || !arguments.TryGetValue("operations", out operationsJson))
            throw new McpException("'operations' is required.");
        var result = await changesets.Execute(agent, packageId, new ChangesetRequest(id, expectedVersion, summary, dryRun, operationsJson), ct);
        return result.Status switch
        {
            ChangesetStatus.Ok => result.Response!,
            ChangesetStatus.Invalid when result.OperationIndex is { } index => throw new McpException($"Operation {index}: {result.Error}"),
            ChangesetStatus.Busy => throw new McpException($"{result.Error} (retry in a few seconds)"),
            ChangesetStatus.RateLimited => throw new McpException($"{result.Error} (retry in a minute)"),
            _ => throw new McpException(result.Error ?? "The changeset failed.")
        };
    }

    internal const string PublishDescription = "Publishes a DRAFT package: visitors see it on the site at once, as far as its accessLevel allows, and with notify true the site's Telegram channel gets a post. Neither can be taken back through the API. "
        + "Call it only for a package the user asked to publish — never for everything list_packages returns as draft: an admin's token also sees other people's unfinished drafts. "
        + "First get_package: check the content and accessLevel (a wrong one is changed by the owner in the editor, before publishing), and pass its version as expectedVersion. "
        + "Ask the user whether to notify the channel, for several packages too; there is no default, and an error without a reason usually means that notify is missing or not a boolean. "
        + "For several packages suggest notify false, because each true is a separate post, and make one call after another in the wanted order: the publication date is the moment of the call, and the last published package comes first on the home page. A package that was published before keeps its old date and place. "
        + "Publish warnings (no questions in the package or in a tour; Своя гра: a theme without a title or without 5 questions, stages) come back as an error and nothing is published: show them to the user, and repeat the call with ignoreWarnings true only if they agree. "
        + "Every answer without an error means that the package is published. changed false: it was already, and this call wrote and posted nothing. "
        + "notification: off (no post was asked for, or nothing changed), sent, notConfigured (the server has no bot, nothing was sent), failed (Telegram refused or didn't answer in time; the post may still have arrived). "
        + "After a lost response, repeating the call is safe, but its answer doesn't tell whether the first call posted. Then, and after 'failed', ask the user to check the channel: another call never posts. "
        + "Archived packages are refused. Requires readWrite scope.";

    [McpServerTool(Name = "publish_package", Destructive = true, Idempotent = true, ReadOnly = false, UseStructuredContent = true)]
    [Description(PublishDescription)]
    public async Task<ManagePublishResponse> PublishPackage(
        [Description("Package id (from list_packages).")] int packageId,
        [Description("true = post to the site's Telegram channel, false = publish silently. The user's decision: ask.")] bool notify,
        [Description("The package 'version' from get_package; the call fails if the package changed since.")] string? expectedVersion = null,
        [Description("true = publish although the package has publish warnings; only after the user has seen them.")] bool ignoreWarnings = false,
        CancellationToken ct = default)
    {
        try
        {
            return await publisher.Publish(Agent, packageId, new PublishPackageRequest(notify, expectedVersion, ignoreWarnings), ct);
        }
        catch (AgentPackagePublishException ex)
        {
            throw new McpException(ex.StatusCode switch
            {
                StatusCodes.Status422UnprocessableEntity => $"{ex.Message}\nWarnings:\n- {string.Join("\n- ", ex.Warnings ?? [])}",
                StatusCodes.Status429TooManyRequests => $"{ex.Message} (retry in a minute)",
                StatusCodes.Status503ServiceUnavailable => $"{ex.Message} (retry in a few seconds)",
                _ => ex.Message
            });
        }
    }

    [McpServerTool(Name = "delete_package", Destructive = true, Idempotent = false, ReadOnly = false)]
    [Description("Deletes a DRAFT package permanently, with its media files, import job and change history — it cannot be undone. Published and archived packages are refused (their owner deletes them in the editor). Typical use: a broken import replaced by a corrected re-import — delete only the draft you are sure is the broken one. Pass expectedVersion from get_package: the call fails if the package changed since. Requires readWrite scope.")]
    public async Task<string> DeletePackage(
        [Description("Package id (from list_packages).")] int packageId,
        [Description("The package 'version' from get_package; the call fails if the package changed since.")] string? expectedVersion = null,
        CancellationToken ct = default)
    {
        var agent = Agent;
        if (agent.FindFirst(AgentClaims.Scope)?.Value != nameof(TokenScope.ReadWrite))
            throw new McpException("The token's scope does not allow changes (read-only token).");

        try
        {
            var deleted = await deleter.DeleteDraft(agent, packageId, expectedVersion, ct);
            return $"Draft {deleted.PackageId} «{deleted.Title}» deleted ({deleted.DeletedMediaFiles} media files removed).";
        }
        catch (AgentPackageDeleteException ex)
        {
            throw new McpException(ex.StatusCode switch
            {
                StatusCodes.Status429TooManyRequests => $"{ex.Message} (retry in a minute)",
                StatusCodes.Status503ServiceUnavailable => $"{ex.Message} (retry in a few seconds)",
                _ => ex.Message
            });
        }
    }

    [McpServerTool(Name = "list_changesets", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("Changesets applied to a package, newest first (who, which token, summary, operation count, versions).")]
    public async Task<ChangesetHistoryPage> ListChangesets(int packageId, int page = 1, int pageSize = 20, CancellationToken ct = default)
    {
        if (!await changesets.CanEdit(Agent, packageId, ct))
            throw new McpException("Package not found.");

        return await changesets.GetHistory(packageId, page, pageSize, ct);
    }

    [McpServerTool(Name = "get_changeset", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("One applied changeset: its operations, the full diff and warnings.")]
    public async Task<ChangesetDetailDto> GetChangeset(int packageId, int changesetId, CancellationToken ct = default)
    {
        if (!await changesets.CanEdit(Agent, packageId, ct))
            throw new McpException("Package not found.");

        return await changesets.GetChangeset(packageId, changesetId, ct) ?? throw new McpException("Changeset not found.");
    }
}

/// <summary>
/// One changeset operation as the MCP input schema describes it: "op" plus that operation's own
/// properties, so clients see an array of objects instead of untyped JSON. Only the schema uses it:
/// apply_changeset hands the operations to the parser as raw JSON.
/// </summary>
public sealed class McpChangesetOperation
{
    [Description("The operation, e.g. updateQuestion — every operation and its properties are listed in the apply_changeset description.")]
    public string? Op { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Properties { get; set; }
}
