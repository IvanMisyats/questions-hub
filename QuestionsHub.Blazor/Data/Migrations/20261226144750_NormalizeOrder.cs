using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuestionsHub.Blazor.Data.Migrations
{
    /// <summary>
    /// The site now takes the order of tours and questions from their positions (OrderIndex). Before, it sorted ЩДК tours by
    /// number and the questions of a tour with blocks by block, so positions could say something else, repeat or have gaps.
    /// This gives every tour and question the position (0..n-1) of the place where the pages show it. Data only.
    /// </summary>
    public partial class NormalizeOrder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ЩДК (Type 0): by number as int.TryParse reads it (the innermost cast can't fail: only digits reach it), the tours
            // whose number isn't an int after the others, by code point. Tours with the same number, whose order the pages left
            // open, and the themes of Своя гра: by position.
            migrationBuilder.Sql("""
                UPDATE "Tours" AS t
                SET "OrderIndex" = shown.position
                FROM (
                    SELECT "Id", (row_number() OVER (
                        PARTITION BY "PackageId" ORDER BY number, label, "OrderIndex", "Id") - 1)::int AS position
                    FROM (
                        SELECT tour."Id", tour."PackageId", tour."OrderIndex",
                            CASE
                                WHEN p."Type" <> 0 THEN 0
                                WHEN tour."Number" !~ '^[\t-\r ]*[+-]?[0-9]+[\t-\r ]*$' THEN 2147483647
                                WHEN substring(tour."Number" from '[+-]?[0-9]+')::numeric BETWEEN -2147483648 AND 2147483647
                                    THEN substring(tour."Number" from '[+-]?[0-9]+')::numeric
                                ELSE 2147483647
                            END AS number,
                            CASE WHEN p."Type" = 0 THEN tour."Number" ELSE '' END COLLATE "C" AS label
                        FROM "Tours" AS tour
                        JOIN "Packages" AS p ON p."Id" = tour."PackageId"
                    ) AS numbered
                ) AS shown
                WHERE t."Id" = shown."Id" AND t."OrderIndex" <> shown.position;
                """);

            // Block after block, then the questions outside the blocks of their tour
            migrationBuilder.Sql("""
                UPDATE "Questions" AS q
                SET "OrderIndex" = shown.position
                FROM (
                    SELECT question."Id", (row_number() OVER (
                        PARTITION BY question."TourId"
                        ORDER BY b."OrderIndex" NULLS LAST, question."OrderIndex", question."Id") - 1)::int AS position
                    FROM "Questions" AS question
                    LEFT JOIN "Blocks" AS b ON b."Id" = question."BlockId" AND b."TourId" = question."TourId"
                ) AS shown
                WHERE q."Id" = shown."Id" AND q."OrderIndex" <> shown.position;
                """);
        }

        /// <summary>
        /// Nothing to undo: the previous version shows the same with the new positions, and the old ones aren't kept.
        /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
