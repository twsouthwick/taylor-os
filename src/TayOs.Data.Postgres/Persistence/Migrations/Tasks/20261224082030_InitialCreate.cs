using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Tasks;

/// <inheritdoc />
internal partial class _20261224082030_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "tasks");

        migrationBuilder.CreateTable(
            name: "sources",
            schema: "tasks",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                AccountAlias = table.Column<string>(type: "character varying(64)", nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                Generation = table.Column<Guid>(type: "uuid", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false),
                LastGoodAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_sources", x => new { x.OwnerId, x.AccountAlias });
                table.ForeignKey(
                    name: "FK_sources_account_connections_OwnerId_AccountAlias",
                    columns: x => new { x.OwnerId, x.AccountAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "lists",
            schema: "tasks",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                AccountAlias = table.Column<string>(type: "character varying(64)", nullable: false),
                ListId = table.Column<string>(type: "text", nullable: false, collation: "C"),
                Name = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_lists", x => new { x.OwnerId, x.AccountAlias, x.ListId });
                table.ForeignKey(
                    name: "FK_lists_sources_OwnerId_AccountAlias",
                    columns: x => new { x.OwnerId, x.AccountAlias },
                    principalSchema: "tasks",
                    principalTable: "sources",
                    principalColumns: new[] { "OwnerId", "AccountAlias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "items",
            schema: "tasks",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                AccountAlias = table.Column<string>(type: "character varying(64)", nullable: false),
                ListId = table.Column<string>(type: "text", nullable: false, collation: "C"),
                TaskId = table.Column<string>(type: "text", nullable: false, collation: "C"),
                Title = table.Column<string>(type: "text", nullable: false),
                Notes = table.Column<string>(type: "text", nullable: true),
                DueKind = table.Column<int>(type: "integer", nullable: true),
                DueDate = table.Column<DateOnly>(type: "date", nullable: true),
                DueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                IsCompleted = table.Column<bool>(type: "boolean", nullable: false),
                Version = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_items", x => new { x.OwnerId, x.AccountAlias, x.ListId, x.TaskId });
                table.ForeignKey(
                    name: "FK_items_lists_OwnerId_AccountAlias_ListId",
                    columns: x => new { x.OwnerId, x.AccountAlias, x.ListId },
                    principalSchema: "tasks",
                    principalTable: "lists",
                    principalColumns: new[] { "OwnerId", "AccountAlias", "ListId" },
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "items",
            schema: "tasks");

        migrationBuilder.DropTable(
            name: "lists",
            schema: "tasks");

        migrationBuilder.DropTable(
            name: "sources",
            schema: "tasks");
    }
}
