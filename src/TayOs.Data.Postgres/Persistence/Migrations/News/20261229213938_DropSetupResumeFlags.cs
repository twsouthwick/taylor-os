using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.News;

/// <inheritdoc />
internal partial class _20261229213938_DropSetupResumeFlags : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ResumeRequired",
            schema: "news",
            table: "opml_lists");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ResumeRequired",
            schema: "news",
            table: "opml_lists",
            type: "boolean",
            nullable: false,
            defaultValue: false);
    }
}
