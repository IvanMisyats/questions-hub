using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Telegram;
using QuestionsHub.UnitTests.TestInfrastructure;
using Xunit;

namespace QuestionsHub.UnitTests;

public class TelegramNotificationServiceTests : IDisposable
{
    private readonly InMemoryDbContextFactory _dbFactory;
    private readonly TelegramNotificationService _service;

    public TelegramNotificationServiceTests()
    {
        _dbFactory = new InMemoryDbContextFactory();
        var settings = Options.Create(new TelegramSettings
        {
            BotToken = "test-token",
            ChannelId = "@test_channel",
            SiteUrl = "https://questions.com.ua"
        });
        var httpClientFactory = new TestHttpClientFactory();
        var logger = NullLogger<TelegramNotificationService>.Instance;
        _service = new TelegramNotificationService(_dbFactory, httpClientFactory, settings, logger);
    }

    public void Dispose()
    {
        using var context = _dbFactory.CreateDbContext();
        context.Database.EnsureDeleted();
    }

    [Fact]
    public void BuildMessage_BasicPackage_ContainsTitleLink()
    {
        var package = CreatePackage("Турнір ЛУК 2025", id: 42);

        var message = _service.BuildMessage(package);

        message.Should().Contain("<a href=\"https://questions.com.ua/package/42\">Турнір ЛУК 2025</a>");
        message.Should().StartWith("Опубліковано:");
    }

    [Fact]
    public void BuildMessage_PackageWith18PlusTag_Appends18Plus()
    {
        var package = CreatePackage("Дорослий пакет", id: 10,
            tags: [new Tag { Id = 1, Name = "18+" }]);

        var message = _service.BuildMessage(package);

        message.Should().Contain("Дорослий пакет</a> [Що?Де?Коли?] (18+)");
    }

    [Fact]
    public void BuildMessage_ShvagerPackage_ContainsTypeLabel()
    {
        var package = CreatePackage("Швагер-ліга", id: 11);
        package.Type = PackageType.Shvager;

        var message = _service.BuildMessage(package);

        message.Should().Contain("Швагер-ліга</a> [Своя гра]");
    }

    [Fact]
    public void BuildMessage_PackageWithout18PlusTag_NoSuffix()
    {
        var package = CreatePackage("Звичайний пакет", id: 5,
            tags: [new Tag { Id = 1, Name = "Спорт" }]);

        var message = _service.BuildMessage(package);

        message.Should().NotContain("(18+)");
    }

    [Fact]
    public void BuildMessage_WithEditors_ContainsEditorLinks()
    {
        var package = CreatePackage("Пакет", id: 7, sharedEditors: true,
            editors:
            [
                new Author { Id = 65, FirstName = "Андрій", LastName = "Гахун" },
                new Author { Id = 163, FirstName = "Сергій", LastName = "Рева" }
            ]);

        var message = _service.BuildMessage(package);

        message.Should().Contain("Редактори:");
        message.Should().Contain("<a href=\"https://questions.com.ua/editor/65\">Андрій Гахун</a>");
        message.Should().Contain("<a href=\"https://questions.com.ua/editor/163\">Сергій Рева</a>");
    }

    [Fact]
    public void BuildMessage_NoEditors_NoEditorsLine()
    {
        var package = CreatePackage("Пакет без редакторів", id: 1);

        var message = _service.BuildMessage(package);

        message.Should().NotContain("Редактори:");
    }

    [Fact]
    public void BuildMessage_HtmlSpecialCharsInTitle_AreEncoded()
    {
        var package = CreatePackage("Тест <script> & \"цитата\"", id: 3);

        var message = _service.BuildMessage(package);

        message.Should().Contain("Тест &lt;script&gt; &amp; &quot;цитата&quot;</a>");
    }

    [Fact]
    public void BuildMessage_SiteUrlTrailingSlash_Normalized()
    {
        var settings = Options.Create(new TelegramSettings
        {
            BotToken = "test-token",
            ChannelId = "@test",
            SiteUrl = "https://questions.com.ua/"
        });
        var service = new TelegramNotificationService(
            _dbFactory,
            new TestHttpClientFactory(),
            settings,
            NullLogger<TelegramNotificationService>.Instance);

        var package = CreatePackage("Пакет", id: 5);

        var message = service.BuildMessage(package);

        message.Should().Contain("https://questions.com.ua/package/5");
        message.Should().NotContain("https://questions.com.ua//package/5");
    }

    /// <summary>A service over the stored package 1 whose HTTP requests go to <paramref name="answer"/>.</summary>
    private (TelegramNotificationService Service, StubHandler Requests) Notifier(
        Func<CancellationToken, Task<HttpResponseMessage>> answer, string botToken = "test-token")
    {
        using (var context = _dbFactory.CreateDbContext())
        {
            context.Packages.Add(CreatePackage("Кубок"));
            context.SaveChanges();
        }

        var handler = new StubHandler(answer);
        var settings = Options.Create(new TelegramSettings
        {
            BotToken = botToken, ChannelId = "@test_channel", SiteUrl = "https://questions.com.ua"
        });
        return (new TelegramNotificationService(_dbFactory, new TestHttpClientFactory(handler), settings,
            NullLogger<TelegramNotificationService>.Instance), handler);
    }

    private static Func<CancellationToken, Task<HttpResponseMessage>> Status(HttpStatusCode status) =>
        _ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });

    [Fact]
    public async Task Notify_Accepted_IsSent_WithTheMessage()
    {
        var (service, requests) = Notifier(Status(HttpStatusCode.OK));

        (await service.NotifyPackagePublished(1)).Should().Be(TelegramOutcome.Sent);

        var (url, body) = requests.Received.Should().ContainSingle().Subject;
        url.Should().Be("https://api.telegram.org/bottest-token/sendMessage");
        WebUtility.UrlDecode(body).Should().Contain("chat_id=@test_channel")
            .And.Contain("Опубліковано: <a href=\"https://questions.com.ua/package/1\">Кубок</a> [Що?Де?Коли?]");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Notify_Refused_IsFailed_AndNotRetried(HttpStatusCode status)
    {
        var (service, requests) = Notifier(Status(status));

        (await service.NotifyPackagePublished(1)).Should().Be(TelegramOutcome.Failed);
        requests.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task Notify_Unreachable_IsFailed()
    {
        var (service, _) = Notifier(_ => throw new HttpRequestException("No route"));

        (await service.NotifyPackagePublished(1)).Should().Be(TelegramOutcome.Failed);
    }

    [Fact]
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

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Notify_WithoutAToken_IsNotConfigured_AndSendsNothing(string botToken)
    {
        var (service, requests) = Notifier(Status(HttpStatusCode.OK), botToken);

        (await service.NotifyPackagePublished(1)).Should().Be(TelegramOutcome.NotConfigured);
        requests.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Notify_AboutAMissingPackage_IsFailed_AndSendsNothing()
    {
        var (service, requests) = Notifier(Status(HttpStatusCode.OK));

        (await service.NotifyPackagePublished(404)).Should().Be(TelegramOutcome.Failed);
        requests.Received.Should().BeEmpty();
    }

    private static Package CreatePackage(
        string title,
        int id = 1,
        bool sharedEditors = true,
        List<Author>? editors = null,
        List<Tag>? tags = null)
    {
        return new Package
        {
            Id = id,
            Title = title,
            SharedEditors = sharedEditors,
            PackageEditors = editors ?? [],
            Tags = tags ?? [],
            Tours = [],
            Status = PackageStatus.Published
        };
    }

    /// <summary>
    /// Clients over <paramref name="handler"/>; without one (the message building tests) any request fails.
    /// </summary>
    private sealed class TestHttpClientFactory(HttpMessageHandler? handler = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler ?? new StubHandler(_ => throw new InvalidOperationException("No request expected.")), disposeHandler: false);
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
