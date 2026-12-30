using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations;

/// <inheritdoc />
internal partial class _20261230072403_AddDisplayPreferences : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DisplayTimeZone",
            table: "dashboard_preferences",
            type: "character varying(128)",
            maxLength: 128,
            nullable: true,
            collation: "C");

        migrationBuilder.AddColumn<string>(
            name: "Theme",
            table: "dashboard_preferences",
            type: "character varying(16)",
            maxLength: 16,
            nullable: true,
            collation: "C");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "DisplayTimeZone",
            table: "dashboard_preferences");

        migrationBuilder.DropColumn(
            name: "Theme",
            table: "dashboard_preferences");
    }
}
