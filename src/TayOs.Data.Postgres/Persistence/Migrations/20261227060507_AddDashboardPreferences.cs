using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations;

/// <inheritdoc />
internal partial class _20261227060507_AddDashboardPreferences : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "dashboard_preferences",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                DesignStyle = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_dashboard_preferences", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_dashboard_preferences_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "dashboard_preferences");
    }
}
