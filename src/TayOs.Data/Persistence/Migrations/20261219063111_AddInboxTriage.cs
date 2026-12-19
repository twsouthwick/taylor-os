using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261219063111_AddInboxTriage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Triage",
            table: "inbox_messages",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "TriageNeedsYouGrant",
            table: "inbox_messages",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "TriageStale",
            table: "inbox_messages",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "inbox_triage_states",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                GrantRevision = table.Column<Guid>(type: "uuid", nullable: false),
                ConsentId = table.Column<Guid>(type: "uuid", nullable: true),
                SyncId = table.Column<Guid>(type: "uuid", nullable: true),
                SweepId = table.Column<Guid>(type: "uuid", nullable: true),
                CompletedSyncId = table.Column<Guid>(type: "uuid", nullable: true),
                AfterThread = table.Column<string>(type: "character varying(514)", maxLength: 514, nullable: true),
                ReportId = table.Column<Guid>(type: "uuid", nullable: true),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                ReportedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastCompleteAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                SweepError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                LastError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                Corrections = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox_triage_states", x => new { x.OwnerId, x.MailboxAlias });
                table.ForeignKey(
                    name: "FK_inbox_triage_states_mailbox_accounts_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "mailbox_accounts",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "inbox_triage_states");

        migrationBuilder.DropColumn(
            name: "Triage",
            table: "inbox_messages");

        migrationBuilder.DropColumn(
            name: "TriageNeedsYouGrant",
            table: "inbox_messages");

        migrationBuilder.DropColumn(
            name: "TriageStale",
            table: "inbox_messages");
    }
}
