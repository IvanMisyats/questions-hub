using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Telegram;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The post about a published package: what is sent, and what each answer of Telegram means. Publishing in the app:
/// <see cref="ManagePublishHttpTests"/>.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class TelegramNotificationServicePostgresTests(PostgresFixture database)
{
    /// <summary>A service over the stored package 1 whose HTTP requests go to <paramref name="answer"/>.</summary>
    private (TelegramNotificationService Service, StubHandler Requests) Notifier(
        Func<CancellationToken, Task<HttpResponseMessage>> answer, string botToken = "test-token")
    {
        var contexts = database.EmptyDatabase();
        using (var context = contexts.CreateDbContext())
        {
            context.Packages.Add(new Package { Title = "Кубок", Status = PackageStatus.Published });
            context.SaveChanges();
        }

        var handler = new StubHandler(answer);
        var settings = Options.Create(new TelegramSettings
        {
            BotToken = botToken, ChannelId = "@test_channel", SiteUrl = "https://questions.com.ua"
        });
        return (new TelegramNotificationService(contexts, new TestHttpClientFactory(handler), settings,
            NullLogger<TelegramNotificationService>.Instance), handler);
    }

    private static Func<CancellationToken, Task<HttpResponseMessage>> Status(HttpStatusCode status) =>
        _ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });

    [SkippableFact]
    public async Task Notify_Accepted_IsSent_WithTheMessage()
    {
        var (service, requests) = Notifier(Status(HttpStatusCode.OK));

        (await service.NotifyPackagePublished(1)).Should().Be(TelegramOutcome.Sent);

        var (url, body) = requests.Received.Should().ContainSingle().Subject;
        url.Should().Be("https://api.telegram.org/bottest-token/sendMessage");
        WebUtility.UrlDecode(body).Should().Contain("chat_id=@test_channel")
            .And.Contain("Опубліковано: <a href=\"https://questions.com.ua/package/1\">Кубок</a> [Що?Де?Коли?]");
    }

    [SkippableTheory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Notify_Refused_IsFailed_AndNotRetried(HttpStatusCode status)
    {
        var (service, requests) = Notifier(Status(status));

        (await service.NotifyPackagePublished(1)).Should().Be(TelegramOutcome.Failed);
        requests.Received.Should().ContainSingle();
    }

    [SkippableFact]
    public async Task Notify_Unreachable_IsFailed()
    {
        var (service, _) = Notifier(_ => throw new HttpRequestException("No route"));

        (await service.NotifyPackagePublished(1)).Should().Be(TelegramOutcome.Failed);
    }

    [SkippableFact]
    public async Task Notify_WithoutAnAnswer_IsFailed_AfterItsOwnTimeout()
    {
        var (service, requests) = Notifier(async ct =>
        {
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        service.Timeout.Should().Be(TimeSpan.FromSeconds(10), "a proxy or an MCP client gives up long before HttpClient's 100 seconds");
        service.Timeout = TimeSpan.FromMilliseconds(100);

        (await service.NotifyPackagePublished(1).WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(TelegramOutcome.Failed);
        requests.Received.Should().ContainSingle();
    }

    [SkippableTheory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Notify_WithoutAToken_IsNotConfigured_AndSendsNothing(string botToken)
    {
        var (service, requests) = Notifier(Status(HttpStatusCode.OK), botToken);

        (await service.NotifyPackagePublished(1)).Should().Be(TelegramOutcome.NotConfigured);
        requests.Received.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Notify_AboutAMissingPackage_IsFailed_AndSendsNothing()
    {
        var (service, requests) = Notifier(Status(HttpStatusCode.OK));

        (await service.NotifyPackagePublished(404)).Should().Be(TelegramOutcome.Failed);
        requests.Received.Should().BeEmpty();
    }

    private sealed class TestHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<(string Url, string Body)> Received { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Received.Add((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            return await answer(cancellationToken);
        }
    }
}
