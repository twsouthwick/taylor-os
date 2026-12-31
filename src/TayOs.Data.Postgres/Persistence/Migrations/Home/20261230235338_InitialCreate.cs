using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Home;

/// <inheritdoc />
internal partial class _20261230235338_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "home");

        migrationBuilder.CreateTable(
            name: "entities",
            schema: "home",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                AccountAlias = table.Column<string>(type: "character varying(64)", nullable: false),
                EntityId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false, collation: "C"),
                Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Domain = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Room = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                Sensitivity = table.Column<int>(type: "integer", nullable: false),
                AddedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_entities", x => new { x.OwnerId, x.AccountAlias, x.EntityId });
                table.ForeignKey(
                    name: "FK_entities_account_connections_OwnerId_AccountAlias",
                    columns: x => new { x.OwnerId, x.AccountAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "states",
            schema: "home",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                AccountAlias = table.Column<string>(type: "character varying(64)", nullable: false),
                EntityId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false, collation: "C"),
                Kind = table.Column<int>(type: "integer", nullable: false),
                Value = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                LastChanged = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ReadAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_states", x => new { x.OwnerId, x.AccountAlias, x.EntityId });
                table.ForeignKey(
                    name: "FK_states_entities_OwnerId_AccountAlias_EntityId",
                    columns: x => new { x.OwnerId, x.AccountAlias, x.EntityId },
                    principalSchema: "home",
                    principalTable: "entities",
                    principalColumns: new[] { "OwnerId", "AccountAlias", "EntityId" },
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "states",
            schema: "home");

        migrationBuilder.DropTable(
            name: "entities",
            schema: "home");
    }
}
