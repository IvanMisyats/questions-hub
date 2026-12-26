using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Infrastructure.Media;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>Uploading a file. Deleting one that no question uses: <c>MediaServicePostgresTests</c>.</summary>
public sealed class MediaServiceTests : IDisposable
{
    private readonly string _uploads = Path.Combine(Path.GetTempPath(), "qh-media-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_uploads))
            Directory.Delete(_uploads, recursive: true);
    }

    [Fact]
    public async Task UploadAsync_SavesUnderARandomName_AndRemovesAPartlyWrittenFile()
    {
        var media = new MediaService(Options.Create(new MediaUploadOptions { UploadsPath = _uploads, HandoutsFolder = "handouts" }),
            dbContextFactory: null!, NullLogger<MediaService>.Instance);
        var handouts = Path.Combine(_uploads, "handouts");

        var saved = await media.UploadAsync(new MemoryStream([1, 2, 3]), "Table.PNG");
        saved.Success.Should().BeTrue();
        saved.RelativeUrl.Should().MatchRegex("^/media/[0-9a-f]{64}\\.png$");
        (await File.ReadAllBytesAsync(Path.Combine(handouts, saved.FileName!))).Should().Equal(1, 2, 3);

        var failed = await media.UploadAsync(new FailingStream(), "broken.png");
        failed.Success.Should().BeFalse();
        Directory.GetFiles(handouts).Should().ContainSingle("the partly written file is removed");
    }

    /// <summary>Yields a few bytes, then fails like a dropped connection.</summary>
    private sealed class FailingStream : Stream
    {
        private bool _served;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_served)
                throw new IOException("Connection lost.");
            _served = true;
            var count = Math.Min(buffer.Length, 10);
            buffer[..count].Fill(7);
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
