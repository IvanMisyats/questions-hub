using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// AuthorService: what counts as an author's question or package, whoever looks; merging two authors; deleting one that nothing needs.
/// The searches and the order of the list: <see cref="AuthorListPostgresTests"/>.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class AuthorServicePostgresTests
{
    private readonly PostgresContexts _dbFactory;
    private readonly AuthorService _service;

    public AuthorServicePostgresTests(PostgresFixture database)
    {
        _dbFactory = database.EmptyDatabase("owner");
        _service = new AuthorService(_dbFactory);
    }

    #region Helper Methods

    /// <summary>
    /// Creates a package with the specified number of tours and questions.
    /// </summary>
    private async Task<Package> CreatePackage(
        string title = "Test Package",
        PackageStatus status = PackageStatus.Published,
        int tourCount = 1,
        int questionsPerTour = 3,
        Author? tourEditor = null,
        Author? questionAuthor = null)
    {
        using var context = _dbFactory.CreateDbContext();

        var package = new Package
        {
            Title = title,
            Status = status,
            AccessLevel = PackageAccessLevel.All,
            NumberingMode = QuestionNumberingMode.Global,
            TotalQuestions = tourCount * questionsPerTour,
            Tours = []
        };

        for (int t = 0; t < tourCount; t++)
        {
            var tour = new Tour
            {
                Number = (t + 1).ToString(CultureInfo.InvariantCulture),
                OrderIndex = t,
                Questions = [],
                Editors = [],
                Blocks = []
            };

            // Add tour editor if specified
            if (tourEditor != null)
            {
                // Attach or add the editor
                var existingEditor = await context.Authors.FindAsync(tourEditor.Id);
                if (existingEditor != null)
                {
                    tour.Editors.Add(existingEditor);
                }
                else
                {
                    context.Authors.Add(tourEditor);
                    tour.Editors.Add(tourEditor);
                }
            }

            for (int q = 0; q < questionsPerTour; q++)
            {
                var globalIndex = t * questionsPerTour + q;
                var question = new Question
                {
                    Number = (globalIndex + 1).ToString(CultureInfo.InvariantCulture),
                    OrderIndex = q,
                    Text = $"Question {globalIndex + 1}",
                    Answer = $"Answer {globalIndex + 1}",
                    Authors = []
                };

                // Add question author if specified
                if (questionAuthor != null)
                {
                    var existingAuthor = await context.Authors.FindAsync(questionAuthor.Id);
                    if (existingAuthor != null)
                    {
                        question.Authors.Add(existingAuthor);
                    }
                    else
                    {
                        context.Authors.Add(questionAuthor);
                        question.Authors.Add(questionAuthor);
                    }
                }

                tour.Questions.Add(question);
            }

            package.Tours.Add(tour);
        }

        context.Packages.Add(package);
        await context.SaveChangesAsync();

        return package;
    }

    /// <summary>
    /// Creates an author and saves it to the database.
    /// </summary>
    private async Task<Author> CreateAuthor(string firstName, string lastName)
    {
        using var context = _dbFactory.CreateDbContext();

        var author = new Author
        {
            FirstName = firstName,
            LastName = lastName
        };

        context.Authors.Add(author);
        await context.SaveChangesAsync();

        return author;
    }

    /// <summary>
    /// Creates a PackageAccessContext for anonymous user (can access all public packages).
    /// </summary>
    private static PackageAccessContext CreateAnonymousAccessContext()
    {
        return new PackageAccessContext(
            IsAdmin: false,
            IsEditor: false,
            HasVerifiedEmail: false,
            UserId: null);
    }

    /// <summary>
    /// Creates a PackageAccessContext for admin user (can access all packages).
    /// </summary>
    private static PackageAccessContext CreateAdminAccessContext()
    {
        return new PackageAccessContext(
            IsAdmin: true,
            IsEditor: false,
            HasVerifiedEmail: true,
            UserId: "admin-user-id");
    }

    #endregion

    #region GetAuthorStatistics Tests

    [SkippableFact]
    public async Task GetAuthorStatistics_AuthorWithQuestionsButNotEditor_ReturnsCorrectQuestionCount()
    {
        // Arrange
        // Create an author who will be a question author but NOT an editor
        var questionAuthor = await CreateAuthor("Іван", "Петренко");

        // Create a different author who will be the editor
        var editor = await CreateAuthor("Марія", "Коваленко");

        // Create a published package where:
        // - editor is the tour editor
        // - questionAuthor is the author of all questions
        await CreatePackage(
            title: "Package 1",
            tourCount: 1,
            questionsPerTour: 5,
            tourEditor: editor,
            questionAuthor: questionAuthor);

        var accessContext = CreateAnonymousAccessContext();

        // Act
        var stats = await _service.GetAuthorStatistics(questionAuthor.Id, accessContext);

        // Assert
        stats.Should().NotBeNull();
        stats!.QuestionCount.Should().Be(5, "author should have 5 questions as question author");
        stats.PackageCount.Should().Be(0, "author is not an editor of any package");
    }

    [SkippableFact]
    public async Task GetAuthorStatistics_AuthorIsEditorButNotQuestionAuthor_ReturnsCorrectPackageCount()
    {
        // Arrange
        // Create an author who will be an editor but NOT a question author
        var editor = await CreateAuthor("Олена", "Шевченко");

        // Create a different author who will be the question author
        var questionAuthor = await CreateAuthor("Петро", "Бондаренко");

        // Create a published package where:
        // - editor is the tour editor
        // - questionAuthor is the author of all questions
        await CreatePackage(
            title: "Package 1",
            tourCount: 2,
            questionsPerTour: 3,
            tourEditor: editor,
            questionAuthor: questionAuthor);

        var accessContext = CreateAnonymousAccessContext();

        // Act
        var stats = await _service.GetAuthorStatistics(editor.Id, accessContext);

        // Assert
        stats.Should().NotBeNull();
        stats!.QuestionCount.Should().Be(0, "author is not a question author");
        stats.PackageCount.Should().Be(1, "author is editor of 1 package");
    }

    [SkippableFact]
    public async Task GetAuthorStatistics_AuthorIsBothEditorAndQuestionAuthor_ReturnsBothCounts()
    {
        // Arrange
        // Create an author who will be both editor AND question author
        var author = await CreateAuthor("Андрій", "Мельник");

        // Create a published package where author is both editor and question author
        await CreatePackage(
            title: "Package 1",
            tourCount: 1,
            questionsPerTour: 4,
            tourEditor: author,
            questionAuthor: author);

        var accessContext = CreateAnonymousAccessContext();

        // Act
        var stats = await _service.GetAuthorStatistics(author.Id, accessContext);

        // Assert
        stats.Should().NotBeNull();
        stats!.QuestionCount.Should().Be(4, "author has 4 questions");
        stats.PackageCount.Should().Be(1, "author is editor of 1 package");
    }

    [SkippableFact]
    public async Task GetAuthorStatistics_AuthorWithQuestionsInMultiplePackages_CountsAllQuestions()
    {
        // Arrange
        var questionAuthor = await CreateAuthor("Наталія", "Козак");
        var editor = await CreateAuthor("Василь", "Ткаченко");

        // Create multiple packages with the same question author
        await CreatePackage(
            title: "Package 1",
            tourCount: 1,
            questionsPerTour: 3,
            tourEditor: editor,
            questionAuthor: questionAuthor);

        await CreatePackage(
            title: "Package 2",
            tourCount: 1,
            questionsPerTour: 5,
            tourEditor: editor,
            questionAuthor: questionAuthor);

        await CreatePackage(
            title: "Package 3",
            tourCount: 2,
            questionsPerTour: 2,
            tourEditor: editor,
            questionAuthor: questionAuthor);

        var accessContext = CreateAnonymousAccessContext();

        // Act
        var stats = await _service.GetAuthorStatistics(questionAuthor.Id, accessContext);

        // Assert
        stats.Should().NotBeNull();
        stats!.QuestionCount.Should().Be(3 + 5 + 4, "author has questions in 3 packages: 3 + 5 + 4 = 12");
        stats.PackageCount.Should().Be(0, "author is not an editor");
    }

    [SkippableFact]
    public async Task GetAuthorStatistics_NonExistentAuthor_ReturnsNull()
    {
        // Arrange
        var accessContext = CreateAnonymousAccessContext();

        // Act
        var stats = await _service.GetAuthorStatistics(99999, accessContext);

        // Assert
        stats.Should().BeNull();
    }

    [SkippableFact]
    public async Task GetAuthorStatistics_DraftPackage_NotIncludedInCounts()
    {
        // Arrange
        var questionAuthor = await CreateAuthor("Сергій", "Іваненко");
        var editor = await CreateAuthor("Олексій", "Петров");

        // Create a draft package (not published) with question author
        await CreatePackage(
            title: "Draft Package",
            status: PackageStatus.Draft,
            tourCount: 1,
            questionsPerTour: 3,
            tourEditor: editor,
            questionAuthor: questionAuthor);

        var accessContext = CreateAdminAccessContext(); // Even admin shouldn't see draft in stats

        // Act
        var stats = await _service.GetAuthorStatistics(questionAuthor.Id, accessContext);

        // Assert
        stats.Should().NotBeNull();
        stats!.QuestionCount.Should().Be(0, "questions in draft packages should not be counted");
        stats.PackageCount.Should().Be(0, "author is question author, not editor");
    }

    #endregion

    #region GetAuthorPackages Tests

    [SkippableFact]
    public async Task GetAuthorPackages_AuthorIsNotEditor_ReturnsEmptyList()
    {
        // Arrange
        var questionAuthor = await CreateAuthor("Тетяна", "Романенко");
        var editor = await CreateAuthor("Олег", "Сидоренко");

        await CreatePackage(
            title: "Package 1",
            tourCount: 1,
            questionsPerTour: 3,
            tourEditor: editor,
            questionAuthor: questionAuthor);

        var accessContext = CreateAnonymousAccessContext();

        // Act
        var packages = await _service.GetAuthorPackages(questionAuthor.Id, accessContext);

        // Assert
        packages.Should().BeEmpty("author is not an editor of any package");
    }

    [SkippableFact]
    public async Task GetAuthorPackages_AuthorIsTourEditor_ReturnsPackageWithTourInfo()
    {
        // Arrange
        var editor = await CreateAuthor("Дмитро", "Павленко");

        await CreatePackage(
            title: "Test Package",
            tourCount: 2,
            questionsPerTour: 3,
            tourEditor: editor,
            questionAuthor: null);

        var accessContext = CreateAnonymousAccessContext();

        // Act
        var packages = await _service.GetAuthorPackages(editor.Id, accessContext);

        // Assert
        packages.Should().HaveCount(1);
        packages[0].PackageTitle.Should().Be("Test Package");
        packages[0].IsGlobalEditor.Should().BeFalse();
        packages[0].Tours.Should().HaveCount(2);
    }

    [SkippableFact]
    public async Task GetAuthorPackages_Tours_GoByPosition_AlsoThoseEditedOnlyInABlock()
    {
        var editor = await CreateAuthor("Дмитро", "Павленко");
        using (var context = _dbFactory.CreateDbContext())
        {
            context.Authors.Attach(editor);
            context.Packages.Add(new Package
            {
                Title = "Пакет",
                Status = PackageStatus.Published,
                Tours =
                [
                    new Tour { Number = "2", OrderIndex = 2, Editors = [editor] },
                    new Tour { Number = "П", OrderIndex = 0, Editors = [editor] },
                    new Tour { Number = "1", OrderIndex = 1, Blocks = [new Block { OrderIndex = 0, Editors = [editor] }] }
                ]
            });
            await context.SaveChangesAsync();
        }

        var packages = await _service.GetAuthorPackages(editor.Id, CreateAnonymousAccessContext());

        packages.Should().ContainSingle().Which.Tours.Select(t => t.TourNumber).Should().Equal("П", "1", "2");
    }

    #endregion

    #region GetAuthorsWithCountsPaginated Tests

    [SkippableFact]
    public async Task GetAuthorsWithCountsPaginated_AuthorWithQuestionsButNotEditor_IncludedInList()
    {
        // Arrange
        // This is a regression test for the bug where authors who are question authors
        // but not editors were not showing correct question counts
        var questionAuthor = await CreateAuthor("Юлія", "Кравченко");
        var editor = await CreateAuthor("Роман", "Литвиненко");

        await CreatePackage(
            title: "Package 1",
            tourCount: 1,
            questionsPerTour: 7,
            tourEditor: editor,
            questionAuthor: questionAuthor);

        var accessContext = CreateAnonymousAccessContext();

        // Act
        var result = await _service.GetAuthorsWithCountsPaginated(accessContext);

        // Assert
        var authorInList = result.Items.FirstOrDefault(a => a.Id == questionAuthor.Id);
        authorInList.Should().NotBeNull("author with questions should appear in the list");
        authorInList!.QuestionCount.Should().Be(7, "author should have 7 questions");
        authorInList.PackageCount.Should().Be(0, "author is not an editor");
    }

    private static PackageAccessContext CreateUserAccessContext(
        string userId = "user", bool isEditor = false, bool hasVerifiedEmail = true) =>
        new(IsAdmin: false, IsEditor: isEditor, HasVerifiedEmail: hasVerifiedEmail, UserId: userId);

    private static Author NewAuthor(string lastName) => new() { FirstName = "Автор", LastName = lastName };

    /// <summary>A package with one tour, holding as many questions as there are <paramref name="questionAuthors"/>.</summary>
    private static Package NewPackage(Author[] tourEditors, Author[] questionAuthors, PackageType type = PackageType.Www) => new()
    {
        Title = "Пакет",
        Type = type,
        Status = PackageStatus.Published,
        Tours =
        [
            new Tour
            {
                Number = "1",
                Editors = [.. tourEditors],
                Questions = [.. questionAuthors.Select((a, i) => new Question { OrderIndex = i, Number = $"{i + 1}", Text = "Т", Answer = "В", Authors = [a] })]
            }
        ]
    };

    private async Task Save(params Package[] packages)
    {
        using var context = _dbFactory.CreateDbContext();
        context.Packages.AddRange(packages);
        await context.SaveChangesAsync();
    }

    [SkippableFact]
    public async Task GetAuthorsWithCountsPaginated_SplitsCountsByGameType()
    {
        var author = NewAuthor("Перший");
        await Save(
            NewPackage([author], [author, author]),
            NewPackage([author], [author, author, author], PackageType.Shvager),
            NewPackage([author], [], PackageType.Shvager));

        var result = await _service.GetAuthorsWithCountsPaginated(CreateAnonymousAccessContext());

        result.Items.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            author.Id, author.FullName,
            WwwPackageCount = 1, WwwQuestionCount = 2, ShvagerPackageCount = 2, ShvagerQuestionCount = 3
        });
    }

    [SkippableFact]
    public async Task GetAuthorsWithCountsPaginated_CountsAPackageOnce_HoweverManyOfItsPartsTheAuthorEdited()
    {
        var author = NewAuthor("Перший");
        var package = NewPackage([author], []);
        package.SharedEditors = true;
        package.PackageEditors = [author];
        package.Tours.Add(new Tour { OrderIndex = 1, Number = "2", Editors = [author] });
        package.Tours.Add(new Tour { OrderIndex = 2, Number = "3", Blocks = [new Block { Editors = [author] }, new Block { OrderIndex = 1, Editors = [author] }] });
        await Save(package);

        var result = await _service.GetAuthorsWithCountsPaginated(CreateAnonymousAccessContext());

        result.Items.Should().ContainSingle().Which.WwwPackageCount.Should().Be(1);
    }

    [SkippableFact]
    public async Task GetAuthorsWithCountsPaginated_CountsBlockEditors_AndPackageEditorsOnlyWhenShared()
    {
        var (block, shared, notShared) = (NewAuthor("Блоковий"), NewAuthor("Спільний"), NewAuthor("Зайвий"));
        var withBlock = NewPackage([], []);
        withBlock.Tours[0].Blocks = [new Block { Editors = [block] }];
        var withShared = NewPackage([], []);
        withShared.SharedEditors = true;
        withShared.PackageEditors = [shared];
        var withoutShared = NewPackage([], []);
        withoutShared.PackageEditors = [notShared];
        await Save(withBlock, withShared, withoutShared);

        var result = await _service.GetAuthorsWithCountsPaginated(CreateAnonymousAccessContext());

        result.Items.Select(a => (a.Id, a.PackageCount)).Should().BeEquivalentTo([(block.Id, 1), (shared.Id, 1)]);
    }

    [SkippableTheory]
    [InlineData(PackageStatus.Draft)]
    [InlineData(PackageStatus.Archived)]
    public async Task GetAuthorsWithCountsPaginated_CountsPublishedPackagesOnly_ForAnAdminToo(PackageStatus status)
    {
        var (published, other) = (NewAuthor("Перший"), NewAuthor("Другий"));
        var hidden = NewPackage([published, other], [published, other]);
        hidden.Status = status;
        await Save(NewPackage([published], [published]), hidden);

        var result = await _service.GetAuthorsWithCountsPaginated(CreateAdminAccessContext());

        var author = result.Items.Should().ContainSingle("an author without published content is not listed").Subject;
        (author.Id, author.PackageCount, author.QuestionCount).Should().Be((published.Id, 1, 1));
        result.TotalCount.Should().Be(1);
    }

    /// <summary>The list of authors, the numbers of an author's page and its list of packages, for every way to edit a package.</summary>
    [SkippableTheory]
    [InlineData(PackageStatus.Draft)]
    [InlineData(PackageStatus.Archived)]
    public async Task AuthorListAndPage_ShowPublishedPackagesOnly_ForAnAdminToo(PackageStatus status)
    {
        var (published, hiddenOnly) = (NewAuthor("Перший"), NewAuthor("Другий"));
        var shown = PackagesInEveryRole(published);
        var hidden = PackagesInEveryRole(published, hiddenOnly);
        foreach (var package in hidden)
            package.Status = status;
        await Save([.. shown, .. hidden]);
        var admin = CreateAdminAccessContext();

        var list = await _service.GetAuthorsWithCountsPaginated(admin);
        list.Items.Select(a => (a.Id, a.PackageCount, a.QuestionCount)).Should().Equal((published.Id, 3, 1));

        var statistics = await _service.GetAuthorStatistics(published.Id, admin);
        (statistics!.PackageCount, statistics.QuestionCount).Should().Be((3, 1));
        (await _service.GetAuthorPackages(published.Id, admin)).Select(p => p.PackageId).Should().BeEquivalentTo(shown.Select(p => p.Id));

        statistics = await _service.GetAuthorStatistics(hiddenOnly.Id, admin);
        (statistics!.PackageCount, statistics.QuestionCount).Should().Be((0, 0));
        (await _service.GetAuthorPackages(hiddenOnly.Id, admin)).Should().BeEmpty();

        // Three packages: the authors edited a tour and wrote a question, edited a block, edited the whole package
        static Package[] PackagesInEveryRole(params Author[] authors)
        {
            var (tour, block, whole) = (NewPackage(authors, []), NewPackage([], []), NewPackage([], []));
            tour.Tours[0].Questions = [new Question { Number = "1", Text = "Т", Answer = "В", Authors = [.. authors] }];
            block.Tours[0].Blocks = [new Block { Editors = [.. authors] }];
            whole.SharedEditors = true;
            whole.PackageEditors = [.. authors];
            return [tour, block, whole];
        }
    }

    [SkippableFact]
    public async Task GetAuthorsWithCountsPaginated_CountsOnlyPackagesTheUserMayOpen()
    {
        var author = NewAuthor("Перший");
        var registered = NewPackage([author], [author]);
        registered.AccessLevel = PackageAccessLevel.RegisteredOnly;
        registered.OwnerId = "owner";
        var editors = NewPackage([author], [author]);
        editors.AccessLevel = PackageAccessLevel.EditorsOnly;
        await Save(NewPackage([author], [author]), registered, editors);

        async Task<(int, int)> CountsFor(PackageAccessContext access)
        {
            var item = (await _service.GetAuthorsWithCountsPaginated(access)).Items.Single();
            return (item.PackageCount, item.QuestionCount);
        }

        (await CountsFor(CreateAnonymousAccessContext())).Should().Be((1, 1));
        (await CountsFor(CreateUserAccessContext())).Should().Be((2, 2));
        (await CountsFor(CreateUserAccessContext("owner", hasVerifiedEmail: false))).Should().Be((2, 2), "owners open their own packages");
        (await CountsFor(CreateUserAccessContext(isEditor: true))).Should().Be((3, 3));
        (await CountsFor(CreateAdminAccessContext())).Should().Be((3, 3));
    }

    [SkippableFact]
    public async Task GetAuthorsWithCountsPaginated_RanksByPackagesThenQuestions_AndPages()
    {
        var (packages, questions, fewer) = (NewAuthor("Я"), NewAuthor("Ю"), NewAuthor("А"));
        await Save(
            NewPackage([packages], []),
            NewPackage([packages, questions, fewer], [questions, questions, fewer]));

        var first = await _service.GetAuthorsWithCountsPaginated(CreateAnonymousAccessContext(), page: 1, pageSize: 2);
        var last = await _service.GetAuthorsWithCountsPaginated(CreateAnonymousAccessContext(), page: 2, pageSize: 2);

        first.Items.Select(a => a.Id).Should().Equal(packages.Id, questions.Id);
        first.TotalCount.Should().Be(3);
        last.Items.Select(a => a.Id).Should().Equal(fewer.Id);
        last.TotalCount.Should().Be(3);
    }

    [SkippableTheory]
    [InlineData(2)]
    [InlineData(100_000_000)]
    [InlineData(int.MaxValue)]
    public async Task GetAuthorsWithCountsPaginated_PastTheLastPage_IsEmpty(int page)
    {
        await Save(NewPackage([NewAuthor("Перший")], []));

        var result = await _service.GetAuthorsWithCountsPaginated(CreateAnonymousAccessContext(), page);

        result.Items.Should().BeEmpty();
        result.TotalCount.Should().Be(1);
    }

    #endregion

    #region MergeAuthors Tests

    /// <summary>Creates a published package with a single question authored by the given authors; returns the question id.</summary>
    private async Task<int> CreateQuestionAuthoredBy(params int[] authorIds)
    {
        using var context = _dbFactory.CreateDbContext();

        var authors = new List<Author>();
        foreach (var id in authorIds)
        {
            authors.Add((await context.Authors.FindAsync(id))!);
        }

        var question = new Question
        {
            Number = "1",
            OrderIndex = 0,
            Text = "Q",
            Answer = "A",
            Authors = authors
        };
        var tour = new Tour { Number = "1", OrderIndex = 0, Questions = [question], Editors = [], Blocks = [] };
        var package = new Package
        {
            Title = "Package",
            Status = PackageStatus.Published,
            AccessLevel = PackageAccessLevel.All,
            NumberingMode = QuestionNumberingMode.Global,
            Tours = [tour]
        };

        context.Packages.Add(package);
        await context.SaveChangesAsync();

        return question.Id;
    }

    /// <summary>Creates a published package with a single tour edited by the given authors; returns the tour id.</summary>
    private async Task<int> CreateTourEditedBy(params int[] authorIds)
    {
        using var context = _dbFactory.CreateDbContext();

        var editors = new List<Author>();
        foreach (var id in authorIds)
        {
            editors.Add((await context.Authors.FindAsync(id))!);
        }

        var tour = new Tour { Number = "1", OrderIndex = 0, Questions = [], Editors = editors, Blocks = [] };
        var package = new Package
        {
            Title = "Package",
            Status = PackageStatus.Published,
            AccessLevel = PackageAccessLevel.All,
            NumberingMode = QuestionNumberingMode.Global,
            Tours = [tour]
        };

        context.Packages.Add(package);
        await context.SaveChangesAsync();

        return tour.Id;
    }

    /// <summary>Creates a published package with a single block edited by the given authors; returns the block id.</summary>
    private async Task<int> CreateBlockEditedBy(params int[] authorIds)
    {
        using var context = _dbFactory.CreateDbContext();

        var editors = new List<Author>();
        foreach (var id in authorIds)
        {
            editors.Add((await context.Authors.FindAsync(id))!);
        }

        var block = new Block { OrderIndex = 0, Editors = editors, Questions = [] };
        var tour = new Tour { Number = "1", OrderIndex = 0, Questions = [], Editors = [], Blocks = [block] };
        var package = new Package
        {
            Title = "Package",
            Status = PackageStatus.Published,
            AccessLevel = PackageAccessLevel.All,
            NumberingMode = QuestionNumberingMode.Global,
            Tours = [tour]
        };

        context.Packages.Add(package);
        await context.SaveChangesAsync();

        return block.Id;
    }

    /// <summary>Creates a published package with shared package-level editors; returns the package id.</summary>
    private async Task<int> CreatePackageEditedBy(params int[] authorIds)
    {
        using var context = _dbFactory.CreateDbContext();

        var editors = new List<Author>();
        foreach (var id in authorIds)
        {
            editors.Add((await context.Authors.FindAsync(id))!);
        }

        var package = new Package
        {
            Title = "Package",
            Status = PackageStatus.Published,
            AccessLevel = PackageAccessLevel.All,
            NumberingMode = QuestionNumberingMode.Global,
            SharedEditors = true,
            PackageEditors = editors,
            Tours = []
        };

        context.Packages.Add(package);
        await context.SaveChangesAsync();

        return package.Id;
    }

    /// <summary>Creates a user and links it to the given author; returns the user id.</summary>
    private async Task<string> LinkUserToAuthor(int authorId, string firstName, string lastName)
    {
        using var context = _dbFactory.CreateDbContext();

        var user = new ApplicationUser
        {
            UserName = $"{firstName}.{lastName}@example.com",
            Email = $"{firstName}.{lastName}@example.com",
            FirstName = firstName,
            LastName = lastName
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var author = await context.Authors.FindAsync(authorId);
        author!.UserId = user.Id;
        await context.SaveChangesAsync();

        return user.Id;
    }

    [SkippableFact]
    public async Task MergeAuthors_ReassignsQuestionAuthorship_AndDeletesSource()
    {
        // Arrange
        var source = await CreateAuthor("Іван", "Петеренко"); // typo
        var target = await CreateAuthor("Іван", "Петренко");  // correct
        var questionId = await CreateQuestionAuthoredBy(source.Id);

        // Act
        var result = await _service.MergeAuthors(source.Id, target.Id);

        // Assert
        result.Success.Should().BeTrue();

        using var context = _dbFactory.CreateDbContext();
        var question = await context.Questions.Include(q => q.Authors).FirstAsync(q => q.Id == questionId);
        question.Authors.Should().ContainSingle().Which.Id.Should().Be(target.Id);
        (await context.Authors.FindAsync(source.Id)).Should().BeNull("source author is deleted after merge");
    }

    [SkippableFact]
    public async Task MergeAuthors_ReassignsTourEditorRole()
    {
        var source = await CreateAuthor("Олена", "Шевченкo"); // typo (latin o)
        var target = await CreateAuthor("Олена", "Шевченко");
        var tourId = await CreateTourEditedBy(source.Id);

        var result = await _service.MergeAuthors(source.Id, target.Id);

        result.Success.Should().BeTrue();
        using var context = _dbFactory.CreateDbContext();
        var tour = await context.Tours.Include(t => t.Editors).FirstAsync(t => t.Id == tourId);
        tour.Editors.Should().ContainSingle().Which.Id.Should().Be(target.Id);
    }

    [SkippableFact]
    public async Task MergeAuthors_ReassignsBlockEditorRole()
    {
        var source = await CreateAuthor("Петро", "Бондаренкo");
        var target = await CreateAuthor("Петро", "Бондаренко");
        var blockId = await CreateBlockEditedBy(source.Id);

        var result = await _service.MergeAuthors(source.Id, target.Id);

        result.Success.Should().BeTrue();
        using var context = _dbFactory.CreateDbContext();
        var block = await context.Blocks.Include(b => b.Editors).FirstAsync(b => b.Id == blockId);
        block.Editors.Should().ContainSingle().Which.Id.Should().Be(target.Id);
    }

    [SkippableFact]
    public async Task MergeAuthors_ReassignsPackageEditorRole()
    {
        var source = await CreateAuthor("Марія", "Коваленкo");
        var target = await CreateAuthor("Марія", "Коваленко");
        var packageId = await CreatePackageEditedBy(source.Id);

        var result = await _service.MergeAuthors(source.Id, target.Id);

        result.Success.Should().BeTrue();
        using var context = _dbFactory.CreateDbContext();
        var package = await context.Packages.Include(p => p.PackageEditors).FirstAsync(p => p.Id == packageId);
        package.PackageEditors.Should().ContainSingle().Which.Id.Should().Be(target.Id);
    }

    [SkippableFact]
    public async Task MergeAuthors_DeduplicatesSharedQuestion()
    {
        // Arrange: a single question authored by BOTH the source and the target.
        var source = await CreateAuthor("Андрій", "Мельникk"); // typo
        var target = await CreateAuthor("Андрій", "Мельник");
        var questionId = await CreateQuestionAuthoredBy(source.Id, target.Id);

        // Act
        var result = await _service.MergeAuthors(source.Id, target.Id);

        // Assert: exactly one authorship link remains (target), no duplicate.
        result.Success.Should().BeTrue();
        using var context = _dbFactory.CreateDbContext();
        var question = await context.Questions.Include(q => q.Authors).FirstAsync(q => q.Id == questionId);
        question.Authors.Should().ContainSingle().Which.Id.Should().Be(target.Id);
        (await context.Authors.FindAsync(source.Id)).Should().BeNull();
    }

    [SkippableFact]
    public async Task MergeAuthors_TransfersUserLink_WhenTargetHasNone()
    {
        var source = await CreateAuthor("Сергій", "Іваненкo");
        var target = await CreateAuthor("Сергій", "Іваненко");
        var userId = await LinkUserToAuthor(source.Id, "Сергій", "Іваненко");

        var result = await _service.MergeAuthors(source.Id, target.Id);

        result.Success.Should().BeTrue();
        using var context = _dbFactory.CreateDbContext();
        var kept = await context.Authors.FindAsync(target.Id);
        kept!.UserId.Should().Be(userId, "the survivor should inherit the deleted author's user link");
        (await context.Authors.FindAsync(source.Id)).Should().BeNull();
    }

    [SkippableFact]
    public async Task MergeAuthors_BlocksMerge_WhenBothLinkedToUsers()
    {
        var source = await CreateAuthor("Роман", "Литвиненкo");
        var target = await CreateAuthor("Роман", "Литвиненко");
        await LinkUserToAuthor(source.Id, "Роман", "Литвиненко-А");
        await LinkUserToAuthor(target.Id, "Роман", "Литвиненко-Б");
        var questionId = await CreateQuestionAuthoredBy(source.Id);

        var result = await _service.MergeAuthors(source.Id, target.Id);

        // Assert: refused, and nothing changed.
        result.Success.Should().BeFalse();
        using var context = _dbFactory.CreateDbContext();
        (await context.Authors.FindAsync(source.Id)).Should().NotBeNull("merge was blocked, source is untouched");
        (await context.Authors.FindAsync(target.Id)).Should().NotBeNull();
        var question = await context.Questions.Include(q => q.Authors).FirstAsync(q => q.Id == questionId);
        question.Authors.Should().ContainSingle().Which.Id.Should().Be(source.Id, "authorship was not reassigned");
    }

    [SkippableFact]
    public async Task MergeAuthors_SameAuthor_Fails()
    {
        var author = await CreateAuthor("Юлія", "Кравченко");

        var result = await _service.MergeAuthors(author.Id, author.Id);

        result.Success.Should().BeFalse();
    }

    [SkippableFact]
    public async Task MergeAuthors_MissingSource_Fails()
    {
        var target = await CreateAuthor("Наталія", "Козак");

        var result = await _service.MergeAuthors(99999, target.Id);

        result.Success.Should().BeFalse();
    }

    [SkippableFact]
    public async Task MergeAuthors_MissingTarget_Fails()
    {
        var source = await CreateAuthor("Василь", "Ткаченко");

        var result = await _service.MergeAuthors(source.Id, 99999);

        result.Success.Should().BeFalse();
    }

    #endregion

    #region TryDeleteAuthorIfOrphaned Tests

    /// <summary>True when the author row is gone from the database.</summary>
    private async Task<bool> AuthorIsDeleted(int authorId)
    {
        using var context = _dbFactory.CreateDbContext();
        return await context.Authors.FindAsync(authorId) == null;
    }

    [SkippableFact]
    public async Task TryDeleteAuthorIfOrphaned_NoRelationships_DeletesAuthor()
    {
        var author = await CreateAuthor("Орест", "Самотній");

        var deleted = await _service.TryDeleteAuthorIfOrphaned(author.Id);

        deleted.Should().BeTrue();
        (await AuthorIsDeleted(author.Id)).Should().BeTrue();
    }

    [SkippableFact]
    public async Task TryDeleteAuthorIfOrphaned_AuthorsAQuestion_KeepsAuthor()
    {
        var author = await CreateAuthor("Петро", "Питальний");
        await CreateQuestionAuthoredBy(author.Id);

        var deleted = await _service.TryDeleteAuthorIfOrphaned(author.Id);

        deleted.Should().BeFalse();
        (await AuthorIsDeleted(author.Id)).Should().BeFalse();
    }

    [SkippableFact]
    public async Task TryDeleteAuthorIfOrphaned_EditsATour_KeepsAuthor()
    {
        var author = await CreateAuthor("Тарас", "Турівський");
        await CreateTourEditedBy(author.Id);

        var deleted = await _service.TryDeleteAuthorIfOrphaned(author.Id);

        deleted.Should().BeFalse();
        (await AuthorIsDeleted(author.Id)).Should().BeFalse();
    }

    [SkippableFact]
    public async Task TryDeleteAuthorIfOrphaned_EditsABlock_KeepsAuthor()
    {
        var author = await CreateAuthor("Богдан", "Блоковий");
        await CreateBlockEditedBy(author.Id);

        var deleted = await _service.TryDeleteAuthorIfOrphaned(author.Id);

        deleted.Should().BeFalse();
        (await AuthorIsDeleted(author.Id)).Should().BeFalse();
    }

    /// <summary>
    /// A package-level editor (shared editors) has no question/tour/block link; deleting them would
    /// silently cascade them off the package.
    /// </summary>
    [SkippableFact]
    public async Task TryDeleteAuthorIfOrphaned_EditsAPackage_KeepsAuthor()
    {
        var author = await CreateAuthor("Павло", "Пакетний");
        using (var context = _dbFactory.CreateDbContext())
        {
            context.Packages.Add(new Package
            {
                Title = "Package",
                SharedEditors = true,
                PackageEditors = [(await context.Authors.FindAsync(author.Id))!]
            });
            await context.SaveChangesAsync();
        }

        var deleted = await _service.TryDeleteAuthorIfOrphaned(author.Id);

        deleted.Should().BeFalse();
        (await AuthorIsDeleted(author.Id)).Should().BeFalse();
    }

    [SkippableFact]
    public async Task TryDeleteAuthorIfOrphaned_LinkedToUser_KeepsAuthor()
    {
        var author = await CreateAuthor("Оксана", "Зареєстрована");
        await LinkUserToAuthor(author.Id, "Оксана", "Зареєстрована");

        var deleted = await _service.TryDeleteAuthorIfOrphaned(author.Id);

        deleted.Should().BeFalse();
        (await AuthorIsDeleted(author.Id)).Should().BeFalse();
    }

    /// <summary>
    /// The reason the orphan check no longer materialises the collections: an author holding all
    /// three roles used to produce their cartesian product in a single result set.
    /// </summary>
    [SkippableFact]
    public async Task TryDeleteAuthorIfOrphaned_HoldsEveryRole_KeepsAuthor()
    {
        var author = await CreateAuthor("Всеволод", "Багаторолевий");
        await CreateQuestionAuthoredBy(author.Id);
        await CreateTourEditedBy(author.Id);
        await CreateBlockEditedBy(author.Id);

        var deleted = await _service.TryDeleteAuthorIfOrphaned(author.Id);

        deleted.Should().BeFalse();
        (await AuthorIsDeleted(author.Id)).Should().BeFalse();
    }

    [SkippableFact]
    public async Task TryDeleteAuthorIfOrphaned_MissingAuthor_ReturnsFalse()
    {
        var deleted = await _service.TryDeleteAuthorIfOrphaned(99999);

        deleted.Should().BeFalse();
    }

    #endregion
}
