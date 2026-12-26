namespace QuestionsHub.Blazor.Infrastructure.AgentApi.Mcp;

/// <summary>
/// What the MCP server tells agents about itself: the instructions sent when a client connects, and the
/// full reference — the "Agent API" section of docs/API.md, embedded at build time (between the
/// <c>agent-reference:start</c> / <c>agent-reference:end</c> markers), so docs and server never drift.
/// </summary>
public static class AgentApiReference
{
    public const string ResourceUri = "questions-hub://docs/agent-api";

    public const int MaxInstructionsLength = 4096;

    private const string ResourceName = "QuestionsHub.Docs.API.md";
    private const string StartMarker = "<!-- agent-reference:start";
    private const string EndMarker = "<!-- agent-reference:end -->";

    private static readonly Lazy<string> Reference = new(Load);

    /// <summary>The "Agent API" documentation section (markdown).</summary>
    public static string Text => Reference.Value;

    /// <summary>
    /// Sent to every client on connect (MCP <c>instructions</c>); points to the reference. At most <see cref="MaxInstructionsLength"/>
    /// characters: Claude Code cuts the rest off without a word, so the pointer comes first.
    /// </summary>
    public const string Instructions = """
        questions-hub edits packages of Ukrainian quiz questions on questions.com.ua on behalf of the token's user. Every operation, field, rule, limit and error: call get_api_reference (also the resource questions-hub://docs/agent-api).
        Game types: «Що? Де? Коли?» (ЩДК, gameType "www") — tours of numbered questions; «Своя гра» (gameType "shvager") — every tour is a theme (title = theme name) and a question's number is its value by position (normally 10, 20, 30, 40, 50). 'stage' on a theme starts a stage («Етап 1», «Фінал»), which lasts until the next theme that has one.
        Structure: package → tours → optional blocks → questions. People name questions by tour and displayed number ("тур 2, питання 17"; both are needed, the ЩДК warmup restarts at 1): look the ids up with get_package, never guess them.
        Question fields (editor label → field): Текст text, Відповідь answer, Залік acceptedAnswers, Незалік rejectedAnswers, Коментар comment, Джерело source, Автори authors, Роздатка handoutText (its file: handoutUrl), Вказівка ведучому hostInstructions, Форма answerForm, Ілюстрація до коментаря commentAttachmentUrl. Keep the Ukrainian wording and the stress marks (о́) exactly as given.

        Workflow:
        1. whoami — the token's scope (read / readWrite) and the packages it may touch.
        2. list_packages, then get_package — note its 'version'.
        3. Preview: apply_changeset with the operations, dryRun true (the default) and expectedVersion = version. Check the diff and warnings; errors name the operation index and what it accepts.
        4. Apply: the same call with dryRun false, the same expectedVersion and a new requestId (a UUID; reuse it only to retry the very same request after a network error).
        5. On a version conflict the package changed meanwhile: get_package again and rebuild.
        A draft stays a draft: publish_package only for a package the user asked to publish, and ask them whether to post to the Telegram channel ('notify' has no default; neither can be undone here).
        Ask the user to close the package's editor tab while you work.

        Authors are {"id": n} (from search_authors, which takes a full name, or the package tree; preferred) or {"firstName": "…", "lastName": "…"} (reused on an exact match, otherwise created). A preview warns when an author or tag will be created: check the spelling first.
        Author, editor and tag lists are replaced as a whole: to add one, send the current entries plus the new one ([] clears the list). 'set' replaces a field's whole value too: to add to Залік or a comment, send the current text plus the addition.
        Adding, deleting or moving questions, tours and blocks is refused when the package has tournament results (hasResults), in the editor too: fix the structure before attaching results. Later it takes deleting all sources first: ask the user.

        Results: attach_results_source for a link the site can load. A ЩДК table in any other form (a web page, Word, Excel): read "Uploading results" in the reference, convert it to the qh-results/1 JSON, show the user how you mapped the columns, send it with upload_results and report the warnings; correct it with replace_uploaded_results.

        Files can't go through these tools: use REST with the same token (curl).
        - A question's image, audio or video: PUT /api/v1/manage/packages/{id}/questions/{questionId}/media/handout (or …/media/comment), multipart 'file'. In a changeset handoutUrl / commentAttachmentUrl take null (remove) or a media URL already used in this package (move, copy).
        - Download a package as .qhub: GET /api/v1/manage/packages/{id}/export.
        - Import (DOCX or .qhub): list_packages with 'search' first (is it on the site already?), then POST /api/v1/manage/imports (multipart 'file' and 'gameType'; not idempotent: after a lost response check list_imports) and poll get_import. The result is the user's draft: compare it with the source, report the warnings, fix it with changesets and media uploads (addBlock for missing blocks), not by re-importing. Only if it is too broken and a corrected file was imported: delete_package for the broken draft (permanent).
        """;

    private static string Load()
    {
        using var stream = typeof(AgentApiReference).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var reader = new StreamReader(stream);
        return Extract(reader.ReadToEnd());
    }

    /// <summary>The text between the markers (the start marker's line excluded).</summary>
    public static string Extract(string markdown)
    {
        var start = markdown.IndexOf(StartMarker, StringComparison.Ordinal);
        var end = markdown.IndexOf(EndMarker, StringComparison.Ordinal);
        if (start < 0 || end < start)
            throw new InvalidOperationException("The agent reference markers are missing in docs/API.md.");

        var afterStartLine = markdown.IndexOf('\n', start) + 1;
        return markdown[afterStartLine..end].Trim();
    }
}
