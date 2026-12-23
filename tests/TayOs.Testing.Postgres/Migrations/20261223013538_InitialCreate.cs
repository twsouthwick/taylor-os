using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Testing.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261223013538_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "test_plugin");

        migrationBuilder.CreateTable(
            name: "test_plugin_notes",
            schema: "test_plugin",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ConnectionAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Text = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_test_plugin_notes", x => x.Id);
                table.ForeignKey(
                    name: "FK_test_plugin_notes_account_connections_OwnerId_ConnectionAli~",
                    columns: x => new { x.OwnerId, x.ConnectionAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_test_plugin_notes_OwnerId_ConnectionAlias",
            schema: "test_plugin",
            table: "test_plugin_notes",
            columns: new[] { "OwnerId", "ConnectionAlias" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "test_plugin_notes",
            schema: "test_plugin");
    }
}
