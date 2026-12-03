using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Helios.Data.Migrations
{
    /// <inheritdoc />
    public partial class KeepStatementsAndAcceptances : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AppStatements_LibraryItems_ItemId",
                table: "AppStatements");

            migrationBuilder.DropForeignKey(
                name: "FK_AppStatements_Users_UserId",
                table: "AppStatements");

            migrationBuilder.DropForeignKey(
                name: "FK_TermsAcceptances_Users_UserId",
                table: "TermsAcceptances");

            migrationBuilder.AlterColumn<int>(
                name: "UserId",
                table: "TermsAcceptances",
                type: "INTEGER",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "INTEGER");

            migrationBuilder.AddColumn<string>(
                name: "UserName",
                table: "TermsAcceptances",
                type: "TEXT",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AlterColumn<int>(
                name: "UserId",
                table: "AppStatements",
                type: "INTEGER",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "INTEGER");

            migrationBuilder.AlterColumn<int>(
                name: "ItemId",
                table: "AppStatements",
                type: "INTEGER",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "INTEGER");

            migrationBuilder.AddColumn<string>(
                name: "AppName",
                table: "AppStatements",
                type: "TEXT",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "EndReason",
                table: "AppStatements",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UserName",
                table: "AppStatements",
                type: "TEXT",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddForeignKey(
                name: "FK_AppStatements_LibraryItems_ItemId",
                table: "AppStatements",
                column: "ItemId",
                principalTable: "LibraryItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_AppStatements_Users_UserId",
                table: "AppStatements",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_TermsAcceptances_Users_UserId",
                table: "TermsAcceptances",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AppStatements_LibraryItems_ItemId",
                table: "AppStatements");

            migrationBuilder.DropForeignKey(
                name: "FK_AppStatements_Users_UserId",
                table: "AppStatements");

            migrationBuilder.DropForeignKey(
                name: "FK_TermsAcceptances_Users_UserId",
                table: "TermsAcceptances");

            migrationBuilder.DropColumn(
                name: "UserName",
                table: "TermsAcceptances");

            migrationBuilder.DropColumn(
                name: "AppName",
                table: "AppStatements");

            migrationBuilder.DropColumn(
                name: "EndReason",
                table: "AppStatements");

            migrationBuilder.DropColumn(
                name: "UserName",
                table: "AppStatements");

            migrationBuilder.AlterColumn<int>(
                name: "UserId",
                table: "TermsAcceptances",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "INTEGER",
                oldNullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "UserId",
                table: "AppStatements",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "INTEGER",
                oldNullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "ItemId",
                table: "AppStatements",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "INTEGER",
                oldNullable: true);

            migrationBuilder.AddForeignKey(
                name: "FK_AppStatements_LibraryItems_ItemId",
                table: "AppStatements",
                column: "ItemId",
                principalTable: "LibraryItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AppStatements_Users_UserId",
                table: "AppStatements",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_TermsAcceptances_Users_UserId",
                table: "TermsAcceptances",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
