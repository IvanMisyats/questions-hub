using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure.Import;

/// <summary>
/// Parses document blocks into structured package data.
/// </summary>
public partial class PackageParser
{
    private readonly ILogger<PackageParser> _logger;

    private enum NumberingMode
    {
        Unknown,
        PerTour,
        Global
    }

    private enum QuestionFormat
    {
        Unknown,
        Named,      // "Запитання N" or "Питання N"
        Numbered    // "N." or "N. text"
    }

    private sealed record AuthorRangeRule(int From, int To, List<string> Authors);

    /// <summary>
    /// Encapsulates mutable parsing state to reduce parameter passing and improve readability.
    /// </summary>
    private sealed class ParserContext
    {
        public ParseResult Result { get; } = new();
        public ParserSection CurrentSection { get; set; } = ParserSection.PackageHeader;
        public TourDto? CurrentTour { get; set; }
        public BlockDto? CurrentBlockDto { get; set; }
        public QuestionDto? CurrentQuestion { get; set; }
        public List<DocBlock> HeaderBlocks { get; } = [];
        public List<(AssetReference Asset, ParserSection Section)> PendingAssets { get; } = [];
        public List<AuthorRangeRule> AuthorRanges { get; } = [];
        public NumberingMode Mode { get; set; } = NumberingMode.Unknown;
        public QuestionFormat Format { get; set; } = QuestionFormat.Unknown;
        public int? ExpectedNextQuestionInTour { get; set; }
        public int? ExpectedNextQuestionGlobal { get; set; }

        /// <summary>
        /// Saved numbering state from before a warmup/shootout tour.
        /// Restored when the next regular tour starts, allowing warmup/shootout
        /// tours to have independent question numbering.
        /// </summary>
        public (NumberingMode Mode, int? ExpectedGlobal)? SavedNumberingState { get; set; }
        public bool QuestionCreatedInCurrentBlock { get; set; }
        public DocBlock? CurrentBlock { get; set; }

        /// <summary>
        /// Indicates we're inside a multiline bracketed handout [Роздатка: ... ] that spans multiple lines.
        /// </summary>
        public bool InsideMultilineHandoutBracket { get; set; }

        /// <summary>
        /// Tracks image occurrences already associated in the current block. Distinct
        /// occurrences may share a file (for example, both handout and comment images).
        /// Reset at the start of each block processing.
        /// </summary>
        public HashSet<AssetReference> AssociatedAssets { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// Tracks the section before transitioning to answer-related sections within a block.
        /// Used for associating assets with the correct section when processing mixed-content blocks.
        /// </summary>
        public ParserSection SectionBeforeAnswerRelated { get; set; } = ParserSection.QuestionText;

        /// <summary>
        /// Whether a blank line, an empty paragraph, a page break or a paragraph with only a picture stands right
        /// before the current line.
        /// </summary>
        public bool IsAfterBlankLine { get; set; }

        /// <summary>
        /// Whether the line before the current one, blank lines aside, is the heading of the current tour.
        /// </summary>
        public bool IsRightUnderTourHeading { get; set; }

        /// <summary>
        /// Whether all tours so far come from headings without a number and no question or answer was found yet. Such a heading can also
        /// be a line of the package header: "Фінальний тур" as the name of the round.
        /// </summary>
        public bool MayStillBePackageHeader { get; set; }

        /// <summary>
        /// Whether another heading came while <see cref="MayStillBePackageHeader"/>: the document has to be read again
        /// with <see cref="KeepsHeadingsWithoutNumberInHeader"/>.
        /// </summary>
        public bool WasHeaderReadAsTour { get; set; }

        /// <summary>
        /// Whether headings without a number that stand before the first tour are lines of the package header.
        /// </summary>
        public bool KeepsHeadingsWithoutNumberInHeader { get; init; }

        /// <summary>
        /// The warning about the missing number in the heading of the current tour, if it got one.
        /// </summary>
        public string? MissingNumberWarning { get; set; }

        /// <summary>
        /// Lines of the current tour that stand after its header but belong to no question.
        /// </summary>
        public List<string> LinesWithoutQuestion { get; } = [];

        /// <summary>
        /// Indicates a handout marker was detected in the current block.
        /// When true and transitioning to answer-related sections, assets are associated with handout.
        /// Reset at the start of each block processing.
        /// </summary>
        public bool HandoutMarkerDetectedInCurrentBlock { get; set; }

        /// <summary>
        /// Tracks the previous question when a new question is detected within the same block.
        /// Used at end-of-block processing to associate assets with the correct question.
        /// Reset at the start of each block processing.
        /// </summary>
        public QuestionDto? PreviousQuestionInBlock { get; set; }

        /// <summary>
        /// Tracks whether any non-blank line has been processed in the current block.
        /// Used to determine if the current question has active content in this block
        /// when deciding whether to set PreviousQuestionInBlock.
        /// </summary>
        public bool HasProcessedContentInBlock { get; set; }

        public bool HasCurrentQuestion => CurrentQuestion != null;
        public bool HasCurrentTour => CurrentTour != null;
        public bool HasCurrentBlock => CurrentBlockDto != null;
    }

    public PackageParser(ILogger<PackageParser> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Parses extracted document blocks into a package structure.
    /// </summary>
    public ParseResult Parse(List<DocBlock> blocks, List<AssetReference> assets)
    {
        _logger.LogInformation("Parsing {BlockCount} blocks", blocks.Count);

        // Whether a heading without a number above the first tour is a tour or a line of the package header depends on what
        // comes first below it, a question (or its answer) or another heading. Only the parser itself can tell what is a
        // question, so it reads the document as if it were a tour and, when that proves wrong, starts again.
        var ctx = ProcessBlocks(blocks, new ParserContext());
        if (ctx.WasHeaderReadAsTour)
            ctx = ProcessBlocks(blocks, new ParserContext { KeepsHeadingsWithoutNumberInHeader = true });

        FinalizeParsingResult(ctx);

        _logger.LogInformation(
            "Parsed {TourCount} tours, {QuestionCount} questions, confidence: {Confidence:P0}",
            ctx.Result.Tours.Count, ctx.Result.TotalQuestions, ctx.Result.Confidence);

        return ctx.Result;
    }

    private ParserContext ProcessBlocks(List<DocBlock> blocks, ParserContext ctx)
    {
        foreach (var block in blocks)
        {
            ProcessBlock(block, ctx);
            if (ctx.WasHeaderReadAsTour)
                break;
        }

        return ctx;
    }

    /// <summary>
    /// Processes a single document block (paragraph).
    /// </summary>
    private void ProcessBlock(DocBlock block, ParserContext ctx)
    {
        var text = NormalizeText(block.Text);
        
        // Handle empty blocks (blank paragraphs in DOCX) - append blank line to content sections
        if (string.IsNullOrWhiteSpace(text) && block.Assets.Count == 0)
        {
            ctx.IsAfterBlankLine = true;
            if (ctx.CurrentQuestion != null)
            {
                if (ctx.CurrentSection == ParserSection.Source)
                {
                    // A blank line after source ends the section, preventing
                    // subsequent numbered lines from being swallowed as source items.
                    ctx.CurrentSection = ParserSection.Comment;
                }
                else if (IsContentSection(ctx.CurrentSection))
                {
                    AppendBlankLineToSection(ctx.CurrentSection, ctx.CurrentQuestion);
                }
                else if (ctx.CurrentSection == ParserSection.Authors)
                {
                    // A blank line after authors ends the author section to prevent
                    // subsequent text (epilogues, preambles) from being parsed as authors.
                    ctx.CurrentSection = ParserSection.Comment;
                }
            }
            return;
        }

        ctx.QuestionCreatedInCurrentBlock = false;
        ctx.CurrentBlock = block;
        ctx.AssociatedAssets.Clear();
        // Preserve handout marker flag when continuing a multiline bracket from the previous block
        ctx.HandoutMarkerDetectedInCurrentBlock = ctx.InsideMultilineHandoutBracket;
        ctx.PreviousQuestionInBlock = null;
        ctx.HasProcessedContentInBlock = false;
        ctx.SectionBeforeAnswerRelated = IsAnswerRelatedSection(ctx.CurrentSection)
            ? ParserSection.QuestionText
            : ctx.CurrentSection;

        // A page break at either end of a paragraph is a line break in its text, which NormalizeText trims
        var untrimmedLines = block.Text.Split('\n');
        if (string.IsNullOrWhiteSpace(untrimmedLines[0]))
            ctx.IsAfterBlankLine = true;

        foreach (var line in SplitIntoLines(text))
        {
            // Handle blank lines - append to content sections to preserve paragraph structure
            if (string.IsNullOrWhiteSpace(line))
            {
                ctx.IsAfterBlankLine = true;
                if (ctx.CurrentQuestion != null)
                {
                    if (IsContentSection(ctx.CurrentSection))
                    {
                        AppendBlankLineToSection(ctx.CurrentSection, ctx.CurrentQuestion);
                    }
                    else if (ctx.CurrentSection == ParserSection.Authors)
                    {
                        // A blank line after authors ends the author section to prevent
                        // subsequent text (epilogues, preambles) from being parsed as authors.
                        ctx.CurrentSection = ParserSection.Comment;
                    }
                }
                continue;
            }

            var sectionBeforeLine = ctx.CurrentSection;
            ProcessLine(line, ctx);
            ctx.HasProcessedContentInBlock = true;
            ctx.IsAfterBlankLine = false;

            if (ctx is { HasCurrentTour: true, HasCurrentQuestion: false }
                && ctx.CurrentSection is not (ParserSection.TourHeader or ParserSection.BlockHeader))
            {
                ctx.LinesWithoutQuestion.Add(line);

                // An answer proves a question, also one whose number the parser doesn't know
                if (ctx.CurrentSection == ParserSection.Answer)
                    ctx.MayStillBePackageHeader = false;
            }

            // When transitioning to an answer-related section AND a handout marker was detected,
            // associate any remaining block assets with the pre-answer section (handout or question text).
            // This ensures assets in blocks with [Роздатковий матеріал: ...] followed by Коментар:
            // are correctly associated with handout, not comment.
            if (ctx.HandoutMarkerDetectedInCurrentBlock &&
                !IsAnswerRelatedSection(sectionBeforeLine) &&
                IsAnswerRelatedSection(ctx.CurrentSection))
            {
                ctx.SectionBeforeAnswerRelated = sectionBeforeLine;
                AssociateBlockAssetsBeforeAnswerSection(block.Assets, ctx);
            }
        }

        if (string.IsNullOrWhiteSpace(untrimmedLines[^1]))
            ctx.IsAfterBlankLine = true;

        // Associate any remaining assets at the end of block processing
        AssociateBlockAssets(block.Assets, ctx);

        // When in Handout section (entered via label, not brackets) and the block contained
        // image assets that were associated as handout — the image IS the handout content.
        // Transition to QuestionText so subsequent blocks become question text, not handout.
        if (ctx.CurrentSection == ParserSection.Handout &&
            !ctx.InsideMultilineHandoutBracket &&
            block.Assets.Count > 0 &&
            ctx.HasCurrentQuestion &&
            ctx.CurrentQuestion!.HandoutAssetFileName != null)
        {
            ctx.CurrentSection = ParserSection.QuestionText;
        }
    }

    /// <summary>
    /// Processes a single line of text within a block.
    /// </summary>
    private void ProcessLine(string line, ParserContext ctx)
    {
        // Handle multiline handout bracket closing first
        if (ctx.InsideMultilineHandoutBracket)
        {
            if (TryProcessMultilineHandoutBracketContent(line, ctx))
                return;
        }

        ctx.IsRightUnderTourHeading = TryProcessTourStart(line, ctx);
        if (ctx.IsRightUnderTourHeading) return;
        if (TryProcessBlockStart(line, ctx)) return;
        if (TryProcessAuthorRange(line, ctx)) return;
        if (TryProcessQuestionStart(line, ctx)) return;
        if (TryCollectHeaderLine(line, ctx)) return;
        if (TryProcessHostInstructions(line, ctx)) return;
        if (TryProcessBracketedHandout(line, ctx)) return;

        ProcessLabelOrContent(line, ctx);
    }
}
