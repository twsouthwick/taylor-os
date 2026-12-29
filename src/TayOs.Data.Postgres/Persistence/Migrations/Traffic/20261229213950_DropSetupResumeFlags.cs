using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Traffic;

/// <inheritdoc />
internal partial class _20261229213950_DropSetupResumeFlags : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ResumeRequired",
            schema: "traffic",
            table: "cameras");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ResumeRequired",
            schema: "traffic",
            table: "cameras",
            type: "boolean",
            nullable: false,
            defaultValue: false);
    }
}
