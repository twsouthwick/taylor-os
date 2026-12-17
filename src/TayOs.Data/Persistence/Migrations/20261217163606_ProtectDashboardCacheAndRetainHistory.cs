using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261217163606_ProtectDashboardCacheAndRetainHistory : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "Preview",
            table: "inbox_messages",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(1024)",
            oldMaxLength: 1024,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "ClassificationRationale",
            table: "inbox_messages",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(300)",
            oldMaxLength: 300,
            oldNullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_prepared_mailbox_operations_ExpiresAtUtc",
            table: "prepared_mailbox_operations",
            column: "ExpiresAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_jobs_CompletedAt",
            table: "jobs",
            column: "CompletedAt",
            filter: " \"CompletedAt\" IS NOT NULL ");

        // Startup seals these values under the managed key ring before it serves dashboard requests, then deletes
        // the marker. Databases without saved payloads never get one, so their startups do no backfill scans.
        migrationBuilder.Sql("""
            CREATE TABLE pending_payload_backfills ("Name" character varying(64) PRIMARY KEY);
            INSERT INTO pending_payload_backfills ("Name")
            SELECT 'protect-dashboard-cache'
            WHERE EXISTS (SELECT 1 FROM inbox_messages WHERE "Preview" IS NOT NULL OR "ClassificationRationale" IS NOT NULL)
               OR EXISTS (SELECT 1 FROM inbox_sync_states WHERE "Cursor" IS NOT NULL)
               OR EXISTS (SELECT 1 FROM jobs WHERE "Result" IS NOT NULL);
            UPDATE inbox_messages
            SET "Preview" = 'legacy:' || "Preview", "ClassificationRationale" = 'legacy:' || "ClassificationRationale"
            WHERE "Preview" IS NOT NULL OR "ClassificationRationale" IS NOT NULL;
            UPDATE inbox_sync_states SET "Cursor" = 'legacy:' || "Cursor" WHERE "Cursor" IS NOT NULL;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        throw new NotSupportedException("Restore a pre-upgrade backup to roll back protected dashboard payloads.");
    }
}
