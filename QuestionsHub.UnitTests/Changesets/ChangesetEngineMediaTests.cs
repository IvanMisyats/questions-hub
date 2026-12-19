using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using Xunit;

namespace QuestionsHub.UnitTests.Changesets;

/// <summary>
/// <c>handoutUrl</c> / <c>commentAttachmentUrl</c> in changesets: clearing, moving, copying and swapping media the
/// package already uses, new files only when the caller allows them, and the media released for cleanup.
/// </summary>
public class ChangesetEngineMediaTests : ChangesetTestBase
{
    private const string A = "/media/aaa.png";
    private const string B = "/media/bbb.jpg";
    private const string C = "/media/ccc.mp3";

    /// <summary><see cref="ChangesetTestBase.SeedWww"/> with Q1: handout A, comment C; Q3 (block): handout B.</summary>
    private async Task<WwwIds> SeedWithMedia()
    {
        var ids = await SeedWww();
        using var context = DbFactory.CreateDbContext();
        var q1 = await context.Questions.FirstAsync(q => q.Id == ids.Q1);
        q1.HandoutUrl = A;
        q1.CommentAttachmentUrl = C;
        (await context.Questions.FirstAsync(q => q.Id == ids.Q3)).HandoutUrl = B;
        await context.SaveChangesAsync();
        return ids;
    }

    /// <summary>Applies and saves; returns the diff and the released media.</summary>
    private async Task<(List<ChangeDto> Changes, List<string> Released)> Run(int packageId, string json, IEnumerable<string>? allowedNewMedia = null)
    {
        using var session = await Open(packageId, allowedNewMedia: allowedNewMedia);
        await Apply(session, json);
        await session.Context.SaveChangesAsync();
        return (ChangeFormatter.ToDtos(session.Engine.Changes, session.Package, session.Context), session.Engine.ReleasedMedia.ToList());
    }

    private static async Task<ChangesetValidationException> Rejects(Session session, string json)
    {
        var act = () => Apply(session, json);
        return (await act.Should().ThrowAsync<ChangesetValidationException>()).Which;
    }

    [Fact]
    public async Task Null_ClearsTheField_RecordsTheChange_AndReleasesTheOldUrl()
    {
        var ids = await SeedWithMedia();

        var (changes, released) = await Run(ids.PackageId,
            $$"""[ { "op": "updateQuestion", "questionId": {{ids.Q1}}, "set": { "handoutUrl": null, "commentAttachmentUrl": null } } ]""");

        var question = await LoadQuestion(ids.Q1);
        question.HandoutUrl.Should().BeNull();
        question.CommentAttachmentUrl.Should().BeNull();
        var handout = changes.Single(c => c.Field == "handoutUrl");
        handout.OperationIndex.Should().Be(0);
        handout.Id.Should().Be(ids.Q1);
        handout.Before!.GetValue<string>().Should().Be(A);
        handout.After.Should().BeNull();
        changes.Single(c => c.Field == "commentAttachmentUrl").Before!.GetValue<string>().Should().Be(C);
        released.Should().Equal(A, C);
    }

    [Fact]
    public async Task UrlUsedByAnotherQuestion_IsCopied_InEitherField_ReleasingNothing()
    {
        var ids = await SeedWithMedia();

        var (changes, released) = await Run(ids.PackageId,
            $$"""[ { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "handoutUrl": "{{B}}", "commentAttachmentUrl": "{{A}}" } } ]""");

        var question = await LoadQuestion(ids.Q2);
        question.HandoutUrl.Should().Be(B);
        question.CommentAttachmentUrl.Should().Be(A, "a URL used in the other field of another question counts too");
        (await LoadQuestion(ids.Q3)).HandoutUrl.Should().Be(B, "copying leaves the source alone");
        changes.Single(c => c.Field == "handoutUrl").After!.GetValue<string>().Should().Be(B);
        released.Should().BeEmpty("the target had no media before");
    }

    [Fact]
    public async Task Move_ClearingTheSourceFirst_UsesTheUrlsTheChangesetStartedWith()
    {
        var ids = await SeedWithMedia();

        var (_, released) = await Run(ids.PackageId, $$"""
            [ { "op": "updateQuestion", "questionId": {{ids.Q1}}, "set": { "handoutUrl": null } },
              { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "handoutUrl": "{{A}}" } } ]
            """);

        (await LoadQuestion(ids.Q1)).HandoutUrl.Should().BeNull();
        (await LoadQuestion(ids.Q2)).HandoutUrl.Should().Be(A);
        released.Should().Equal([A], "released for cleanup, which keeps it because Q2 uses it after the commit");
    }

    [Fact]
    public async Task Swap_InOneChangeset_ReleasesBothOldUrls()
    {
        var ids = await SeedWithMedia();

        var (changes, released) = await Run(ids.PackageId, $$"""
            [ { "op": "updateQuestion", "questionId": {{ids.Q1}}, "set": { "handoutUrl": "{{B}}" } },
              { "op": "updateQuestion", "questionId": {{ids.Q3}}, "set": { "handoutUrl": "{{A}}" } } ]
            """);

        (await LoadQuestion(ids.Q1)).HandoutUrl.Should().Be(B);
        (await LoadQuestion(ids.Q3)).HandoutUrl.Should().Be(A);
        changes.Should().HaveCount(2).And.OnlyContain(c => c.Field == "handoutUrl");
        released.Should().Equal(A, B);
    }

    [Fact]
    public async Task AbsoluteUrls_AreStoredAsTheRelativePath()
    {
        var ids = await SeedWithMedia();

        var (changes, _) = await Run(ids.PackageId, $$"""
            [ { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": {
                  "handoutUrl": "https://questions.com.ua{{A}}",
                  "commentAttachmentUrl": " HTTP://localhost:5001{{B}}?v=2 " } } ]
            """);

        var question = await LoadQuestion(ids.Q2);
        question.HandoutUrl.Should().Be(A);
        question.CommentAttachmentUrl.Should().Be(B, "only the path of an absolute URL is used");
        changes.Single(c => c.Field == "handoutUrl").After!.GetValue<string>().Should().Be(A, "the diff shows stored values");
    }

    [Theory]
    [InlineData("/media/../aaa.png")]
    [InlineData("/media/a/aaa.png")]
    [InlineData("/other/aaa.png")]
    [InlineData("media/aaa.png")]
    [InlineData("/MEDIA/aaa.png")]
    [InlineData("/media/aaa.exe")]
    [InlineData("/media/")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://questions.com.ua/other/aaa.png")]
    [InlineData("https://questions.com.ua/media/..%2Faaa.png")]
    [InlineData("ftp://questions.com.ua/media/aaa.png")]
    public async Task InvalidValues_AreRejected_WithTheOperationIndex(string value)
    {
        var ids = await SeedWithMedia();
        using var session = await Open(ids.PackageId);

        var error = await Rejects(session, $$"""
            [ { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "text": "Змінено" } },
              { "op": "updateQuestion", "questionId": {{ids.Q1}}, "set": { "handoutUrl": "{{value}}" } } ]
            """);

        error.OperationIndex.Should().Be(1);
        error.Message.Should().Be(
            "'handoutUrl' must be null or the URL of a media file already used in this package. Upload a new file with " +
            $"PUT /api/v1/manage/packages/{ids.PackageId}/questions/{ids.Q1}/media/handout.");
    }

    [Fact]
    public async Task CommentAttachmentUrl_Rejection_PointsToTheCommentUpload()
    {
        var ids = await SeedWithMedia();
        using var session = await Open(ids.PackageId);

        var error = await Rejects(session,
            $$"""[ { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "commentAttachmentUrl": "/media/new.png" } } ]""");

        error.OperationIndex.Should().Be(0);
        error.Message.Should().StartWith("'commentAttachmentUrl' must be null")
            .And.EndWith($"/packages/{ids.PackageId}/questions/{ids.Q2}/media/comment.");
    }

    [Fact]
    public async Task NonStringValue_IsRejected()
    {
        var ids = await SeedWithMedia();
        using var session = await Open(ids.PackageId);

        (await Rejects(session, $$"""[ { "op": "updateQuestion", "questionId": {{ids.Q1}}, "set": { "handoutUrl": 5 } } ]"""))
            .Message.Should().Contain("'handoutUrl' must be a string or null");
    }

    [Fact]
    public async Task UrlUsedOnlyInAnotherPackage_IsRejected()
    {
        var ids = await SeedWithMedia();
        var other = await SeedWww();
        using (var context = DbFactory.CreateDbContext())
        {
            (await context.Questions.FirstAsync(q => q.Id == other.Q1)).HandoutUrl = "/media/foreign.png";
            await context.SaveChangesAsync();
        }

        using var session = await Open(ids.PackageId);
        (await Rejects(session, $$"""[ { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "handoutUrl": "/media/foreign.png" } } ]"""))
            .Message.Should().Contain("already used in this package");
    }

    [Fact]
    public async Task NewUrl_IsAcceptedOnlyWhenTheCallerAllowsIt()
    {
        var ids = await SeedWithMedia();
        const string upload = "/media/new.webp";

        using (var session = await Open(ids.PackageId))
        {
            (await Rejects(session, $$"""[ { "op": "updateQuestion", "questionId": {{ids.Q1}}, "set": { "handoutUrl": "{{upload}}" } } ]"""))
                .OperationIndex.Should().Be(0);
        }

        var (changes, released) = await Run(ids.PackageId,
            $$"""[ { "op": "updateQuestion", "questionId": {{ids.Q1}}, "set": { "handoutUrl": "https://questions.com.ua{{upload}}" } } ]""",
            allowedNewMedia: [upload]);

        (await LoadQuestion(ids.Q1)).HandoutUrl.Should().Be(upload);
        changes.Single().After!.GetValue<string>().Should().Be(upload);
        released.Should().Equal([A], "the replaced file is released");

        using (var session = await Open(ids.PackageId, allowedNewMedia: [upload]))
        {
            (await Rejects(session, $$"""[ { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "handoutUrl": "/media/other-new.webp" } } ]"""))
                .Message.Should().Contain("already used in this package", "only the allowed URL is accepted");
        }
    }

    [Fact]
    public async Task AddQuestion_AndAddTourQuestions_AcceptMedia()
    {
        var ids = await SeedWithMedia();

        var (changes, released) = await Run(ids.PackageId, $$"""
            [ { "op": "addQuestion", "tourId": {{ids.Tour1}}, "set": { "text": "Нове", "handoutUrl": "{{A}}", "commentAttachmentUrl": "https://questions.com.ua{{B}}" } },
              { "op": "addTour", "questions": [ { "set": { "text": "У новому турі", "handoutUrl": "{{C}}" } } ] } ]
            """);

        released.Should().BeEmpty();
        var package = await LoadPackage(ids.PackageId);
        var added = package.Tours.Single(t => t.Id == ids.Tour1).Questions.Single(q => q.Text == "Нове");
        added.HandoutUrl.Should().Be(A);
        added.CommentAttachmentUrl.Should().Be(B);
        package.Tours.SelectMany(t => t.Questions).Single(q => q.Text == "У новому турі").HandoutUrl.Should().Be(C);
        changes.Single(c => c.Kind == "added" && c.Entity == "question" && c.OperationIndex == 0)
            .Snapshot!["handoutUrl"]!.GetValue<string>().Should().Be(A);
    }

    [Fact]
    public async Task AddTourQuestion_WithAnUnknownUrl_IsRejected_WithAPlaceholderQuestionId()
    {
        var ids = await SeedWithMedia();
        using var session = await Open(ids.PackageId);

        var error = await Rejects(session, $$"""
            [ { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "text": "Змінено" } },
              { "op": "addTour", "questions": [ { "set": { "text": "Т" } }, { "set": { "text": "Т", "commentAttachmentUrl": "/media/new.png" } } ] } ]
            """);

        error.OperationIndex.Should().Be(1);
        error.Message.Should().EndWith($"/packages/{ids.PackageId}/questions/{{questionId}}/media/comment.");
    }

    [Fact]
    public async Task MediaOfAQuestionDeletedEarlier_CanBeMovedToAnotherQuestion()
    {
        var ids = await SeedWithMedia();

        var (_, released) = await Run(ids.PackageId, $$"""
            [ { "op": "deleteQuestion", "questionId": {{ids.Q1}} },
              { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "handoutUrl": "{{A}}", "commentAttachmentUrl": "{{C}}" } } ]
            """);

        var question = await LoadQuestion(ids.Q2);
        question.HandoutUrl.Should().Be(A);
        question.CommentAttachmentUrl.Should().Be(C);
        released.Should().BeEmpty();
    }

    [Fact]
    public async Task DeletingQuestionsAndTours_ReleasesNothing()
    {
        var ids = await SeedWithMedia();

        var (_, released) = await Run(ids.PackageId, $$"""
            [ { "op": "deleteQuestion", "questionId": {{ids.Q1}} },
              { "op": "deleteTour", "tourId": {{ids.Tour2}} } ]
            """);

        released.Should().BeEmpty("media files of deleted questions are kept, as in the editor");
    }

    [Fact]
    public async Task ReleasedMedia_IsDeduplicated_AndLeavesOutExternalUrls_AndUnchangedValues()
    {
        var ids = await SeedWithMedia();
        using (var context = DbFactory.CreateDbContext())
        {
            (await context.Questions.FirstAsync(q => q.Id == ids.Q2)).CommentAttachmentUrl = "https://example.com/picture.png";
            await context.SaveChangesAsync();
        }

        var (changes, released) = await Run(ids.PackageId, $$"""
            [ { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "handoutUrl": "{{B}}", "commentAttachmentUrl": null } },
              { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "handoutUrl": null } },
              { "op": "updateQuestion", "questionId": {{ids.Q3}}, "set": { "handoutUrl": null } },
              { "op": "updateQuestion", "questionId": {{ids.Q1}}, "set": { "handoutUrl": "{{A}}" } } ]
            """);

        released.Should().Equal([B], "B was cleared twice; the external URL has no local file; A did not change");
        changes.Should().NotContain(c => c.Id == ids.Q1, "setting the current value is not a change");
        (await LoadQuestion(ids.Q2)).CommentAttachmentUrl.Should().BeNull();
    }

    [Fact]
    public async Task StoredLocalFile_WithANameUploadsNoLongerAllow_IsStillReleased()
    {
        var ids = await SeedWithMedia();
        using (var context = DbFactory.CreateDbContext())
        {
            (await context.Questions.FirstAsync(q => q.Id == ids.Q2)).HandoutUrl = "/media/legacy.bmp";
            await context.SaveChangesAsync();
        }

        var (_, released) = await Run(ids.PackageId,
            $$"""[ { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "handoutUrl": "{{A}}" } } ]""");

        released.Should().Equal("/media/legacy.bmp");
    }

    [Fact]
    public async Task ExternalUrlStoredInThePackage_CannotBeCopied()
    {
        var ids = await SeedWithMedia();
        using (var context = DbFactory.CreateDbContext())
        {
            (await context.Questions.FirstAsync(q => q.Id == ids.Q2)).HandoutUrl = "https://example.com/media/picture.png";
            await context.SaveChangesAsync();
        }

        using var session = await Open(ids.PackageId);
        (await Rejects(session, $$"""[ { "op": "updateQuestion", "questionId": {{ids.Q1}}, "set": { "handoutUrl": "https://example.com/media/picture.png" } } ]"""))
            .OperationIndex.Should().Be(0);
    }

    [Fact]
    public async Task MediaEdits_AreAllowed_WhenResultsAreAttached()
    {
        var ids = await SeedWithMedia();
        using var session = await Open(ids.PackageId, hasResults: true);

        await Apply(session, $$"""
            [ { "op": "updateQuestion", "questionId": {{ids.Q1}}, "set": { "handoutUrl": null } },
              { "op": "updateQuestion", "questionId": {{ids.Q2}}, "set": { "handoutUrl": "{{A}}" } } ]
            """);

        session.Engine.Changes.Should().HaveCount(2);
    }
}
