using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261218013936_AddInboxCleanup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SenderKey",
            table: "inbox_messages",
            type: "character varying(256)",
            maxLength: 256,
            nullable: false,
            defaultValue: "",
            collation: "C");

        // Matches CleanupGrouping.SenderKey: the last "<address>" if present, otherwise the whole sender, lowercased.
        migrationBuilder.Sql("""
            UPDATE inbox_messages
            SET "SenderKey" = left(lower(btrim(COALESCE(substring("Sender" from '<([^<>]*)>\s*$'), "Sender"))), 256);
            """);

        migrationBuilder.AddColumn<bool>(
            name: "CleanupEnabled",
            table: "connected_accounts",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "cleanup_plans",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                GrantRevision = table.Column<Guid>(type: "uuid", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ConfirmedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ApplyJobId = table.Column<Guid>(type: "uuid", nullable: true),
                Digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Omitted = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cleanup_plans", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_cleanup_plans_mailbox_accounts_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "mailbox_accounts",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "inbox_sender_preferences",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                KeepAlways = table.Column<bool>(type: "boolean", nullable: false),
                ApprovedCleanups = table.Column<int>(type: "integer", nullable: false),
                DeclinedCleanups = table.Column<int>(type: "integer", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox_sender_preferences", x => new { x.OwnerId, x.MailboxAlias, x.SenderKey });
                table.ForeignKey(
                    name: "FK_inbox_sender_preferences_mailbox_accounts_OwnerId_MailboxAl~",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "mailbox_accounts",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "cleanup_plan_items",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                PlanId = table.Column<Guid>(type: "uuid", nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                ContentVersion = table.Column<int>(type: "integer", nullable: false),
                Action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                DestinationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                GroupKey = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                Sender = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Excluded = table.Column<bool>(type: "boolean", nullable: false),
                Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                OutcomeReason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cleanup_plan_items", x => new { x.OwnerId, x.PlanId, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_cleanup_plan_items_cleanup_plans_OwnerId_PlanId",
                    columns: x => new { x.OwnerId, x.PlanId },
                    principalTable: "cleanup_plans",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_plans_CreatedAtUtc",
            table: "cleanup_plans",
            column: "CreatedAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_plans_OwnerId_ApplyJobId",
            table: "cleanup_plans",
            columns: new[] { "OwnerId", "ApplyJobId" },
            unique: true,
            filter: "\"ApplyJobId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_plans_OwnerId_MailboxAlias_CreatedAtUtc",
            table: "cleanup_plans",
            columns: new[] { "OwnerId", "MailboxAlias", "CreatedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "cleanup_plan_items");

        migrationBuilder.DropTable(
            name: "inbox_sender_preferences");

        migrationBuilder.DropTable(
            name: "cleanup_plans");

        migrationBuilder.DropColumn(
            name: "SenderKey",
            table: "inbox_messages");

        migrationBuilder.DropColumn(
            name: "CleanupEnabled",
            table: "connected_accounts");
    }
}
