using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Mail;

/// <inheritdoc />
internal partial class _20261224101844_StoreMessageBodiesAndSent : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "message_bodies",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Body = table.Column<string>(type: "text", nullable: true),
                Truncated = table.Column<bool>(type: "boolean", nullable: false),
                ReadAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_bodies", x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_message_bodies_account_connections_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "sent_sync_states",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                FolderId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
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
                table.PrimaryKey("PK_sent_sync_states", x => new { x.OwnerId, x.MailboxAlias });
                table.ForeignKey(
                    name: "FK_sent_sync_states_account_connections_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "sent_messages",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Sender = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Preview = table.Column<string>(type: "text", nullable: true),
                ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ConversationId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true, collation: "C"),
                FirstSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_sent_messages", x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_sent_messages_sent_sync_states_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalSchema: "mail",
                    principalTable: "sent_sync_states",
                    principalColumns: new[] { "OwnerId", "MailboxAlias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_sent_messages_OwnerId_MailboxAlias_ConversationId",
            schema: "mail",
            table: "sent_messages",
            columns: new[] { "OwnerId", "MailboxAlias", "ConversationId" });

        migrationBuilder.CreateIndex(
            name: "IX_sent_messages_OwnerId_ReceivedAtUtc",
            schema: "mail",
            table: "sent_messages",
            columns: new[] { "OwnerId", "ReceivedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "message_bodies",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "sent_messages",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "sent_sync_states",
            schema: "mail");
    }
}
