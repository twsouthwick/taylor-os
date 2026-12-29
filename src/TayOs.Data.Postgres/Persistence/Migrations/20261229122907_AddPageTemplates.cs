using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations;

/// <inheritdoc />
internal partial class _20261229122907_AddPageTemplates : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "TemplateId",
            table: "custom_pages",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true,
            collation: "C");

        migrationBuilder.CreateTable(
            name: "custom_page_seeds",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_custom_page_seeds", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_custom_page_seeds_owners_OwnerId",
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
            name: "custom_page_seeds");

        migrationBuilder.DropColumn(
            name: "TemplateId",
            table: "custom_pages");
    }
}
