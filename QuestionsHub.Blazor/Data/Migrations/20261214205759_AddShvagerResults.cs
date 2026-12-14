using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuestionsHub.Blazor.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddShvagerResults : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BattleLabel",
                table: "TeamResults",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BattleNumber",
                table: "TeamResults",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Division",
                table: "TeamResults",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "ExternalId",
                table: "ResultsSources",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(50)",
                oldMaxLength: 50,
                oldNullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BattlesCount",
                table: "ResultsSources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WrongCount",
                table: "QuestionStats",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BattleLabel",
                table: "TeamResults");

            migrationBuilder.DropColumn(
                name: "BattleNumber",
                table: "TeamResults");

            migrationBuilder.DropColumn(
                name: "Division",
                table: "TeamResults");

            migrationBuilder.DropColumn(
                name: "BattlesCount",
                table: "ResultsSources");

            migrationBuilder.DropColumn(
                name: "WrongCount",
                table: "QuestionStats");

            migrationBuilder.AlterColumn<string>(
                name: "ExternalId",
                table: "ResultsSources",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(100)",
                oldMaxLength: 100,
                oldNullable: true);
        }
    }
}
