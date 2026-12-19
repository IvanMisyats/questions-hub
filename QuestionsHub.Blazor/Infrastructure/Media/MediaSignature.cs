namespace QuestionsHub.Blazor.Infrastructure.Media;

/// <summary>
/// Checks that a media file's first bytes (its "magic number") match the type its extension claims, so an
/// upload cannot store, say, an HTML page or a ZIP under a <c>.png</c> name.
/// </summary>
public static class MediaSignature
{
    /// <summary>How many leading bytes <see cref="Matches(string, ReadOnlySpan{byte})"/> needs at most.</summary>
    public const int HeaderLength = 12;

    private static ReadOnlySpan<byte> Png => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> Jpeg => [0xFF, 0xD8, 0xFF];
    private static ReadOnlySpan<byte> Gif87 => "GIF87a"u8;
    private static ReadOnlySpan<byte> Gif89 => "GIF89a"u8;
    private static ReadOnlySpan<byte> Riff => "RIFF"u8;
    private static ReadOnlySpan<byte> Webp => "WEBP"u8;
    private static ReadOnlySpan<byte> Wave => "WAVE"u8;
    private static ReadOnlySpan<byte> Ftyp => "ftyp"u8;
    private static ReadOnlySpan<byte> Ebml => [0x1A, 0x45, 0xDF, 0xA3];
    private static ReadOnlySpan<byte> Id3 => "ID3"u8;
    private static ReadOnlySpan<byte> Ogg => "OggS"u8;

    /// <summary>
    /// Whether <paramref name="header"/> (the file's first bytes, up to <see cref="HeaderLength"/>) matches the
    /// type of <paramref name="fileName"/>'s extension (case-insensitive). An unknown extension never matches.
    /// </summary>
    public static bool Matches(string fileName, ReadOnlySpan<byte> header) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".png" => header.StartsWith(Png),
            ".jpg" or ".jpeg" => header.StartsWith(Jpeg),
            ".gif" => header.StartsWith(Gif87) || header.StartsWith(Gif89),
            ".webp" => IsRiff(header, Webp),
            ".mp4" => header.Length >= 8 && header[4..8].SequenceEqual(Ftyp),
            ".webm" => header.StartsWith(Ebml),
            // An ID3v2 tag, or an MPEG audio frame sync: 11 set bits (0xFF, then the top 3 bits of the next byte).
            ".mp3" => header.StartsWith(Id3) || (header.Length >= 2 && header[0] == 0xFF && (header[1] & 0xE0) == 0xE0),
            ".ogg" => header.StartsWith(Ogg),
            ".wav" => IsRiff(header, Wave),
            _ => false
        };

    /// <summary>
    /// Reads up to <see cref="HeaderLength"/> bytes from <paramref name="content"/> (a fresh stream the caller
    /// owns) and checks them with <see cref="Matches(string, ReadOnlySpan{byte})"/>.
    /// </summary>
    public static async Task<bool> Matches(string fileName, Stream content, CancellationToken ct = default)
    {
        var buffer = new byte[HeaderLength];
        var read = await content.ReadAtLeastAsync(buffer, HeaderLength, throwOnEndOfStream: false, ct);
        return Matches(fileName, buffer.AsSpan(0, read));
    }

    // "RIFF", a 4-byte chunk size, then the form type.
    private static bool IsRiff(ReadOnlySpan<byte> header, ReadOnlySpan<byte> form) =>
        header.Length >= 12 && header.StartsWith(Riff) && header[8..12].SequenceEqual(form);
}
