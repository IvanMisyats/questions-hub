using System.Text;
using FluentAssertions;
using QuestionsHub.Blazor.Infrastructure.Media;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>MediaSignature: a media file's first bytes must match the type its extension claims.</summary>
public class MediaSignatureTests
{
    private static byte[] Bytes(params object[] parts) =>
        parts.SelectMany(p => p switch
        {
            string s => Encoding.ASCII.GetBytes(s),
            byte[] b => b,
            int i => [(byte)i],
            _ => throw new ArgumentException("Unsupported part.", nameof(parts))
        }).ToArray();

    // A realistic header of each type, padded like a real file.
    private static readonly Dictionary<string, byte[]> Valid = new()
    {
        [".png"] = Bytes(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, new byte[] { 0, 0, 0, 0x0D }, "IHDR"),
        [".jpg"] = Bytes(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 }, "JFIF", 0, 1),
        [".gif"] = Bytes("GIF89a", new byte[6]),
        [".webp"] = Bytes("RIFF", new byte[] { 0x24, 0, 0, 0 }, "WEBPVP8 "),
        [".mp4"] = Bytes(new byte[] { 0, 0, 0, 0x20 }, "ftypisom", new byte[4]),
        [".webm"] = Bytes(new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01, 0x42, 0xF7, 0x81 }),
        [".mp3"] = Bytes("ID3", 4, 0, 0, new byte[6]),
        [".ogg"] = Bytes("OggS", 0, 2, new byte[6]),
        [".wav"] = Bytes("RIFF", new byte[] { 0x24, 0x08, 0, 0 }, "WAVEfmt "),
    };

    public static TheoryData<string> Extensions()
    {
        var data = new TheoryData<string>();
        foreach (var extension in Valid.Keys)
            data.Add(extension);
        return data;
    }

    [Theory]
    [MemberData(nameof(Extensions))]
    public void ValidHeader_Matches(string extension)
    {
        MediaSignature.Matches("file" + extension, Valid[extension]).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Extensions))]
    public void HeaderOfAnotherType_DoesNotMatch(string extension)
    {
        foreach (var (other, header) in Valid)
        {
            if (other == extension)
                continue;
            MediaSignature.Matches("file" + extension, header).Should().BeFalse($"{other} content is not {extension}");
        }
    }

    [Theory]
    [MemberData(nameof(Extensions))]
    public void TruncatedOrEmptyFile_DoesNotMatch(string extension)
    {
        var header = Valid[extension];
        // The shortest prefix that still matches is the signature itself; one byte less must fail.
        var shortest = Enumerable.Range(1, header.Length).First(n => MediaSignature.Matches("f" + extension, header.AsSpan(0, n)));
        MediaSignature.Matches("f" + extension, header.AsSpan(0, shortest - 1)).Should().BeFalse();
        MediaSignature.Matches("f" + extension, []).Should().BeFalse();
    }

    [Fact]
    public void Jpeg_AcceptsBothExtensions_AndExtensionCaseDoesNotMatter()
    {
        MediaSignature.Matches("photo.jpeg", Valid[".jpg"]).Should().BeTrue();
        MediaSignature.Matches("PHOTO.JPG", Valid[".jpg"]).Should().BeTrue();
        MediaSignature.Matches("Table.Png", Valid[".png"]).Should().BeTrue();
        MediaSignature.Matches("clip.MP4", Valid[".mp4"]).Should().BeTrue();
    }

    [Fact]
    public void Gif87a_And_Mp3FrameSync_Match()
    {
        MediaSignature.Matches("a.gif", Bytes("GIF87a", new byte[6])).Should().BeTrue();
        MediaSignature.Matches("a.mp3", Bytes(0xFF, 0xFB, 0x90, 0x64)).Should().BeTrue("an MPEG-1 Layer III frame without an ID3 tag");
        MediaSignature.Matches("a.mp3", Bytes(0xFF, 0xF3, 0x48, 0xC4)).Should().BeTrue("an MPEG-2 frame");
        MediaSignature.Matches("a.mp3", Bytes(0xFF, 0xD8, 0xFF, 0xE0)).Should().BeFalse("a JPEG is not a frame sync (0xD8 lacks the top bits)");
    }

    [Fact]
    public void RiffOfTheOtherForm_DoesNotMatch()
    {
        MediaSignature.Matches("a.webp", Valid[".wav"]).Should().BeFalse();
        MediaSignature.Matches("a.wav", Valid[".webp"]).Should().BeFalse();
        MediaSignature.Matches("a.webp", Bytes("RIFX", new byte[4], "WEBP")).Should().BeFalse();
    }

    [Theory]
    [InlineData("page.html")]
    [InlineData("noextension")]
    [InlineData("archive.zip")]
    public void UnknownExtension_NeverMatches(string fileName)
    {
        MediaSignature.Matches(fileName, Valid[".png"]).Should().BeFalse();
    }

    [Fact]
    public void TextPretendingToBeAnImage_DoesNotMatch()
    {
        MediaSignature.Matches("table.png", Encoding.UTF8.GetBytes("<html><body>not an image</body></html>")).Should().BeFalse();
    }

    [Fact]
    public async Task StreamOverload_ReadsOnlyTheHeader_AndHandlesShortStreams()
    {
        var content = Valid[".png"].Concat(new byte[1000]).ToArray();
        await using (var stream = new MemoryStream(content))
        {
            (await MediaSignature.Matches("a.png", stream)).Should().BeTrue();
            stream.Position.Should().Be(MediaSignature.HeaderLength);
        }

        await using var shortStream = new MemoryStream([0x89, 0x50]);
        (await MediaSignature.Matches("a.png", shortStream)).Should().BeFalse();
    }
}
