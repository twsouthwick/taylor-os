using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Weather;

/// <inheritdoc />
internal partial class _20261229072714_AddWeatherPlaceRevision : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "Revision",
            schema: "weather",
            table: "places",
            type: "uuid",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

        // Existing places get their own revisions; agent tools treat an empty revision as unavailable.
        migrationBuilder.Sql("""UPDATE weather.places SET "Revision" = gen_random_uuid();""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Revision",
            schema: "weather",
            table: "places");
    }
}
