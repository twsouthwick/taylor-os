using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class AddInboxSync : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "inbox_messages",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Sender = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Preview = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                IsRead = table.Column<bool>(type: "boolean", nullable: false),
                FirstSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                HandledAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ContentVersion = table.Column<int>(type: "integer", nullable: false),
                Attention = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Suggestion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                ClassificationRationale = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                ClassifiedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox_messages", x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_inbox_messages_mailbox_accounts_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "mailbox_accounts",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "inbox_sync_states",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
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
                table.PrimaryKey("PK_inbox_sync_states", x => new { x.OwnerId, x.MailboxAlias });
                table.ForeignKey(
                    name: "FK_inbox_sync_states_mailbox_accounts_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "mailbox_accounts",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_OwnerId_ReceivedAtUtc",
            table: "inbox_messages",
            columns: new[] { "OwnerId", "ReceivedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "inbox_messages");

        migrationBuilder.DropTable(
            name: "inbox_sync_states");
    }
}
