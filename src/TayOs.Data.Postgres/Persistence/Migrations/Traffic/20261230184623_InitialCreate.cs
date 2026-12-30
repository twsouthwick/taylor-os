using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Traffic;

/// <inheritdoc />
internal partial class _20261230184623_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "traffic");

        migrationBuilder.CreateTable(
            name: "cameras",
            schema: "traffic",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Source = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                CameraId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cameras", x => x.Id);
                table.ForeignKey(
                    name: "FK_cameras_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "preferences",
            schema: "traffic",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                NearbyResortCameras = table.Column<bool>(type: "boolean", nullable: false)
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
            name: "IX_cameras_OwnerId_Source_CameraId",
            schema: "traffic",
            table: "cameras",
            columns: new[] { "OwnerId", "Source", "CameraId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "cameras",
            schema: "traffic");

        migrationBuilder.DropTable(
            name: "preferences",
            schema: "traffic");
    }
}
