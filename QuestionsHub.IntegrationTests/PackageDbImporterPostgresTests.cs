using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.Blazor.Infrastructure.Import;
using QuestionsHub.Blazor.Infrastructure.Media;
using QuestionsHub.Blazor.Utils;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// PackageDbImporter: a ParseResult becomes rows of a package, its authors, tags and media.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PackageDbImporterPostgresTests(PostgresFixture database) : IDisposable
{
    private const string OwnerId = "test-owner-id";

    private readonly PostgresContexts _dbFactory = database.EmptyDatabase(OwnerId);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly string _tempDir = Directory.CreateTempSubdirectory("dbimporter_tests_").FullName;

    public void Dispose()
    {
        _cache.Dispose();
        Directory.Delete(_tempDir, recursive: true);
    }

    #region Helpers

    private PackageDbImporter CreateImporter() => new(
        _dbFactory.CreateDbContext(),
        Options.Create(new MediaUploadOptions { UploadsPath = _tempDir, HandoutsFolder = "handouts" }),
        new AuthorService(_dbFactory),
        new TagService(_dbFactory, _cache),
        NullLogger<PackageDbImporter>.Instance,
        _dbFactory);

    private static ParseResult MinimalParseResult(string title = "Тестовий пакет") => new()
    {
        Title = title,
        Tours = new List<TourDto>
        {
            new()
            {
                Number = "1",
                OrderIndex = 0,
                Questions = new List<QuestionDto>
                {
                    new()
                    {
                        Number = "1",
                        Text = "Тестове запитання",
                        Answer = "Тестова відповідь"
                    }
                }
            }
        }
    };

    #endregion

    #region Basic Import

    [SkippableFact]
    public async Task Import_MinimalPackage_CreatesEntities()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();
        var jobId = Guid.NewGuid();

        var package = await importer.Import(parseResult, OwnerId, jobId, _tempDir, CancellationToken.None);

        package.Should().NotBeNull();
        package.Title.Should().Be("Тестовий пакет");
        package.Status.Should().Be(PackageStatus.Draft);
        package.OwnerId.Should().Be(OwnerId);

        // Verify entities via a fresh context
        using var db = _dbFactory.CreateDbContext();
        db.Packages.Should().HaveCount(1);
        db.Tours.Should().HaveCount(1);
        db.Questions.Should().HaveCount(1);
    }

    /// <summary>
    /// Tour numbers go from the document to the database as the parser gives them, and the positions follow them.
    /// </summary>
    [SkippableFact]
    public async Task Import_TourHeadingsInWords_KeepNumbersAndOrder()
    {
        string[] headings = ["Дев'ятий тур", "Десятий тур", "Одинадцятий тур", "П'ятнадцятий тур", "Додатковий тур"];
        var blocks = headings
            .SelectMany((heading, i) => new[] { heading, $"{i + 1}. Питання", "Відповідь: Тест" })
            .Select((text, i) => new DocBlock { Index = i, Text = text })
            .ToList();
        var parseResult = new PackageParser(NullLogger<PackageParser>.Instance).Parse(blocks, []);
        var jobId = Guid.NewGuid();
        using (var seed = _dbFactory.CreateDbContext())
        {
            seed.PackageImportJobs.Add(new PackageImportJob { Id = jobId, OwnerId = OwnerId, InputFileName = "test.docx", InputFilePath = "test.docx" });
            await seed.SaveChangesAsync();
        }

        await CreateImporter().Import(parseResult, OwnerId, jobId, _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var tours = TourOrdering.InOrder(db.Tours.Include(t => t.Questions));
        tours.Select(t => t.Number).Should().Equal("9", "10", "11", "15", "16");
        tours.Select(t => t.OrderIndex).Should().Equal(0, 1, 2, 3, 4);
        tours.Select(t => t.Questions.Single().Number).Should().Equal("1", "2", "3", "4", "5");
        var warnings = JsonSerializer.Deserialize<string[]>(db.PackageImportJobs.Single().WarningsJson!);
        warnings.Should().ContainSingle().Which.Should().Contain("«Додатковий тур»");
    }

    [SkippableFact]
    public async Task Import_SetsDescription_And_Preamble()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();
        parseResult.Description = "Опис пакету";
        parseResult.Preamble = "Преамбула пакету";

        var package = await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        package.Description.Should().Be("Опис пакету");
        package.Preamble.Should().Be("Преамбула пакету");
    }

    [SkippableFact]
    public async Task Import_ShvagerPackage_MapsTypeTitleAndForm()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Type = PackageType.Shvager,
            Title = "Швагер-пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1",
                    Title = "Жереб",
                    OrderIndex = 0,
                    Editors = ["Євген Шляхов"],
                    Questions = new List<QuestionDto>
                    {
                        new()
                        {
                            Number = "10",
                            Text = "Питання за 10",
                            Answer = "Відповідь",
                            Form = "таку назву"
                        }
                    }
                }
            }
        };

        var package = await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        package.Type.Should().Be(PackageType.Shvager);

        using var db = _dbFactory.CreateDbContext();
        var tour = db.Tours.Include(t => t.Editors).Single();
        tour.Title.Should().Be("Жереб");
        tour.Editors.Should().ContainSingle().Which.LastName.Should().Be("Шляхов");

        var question = db.Questions.Single();
        question.Number.Should().Be("10");
        question.AnswerForm.Should().Be("таку назву");
    }

    [SkippableFact]
    public async Task Import_Stage_IsSaved_AndCutTo100WithAWarning()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Type = PackageType.Shvager,
            Title = "Швагер-пакет",
            Tours =
            [
                new TourDto { Number = "1", OrderIndex = 0, Stage = "Етап 1" },
                new TourDto { Number = "2", OrderIndex = 1 },
                new TourDto { Number = "3", OrderIndex = 2, Stage = new string('е', 120) }
            ]
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        db.Tours.OrderBy(t => t.OrderIndex).Select(t => t.Stage).Should().Equal("Етап 1", null, new string('е', 100));
        parseResult.Warnings.Should().ContainSingle(w => w.Contains("Етап теми 3"));
    }

    [SkippableFact]
    public async Task Import_WwwPackage_LeavesTitleAndFormNull()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();

        var package = await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        package.Type.Should().Be(PackageType.Www);

        using var db = _dbFactory.CreateDbContext();
        db.Tours.Single().Title.Should().BeNull();
        db.Questions.Single().AnswerForm.Should().BeNull();
    }

    [SkippableFact]
    public async Task Import_SetsSourceUrl()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();
        parseResult.SourceUrl = "https://example.com/package";

        var package = await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        package.SourceUrl.Should().Be("https://example.com/package");
    }

    [SkippableFact]
    public async Task Import_SetsPlayedDates()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();
        parseResult.PlayedFrom = new DateOnly(2025, 3, 15);
        parseResult.PlayedTo = new DateOnly(2025, 3, 16);

        var package = await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        package.PlayedFrom.Should().Be(new DateOnly(2025, 3, 15));
        package.PlayedTo.Should().Be(new DateOnly(2025, 3, 16));
    }

    [SkippableFact]
    public async Task Import_SetsNumberingMode()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();
        parseResult.NumberingMode = QuestionNumberingMode.PerTour;

        var package = await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        package.NumberingMode.Should().Be(QuestionNumberingMode.PerTour);
    }

    #endregion

    #region SharedEditors & PackageEditors

    [SkippableFact]
    public async Task Import_SharedEditors_CreatesPackageEditors()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();
        parseResult.SharedEditors = true;
        parseResult.PackageEditors = new List<string> { "Іван Місяць", "Андрій Пундор" };

        var package = await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        package.SharedEditors.Should().BeTrue();

        using var db = _dbFactory.CreateDbContext();
        var reloaded = db.Packages.Include(p => p.PackageEditors).First();
        reloaded.PackageEditors.Should().HaveCount(2);
        reloaded.PackageEditors.Select(a => a.FirstName).Should().Contain("Іван");
        reloaded.PackageEditors.Select(a => a.LastName).Should().Contain("Місяць");
    }

    [SkippableFact]
    public async Task Import_SharedEditorsFalse_DoesNotCreatePackageEditors()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();
        parseResult.SharedEditors = false;
        parseResult.PackageEditors = new List<string>(); // empty

        var package = await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        package.SharedEditors.Should().BeFalse();

        using var db = _dbFactory.CreateDbContext();
        var reloaded = db.Packages.Include(p => p.PackageEditors).First();
        reloaded.PackageEditors.Should().BeEmpty();
    }

    #endregion

    #region Tags

    [SkippableFact]
    public async Task Import_Tags_CreatesAndAssociates()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();
        parseResult.Tags = new List<string> { "2025" };

        var package = await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        db.Tags.Should().HaveCount(1);
        db.Tags.First().Name.Should().Be("2025");

        // Verify tag is associated with the package (via join table)
        var reloaded = db.Packages.Include(p => p.Tags).First();
        reloaded.Tags.Should().HaveCount(1);
        reloaded.Tags[0].Name.Should().Be("2025");
    }

    [SkippableFact]
    public async Task Import_MultipleTags_CreatesAll()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();
        parseResult.Tags = new List<string> { "2025", "ЛУК" };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        db.Packages.Include(p => p.Tags).Single().Tags.Select(t => t.Name).Should().BeEquivalentTo("2025", "ЛУК");
        db.Tags.Should().HaveCount(2);
    }

    [SkippableFact]
    public async Task Import_TagsThatDifferInCase_AreOneTag()
    {
        var parseResult = MinimalParseResult();
        parseResult.Tags = ["Лук", "ЛУК"];

        await CreateImporter().Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        db.Packages.Include(p => p.Tags).Single().Tags.Select(t => t.Name).Should().Equal("Лук");
        db.Tags.Should().HaveCount(1);
    }

    [SkippableFact]
    public async Task Import_TagThatCannotBeSaved_IsSkippedWithAWarning_AndTheRestIsImported()
    {
        var parseResult = MinimalParseResult();
        parseResult.Tags = [new string('т', 101), "2025"];

        await CreateImporter().Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        db.Packages.Include(p => p.Tags).Single().Tags.Select(t => t.Name).Should().Equal("2025");
        db.Questions.Should().HaveCount(1);
        parseResult.Warnings.Should().ContainSingle().Which.Should().StartWith("Не вдалося додати тег «ттт").And.EndWith("» — пропущено");
    }

    [SkippableFact]
    public async Task Import_EmptyTagNames_AreIgnored()
    {
        var importer = CreateImporter();
        var parseResult = MinimalParseResult();
        parseResult.Tags = new List<string> { "2025", "", "  " };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        db.Tags.Select(t => t.Name).Should().Equal("2025");
    }

    #endregion

    #region Tours & Blocks

    /// <summary>
    /// The site shows tours by position, and a visitor expects them by number, whatever the order in the document. The tours
    /// are still created in the order of the document: people new to the site get their ids in it, and pages list them by id.
    /// </summary>
    [SkippableFact]
    public async Task Import_Www_PositionsFollowTheNumbers_IdsTheDocument()
    {
        var parseResult = MinimalParseResult();
        parseResult.Tours =
        [
            Tour("П", TourType.Shootout), Tour("10"), Tour("2"), Tour("Фінал"), Tour("2", preamble: "другий"), Tour("Б"),
            Tour(" 1 "), Tour("0", TourType.Warmup)
        ];

        await CreateImporter().Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var tours = TourOrdering.InOrder(db.Tours.Include(t => t.Questions));
        tours.Select(t => t.OrderIndex).Should().Equal(0, 1, 2, 3, 4, 5, 6, 7);
        tours.Select(t => t.Number).Should().Equal("0", " 1 ", "2", "2", "10", "Б", "Фінал", "П");
        tours.Select(t => t.Preamble).Should().Equal(null, null, null, "другий", null, null, null, null);
        tours.Should().OnlyContain(t => t.Questions.Single().Text == t.Number, "the questions stay with their tour");
        tours.OrderBy(t => t.Id).Select(t => t.Number).Should().Equal("П", "10", "2", "Фінал", "2", "Б", " 1 ", "0");
    }

    [SkippableFact]
    public async Task Import_Shvager_KeepsTheOrderOfTheDocument()
    {
        var parseResult = MinimalParseResult();
        parseResult.Type = PackageType.Shvager;
        parseResult.Tours = [Tour("3"), Tour("1"), Tour("1"), Tour("2")];

        await CreateImporter().Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var tours = TourOrdering.InOrder(db.Tours);
        tours.Select(t => t.OrderIndex).Should().Equal(0, 1, 2, 3);
        tours.Select(t => t.Number).Should().Equal("3", "1", "1", "2");
    }

    [SkippableFact]
    public async Task Import_TourWithBlocks_PositionsRunThroughTheTour()
    {
        static BlockDto Block(int position, params string[] numbers) => new()
        {
            OrderIndex = position,
            Questions = [.. numbers.Select(n => new QuestionDto { Number = n, Text = n, Answer = "Відповідь" })]
        };
        var parseResult = MinimalParseResult();
        parseResult.Tours[0].Questions = [];
        parseResult.Tours[0].Blocks = [Block(0, "1", "2"), Block(1, "3"), Block(2, "4", "5")];

        await CreateImporter().Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var questions = db.Questions.Include(q => q.Block).OrderBy(q => q.OrderIndex).ToList();
        questions.Select(q => q.OrderIndex).Should().Equal(0, 1, 2, 3, 4);
        questions.Select(q => q.Number).Should().Equal("1", "2", "3", "4", "5");
        questions.Select(q => q.Block!.OrderIndex).Should().Equal(0, 0, 1, 2, 2);
    }

    private static TourDto Tour(string number, TourType type = TourType.Regular, string? preamble = null) => new()
    {
        Number = number,
        Type = type,
        Preamble = preamble,
        Questions = [new QuestionDto { Number = "1", Text = number, Answer = "Відповідь" }]
    };

    [SkippableFact]
    public async Task Import_MultipleTours_CreatesCorrectStructure()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Questions = new List<QuestionDto>
                    {
                        new() { Number = "1", Text = "Q1", Answer = "A1" },
                        new() { Number = "2", Text = "Q2", Answer = "A2" }
                    }
                },
                new()
                {
                    Number = "2", OrderIndex = 1,
                    Questions = new List<QuestionDto>
                    {
                        new() { Number = "1", Text = "Q3", Answer = "A3" }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        db.Tours.Should().HaveCount(2);
        db.Questions.Should().HaveCount(3);

        var tour1 = db.Tours.Include(t => t.Questions).First(t => t.Number == "1");
        tour1.Questions.Should().HaveCount(2);
        tour1.OrderIndex.Should().Be(0);

        var tour2 = db.Tours.Include(t => t.Questions).First(t => t.Number == "2");
        tour2.Questions.Should().HaveCount(1);
        tour2.OrderIndex.Should().Be(1);
    }

    [SkippableFact]
    public async Task Import_WarmupTour_SetsIsWarmup()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "0", OrderIndex = 0, Type = TourType.Warmup,
                    Questions = new List<QuestionDto>
                    {
                        new() { Number = "1", Text = "Розминка", Answer = "Так" }
                    }
                },
                new()
                {
                    Number = "1", OrderIndex = 1,
                    Questions = new List<QuestionDto>
                    {
                        new() { Number = "1", Text = "Q1", Answer = "A1" }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var warmup = db.Tours.First(t => t.Number == "0");
        warmup.Type.Should().Be(TourType.Warmup);

        var regular = db.Tours.First(t => t.Number == "1");
        regular.Type.Should().Be(TourType.Regular);
    }

    [SkippableFact]
    public async Task Import_TourWithBlocks_CreatesBlockEntities()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Blocks = new List<BlockDto>
                    {
                        new()
                        {
                            Name = "Фізики", OrderIndex = 0,
                            Questions = new List<QuestionDto>
                            {
                                new() { Number = "1", Text = "Q1", Answer = "A1" },
                                new() { Number = "2", Text = "Q2", Answer = "A2" }
                            }
                        },
                        new()
                        {
                            Name = "Лірики", OrderIndex = 1,
                            Questions = new List<QuestionDto>
                            {
                                new() { Number = "3", Text = "Q3", Answer = "A3" }
                            }
                        }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        db.Blocks.Should().HaveCount(2);
        db.Questions.Should().HaveCount(3);

        var block1 = db.Blocks.Include(b => b.Questions).First(b => b.Name == "Фізики");
        block1.OrderIndex.Should().Be(0);
        block1.Questions.Should().HaveCount(2);

        var block2 = db.Blocks.Include(b => b.Questions).First(b => b.Name == "Лірики");
        block2.OrderIndex.Should().Be(1);
        block2.Questions.Should().HaveCount(1);
    }

    [SkippableFact]
    public async Task Import_TourPreamble_SetsPreambleOnTour()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Preamble = "Тестувала: Марія Іваненко",
                    Questions = new List<QuestionDto>
                    {
                        new() { Number = "1", Text = "Q1", Answer = "A1" }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        db.Tours.First().Preamble.Should().Be("Тестувала: Марія Іваненко");
    }

    [SkippableFact]
    public async Task Import_TourEditors_CreatesAuthorEntities()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Editors = new List<string> { "Іван Місяць" },
                    Questions = new List<QuestionDto>
                    {
                        new() { Number = "1", Text = "Q1", Answer = "A1" }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var tour = db.Tours.Include(t => t.Editors).First();
        tour.Editors.Should().HaveCount(1);
        tour.Editors[0].FirstName.Should().Be("Іван");
        tour.Editors[0].LastName.Should().Be("Місяць");
    }

    #endregion

    #region Question Fields

    [SkippableFact]
    public async Task Import_QuestionAllFields_SetsCorrectly()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Questions = new List<QuestionDto>
                    {
                        new()
                        {
                            Number = "7",
                            HostInstructions = "Вказівка ведучому",
                            HandoutText = "Роздатка",
                            Text = "Основне запитання",
                            Answer = "Правильна відповідь",
                            AcceptedAnswers = "За змістом",
                            RejectedAnswers = "Неправильні",
                            Comment = "Пояснення",
                            Source = "https://uk.wikipedia.org",
                            Authors = new List<string> { "Іван Місяць" }
                        }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var q = db.Questions.Include(q => q.Authors).First();
        q.Number.Should().Be("7");
        q.HostInstructions.Should().Be("Вказівка ведучому");
        q.HandoutText.Should().Be("Роздатка");
        q.Text.Should().Be("Основне запитання");
        q.Answer.Should().Be("Правильна відповідь");
        q.AcceptedAnswers.Should().Be("За змістом");
        q.RejectedAnswers.Should().Be("Неправильні");
        q.Comment.Should().Be("Пояснення");
        q.Source.Should().Be("https://uk.wikipedia.org");
        q.Authors.Should().HaveCount(1);
        q.Authors[0].FirstName.Should().Be("Іван");
    }

    [SkippableFact]
    public async Task Import_QuestionOrderIndex_IsSequential()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Questions = new List<QuestionDto>
                    {
                        new() { Number = "1", Text = "Q1", Answer = "A1" },
                        new() { Number = "2", Text = "Q2", Answer = "A2" },
                        new() { Number = "3", Text = "Q3", Answer = "A3" }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var questions = db.Questions.OrderBy(q => q.OrderIndex).ToList();
        questions.Select(q => q.OrderIndex).Should().BeEquivalentTo(new[] { 0, 1, 2 });
    }

    [SkippableFact]
    public async Task Import_BlockQuestionsOrderIndex_IsGloballySequentialWithinTour()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Blocks = new List<BlockDto>
                    {
                        new()
                        {
                            Name = "A", OrderIndex = 0,
                            Questions = new List<QuestionDto>
                            {
                                new() { Number = "1", Text = "Q1", Answer = "A1" },
                                new() { Number = "2", Text = "Q2", Answer = "A2" }
                            }
                        },
                        new()
                        {
                            Name = "B", OrderIndex = 1,
                            Questions = new List<QuestionDto>
                            {
                                new() { Number = "3", Text = "Q3", Answer = "A3" }
                            }
                        }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var questions = db.Questions.OrderBy(q => q.OrderIndex).ToList();
        questions.Select(q => q.OrderIndex).Should().BeEquivalentTo(new[] { 0, 1, 2 });
    }

    #endregion

    #region Asset URL Fallback

    [SkippableFact]
    public async Task Import_HandoutAssetUrl_UsedAsFallbackWhenNoLocalFile()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Questions = new List<QuestionDto>
                    {
                        new()
                        {
                            Number = "1",
                            Text = "Q1",
                            Answer = "A1",
                            HandoutAssetUrl = "https://example.com/image.png"
                        }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var q = db.Questions.First();
        q.HandoutUrl.Should().Be("https://example.com/image.png");
    }

    [SkippableFact]
    public async Task Import_CommentAssetUrl_UsedAsFallbackWhenNoLocalFile()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Questions = new List<QuestionDto>
                    {
                        new()
                        {
                            Number = "1",
                            Text = "Q1",
                            Answer = "A1",
                            CommentAssetUrl = "https://example.com/comment.jpg"
                        }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var q = db.Questions.First();
        q.CommentAttachmentUrl.Should().Be("https://example.com/comment.jpg");
    }

    [SkippableFact]
    public async Task Import_LocalAssetFile_CopiedToHandoutsFolder()
    {
        // Create a local asset file
        var handoutsPath = Path.Combine(_tempDir, "handouts");
        Directory.CreateDirectory(handoutsPath);

        var assetFileName = "test_image.png";
        var assetPath = Path.Combine(_tempDir, assetFileName);
        await File.WriteAllBytesAsync(assetPath, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Questions = new List<QuestionDto>
                    {
                        new()
                        {
                            Number = "1",
                            Text = "Q1",
                            Answer = "A1",
                            HandoutAssetFileName = assetFileName
                        }
                    }
                }
            }
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var q = db.Questions.First();
        q.HandoutUrl.Should().MatchRegex("^/media/[0-9a-f]{64}[.]png$", "imported assets get a fresh random name");
        File.Exists(Path.Combine(handoutsPath, q.HandoutUrl!["/media/".Length..])).Should().BeTrue();
        File.Exists(Path.Combine(handoutsPath, assetFileName)).Should().BeFalse();
    }

    [SkippableFact]
    public async Task Import_AssetWithTheNameOfExistingMedia_DoesNotOverwriteIt()
    {
        var handoutsPath = Path.Combine(_tempDir, "handouts");
        Directory.CreateDirectory(handoutsPath);
        var existing = Path.Combine(handoutsPath, "victim.png");
        await File.WriteAllBytesAsync(existing, [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "victim.png"), [9, 9, 9, 9]);

        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours =
            [
                new() { Number = "1", OrderIndex = 0, Questions = [new() { Number = "1", Text = "Q1", Answer = "A1", HandoutAssetFileName = "victim.png" }] }
            ]
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        (await File.ReadAllBytesAsync(existing)).Should().Equal(1, 2, 3);
        using var db = _dbFactory.CreateDbContext();
        db.Questions.First().HandoutUrl.Should().NotBe("/media/victim.png");
    }

    [SkippableFact]
    public async Task Import_AssetReferencedByManyQuestions_IsStoredOnce()
    {
        var handoutsPath = Path.Combine(_tempDir, "handouts");
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "theme.png"), [1, 2, 3]);

        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours =
            [
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Questions =
                    [
                        new() { Number = "1", Text = "Q1", Answer = "A1", HandoutAssetFileName = "theme.png" },
                        new() { Number = "2", Text = "Q2", Answer = "A2", HandoutAssetFileName = "theme.png", CommentAssetFileName = "theme.png" }
                    ]
                }
            ]
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        var urls = db.Questions.AsEnumerable().SelectMany(q => new[] { q.HandoutUrl, q.CommentAttachmentUrl }).OfType<string>().Distinct().ToList();
        urls.Should().ContainSingle();
        Directory.GetFiles(handoutsPath).Should().ContainSingle();
    }

    [SkippableTheory]
    [InlineData("../outside.png")]
    [InlineData("drawing.svg")]
    public async Task Import_UnsafeAssetName_IsSkipped(string name)
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours =
            [
                new() { Number = "1", OrderIndex = 0, Questions = [new() { Number = "1", Text = "Q1", Answer = "A1", HandoutAssetFileName = name }] }
            ]
        };

        await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        using var db = _dbFactory.CreateDbContext();
        db.Questions.First().HandoutUrl.Should().BeNull();
    }

    #endregion

    #region TotalQuestions

    [SkippableFact]
    public async Task Import_TotalQuestions_SetCorrectly()
    {
        var importer = CreateImporter();
        var parseResult = new ParseResult
        {
            Title = "Пакет",
            Tours = new List<TourDto>
            {
                new()
                {
                    Number = "1", OrderIndex = 0,
                    Questions = new List<QuestionDto>
                    {
                        new() { Number = "1", Text = "Q1", Answer = "A1" },
                        new() { Number = "2", Text = "Q2", Answer = "A2" }
                    }
                },
                new()
                {
                    Number = "2", OrderIndex = 1,
                    Questions = new List<QuestionDto>
                    {
                        new() { Number = "1", Text = "Q3", Answer = "A3" }
                    }
                }
            }
        };

        var package = await importer.Import(parseResult, OwnerId, Guid.NewGuid(), _tempDir, CancellationToken.None);

        package.TotalQuestions.Should().Be(3);
    }

    #endregion
}
