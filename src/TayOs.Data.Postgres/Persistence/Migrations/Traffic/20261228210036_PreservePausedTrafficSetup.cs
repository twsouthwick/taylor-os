using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Traffic;

/// <inheritdoc />
internal partial class _20261228210036_PreservePausedTrafficSetup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ResumeRequired",
            schema: "traffic",
            table: "cameras",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.Sql("""
            UPDATE traffic.cameras AS camera
            SET "ResumeRequired" = TRUE
            WHERE NOT EXISTS (
                SELECT 1 FROM public.provider_opt_ins AS choice
                WHERE choice."OwnerId" = camera."OwnerId" AND choice."ProviderId" = camera."Source"
            );
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ResumeRequired",
            schema: "traffic",
            table: "cameras");
    }
}
