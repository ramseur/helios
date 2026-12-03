using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Helios.Data.Migrations
{
    /// <summary>Each app gets its own folder (its old library folder plus its path inside it) and what runs it; statements get their table. The old tables go in <see cref="DropLibraryRoots"/>.</summary>
    public partial class AppFolders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Carry every app over: its folder is its old library folder plus its path inside it, joined with the separator the root path uses.
            migrationBuilder.Sql(@"
UPDATE LibraryItems SET RelativePath =
    (SELECT r.Path || CASE WHEN instr(r.Path, '\') > 0 THEN '\' ELSE '/' END FROM LibraryRoots r WHERE r.Id = LibraryItems.RootId)
    || RelativePath
WHERE RootId IN (SELECT Id FROM LibraryRoots);");

            // The emulators an app ran with are gone, and an old test launch says nothing about the new way of running: an admin chooses again.
            migrationBuilder.Sql("UPDATE LibraryItems SET ProviderId = NULL, LastTestAt = NULL, LastTestOutcome = NULL, LastTestMessage = NULL;");

            migrationBuilder.Sql("UPDATE AuditEntries SET Area = 'Providers' WHERE Area = 'Emulators';");
            migrationBuilder.Sql("UPDATE AuditEntries SET Area = 'Apps' WHERE Area = 'Playing';");

            migrationBuilder.DropForeignKey(
                name: "FK_LibraryItems_LibraryRoots_RootId",
                table: "LibraryItems");

            migrationBuilder.DropIndex(
                name: "IX_LibraryItems_RootId_RelativePath",
                table: "LibraryItems");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "LibraryItems");

            migrationBuilder.DropColumn(
                name: "RootId",
                table: "LibraryItems");

            migrationBuilder.DropColumn(
                name: "System",
                table: "LibraryItems");

            migrationBuilder.RenameColumn(
                name: "RelativePath",
                table: "LibraryItems",
                newName: "AppFolder");

            migrationBuilder.RenameColumn(
                name: "ProviderId",
                table: "LibraryItems",
                newName: "RunsWith");

            migrationBuilder.RenameColumn(
                name: "LastTestOutcome",
                table: "LibraryItems",
                newName: "LastCheckOutcome");

            migrationBuilder.RenameColumn(
                name: "LastTestMessage",
                table: "LibraryItems",
                newName: "LastCheckMessage");

            migrationBuilder.RenameColumn(
                name: "LastTestAt",
                table: "LibraryItems",
                newName: "LastCheckAt");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BuildApprovedAt",
                table: "LibraryItems",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BuildApprovedByUserId",
                table: "LibraryItems",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BuildFingerprint",
                table: "LibraryItems",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OperatorStatedAt",
                table: "LibraryItems",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OperatorUserId",
                table: "LibraryItems",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AppStatements",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ItemId = table.Column<int>(type: "INTEGER", nullable: false),
                    UserId = table.Column<int>(type: "INTEGER", nullable: false),
                    StatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    NoticeVersion = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RevokedByUserId = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppStatements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AppStatements_LibraryItems_ItemId",
                        column: x => x.ItemId,
                        principalTable: "LibraryItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AppStatements_Users_RevokedByUserId",
                        column: x => x.RevokedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_AppStatements_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LibraryItems_AppFolder",
                table: "LibraryItems",
                column: "AppFolder",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LibraryItems_BuildApprovedByUserId",
                table: "LibraryItems",
                column: "BuildApprovedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryItems_OperatorUserId",
                table: "LibraryItems",
                column: "OperatorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_AppStatements_ItemId_UserId",
                table: "AppStatements",
                columns: new[] { "ItemId", "UserId" });

            migrationBuilder.CreateIndex(
                name: "IX_AppStatements_RevokedByUserId",
                table: "AppStatements",
                column: "RevokedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_AppStatements_UserId",
                table: "AppStatements",
                column: "UserId");

            migrationBuilder.AddForeignKey(
                name: "FK_LibraryItems_Users_BuildApprovedByUserId",
                table: "LibraryItems",
                column: "BuildApprovedByUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_LibraryItems_Users_OperatorUserId",
                table: "LibraryItems",
                column: "OperatorUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_LibraryItems_Users_BuildApprovedByUserId",
                table: "LibraryItems");

            migrationBuilder.DropForeignKey(
                name: "FK_LibraryItems_Users_OperatorUserId",
                table: "LibraryItems");

            migrationBuilder.DropTable(
                name: "AppStatements");

            migrationBuilder.DropIndex(
                name: "IX_LibraryItems_AppFolder",
                table: "LibraryItems");

            migrationBuilder.DropIndex(
                name: "IX_LibraryItems_BuildApprovedByUserId",
                table: "LibraryItems");

            migrationBuilder.DropIndex(
                name: "IX_LibraryItems_OperatorUserId",
                table: "LibraryItems");

            migrationBuilder.DropColumn(
                name: "BuildApprovedAt",
                table: "LibraryItems");

            migrationBuilder.DropColumn(
                name: "BuildApprovedByUserId",
                table: "LibraryItems");

            migrationBuilder.DropColumn(
                name: "BuildFingerprint",
                table: "LibraryItems");

            migrationBuilder.DropColumn(
                name: "OperatorStatedAt",
                table: "LibraryItems");

            migrationBuilder.DropColumn(
                name: "OperatorUserId",
                table: "LibraryItems");

            migrationBuilder.RenameColumn(
                name: "RunsWith",
                table: "LibraryItems",
                newName: "ProviderId");

            migrationBuilder.RenameColumn(
                name: "LastCheckAt",
                table: "LibraryItems",
                newName: "LastTestAt");

            migrationBuilder.RenameColumn(
                name: "LastCheckOutcome",
                table: "LibraryItems",
                newName: "LastTestOutcome");

            migrationBuilder.RenameColumn(
                name: "LastCheckMessage",
                table: "LibraryItems",
                newName: "LastTestMessage");

            migrationBuilder.RenameColumn(
                name: "AppFolder",
                table: "LibraryItems",
                newName: "RelativePath");

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "LibraryItems",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "RootId",
                table: "LibraryItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "System",
                table: "LibraryItems",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryItems_RootId_RelativePath",
                table: "LibraryItems",
                columns: new[] { "RootId", "RelativePath" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_LibraryItems_LibraryRoots_RootId",
                table: "LibraryItems",
                column: "RootId",
                principalTable: "LibraryRoots",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
