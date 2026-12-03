using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Helios.Data.Migrations
{
    /// <inheritdoc />
    public partial class NameTheKeptStatements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The records that exist already get the names they were made with (the names as they are now, which is the best that is known), and a reason for each that has ended.
            migrationBuilder.Sql("""
                UPDATE AppStatements SET
                    AppName = COALESCE((SELECT Name FROM LibraryItems WHERE LibraryItems.Id = AppStatements.ItemId), ''),
                    UserName = COALESCE((SELECT UserName FROM Users WHERE Users.Id = AppStatements.UserId), '');
                """);
            migrationBuilder.Sql("""
                UPDATE AppStatements SET EndReason = CASE WHEN RevokedByUserId = UserId THEN 'Withdrawn by the person' ELSE 'Revoked by an admin' END
                WHERE RevokedAt IS NOT NULL;
                """);
            migrationBuilder.Sql("""
                UPDATE TermsAcceptances SET UserName = COALESCE((SELECT UserName FROM Users WHERE Users.Id = TermsAcceptances.UserId), '');
                """);

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
