using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Mail.Migrations;

/// <inheritdoc />
internal partial class _20261222020846_AddWatchedFolderTriage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "FolderId",
            schema: "mail",
            table: "inbox_messages",
            type: "character varying(512)",
            maxLength: 512,
            nullable: true,
            collation: "C");

        migrationBuilder.AddColumn<string>(
            name: "FolderName",
            schema: "mail",
            table: "inbox_messages",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "PendingFolderHandoff",
            schema: "mail",
            table: "inbox_messages",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "SourceFolderId",
            schema: "mail",
            table: "cleanup_plan_items",
            type: "character varying(512)",
            maxLength: 512,
            nullable: true,
            collation: "C");

        migrationBuilder.AddColumn<string>(
            name: "SourceFolderName",
            schema: "mail",
            table: "cleanup_plan_items",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "FolderId",
            schema: "mail",
            table: "inbox_messages");

        migrationBuilder.DropColumn(
            name: "FolderName",
            schema: "mail",
            table: "inbox_messages");

        migrationBuilder.DropColumn(
            name: "PendingFolderHandoff",
            schema: "mail",
            table: "inbox_messages");

        migrationBuilder.DropColumn(
            name: "SourceFolderId",
            schema: "mail",
            table: "cleanup_plan_items");

        migrationBuilder.DropColumn(
            name: "SourceFolderName",
            schema: "mail",
            table: "cleanup_plan_items");
    }
}
