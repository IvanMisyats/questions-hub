using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuestionsHub.Blazor.Data.Migrations
{
    /// <summary>
    /// The model no longer has <c>AspNetUsers.AuthorId</c> and <c>PackageImportJobs.ConvertedFilePath</c>, but both
    /// columns stay in the database. The previous version of the app selects them with every user and every import
    /// job, so without them signing in would fail after a rollback. Both are nullable: inserts work without them.
    /// <para>
    /// A later migration can drop them once no version that selects them can come back. Write it by hand: the model
    /// snapshot doesn't have the columns any more, so <c>dotnet ef migrations add</c> generates nothing for them.
    /// </para>
    /// </summary>
    public partial class RemoveUnusedColumnsFromModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Nothing on purpose, see the summary.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing: Up changes nothing.
        }
    }
}
