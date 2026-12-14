using System.Net;
using System.Text;
using Microsoft.Extensions.Options;

namespace QuestionsHub.Blazor.Infrastructure.Results.GoogleSheets;

/// <summary>A downloaded sheet tab: the CSV text, the «{document} - {tab}» title, and the public link to show.</summary>
public sealed record GoogleSheetsTab(string Csv, string? Title, string DisplayUrl);

/// <summary>
/// Downloads one tab of a public Google Sheet as CSV — anonymously, through the export endpoint. The URL is built
/// from the parsed spreadsheet id and gid only, never from user input. The tab title comes from the response's
/// Content-Disposition file name («ШЛ26О Результати і пакет - Коло 5.csv»), so no second request is needed.
/// Throws <see cref="ResultsLoadException"/> with a user-facing message on any failure.
/// </summary>
public class GoogleSheetsResultsClient(
    IHttpClientFactory httpClientFactory,
    IOptions<ResultsOptions> options)
{
    /// <summary>A results tab is ~50 KB; anything far bigger is not one.</summary>
    public const int MaxBytes = 5 * 1024 * 1024;

    public async Task<GoogleSheetsTab> Load(string spreadsheetId, string gid, CancellationToken cancellationToken = default)
    {
        var baseUrl = options.Value.GoogleSheetsBaseUrl.TrimEnd('/');
        var url = $"{baseUrl}/spreadsheets/d/{spreadsheetId}/export?format=csv&gid={gid}";
        var client = httpClientFactory.CreateClient(PackageResultsServiceExtensions.HttpClientName);
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new ResultsLoadException("Таблицю або вкладку не знайдено — перевірте посилання.");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new ResultsLoadException("Таблиця недоступна — відкрийте доступ «Усі, хто має посилання» (перегляд).");
            }

            if (!response.IsSuccessStatusCode)
            {
                // An error page (503, 429) is HTML too — status first, so it isn't mistaken for a private sheet.
                // Only a throttle or a server error is worth retrying; another 4xx means the link is wrong.
                var status = (int)response.StatusCode;
                throw new ResultsLoadException(status == 429 || status >= 500
                    ? $"Google Таблиці повернули помилку (HTTP {status}) — спробуйте пізніше."
                    : $"Google Таблиці не віддали вкладку (HTTP {status}) — перевірте посилання.");
            }

            if (response.Content.Headers.ContentType?.MediaType == "text/html")
            {
                // A private sheet answers 200 with Google's sign-in page instead of the CSV
                throw new ResultsLoadException("Таблиця недоступна — відкрийте доступ «Усі, хто має посилання» (перегляд).");
            }

            if (response.Content.Headers.ContentLength > MaxBytes)
            {
                throw new ResultsLoadException("Вкладка завелика для таблиці результатів.");
            }

            var csv = await ReadCapped(response.Content, cancellationToken);
            return new GoogleSheetsTab(csv, TitleOf(response), $"{baseUrl}/spreadsheets/d/{spreadsheetId}/edit#gid={gid}");
        }
        // A cancellation by the caller propagates as such; a TaskCanceledException without it is the client timeout
        catch (Exception ex) when (ex is HttpRequestException or IOException
                                   || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ResultsLoadException("Не вдалося з'єднатися з Google Таблицями — спробуйте пізніше.", ex);
        }
    }

    private static async Task<string> ReadCapped(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
            {
                throw new ResultsLoadException("Вкладка завелика для таблиці результатів.");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>«ШЛ26О Результати і пакет - Коло 5» from the attachment file name, or null.</summary>
    private static string? TitleOf(HttpResponseMessage response)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        var name = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        name = name.Trim();
        if (name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name.Length > 0 ? name : null;
    }
}
