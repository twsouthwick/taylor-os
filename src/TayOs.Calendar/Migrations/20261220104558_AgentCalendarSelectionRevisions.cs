using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Calendar.Migrations;

/// <inheritdoc />
internal partial class _20261220104558_AgentCalendarSelectionRevisions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AgentSelectionRevisions",
            schema: "calendar",
            table: "settings",
            type: "jsonb",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AgentSelectionRevisions",
            schema: "calendar",
            table: "settings");
    }
}
