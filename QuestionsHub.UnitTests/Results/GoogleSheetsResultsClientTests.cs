using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;
using Xunit;

namespace QuestionsHub.UnitTests.Results;

public class GoogleSheetsResultsClientTests
{
    private const string SheetId = "0123456789abcdefghijABCDEFGHIJ0123456789_-xy"; // obvious placeholder, not a real sheet

    /// <summary>Answers every request with one prepared response and records the URLs.</summary>
    private sealed class OneResponseHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond());
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }

    private static HttpResponseMessage Csv(string body, string? fileNameStar = null, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "text/csv") };
        if (fileNameStar != null)
        {
            response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
            {
                FileName = "\"26-5.csv\"",
                FileNameStar = fileNameStar
            };
        }

        return response;
    }

    private static GoogleSheetsResultsClient Client(HttpMessageHandler handler) =>
        new(new FakeHttpClientFactory(handler), Options.Create(new ResultsOptions()));

    [Fact]
    public async Task Load_BuildsTheExportUrl_AndTakesTheTitleFromTheFileName()
    {
        var handler = new OneResponseHandler(() => Csv("a,b\r\n", "ШЛ26О Результати і пакет - Коло 5.csv"));

        var tab = await Client(handler).Load(SheetId, "286846599");

        handler.RequestedUrls.Should().Equal($"https://docs.google.com/spreadsheets/d/{SheetId}/export?format=csv&gid=286846599");
        tab.Csv.Should().Be("a,b\r\n");
        tab.Title.Should().Be("ШЛ26О Результати і пакет - Коло 5");
        tab.DisplayUrl.Should().Be($"https://docs.google.com/spreadsheets/d/{SheetId}/edit#gid=286846599");
    }

    [Fact]
    public async Task Load_WithoutContentDisposition_HasNoTitle()
    {
        var tab = await Client(new OneResponseHandler(() => Csv("x"))).Load(SheetId, "0");

        tab.Title.Should().BeNull();
    }

    [Fact]
    public async Task Load_HtmlAnswer_MeansThePrivateSheetSignInPage()
    {
        var handler = new OneResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>Sign in</html>", Encoding.UTF8, "text/html")
        });

        await FluentActions.Awaiting(() => Client(handler).Load(SheetId, "0"))
            .Should().ThrowAsync<ResultsLoadException>().WithMessage("*Усі, хто має посилання*");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "*не знайдено*")]
    [InlineData(HttpStatusCode.Forbidden, "*Усі, хто має посилання*")]
    [InlineData(HttpStatusCode.InternalServerError, "*HTTP 500*спробуйте пізніше*")]
    [InlineData(HttpStatusCode.TooManyRequests, "*HTTP 429*спробуйте пізніше*")]
    [InlineData(HttpStatusCode.BadRequest, "*HTTP 400*перевірте посилання*")]
    public async Task Load_ErrorStatuses_AreUserFacing(HttpStatusCode status, string message)
    {
        await FluentActions.Awaiting(() => Client(new OneResponseHandler(() => Csv("", status: status))).Load(SheetId, "0"))
            .Should().ThrowAsync<ResultsLoadException>().WithMessage(message);
    }

    [Fact]
    public async Task Load_HtmlErrorPage_IsAnErrorStatus_NotAPrivateSheet()
    {
        var handler = new OneResponseHandler(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("<html>Try again later</html>", Encoding.UTF8, "text/html")
        });

        await FluentActions.Awaiting(() => Client(handler).Load(SheetId, "0"))
            .Should().ThrowAsync<ResultsLoadException>().WithMessage("*HTTP 503*спробуйте пізніше*");
    }

    [Fact]
    public async Task Load_OversizedBody_IsRejectedWhileReading()
    {
        // StringContent reports its length up front; the streamed check matters for chunked answers, the header check otherwise
        var big = new string('x', GoogleSheetsResultsClient.MaxBytes + 1);

        await FluentActions.Awaiting(() => Client(new OneResponseHandler(() => Csv(big))).Load(SheetId, "0"))
            .Should().ThrowAsync<ResultsLoadException>().WithMessage("*завелика*");
    }

    [Fact]
    public async Task Load_ChunkedOversizedBody_IsRejectedWhileReading()
    {
        var handler = new OneResponseHandler(() =>
        {
            var content = new StreamContent(new MemoryStream(new byte[GoogleSheetsResultsClient.MaxBytes + 10]));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        await FluentActions.Awaiting(() => Client(handler).Load(SheetId, "0"))
            .Should().ThrowAsync<ResultsLoadException>().WithMessage("*завелика*");
    }

    [Fact]
    public async Task Load_CancelledByTheCaller_PropagatesAsCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => Client(new OneResponseHandler(() => Csv("x"))).Load(SheetId, "0", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Load_NetworkFailure_IsUserFacing()
    {
        await FluentActions.Awaiting(() => Client(new ThrowingHandler()).Load(SheetId, "0"))
            .Should().ThrowAsync<ResultsLoadException>().WithMessage("*Google Таблицями*");
    }
}
