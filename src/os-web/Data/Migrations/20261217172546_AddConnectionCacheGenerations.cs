using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261217172546_AddConnectionCacheGenerations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "connection_cache_generations",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ConnectionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Generation = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_connection_cache_generations", x => new { x.OwnerId, x.ConnectionId });
                table.ForeignKey(
                    name: "FK_connection_cache_generations_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "connection_cache_generations");
    }
}
