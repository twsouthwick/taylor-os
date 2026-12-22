using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Mail.Migrations;

/// <inheritdoc />
internal partial class _20261222010443_AddMailFolders : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "watched_folders",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                FolderId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                WatchedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                WatchId = table.Column<Guid>(type: "uuid", nullable: false),
                Cursor = table.Column<string>(type: "text", nullable: true),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                LastAttemptAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastSuccessAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CursorResets = table.Column<int>(type: "integer", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_watched_folders", x => new { x.OwnerId, x.MailboxAlias, x.FolderId });
                table.ForeignKey(
                    name: "FK_watched_folders_account_connections_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "folder_messages",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                FolderId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Sender = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Preview = table.Column<string>(type: "text", nullable: true),
                ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                IsRead = table.Column<bool>(type: "boolean", nullable: false),
                ConversationId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true, collation: "C"),
                FirstSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_folder_messages", x => new { x.OwnerId, x.MailboxAlias, x.FolderId, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_folder_messages_watched_folders_OwnerId_MailboxAlias_Folder~",
                    columns: x => new { x.OwnerId, x.MailboxAlias, x.FolderId },
                    principalSchema: "mail",
                    principalTable: "watched_folders",
                    principalColumns: new[] { "OwnerId", "MailboxAlias", "FolderId" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_folder_messages_OwnerId_MailboxAlias_FolderId_ReceivedAtUtc",
            schema: "mail",
            table: "folder_messages",
            columns: new[] { "OwnerId", "MailboxAlias", "FolderId", "ReceivedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_folder_messages_OwnerId_MailboxAlias_ProviderMessageId",
            schema: "mail",
            table: "folder_messages",
            columns: new[] { "OwnerId", "MailboxAlias", "ProviderMessageId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "folder_messages",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "watched_folders",
            schema: "mail");
    }
}
