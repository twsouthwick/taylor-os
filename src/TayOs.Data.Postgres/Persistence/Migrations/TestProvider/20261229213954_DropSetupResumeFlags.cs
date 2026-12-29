using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.TestProvider;

/// <inheritdoc />
internal partial class _20261229213954_DropSetupResumeFlags : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ResumeRequired",
            schema: "test_provider",
            table: "feature_choices");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ResumeRequired",
            schema: "test_provider",
            table: "feature_choices",
            type: "boolean",
            nullable: false,
            defaultValue: false);
    }
}
