using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.TestProvider;

/// <inheritdoc />
internal partial class _20261228210043_PreservePausedTestProviderSetup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ResumeRequired",
            schema: "test_provider",
            table: "feature_choices",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.Sql("""
            UPDATE test_provider.feature_choices AS feature
            SET "ResumeRequired" = TRUE
            WHERE NOT EXISTS (
                SELECT 1 FROM public.provider_opt_ins AS choice
                WHERE choice."OwnerId" = feature."OwnerId" AND choice."ProviderId" = 'test-provider'
            );
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ResumeRequired",
            schema: "test_provider",
            table: "feature_choices");
    }
}
