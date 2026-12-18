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

        // Every earlier connection had to grant mail. Outlook connections also had to grant calendar access, so they
        // keep calendar; Gmail connections never requested it and get Accounts' reconnect-to-enable-calendar path.
        migrationBuilder.Sql("""
            UPDATE connected_accounts SET "Capabilities" = CASE WHEN "Provider" = 'graph' THEN 3 ELSE 1 END;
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
