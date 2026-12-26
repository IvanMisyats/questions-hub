using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Data;

public class QuestionsHubDbContext(DbContextOptions<QuestionsHubDbContext> options)
    : IdentityDbContext<ApplicationUser>(options)
{
    public DbSet<Package> Packages => Set<Package>();
    public DbSet<Tour> Tours => Set<Tour>();
    public DbSet<Block> Blocks => Set<Block>();
    public DbSet<Question> Questions => Set<Question>();
    public DbSet<Author> Authors => Set<Author>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<PackageImportJob> PackageImportJobs => Set<PackageImportJob>();
    public DbSet<ApiClient> ApiClients => Set<ApiClient>();
    public DbSet<ResultsSource> ResultsSources => Set<ResultsSource>();
    public DbSet<TeamResult> TeamResults => Set<TeamResult>();
    public DbSet<QuestionStat> QuestionStats => Set<QuestionStat>();
    public DbSet<PersonalAccessToken> PersonalAccessTokens => Set<PersonalAccessToken>();
    public DbSet<PackageChangeset> PackageChangesets => Set<PackageChangeset>();
    public DbSet<Favorite> Favorites => Set<Favorite>();
    public DbSet<TrainingAnswer> TrainingAnswers => Set<TrainingAnswer>();

    /// <summary>Unique index that makes changeset requests idempotent (violations mean "already applied").</summary>
    public const string PackageChangesetRequestIndex = "IX_PackageChangesets_TokenId_RequestId";

    /// <summary>
    /// What keeps two tours of a package, and two blocks or questions of a tour, from having the same position. Of the three
    /// this model has the one of blocks only; the code is ready for a database that has them all.
    /// </summary>
    public static readonly IReadOnlySet<string> PositionConstraints = new HashSet<string>
    {
        "IX_Tours_PackageId_OrderIndex", "IX_Blocks_TourId_OrderIndex", "IX_Questions_TourId_OrderIndex"
    };

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<Author>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.Property(a => a.FirstName).IsRequired().HasMaxLength(100);
            entity.Property(a => a.LastName).IsRequired().HasMaxLength(100);
            entity.HasIndex(a => new { a.FirstName, a.LastName }).IsUnique();

            // One-to-one optional relationship with ApplicationUser
            entity.HasOne(a => a.User)
                .WithOne(u => u.Author)
                .HasForeignKey<Author>(a => a.UserId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasMany(a => a.Questions)
                .WithMany(q => q.Authors)
                .UsingEntity("QuestionAuthors");

            entity.HasMany(a => a.Tours)
                .WithMany(t => t.Editors)
                .UsingEntity("TourEditors");

            entity.HasMany(a => a.Blocks)
                .WithMany(b => b.Editors)
                .UsingEntity("BlockEditors");

            entity.HasMany(a => a.Packages)
                .WithMany(p => p.PackageEditors)
                .UsingEntity("PackageEditors");
        });

        builder.Entity<Package>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Title).IsRequired().HasMaxLength(500);
            entity.Property(p => p.SourceUrl).HasMaxLength(2000);
            entity.Property(p => p.Description).HasMaxLength(2000);
            entity.Property(p => p.Status).HasDefaultValue(PackageStatus.Draft);
            entity.Property(p => p.Type).HasDefaultValue(PackageType.Www);
            entity.Property(p => p.NumberingMode).HasDefaultValue(QuestionNumberingMode.Global);
            entity.Property(p => p.SharedEditors).HasDefaultValue(false);

            entity.HasOne(p => p.Owner)
                .WithMany()
                .HasForeignKey(p => p.OwnerId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasMany(p => p.Tours)
                .WithOne(t => t.Package)
                .HasForeignKey(t => t.PackageId)
                .OnDelete(DeleteBehavior.Cascade);

            // Indexes for home page query optimization
            entity.HasIndex(p => p.Status)
                .HasDatabaseName("IX_Packages_Status");

            entity.HasIndex(p => p.OwnerId)
                .HasDatabaseName("IX_Packages_OwnerId");

            entity.HasIndex(p => new { p.Status, p.AccessLevel })
                .HasDatabaseName("IX_Packages_Status_AccessLevel");
        });

        builder.Entity<Tour>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Number).IsRequired().HasMaxLength(50);
            entity.Property(t => t.Title).HasMaxLength(200);
            entity.Property(t => t.Stage).HasMaxLength(ShvagerStages.MaxLength);
            entity.Property(t => t.Preamble);
            entity.Property(t => t.Comment).HasMaxLength(2000);
            entity.Property(t => t.OrderIndex).HasDefaultValue(0);
            entity.Property(t => t.Type).HasDefaultValue(TourType.Regular);
            entity.Ignore(t => t.IsWarmup);
            entity.Ignore(t => t.IsShootout);
            entity.Ignore(t => t.IsSpecial);

            entity.HasMany(t => t.Questions)
                .WithOne(q => q.Tour)
                .HasForeignKey(q => q.TourId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(t => t.Blocks)
                .WithOne(b => b.Tour)
                .HasForeignKey(b => b.TourId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Block>(entity =>
        {
            entity.HasKey(b => b.Id);
            entity.Property(b => b.Name).HasMaxLength(200);
            entity.Property(b => b.Preamble);

            // Unique constraint on OrderIndex within Tour
            entity.HasIndex(b => new { b.TourId, b.OrderIndex })
                .IsUnique()
                .HasDatabaseName("IX_Blocks_TourId_OrderIndex");

            entity.HasMany(b => b.Questions)
                .WithOne(q => q.Block)
                .HasForeignKey(q => q.BlockId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<Question>(entity =>
        {
            entity.HasKey(q => q.Id);
            entity.Property(q => q.Number).IsRequired().HasMaxLength(20);
            entity.Property(q => q.HostInstructions).HasMaxLength(1000);
            entity.Property(q => q.Text).IsRequired();
            entity.Property(q => q.Answer).IsRequired().HasMaxLength(1000);
            entity.Property(q => q.AcceptedAnswers).HasMaxLength(1000);
            entity.Property(q => q.RejectedAnswers).HasMaxLength(1000);
            entity.Property(q => q.AnswerForm).HasMaxLength(1000);
            entity.Property(q => q.HandoutUrl).HasMaxLength(500);
            entity.Property(q => q.CommentAttachmentUrl).HasMaxLength(500);

            // Search columns (database-generated, read-only)
            entity.Property(q => q.SearchTextNorm)
                .ValueGeneratedOnAddOrUpdate();
            entity.Property(q => q.SearchVector)
                .HasColumnType("tsvector")
                .ValueGeneratedOnAddOrUpdate();
        });

        builder.Entity<Tag>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Name).IsRequired().HasMaxLength(100);

            // Unique per exact name. NB: "und-x-icu" is deterministic, so this index is NOT
            // case-insensitive; migration TagsCaseInsensitiveUnique adds IX_Tags_Name_Lower on
            // lower("Name") (an expression index, not expressible in the EF model) for that.
            entity.HasIndex(t => t.Name)
                .IsUnique()
                .HasDatabaseName("IX_Tags_Name_CI")
                .UseCollation("und-x-icu");

            entity.HasMany(t => t.Packages)
                .WithMany(p => p.Tags)
                .UsingEntity("PackageTags");
        });

        builder.Entity<ApiClient>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Name).IsRequired().HasMaxLength(200);
            entity.Property(a => a.KeyHash).IsRequired().HasMaxLength(64); // SHA-256 hex
            entity.Property(a => a.KeyPrefix).IsRequired().HasMaxLength(16);
            entity.Property(a => a.ContactEmail).HasMaxLength(200);
            entity.Property(a => a.IsActive).HasDefaultValue(true);

            entity.HasIndex(a => a.KeyHash)
                .IsUnique()
                .HasDatabaseName("IX_ApiClients_KeyHash");
        });

        builder.Entity<PersonalAccessToken>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.Property(t => t.UserId).IsRequired();
            entity.Property(t => t.Name).IsRequired().HasMaxLength(100);
            entity.Property(t => t.TokenHash).IsRequired().HasMaxLength(64); // SHA-256 hex
            entity.Property(t => t.TokenPrefix).IsRequired().HasMaxLength(16);

            entity.HasOne(t => t.User)
                .WithMany()
                .HasForeignKey(t => t.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(t => t.TokenHash)
                .IsUnique()
                .HasDatabaseName("IX_PersonalAccessTokens_TokenHash");

            entity.HasIndex(t => t.UserId)
                .HasDatabaseName("IX_PersonalAccessTokens_UserId");
        });

        builder.Entity<PackageChangeset>(entity =>
        {
            entity.HasKey(c => c.Id);
            entity.Property(c => c.UserDisplayName).IsRequired().HasMaxLength(200);
            entity.Property(c => c.TokenName).HasMaxLength(100);
            entity.Property(c => c.RequestHash).IsRequired().HasMaxLength(64);
            entity.Property(c => c.Summary).HasMaxLength(500);
            entity.Property(c => c.VersionBefore).IsRequired().HasMaxLength(64);
            entity.Property(c => c.VersionAfter).IsRequired().HasMaxLength(64);
            entity.Property(c => c.OperationsJson).IsRequired().HasColumnType("jsonb");
            entity.Property(c => c.ChangesJson).IsRequired().HasColumnType("jsonb");
            entity.Property(c => c.WarningsJson).HasColumnType("jsonb");

            entity.HasOne(c => c.Package)
                .WithMany()
                .HasForeignKey(c => c.PackageId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(c => c.User)
                .WithMany()
                .HasForeignKey(c => c.UserId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(c => c.Token)
                .WithMany()
                .HasForeignKey(c => c.TokenId)
                .OnDelete(DeleteBehavior.SetNull);

            // History of a package, newest first
            entity.HasIndex(c => new { c.PackageId, c.CreatedAt })
                .IsDescending(false, true)
                .HasDatabaseName("IX_PackageChangesets_PackageId_CreatedAt");

            // Idempotency: one changeset per (token, request id)
            entity.HasIndex(c => new { c.TokenId, c.RequestId })
                .IsUnique()
                .HasDatabaseName(PackageChangesetRequestIndex);
        });

        builder.Entity<PackageImportJob>(entity =>
        {
            entity.HasKey(j => j.Id);

            entity.Property(j => j.OwnerId).IsRequired();
            entity.Property(j => j.Type).HasDefaultValue(PackageType.Www);
            entity.Property(j => j.InputFileName).IsRequired().HasMaxLength(500);
            entity.Property(j => j.InputFilePath).IsRequired().HasMaxLength(1000);
            entity.Property(j => j.CurrentStep).HasMaxLength(100);
            entity.Property(j => j.ErrorMessage).HasMaxLength(1000);

            entity.HasOne(j => j.Owner)
                .WithMany()
                .HasForeignKey(j => j.OwnerId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(j => j.Package)
                .WithMany()
                .HasForeignKey(j => j.PackageId)
                .OnDelete(DeleteBehavior.SetNull);

            // Index for efficient job queue polling
            entity.HasIndex(j => new { j.Status, j.CreatedAt })
                .HasDatabaseName("IX_PackageImportJobs_Status_CreatedAt");
        });

        builder.Entity<ResultsSource>(entity =>
        {
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Platform).HasDefaultValue(ResultsPlatform.Other);
            entity.Property(s => s.Url).IsRequired().HasMaxLength(2000);
            entity.Property(s => s.ExternalId).HasMaxLength(100);
            entity.Property(s => s.Title).HasMaxLength(500);
            entity.Property(s => s.DisplayUrl).HasMaxLength(2000);
            entity.Property(s => s.LoadError).HasMaxLength(1000);
            entity.Property(s => s.LoadErrorDetail).HasMaxLength(8000);
            entity.Property(s => s.RawPayload).HasColumnType("jsonb");
            entity.Property(s => s.TiebreakLabel).HasMaxLength(30);
            entity.Property(s => s.Provenance).HasMaxLength(1000);

            entity.HasOne(s => s.Package)
                .WithMany(p => p.ResultsSources)
                .HasForeignKey(s => s.PackageId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(s => s.TeamResults)
                .WithOne(t => t.ResultsSource)
                .HasForeignKey(t => t.ResultsSourceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(s => s.PackageId)
                .HasDatabaseName("IX_ResultsSources_PackageId");
        });

        builder.Entity<TeamResult>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Name).IsRequired().HasMaxLength(200);
            entity.Property(t => t.Town).HasMaxLength(200);
            entity.Property(t => t.ResultsByQuestionJson).HasColumnType("jsonb");
            entity.Property(t => t.BattleLabel).HasMaxLength(200);
            entity.Property(t => t.Division).HasMaxLength(50);
            entity.Property(t => t.Tiebreak).HasPrecision(18, 4);
            entity.Property(t => t.ResultsByTourJson).HasColumnType("jsonb");

            entity.HasIndex(t => t.ResultsSourceId)
                .HasDatabaseName("IX_TeamResults_ResultsSourceId");
        });

        builder.Entity<QuestionStat>(entity =>
        {
            entity.HasKey(s => s.QuestionId);

            entity.HasOne(s => s.Question)
                .WithOne()
                .HasForeignKey<QuestionStat>(s => s.QuestionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Favorite>(entity =>
        {
            entity.HasKey(f => f.Id);
            entity.Property(f => f.UserId).IsRequired();

            // Package and tour deletes rely on database cascades (the graph is not loaded), so every
            // target is a real FK that cascades.
            entity.HasOne(f => f.User).WithMany().HasForeignKey(f => f.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(f => f.Package).WithMany().HasForeignKey(f => f.PackageId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(f => f.Question).WithMany().HasForeignKey(f => f.QuestionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(f => f.Tour).WithMany().HasForeignKey(f => f.TourId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(f => f.Block).WithMany().HasForeignKey(f => f.BlockId).OnDelete(DeleteBehavior.Cascade);

            entity.ToTable(t => t.HasCheckConstraint(
                "CK_Favorites_SingleTarget",
                "num_nonnulls(\"QuestionId\", \"TourId\", \"BlockId\") <= 1"));

            // Each FK column leads an index: Postgres does not index FKs, and deleting a package with
            // many questions would otherwise scan Favorites once per deleted row.
            // NULLs are distinct in unique indexes, so the item indexes need no filter.
            entity.HasIndex(f => new { f.QuestionId, f.UserId }, "IX_Favorites_QuestionId_UserId").IsUnique();
            entity.HasIndex(f => new { f.TourId, f.UserId }, "IX_Favorites_TourId_UserId").IsUnique();
            entity.HasIndex(f => new { f.BlockId, f.UserId }, "IX_Favorites_BlockId_UserId").IsUnique();

            // Every heart on a package page in one lookup; also serves the package cascade
            entity.HasIndex(f => new { f.PackageId, f.UserId }, "IX_Favorites_PackageId_UserId");

            // One favorite per package itself
            entity.HasIndex(f => new { f.PackageId, f.UserId }, "IX_Favorites_PackageId_UserId_PackageOnly")
                .IsUnique()
                .HasFilter("\"QuestionId\" IS NULL AND \"TourId\" IS NULL AND \"BlockId\" IS NULL");

            // The favorites page, newest first; also serves the user cascade
            entity.HasIndex(f => new { f.UserId, f.CreatedAt }, "IX_Favorites_UserId_CreatedAt")
                .IsDescending(false, true);
        });

        builder.Entity<TrainingAnswer>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.Property(a => a.UserId).IsRequired();
            entity.Property(a => a.Answer).IsRequired().HasMaxLength(TrainingAnswer.MaxAnswerLength);

            // Package and tour deletes rely on database cascades (the graph is not loaded)
            entity.HasOne(a => a.User).WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(a => a.Package).WithMany().HasForeignKey(a => a.PackageId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(a => a.Question).WithMany().HasForeignKey(a => a.QuestionId).OnDelete(DeleteBehavior.Cascade);

            // One answer per user and question, written once: the lock rule. Also serves the question cascade.
            entity.HasIndex(a => new { a.QuestionId, a.UserId }, "IX_TrainingAnswers_QuestionId_UserId").IsUnique();

            // A user's training of a package, «Мої тренування»; also serves the user cascade
            entity.HasIndex(a => new { a.UserId, a.PackageId }, "IX_TrainingAnswers_UserId_PackageId");

            // The package cascade
            entity.HasIndex(a => a.PackageId, "IX_TrainingAnswers_PackageId");
        });
    }
}

