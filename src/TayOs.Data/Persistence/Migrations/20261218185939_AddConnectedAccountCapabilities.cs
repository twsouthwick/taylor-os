using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261218185939_AddConnectedAccountCapabilities : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Capabilities",
            table: "connected_accounts",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        // Every earlier connection had to grant mail. Calendar access is kept only where existing data proves it: an Outlook
        // connection whose calendars refreshed successfully. Other Outlook grants (some predate Calendars.ReadWrite) and
        // all Gmail grants start mail-only, and Accounts offers a reconnect to enable calendar.
        migrationBuilder.Sql("""
            UPDATE connected_accounts
            SET "Capabilities" = CASE WHEN "Provider" = 'graph' AND "CalendarSyncedAt" IS NOT NULL THEN 3 ELSE 1 END;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Capabilities",
            table: "connected_accounts");
    }
}
