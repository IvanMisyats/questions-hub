using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuestionsHub.Blazor.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddUploadedResults : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ResultsByTourJson",
                table: "TeamResults",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "Tiebreak",
                table: "TeamResults",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provenance",
                table: "ResultsSources",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TiebreakLabel",
                table: "ResultsSources",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ResultsByTourJson",
                table: "TeamResults");

            migrationBuilder.DropColumn(
                name: "Tiebreak",
                table: "TeamResults");

            migrationBuilder.DropColumn(
                name: "Provenance",
                table: "ResultsSources");

            migrationBuilder.DropColumn(
                name: "TiebreakLabel",
                table: "ResultsSources");
        }
    }
}
