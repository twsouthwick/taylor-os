using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations;

/// <inheritdoc />
internal partial class _20261225201442_AddProviderOptIns : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "provider_opt_ins",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ProviderId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_provider_opt_ins", x => new { x.OwnerId, x.ProviderId });
                table.ForeignKey(
                    name: "FK_provider_opt_ins_owners_OwnerId",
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
            name: "provider_opt_ins");
    }
}
