using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Weather;

/// <inheritdoc />
internal partial class _20261230184627_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "weather");

        migrationBuilder.CreateTable(
            name: "places",
            schema: "weather",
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
                IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_places", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_places_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "preferences",
            schema: "weather",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Unit = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_preferences", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_preferences_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_places_OwnerId",
            schema: "weather",
            table: "places",
            column: "OwnerId",
            unique: true,
            filter: "\"IsDefault\"");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "places",
            schema: "weather");

        migrationBuilder.DropTable(
            name: "preferences",
            schema: "weather");
    }
}
