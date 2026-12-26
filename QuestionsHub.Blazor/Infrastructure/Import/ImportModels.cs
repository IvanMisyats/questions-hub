using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure.Import;

/// <summary>
/// Represents a block of content extracted from a DOCX document.
/// </summary>
public record DocBlock
{
    public int Index { get; init; }
    public required string Text { get; init; }
    public string? StyleId { get; init; }
    public bool IsBold { get; init; }
    public bool IsItalic { get; init; }
    public bool IsHeading { get; init; }

    /// <summary>
    /// Font size in half-points (e.g., 24 = 12pt). Null if not explicitly set.
    /// </summary>
    public int? FontSizeHalfPoints { get; init; }

    /// <summary>
    /// Font size in points. Returns null if not explicitly set.
    /// </summary>
    public double? FontSizePoints => FontSizeHalfPoints.HasValue ? FontSizeHalfPoints.Value / 2.0 : null;

    public List<AssetReference> Assets { get; init; } = [];
}

/// <summary>
/// Represents an image or other asset extracted from a document.
/// </summary>
public record AssetReference
{
    /// <summary>File name in the assets folder (e.g., "a1b2c3d4_img_001.png").</summary>
    public required string FileName { get; init; }

    /// <summary>Relative URL for serving the file (e.g., "/media/a1b2c3d4_img_001.png").</summary>
    public required string RelativeUrl { get; init; }

    /// <summary>MIME content type (e.g., "image/png").</summary>
    public required string ContentType { get; init; }

    /// <summary>File size in bytes.</summary>
    public long SizeBytes { get; init; }
}

/// <summary>
/// Result of DOCX extraction.
/// </summary>
public record ExtractionResult(
    List<DocBlock> Blocks,
    List<AssetReference> Assets,
    ImportWarnings Warnings
);

/// <summary>
/// Parsed package structure.
/// </summary>
public class ParseResult
{
    /// <summary>Game type of the parsed package.</summary>
    public PackageType Type { get; set; } = PackageType.Www;

    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Preamble { get; set; }
    public string? SourceUrl { get; set; }
    public List<string> Editors { get; set; } = [];
    public List<TourDto> Tours { get; set; } = [];
    public ImportWarnings Warnings { get; set; } = [];

    /// <summary>Start date when the package was played.</summary>
    public DateOnly? PlayedFrom { get; set; }

    /// <summary>End date when the package was played.</summary>
    public DateOnly? PlayedTo { get; set; }

    /// <summary>When true, editors are defined at package level and shared across all tours.</summary>
    public bool SharedEditors { get; set; }

    /// <summary>Package-level editors (when SharedEditors is true).</summary>
    public List<string> PackageEditors { get; set; } = [];

    /// <summary>Tag labels associated with the package.</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>Parser confidence score (0.0 - 1.0).</summary>
    public double Confidence { get; set; } = 1.0;

    /// <summary>Detected numbering mode for the package.</summary>
    public QuestionNumberingMode NumberingMode { get; set; } = QuestionNumberingMode.Global;

    /// <summary>Total number of questions across all tours (including questions in blocks).</summary>
    public int TotalQuestions => Tours.Sum(t => t.TotalQuestions);
}

/// <summary>
/// Parsed tour data.
/// </summary>
public class TourDto
{
    public required string Number { get; set; }

    /// <summary>Theme title (Своя гра packages). Null for Що?Де?Коли? tours.</summary>
    public string? Title { get; set; }

    /// <summary>Name of the stage that starts at this theme (Своя гра); only .qhub files carry it.</summary>
    public string? Stage { get; set; }

    /// <summary>Place in the document (0-based). The import gives ЩДК tours their positions by number instead.</summary>
    public int OrderIndex { get; set; }

    /// <summary>Tour type (Regular, Warmup, or Shootout).</summary>
    public TourType Type { get; set; }

    public List<string> Editors { get; set; } = [];
    public string? Preamble { get; set; }

    /// <summary>Tour comment (shown after the tour); only .qhub files carry it.</summary>
    public string? Comment { get; set; }

    public List<QuestionDto> Questions { get; set; } = [];

    /// <summary>Blocks within this tour (optional structure).</summary>
    public List<BlockDto> Blocks { get; set; } = [];

    /// <summary>Total questions in this tour (including questions in blocks).</summary>
    public int TotalQuestions => Questions.Count + Blocks.Sum(b => b.Questions.Count);
}

/// <summary>
/// Parsed block data. Blocks are optional subdivisions within a tour.
/// </summary>
public class BlockDto
{
    /// <summary>Block name (e.g., "1" for "Блок 1", or empty for just "Блок").</summary>
    public string? Name { get; set; }

    /// <summary>Order index within the tour (0-based).</summary>
    public int OrderIndex { get; set; }

    public List<string> Editors { get; set; } = [];
    public string? Preamble { get; set; }
    public List<QuestionDto> Questions { get; set; } = [];
}

/// <summary>
/// Parsed question data.
/// </summary>
public class QuestionDto
{
    public required string Number { get; set; }
    public string? HostInstructions { get; set; }
    public string? HandoutText { get; set; }
    public string? HandoutAssetFileName { get; set; }
    public string? HandoutAssetUrl { get; set; }
    public string Text { get; set; } = "";
    public string Answer { get; set; } = "";
    public string? AcceptedAnswers { get; set; }
    public string? RejectedAnswers { get; set; }

    /// <summary>Answer-form hint (Форма). Своя гра questions only.</summary>
    public string? Form { get; set; }

    public string? Comment { get; set; }
    public string? CommentAssetFileName { get; set; }
    public string? CommentAssetUrl { get; set; }
    public string? Source { get; set; }
    public List<string> Authors { get; set; } = [];

    /// <summary>Whether the question has a valid answer.</summary>
    public bool HasAnswer => !string.IsNullOrWhiteSpace(Answer);

    /// <summary>Whether the question has text.</summary>
    public bool HasText => !string.IsNullOrWhiteSpace(Text);
}

