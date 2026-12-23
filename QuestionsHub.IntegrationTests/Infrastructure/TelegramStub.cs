using System.Collections.Concurrent;
using System.Net;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Infrastructure.Telegram;

namespace QuestionsHub.IntegrationTests.Infrastructure;

/// <summary>
/// Stands in for the Telegram API in one host: records the messages and answers with <see cref="Answer"/>. Without it a test
/// host has no bot token and no network behind the Telegram client (<see cref="QuestionsHubAppFactory"/>).
/// </summary>
public sealed class TelegramStub : HttpMessageHandler
{
    private readonly ConcurrentQueue<string> _messages = new();

    /// <summary>The text of every message received, in order.</summary>
    public IReadOnlyList<string> Messages => [.. _messages];

    /// <summary>Runs for each message; 200 by default.</summary>
    public Func<CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } =
        _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

    /// <summary>Gives the host a bot token and puts the stub behind the Telegram client.</summary>
    public void Register(IServiceCollection services)
    {
        services.PostConfigure<TelegramSettings>(settings => settings.BotToken = "test-token");
        services.AddHttpClient(TelegramNotificationService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => this);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
        _messages.Enqueue(form["text"]!);
        return await Answer(cancellationToken);
    }
}

/// <summary>The Telegram client's handler in every test host by default: a test must never reach the real channel.</summary>
public sealed class NoTelegram : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("A test tried to post to Telegram without a TelegramStub.");
}
