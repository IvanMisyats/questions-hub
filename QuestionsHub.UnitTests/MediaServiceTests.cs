using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.UnitTests.TestInfrastructure;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>MediaService.DeleteIfUnreferenced: a file several questions share stays until the last one lets go.</summary>
public sealed class MediaServiceTests : IDisposable
{
    private readonly string _uploads = Path.Combine(Path.GetTempPath(), "qh-media-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryDbContextFactory _db = new();

    public void Dispose()
    {
        using (var context = _db.CreateDbContext())
            context.Database.EnsureDeleted();
        if (Directory.Exists(_uploads))
            Directory.Delete(_uploads, recursive: true);
    }

    [Fact]
    public async Task DeleteIfUnreferenced_KeepsAFileAnotherQuestionUses()
    {
        var media = new MediaService(Options.Create(new MediaUploadOptions { UploadsPath = _uploads, HandoutsFolder = "handouts" }),
            _db, NullLogger<MediaService>.Instance);
        var path = Path.Combine(_uploads, "handouts", "shared.png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        int otherId;
        await using (var context = _db.CreateDbContext())
        {
            var tour = new Tour { Number = "1", Questions =
            [
                new Question { Number = "1", Text = "A", Answer = "A" },
                new Question { Number = "2", Text = "B", Answer = "B", CommentAttachmentUrl = "/media/shared.png" }
            ] };
            context.Packages.Add(new Package { Title = "P", Tours = [tour] });
            await context.SaveChangesAsync();
            otherId = tour.Questions[1].Id;
        }

        // The first question let go of the file (its URL is already saved as null); the second still uses it.
        (await media.DeleteIfUnreferenced("/media/shared.png")).Should().BeFalse();
        File.Exists(path).Should().BeTrue();

        await using (var context = _db.CreateDbContext())
        {
            (await context.Questions.FindAsync(otherId))!.CommentAttachmentUrl = null;
            await context.SaveChangesAsync();
        }
        (await media.DeleteIfUnreferenced("/media/shared.png")).Should().BeTrue();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task UploadAsync_SavesUnderARandomName_AndRemovesAPartlyWrittenFile()
    {
        var media = new MediaService(Options.Create(new MediaUploadOptions { UploadsPath = _uploads, HandoutsFolder = "handouts" }),
            _db, NullLogger<MediaService>.Instance);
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
