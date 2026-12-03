using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Helios.Data.Migrations
{
    /// <inheritdoc />
    public partial class OneActiveStatementAndOpenSession : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A double submit could have left two active rows. Keep the oldest of each and end the rest, or the new rules could not be created.
            migrationBuilder.Sql("""
                UPDATE AppStatements SET RevokedAt = strftime('%Y-%m-%d %H:%M:%f', 'now') || '+00:00'
                WHERE RevokedAt IS NULL AND Id NOT IN (SELECT MIN(Id) FROM AppStatements WHERE RevokedAt IS NULL GROUP BY ItemId, UserId);
                """);
            migrationBuilder.Sql("""
                UPDATE AppSessions SET EndedAt = strftime('%Y-%m-%d %H:%M:%f', 'now') || '+00:00', EndReason = 'Replaced by another app'
                WHERE EndedAt IS NULL AND Id NOT IN (SELECT MAX(Id) FROM AppSessions WHERE EndedAt IS NULL GROUP BY UserId);
                """);

            migrationBuilder.DropIndex(
                name: "IX_AppStatements_ItemId_UserId",
                table: "AppStatements");

            migrationBuilder.CreateIndex(
                name: "IX_AppStatements_OneActive",
                table: "AppStatements",
                columns: new[] { "ItemId", "UserId" },
                unique: true,
                filter: "\"RevokedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AppSessions_OneOpen",
                table: "AppSessions",
                column: "UserId",
                unique: true,
                filter: "\"EndedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AppStatements_OneActive",
                table: "AppStatements");

            migrationBuilder.DropIndex(
                name: "IX_AppSessions_OneOpen",
                table: "AppSessions");

            migrationBuilder.CreateIndex(
                name: "IX_AppStatements_ItemId_UserId",
                table: "AppStatements",
                columns: new[] { "ItemId", "UserId" });
        }
    }
}
