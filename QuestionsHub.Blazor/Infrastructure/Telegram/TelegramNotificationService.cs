using System.Globalization;
using System.Text;
using System.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure.Telegram;

/// <summary>What became of a post to the Telegram channel.</summary>
public enum TelegramOutcome
{
    /// <summary>The server has no bot token: nothing was sent.</summary>
    NotConfigured,
    /// <summary>Telegram accepted the message.</summary>
    Sent,
    /// <summary>Telegram refused, didn't answer in time or wasn't reached. After a timeout the message may still be there.</summary>
    Failed
}

/// <summary>
/// Sends notifications to a Telegram channel when packages are published.
/// </summary>
public class TelegramNotificationService(
    IDbContextFactory<QuestionsHubDbContext> contextFactory,
    IHttpClientFactory httpClientFactory,
    IOptions<TelegramSettings> settings,
    ILogger<TelegramNotificationService> logger)
{
    /// <summary>The named HTTP client, so that a test host can replace its handler.</summary>
    public const string HttpClientName = "Telegram";

    private readonly TelegramSettings _settings = settings.Value;

    /// <summary>
    /// For the whole notification. <see cref="HttpClient"/> would wait 100 seconds, longer than a proxy or an MCP client.
    /// </summary>
    internal TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Sends a notification about a newly published package to the Telegram channel.
    /// Never throws: a failure is logged and returned.
    /// </summary>
    public async Task<TelegramOutcome> NotifyPackagePublished(int packageId)
    {
        if (string.IsNullOrWhiteSpace(_settings.BotToken))
        {
            logger.LogDebug("Telegram bot token is not configured — skipping notification");
            return TelegramOutcome.NotConfigured;
        }

        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await using var context = await contextFactory.CreateDbContextAsync(timeout.Token);
            var package = await context.Packages
                .Include(p => p.PackageEditors)
                .Include(p => p.Tags)
                .Include(p => p.Tours)
                    .ThenInclude(t => t.Editors)
                .Include(p => p.Tours)
                    .ThenInclude(t => t.Blocks)
                        .ThenInclude(b => b.Editors)
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == packageId, timeout.Token);

            if (package == null)
            {
                logger.LogWarning("Cannot send Telegram notification: package {PackageId} not found", packageId);
                return TelegramOutcome.Failed;
            }

            var message = BuildMessage(package);
            if (!await SendMessage(message, timeout.Token))
                return TelegramOutcome.Failed;

            logger.LogInformation("Telegram notification sent for package {PackageId} \"{Title}\"",
                packageId, package.Title);
            return TelegramOutcome.Sent;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send Telegram notification for package {PackageId}", packageId);
            return TelegramOutcome.Failed;
        }
    }

    /// <summary>
    /// Builds the HTML-formatted Telegram message for a published package.
    /// </summary>
    internal string BuildMessage(Domain.Package package)
    {
        var sb = new StringBuilder();
        var siteUrl = _settings.SiteUrl.TrimEnd('/');

        // Line 1: Опубліковано: <a href="...">Title</a> (18+)
        var packageUrl = $"{siteUrl}/package/{package.Id}";
        var titleText = HtmlEncode(package.Title);
        var has18Plus = package.Tags.Any(t =>
            t.Name.Equals("18+", StringComparison.OrdinalIgnoreCase));

        sb.Append(CultureInfo.InvariantCulture, $"Опубліковано: <a href=\"{packageUrl}\">{titleText}</a>");
        sb.Append(CultureInfo.InvariantCulture, $" [{package.Type.DisplayName()}]");
        if (has18Plus)
        {
            sb.Append(" (18+)");
        }

        // Line 2: Редактори: editor links
        var editors = package.Editors.ToList();
        if (editors.Count > 0)
        {
            sb.AppendLine();
            sb.Append("Редактори: ");

            var editorLinks = editors.Select(e =>
            {
                var editorUrl = $"{siteUrl}/editor/{e.Id}";
                var name = HtmlEncode(e.FullName);
                return $"<a href=\"{editorUrl}\">{name}</a>";
            });

            sb.Append(string.Join(", ", editorLinks));
        }

        return sb.ToString();
    }

    /// <returns>Whether Telegram accepted the message; a refusal is logged.</returns>
    private async Task<bool> SendMessage(string htmlText, CancellationToken ct)
    {
        var url = $"https://api.telegram.org/bot{_settings.BotToken}/sendMessage";

        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["chat_id"] = _settings.ChannelId,
            ["text"] = htmlText,
            ["parse_mode"] = "HTML",
            ["disable_web_page_preview"] = "true"
        });

        using var response = await client.PostAsync(url, content, ct);
        if (response.IsSuccessStatusCode)
            return true;

        var body = await response.Content.ReadAsStringAsync(ct);
        logger.LogWarning(
            "Telegram API returned {StatusCode}: {Body}",
            (int)response.StatusCode, body);
        return false;
    }

    private static string HtmlEncode(string text)
    {
        return HttpUtility.HtmlEncode(text);
    }
}
