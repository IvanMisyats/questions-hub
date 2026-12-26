using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>MediaService.DeleteIfUnreferenced: a file several questions share stays until the last one lets go.</summary>
[Collection(IntegrationCollection.Name)]
public sealed class MediaServicePostgresTests(PostgresFixture database) : IDisposable
{
    private readonly string _uploads = Path.Combine(Path.GetTempPath(), "qh-media-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_uploads))
            Directory.Delete(_uploads, recursive: true);
    }

    [SkippableFact]
    public async Task DeleteIfUnreferenced_KeepsAFileAnotherQuestionUses()
    {
        var db = database.EmptyDatabase();
        var media = new MediaService(Options.Create(new MediaUploadOptions { UploadsPath = _uploads, HandoutsFolder = "handouts" }),
            db, NullLogger<MediaService>.Instance);
        var path = Path.Combine(_uploads, "handouts", "shared.png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        int otherId;
        await using (var context = db.CreateDbContext())
        {
            var tour = new Tour { Number = "1", Questions =
            [
                new Question { Number = "1", Text = "A", Answer = "A" },
                new Question { Number = "2", OrderIndex = 1, Text = "B", Answer = "B", CommentAttachmentUrl = "/media/shared.png" }
            ] };
            context.Packages.Add(new Package { Title = "P", Tours = [tour] });
            await context.SaveChangesAsync();
            otherId = tour.Questions[1].Id;
        }

        // The first question let go of the file (its URL is already saved as null); the second still uses it.
        (await media.DeleteIfUnreferenced("/media/shared.png")).Should().BeFalse();
        File.Exists(path).Should().BeTrue();

        await using (var context = db.CreateDbContext())
        {
            (await context.Questions.FindAsync(otherId))!.CommentAttachmentUrl = null;
            await context.SaveChangesAsync();
        }
        (await media.DeleteIfUnreferenced("/media/shared.png")).Should().BeTrue();
        File.Exists(path).Should().BeFalse();
    }
}
