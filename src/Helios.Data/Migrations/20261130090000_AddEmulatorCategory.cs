using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Helios.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEmulatorCategory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Emulator is a category every host starts with. An admin may already have made one with that name, so it is added only when it is missing (the name is not case sensitive).
            migrationBuilder.Sql("""
                INSERT INTO LibraryCategories (Name)
                SELECT 'Emulator' WHERE NOT EXISTS (SELECT 1 FROM LibraryCategories WHERE Name = 'Emulator' COLLATE NOCASE);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
