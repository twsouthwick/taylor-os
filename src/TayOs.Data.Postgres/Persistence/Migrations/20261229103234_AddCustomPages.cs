using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations;

/// <inheritdoc />
internal partial class _20261229103234_AddCustomPages : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "custom_pages",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                IconId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                LayoutStyleId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Order = table.Column<int>(type: "integer", nullable: false),
                IsHidden = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_custom_pages", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_custom_pages_owners_OwnerId",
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
            name: "custom_pages");
    }
}
