using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220113620_PrivateAgentDefinitions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "private_agent_definitions",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CurrentRevision = table.Column<int>(type: "integer", nullable: false),
                Archived = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_private_agent_definitions", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_private_agent_definitions_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "private_agent_revisions",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                DefinitionId = table.Column<Guid>(type: "uuid", nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                ProtectedConfiguration = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_private_agent_revisions", x => new { x.OwnerId, x.DefinitionId, x.Version });
                table.ForeignKey(
                    name: "FK_private_agent_revisions_private_agent_definitions_OwnerId_D~",
                    columns: x => new { x.OwnerId, x.DefinitionId },
                    principalTable: "private_agent_definitions",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "private_agent_revisions");

        migrationBuilder.DropTable(
            name: "private_agent_definitions");
    }
}
