namespace QuestionsHub.Blazor.Infrastructure.AgentApi;

// Response shapes of the agent read API (/api/v1/manage). Enum values are camelCase strings
// (AgentApiNames); ids, orderIndex and blockId are included so changesets can address everything.

public record ManageAuthorDto(int Id, string FirstName, string LastName);

public record ManageTagDto(int Id, string Name);

public record ManagePackageListItemDto(
    int Id,
    string Title,
    string GameType,
    string Status,
    string AccessLevel,
    int TotalQuestions,
    int ToursCount,
    DateOnly? PlayedFrom,
    DateOnly? PlayedTo,
    DateTime? PublicationDate,
    string? OwnerName,
    bool HasResults);

public record ManagePackageListResponse(
    IReadOnlyList<ManagePackageListItemDto> Packages,
    int TotalCount,
    int Page,
    int PageSize);

/// <param name="Version">Content fingerprint; pass it as <c>expectedVersion</c> when applying a changeset.</param>
/// <param name="HasResults">Tournament results are attached — structural changes are rejected for such packages.</param>
public record ManagePackageDto(
    int Id,
    string Title,
    string GameType,
    string Status,
    string AccessLevel,
    string NumberingMode,
    bool SharedEditors,
    string? Description,
    string? Preamble,
    DateOnly? PlayedFrom,
    DateOnly? PlayedTo,
    DateTime? PublicationDate,
    int TotalQuestions,
    bool HasResults,
    string Version,
    IReadOnlyList<ManageAuthorDto> Editors,
    IReadOnlyList<ManageTagDto> Tags,
    IReadOnlyList<ManageTourDto> Tours);

/// <param name="Stage">Своя гра: the name of the stage that starts at this theme; null for the other themes.</param>
/// <param name="Questions">Questions not in any block; questions in blocks are listed under <c>Blocks</c>.</param>
public record ManageTourDto(
    int Id,
    int OrderIndex,
    string Number,
    string Type,
    string? Title,
    string? Stage,
    string? Preamble,
    string? Comment,
    IReadOnlyList<ManageAuthorDto> Editors,
    IReadOnlyList<ManageBlockDto> Blocks,
    IReadOnlyList<ManageQuestionDto> Questions);

public record ManageBlockDto(
    int Id,
    int OrderIndex,
    string? Name,
    string? Preamble,
    IReadOnlyList<ManageAuthorDto> Editors,
    IReadOnlyList<ManageQuestionDto> Questions);

public record ManageQuestionDto(
    int Id,
    int OrderIndex,
    int? BlockId,
    string Number,
    string? HostInstructions,
    string Text,
    string? HandoutText,
    string? HandoutUrl,
    string Answer,
    string? AcceptedAnswers,
    string? RejectedAnswers,
    string? AnswerForm,
    string? Comment,
    string? CommentAttachmentUrl,
    string? Source,
    IReadOnlyList<ManageAuthorDto> Authors);

/// <summary>The answer to <c>POST /api/v1/manage/packages/{id}/publish</c>.</summary>
/// <param name="AccessLevel">Who can open the package now that it is published.</param>
/// <param name="Changed">False when the package was already published: this call wrote and posted nothing.</param>
/// <param name="Notification">
/// This call's Telegram post: <c>off</c>, <c>sent</c>, <c>notConfigured</c> or <c>failed</c> (the package is published).
/// </param>
/// <param name="Warnings">The publish warnings that <c>ignoreWarnings</c> overrode.</param>
public record ManagePublishResponse(
    int Id,
    string Title,
    string Status,
    string AccessLevel,
    DateTime? PublicationDate,
    bool Changed,
    string Notification,
    IReadOnlyList<string> Warnings);

/// <summary>
/// A tournament-results source of a package (<c>/api/v1/manage/packages/{id}/results</c>). A failed load
/// is reported in <see cref="LoadError"/> (and <see cref="ResultsAvailableAfter"/> for an embargo), not as an
/// HTTP error. Raw platform payloads and technical error details are never exposed.
/// </summary>
/// <param name="Platform">
/// <c>rating</c>, <c>openQuiz</c>, <c>googleSheets</c>, <c>upload</c> (a table sent as JSON) or <c>other</c> (display-only link).
/// </param>
/// <param name="Url">The link as attached; empty for an upload without a public source page.</param>
/// <param name="StatsMapped">Per-question statistics were mapped; false means standings only (see <see cref="Warnings"/>).</param>
/// <param name="PlayDatesFilled">This request filled the package's empty play dates, so its version changed; false in a list.</param>
public record ManageResultsSourceDto(
    int Id,
    string Platform,
    string Url,
    string? DisplayUrl,
    string? Title,
    DateTime? LoadedAt,
    int? TeamsCount,
    bool StatsMapped,
    IReadOnlyList<string> Warnings,
    string? LoadError,
    DateTime? ResultsAvailableAfter,
    int? BattlesCount = null,
    bool PlayDatesFilled = false);

public record ManageResultsSourcesResponse(IReadOnlyList<ManageResultsSourceDto> Sources);
