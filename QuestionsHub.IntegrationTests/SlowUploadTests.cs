using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Infrastructure.Import;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// An upload that takes longer than the deadline is answered while the client is still sending it. Over a socket to a real
/// Kestrel: whether the answer leaves before the connection closes is what the in-memory test server can't show.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class SlowUploadTests(PostgresFixture database) : IDisposable
{
    private readonly string _files = Path.Combine(Path.GetTempPath(), "qh-slow-upload-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_files)) Directory.Delete(_files, true);
    }

    [SkippableFact]
    public async Task TheClientGetsThe408_WhereverTheBodyIs()
    {
        database.SkipIfUnavailable();
        Directory.CreateDirectory(Path.Combine(_files, "handouts"));
        await using var factory = new QuestionsHubAppFactory(database, configureServices: services =>
        {
            services.PostConfigure<MediaUploadOptions>(options => options.UploadsPath = _files);
            services.PostConfigure<PackageImportOptions>(options => options.AgentUploadTimeout = TimeSpan.FromMilliseconds(300));
        });
        factory.UseKestrel(0);
        factory.StartServer();
        var address = new Uri(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());

        var editor = await TestBrowser.CreateUser(factory, "Editor");
        var package = await TestData.CreatePackage(factory, editor.Id);
        var token = await TestData.CreateToken(factory, editor.Id);
        const string import = "POST /api/v1/manage/imports";
        var media = $"PUT /api/v1/manage/packages/{package.Id}/questions/{package.Tours[0].Questions[0].Id}/media/handout";

        // A file is copied to a buffer and a field is read as text; Kestrel reads a body with a length and a chunked one differently
        foreach (var (request, part, chunked) in new[]
                 {
                     (import, "name=\"file\"; filename=\"a.qhub\"", false), (import, "name=\"gameType\"", false),
                     (import, "name=\"file\"; filename=\"a.qhub\"", true),
                     (media, "name=\"file\"; filename=\"a.png\"", false), (media, "name=\"summary\"", false),
                     (media, "name=\"file\"; filename=\"a.png\"", true)
                 })
        {
            var answer = await SendSlowly(address, request, token, part, chunked);
            answer.Should().StartWith("HTTP/1.1 408 ", $"{request}, {part}, chunked: {chunked}")
                .And.Contain("Content-Type: application/json; charset=utf-8")
                .And.Contain("""{"error":"The upload took too long."}""");
        }

        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().PackageImportJobs.AnyAsync(j => j.OwnerId == editor.Id))
            .Should().BeFalse("an upload that was cut off is no import");
    }

    /// <summary>
    /// Starts a multipart body with one part and goes on sending it byte by byte, as a slow connection does. Returns what the
    /// server has answered by the end of the JSON or of the connection.
    /// </summary>
    private static async Task<string> SendSlowly(Uri address, string request, string token, string part, bool chunked)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(address.Host, address.Port, timeout.Token);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"{request} HTTP/1.1\r\nHost: {address.Authority}\r\nAuthorization: Bearer {token}\r\n" +
            $"Content-Type: multipart/form-data; boundary=b\r\n{(chunked ? "Transfer-Encoding: chunked" : "Content-Length: 1000000")}\r\n\r\n"),
            timeout.Token);
        await stream.WriteAsync(Body($"--b\r\nContent-Disposition: form-data; {part}\r\n\r\n"), timeout.Token);

        using var answered = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var sending = Trickle(stream, Body("x"), answered.Token);
        var answer = new StringBuilder();
        try
        {
            var buffer = new byte[4096];
            while (!answer.ToString().Contains('}') && await stream.ReadAsync(buffer, timeout.Token) is > 0 and var read)
                answer.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }
        catch (IOException ex)
        {
            answer.Append(ex.Message);
        }

        await answered.CancelAsync();
        await sending;
        return answer.ToString();

        byte[] Body(string text) => Encoding.ASCII.GetBytes(chunked ? $"{text.Length:x}\r\n{text}\r\n" : text);
    }

    private static async Task Trickle(NetworkStream stream, byte[] bytes, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await stream.WriteAsync(bytes, ct);
                await Task.Delay(20, ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // Answered, or the server has closed the connection
        }
    }
}
