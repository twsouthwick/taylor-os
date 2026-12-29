using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Mountains;

/// <inheritdoc />
internal partial class _20261229085623_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "mountains");

        migrationBuilder.CreateTable(
            name: "resorts",
            schema: "mountains",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                Latitude = table.Column<double>(type: "double precision", nullable: false),
                Longitude = table.Column<double>(type: "double precision", nullable: false),
                Elevation = table.Column<double>(type: "double precision", nullable: true),
                Link = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_resorts", x => x.Id);
                table.ForeignKey(
                    name: "FK_resorts_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_resorts_OwnerId",
            schema: "mountains",
            table: "resorts",
            column: "OwnerId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "resorts",
            schema: "mountains");
    }
}
