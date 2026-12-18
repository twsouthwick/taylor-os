using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261218002334_AddInboxConversations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ConversationId",
            table: "inbox_messages",
            type: "character varying(512)",
            maxLength: 512,
            nullable: true,
            collation: "C");

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_OwnerId_MailboxAlias_ConversationId",
            table: "inbox_messages",
            columns: new[] { "OwnerId", "MailboxAlias", "ConversationId" });

        // Saved Graph delta links keep the old $select, which has no conversationId. Clearing Outlook cursors makes the
        // next sync take a full snapshot, which fills in thread ids and keeps handled state and classifications. Gmail
        // reads threadId with each message, so its cursors stay.
        migrationBuilder.Sql("""
            UPDATE inbox_sync_states AS s SET "Cursor" = NULL
            FROM connected_accounts AS a
            WHERE a."OwnerId" = s."OwnerId" AND a."ConnectionId" = s."MailboxAlias" AND a."Provider" = 'graph';
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_inbox_messages_OwnerId_MailboxAlias_ConversationId",
            table: "inbox_messages");

        migrationBuilder.DropColumn(
            name: "ConversationId",
            table: "inbox_messages");
    }
}
