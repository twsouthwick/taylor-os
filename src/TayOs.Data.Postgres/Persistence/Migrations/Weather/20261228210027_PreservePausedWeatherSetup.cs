using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Weather;

/// <inheritdoc />
internal partial class _20261228210027_PreservePausedWeatherSetup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ResumeRequired",
            schema: "weather",
            table: "places",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.Sql("""
            UPDATE weather.places AS place
            SET "ResumeRequired" = TRUE
            WHERE NOT EXISTS (
                SELECT 1 FROM public.provider_opt_ins AS choice
                WHERE choice."OwnerId" = place."OwnerId" AND choice."ProviderId" = 'open-meteo'
            );
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ResumeRequired",
            schema: "weather",
            table: "places");
    }
}
