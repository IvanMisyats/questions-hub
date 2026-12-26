using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.AgentApi;
using QuestionsHub.Blazor.Infrastructure.AgentApi.Changesets;
using QuestionsHub.Blazor.Infrastructure.Api;
using QuestionsHub.Blazor.Infrastructure.Import;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.Blazor.Infrastructure.Results;
using QuestionsHub.Blazor.Infrastructure.Training;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;
using Tag = QuestionsHub.Blazor.Domain.Tag;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// One definition of order: every page takes the order of tours and questions from the positions, and whatever changes a
/// package's structure leaves positions 0..n-1 in the order of display — tours with the warmup first and the shootout last,
/// questions through the whole tour, block after block, those outside a block last.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PackageOrderPostgresTests(PostgresFixture database) : IDisposable
{
    private readonly string _uploads = Path.Combine(Path.GetTempPath(), "qh-order-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_uploads))
            Directory.Delete(_uploads, true);
    }

    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        Directory.CreateDirectory(Path.Combine(_uploads, "handouts"));
        return new QuestionsHubAppFactory(database, configureServices: services =>
        {
            services.PostConfigure<MediaUploadOptions>(o => o.UploadsPath = _uploads);
            foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType == typeof(PackageImportBackgroundService)).ToArray())
                services.Remove(descriptor);
        });
    }

    private static async Task<T> With<TService, T>(QuestionsHubAppFactory factory, Func<TService, Task<T>> action) where TService : notnull
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private static Task<int> Change(QuestionsHubAppFactory factory, Func<QuestionsHubDbContext, Task> change) =>
        With<QuestionsHubDbContext, int>(factory, async db =>
        {
            await change(db);
            return await db.SaveChangesAsync();
        });

    private static Question Q(string text, int position, Block? block = null) =>
        new() { OrderIndex = position, Number = "?", Text = text, Answer = "Відповідь", Block = block };

    [SkippableFact]
    public async Task EveryReader_GoesByPosition_WhateverTheNumbersAndIdsSay()
    {
        await using var factory = CreateFactory();
        // Saved first, so that ids and positions disagree too
        Block last = new() { OrderIndex = 1, Name = "Останній" }, first = new() { OrderIndex = 0, Name = "Перший" };
        var author = new Author { FirstName = "Порядок", LastName = Guid.NewGuid().ToString("N")[..12] };
        var package = new Package
        {
            Title = "Порядок сторінок", Status = PackageStatus.Published, NumberingMode = QuestionNumberingMode.Manual, TotalQuestions = 8,
            Tours =
            [
                new Tour { OrderIndex = 2, Number = "1", Questions = [Q("7", 1), Q("6", 0)] },
                new Tour { OrderIndex = 0, Number = "10", Questions = [Q("1", 0)] },
                new Tour { OrderIndex = 1, Number = "2", Blocks = [last, first] },
                new Tour { OrderIndex = 3, Number = "0", Type = TourType.Shootout, Questions = [Q("8", 0)] }
            ]
        };
        await Change(factory, async db =>
        {
            db.Packages.Add(package);
            await db.SaveChangesAsync();
            package.Tours[2].Questions.AddRange([Q("5", 3), Q("4", 2, last), Q("3", 1, first), Q("2", 0, first)]);
        });
        await Change(factory, async db =>
        {
            db.Authors.Add(author);
            foreach (var question in await db.Questions.Include(q => q.Authors).Where(q => q.Tour.PackageId == package.Id).ToListAsync())
                question.Authors.Add(author);
        });
        var expected = package.Tours.SelectMany(t => t.Questions).OrderBy(q => q.Text).Select(q => q.Id).ToList();
        expected.Should().HaveCount(8).And.NotBeInAscendingOrder();

        // Question i is taken by i teams, so the statistics tell which question got which column of the table
        const int regular = 7;
        await With<PackageResultsService, ResultsSource>(factory, s => s.UploadSource(package.Id, JsonSerializer.SerializeToElement(new
        {
            format = "qh-results/1",
            title = "Кубок",
            questions = Enumerable.Range(1, regular).Select(i => new { name = $"{i}", kind = "regular" }),
            teams = Enumerable.Range(1, regular).Select(team => new
            {
                name = $"Команда {team}",
                points = regular - team + 1,
                answers = Enumerable.Range(1, regular).Select(i => i >= team ? 1 : 0)
            })
        })));

        using var browser = TestBrowser.Create(factory);
        QuestionIds(await browser.GetStringAsync($"/package/{package.Id}"), "id=\"question-").Should().Equal(expected);
        QuestionIds(await browser.GetStringAsync($"/package/{package.Id}/results"), $"href=\"/package/{package.Id}#question-")
            .Should().Equal(expected.Take(regular));
        QuestionIds(await browser.GetStringAsync($"/editor/{author.Id}?view=questions"), "id=\"question-").Should().Equal(expected);

        var stats = await With<QuestionsHubDbContext, Dictionary<int, int>>(factory, db => db.QuestionStats.AsNoTracking()
            .Where(s => s.Question.Tour.PackageId == package.Id).ToDictionaryAsync(s => s.QuestionId, s => s.CorrectCount));
        expected.Take(regular).Select(id => stats[id]).Should().Equal(Enumerable.Range(1, regular));

        var admin = new PackageAccessContext(IsAdmin: true, IsEditor: false, HasVerifiedEmail: true, UserId: await TestData.AdminId(factory));
        await With<TrainingService, LockResult>(factory, s => s.Lock(admin, expected[3], ["відповідь"], TrainingTimer.Regular, false));
        (await With<TrainingService, TrainingSession?>(factory, s => s.GetSession(admin, package.Id)))!
            .Order.Select(q => q.QuestionId).Should().Equal(expected);

        var (_, apiKey) = await With<ApiKeyService, (ApiClient, string)>(factory, s => s.Create("order"));
        browser.DefaultRequestHeaders.Add(ApiKeyAuthenticationOptions.HeaderName, apiKey);
        using var api = JsonDocument.Parse(await browser.GetStringAsync($"/api/v1/packages/{package.Id}"));
        api.RootElement.GetProperty("tours").EnumerateArray()
            .SelectMany(t => t.GetProperty("blocks").EnumerateArray().Append(t))
            .SelectMany(container => container.GetProperty("questions").EnumerateArray())
            .Select(q => q.GetProperty("id").GetInt32())
            .Should().Equal(expected);
    }

    /// <summary>The read of the public page and of the editor: everything they show, whatever order the rows were saved in.</summary>
    [SkippableFact]
    public async Task LoadSorted_ReadsEveryLevel_InOrder()
    {
        await using var factory = CreateFactory();
        static Author Person(string name) => new() { FirstName = name, LastName = Guid.NewGuid().ToString("N")[..12] };
        Author[] people = [Person("Перша"), Person("Друга"), Person("Третя")];
        Tag[] tags = [new() { Name = Guid.NewGuid().ToString("N") }, new() { Name = Guid.NewGuid().ToString("N") }];
        Block last = new() { OrderIndex = 1, Name = "Останній" }, first = new() { OrderIndex = 0, Name = "Перший" };
        var package = new Package
        {
            Title = "Читання", Status = PackageStatus.Draft,
            Tours = [new Tour { OrderIndex = 1, Number = "2" }, new Tour { OrderIndex = 0, Number = "1", Blocks = [last, first] }]
        };
        await Change(factory, async db =>
        {
            db.AddRange(people);
            db.AddRange(tags);
            db.Packages.Add(package);
            await db.SaveChangesAsync();

            var tour = package.Tours.Single(t => t.Number == "1");
            tour.Questions.AddRange([Q("4", 3), Q("3", 2, last), Q("2", 1, first), Q("1", 0, first)]);
            foreach (var authors in new[] { package.PackageEditors, tour.Editors, first.Editors, tour.Questions[3].Authors })
                authors.AddRange(people.Reverse());
            package.Tags.AddRange(tags.Reverse());
        });

        var read = (await With<QuestionsHubDbContext, Package?>(factory, db => PackageGraph.LoadSorted(db, db.Packages.AsNoTracking(), package.Id)))!;

        var ids = people.Select(a => a.Id).Order().ToList();
        read.PackageEditors.Select(a => a.Id).Should().Equal(ids);
        read.Tags.Select(t => t.Id).Should().Equal(tags.Select(t => t.Id).Order());
        read.Tours.Select(t => t.Number).Should().Equal("1", "2");
        var shown = read.Tours[0];
        shown.Editors.Select(a => a.Id).Should().Equal(ids);
        shown.Blocks.Select(b => b.Name).Should().Equal("Перший", "Останній");
        shown.Blocks[0].Editors.Select(a => a.Id).Should().Equal(ids);
        shown.Questions.Select(q => q.Text).Should().Equal("1", "2", "3", "4");
        shown.Questions[0].Authors.Select(a => a.Id).Should().Equal(ids);
    }

    /// <summary>The ids that follow <paramref name="prefix"/> in the page, each once.</summary>
    private static List<int> QuestionIds(string html, string prefix) =>
        Regex.Matches(html, Regex.Escape(prefix) + "([0-9]+)\"")
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct().ToList();

    [SkippableFact]
    public async Task ChangesetEngine_KeepsThePositions()
    {
        await using var factory = CreateFactory();
        var package = await PackageLayout.Seed(factory, "0[w1] 1[a1 a2 a3] 2[Б1(b1 b2) Б2(b3) b4] П[s1]");
        var ids = package.QuestionIds();
        var (one, two, shootout) = (package.Tours[1].Id, package.Tours[2].Id, package.Tours[3].Id);
        var (b1, b2) = (package.Tours[2].Blocks[0].Id, package.Tours[2].Blocks[1].Id);
        var user = await TestBrowser.CreateUser(factory, "Admin");
        var token = await TestData.CreateToken(factory, user.Id);
        var agent = PersonalAccessTokenAuthenticationHandler.CreatePrincipal(
            (await With<PersonalAccessTokenService, ValidatedToken?>(factory, s => s.Validate(token)))!);

        async Task After(string operations, string expected)
        {
            using var json = JsonDocument.Parse(operations);
            var result = await With<PackageChangesetService, ChangesetResult>(factory, s => s.Execute(agent, package.Id,
                new ChangesetRequest(Guid.NewGuid(), null, null, false, json.RootElement.Clone())));
            result.Status.Should().Be(ChangesetStatus.Ok, result.Error);
            (await PackageLayout.Of(factory, package.Id)).Should().Be(expected);
        }

        await After("""[ { "op": "addTour", "questions": [ { "set": { "text": "c1" } }, { "set": { "text": "c2" } } ] } ]""",
            "0[w1] 1[a1 a2 a3] 2[Б1(b1 b2) Б2(b3) b4] 3[c1 c2] П[s1]");
        await After($$"""[ { "op": "moveTour", "tourId": {{one}}, "position": 9 }, { "op": "moveTour", "tourId": {{shootout}}, "position": 0 } ]""",
            "0[w1] 1[Б1(b1 b2) Б2(b3) b4] 2[c1 c2] 3[a1 a2 a3] П[s1]");
        await After($$"""
            [ { "op": "moveQuestion", "questionId": {{ids["b4"]}}, "tourId": {{two}}, "blockId": {{b1}}, "position": 1 },
              { "op": "moveQuestion", "questionId": {{ids["a3"]}}, "tourId": {{two}}, "blockId": {{b2}}, "position": 0 },
              { "op": "addQuestion", "tourId": {{two}}, "blockId": {{b1}}, "set": { "text": "d" } } ]
            """, "0[w1] 1[Б1(b1 b4 b2 d) Б2(a3 b3)] 2[c1 c2] 3[a1 a2] П[s1]");
        await After($$"""
            [ { "op": "moveBlock", "blockId": {{b2}}, "position": 0 },
              { "op": "addBlock", "tourId": {{two}}, "position": 1, "set": { "name": "Б3" }, "questionIds": [ {{ids["b2"]}}, {{ids["b3"]}} ] },
              { "op": "deleteQuestion", "questionId": {{ids["b4"]}} } ]
            """, "0[w1] 1[Б2(a3) Б3(b3 b2) Б1(b1 d)] 2[c1 c2] 3[a1 a2] П[s1]");
        await After($$"""[ { "op": "setTourType", "tourId": {{one}}, "type": "warmup" }, { "op": "setTourType", "tourId": {{two}}, "type": "shootout" } ]""",
            "0[a1 a2] 1[w1] 2[c1 c2] 3[s1] П[Б2(a3) Б3(b3 b2) Б1(b1 d)]");
        await After($$"""[ { "op": "deleteTour", "tourId": {{one}} } ]""", "1[w1] 2[c1 c2] 3[s1] П[Б2(a3) Б3(b3 b2) Б1(b1 d)]");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_ToursOutOfOrderInTheFile_AreShownByNumber(bool docx)
    {
        await using var factory = CreateFactory();
        var owner = await TestData.AdminId(factory);
        using var file = docx ? Docx() : Qhub();

        var job = await With<PackageImportService, PackageImportJob>(factory, async imports =>
        {
            var queued = await imports.Enqueue(owner, docx ? "order.docx" : "order.qhub", file, file.Length, PackageType.Www);
            await imports.Process(queued.Id, default);
            return queued;
        });

        var packageId = await With<QuestionsHubDbContext, int?>(factory, async db =>
        {
            var done = await db.PackageImportJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
            done.Status.Should().Be(ImportJobStatus.Succeeded, done.ErrorMessage);
            return done.PackageId;
        });
        (await PackageLayout.Of(factory, packageId!.Value, numbered: false)).Should().Be(docx
            ? "0[розминка] 1[перше] 2[друге третє] 10[десяте]"
            : "0[розминка] 1[перше] 2[Б1(друге) Б2(третє четверте)] 10[десяте] Ф[фінал] П[перестрілка]");
    }

    private static MemoryStream Qhub()
    {
        static object Question(string text) => new { number = "1", text, answer = "Відповідь" };
        static object Tour(string number, params string[] texts) =>
            new { number, isWarmup = number == "0", isShootout = number == "П", questions = texts.Select(Question) };
        var package = new
        {
            formatVersion = "1.2",
            gameType = "www",
            title = "Тури не за номерами",
            tours = new[]
            {
                Tour("П", "перестрілка"),
                Tour("Ф", "фінал"),
                Tour("10", "десяте"),
                new
                {
                    number = "2", blocks = new[]
                    {
                        new { name = "Б1", questions = new[] { Question("друге") } },
                        new { name = "Б2", questions = new[] { Question("третє"), Question("четверте") } }
                    }
                },
                Tour("0", "розминка"),
                Tour("1", "перше")
            }
        };
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var json = new StreamWriter(zip.CreateEntry("package.json").Open(), new UTF8Encoding(false)))
            json.Write(JsonSerializer.Serialize(package));
        stream.Position = 0;
        return stream;
    }

    private static MemoryStream Docx()
    {
        static string[] Question(int number, string text) => [$"{number}. {text}", "Відповідь: Відповідь."];
        string[] paragraphs =
        [
            "Тури не за номерами",
            "Тур 10", .. Question(1, "десяте"),
            "Тур 2", .. Question(1, "друге"), .. Question(2, "третє"),
            "Розминка", .. Question(1, "розминка"),
            "Тур 1", .. Question(1, "перше")
        ];
        var stream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document, true))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body(paragraphs.Select(text => new Paragraph(new Run(new Text(text))))));
            main.Document.Save();
        }
        stream.Position = 0;
        return stream;
    }
}
