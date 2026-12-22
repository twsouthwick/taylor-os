using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222172846_AddWeatherPlaces : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "weather_places",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<long>(type: "bigint", nullable: false),
                City = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Region = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                Country = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                Latitude = table.Column<double>(type: "double precision", nullable: false),
                Longitude = table.Column<double>(type: "double precision", nullable: false),
                Label = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                IsDefault = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_weather_places", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_weather_places_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_weather_places_OwnerId",
            table: "weather_places",
            column: "OwnerId",
            unique: true,
            filter: "\"IsDefault\"");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "weather_places");
    }
}
