using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Photos;

/// <inheritdoc />
internal partial class _20261231034535_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "photos");

        migrationBuilder.CreateTable(
            name: "memory_sources",
            schema: "photos",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                AccountAlias = table.Column<string>(type: "character varying(64)", nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                AttemptedFor = table.Column<DateOnly>(type: "date", nullable: false),
                AttemptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                SyncedFor = table.Column<DateOnly>(type: "date", nullable: true),
                SyncedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Status = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_memory_sources", x => new { x.OwnerId, x.AccountAlias });
                table.ForeignKey(
                    name: "FK_memory_sources_account_connections_OwnerId_AccountAlias",
                    columns: x => new { x.OwnerId, x.AccountAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "memories",
            schema: "photos",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                AccountAlias = table.Column<string>(type: "character varying(64)", nullable: false),
                Year = table.Column<int>(type: "integer", nullable: false),
                Position = table.Column<int>(type: "integer", nullable: false),
                PhotoKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false, collation: "C"),
                Placeholder = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_memories", x => new { x.OwnerId, x.AccountAlias, x.Year, x.Position });
                table.ForeignKey(
                    name: "FK_memories_memory_sources_OwnerId_AccountAlias",
                    columns: x => new { x.OwnerId, x.AccountAlias },
                    principalSchema: "photos",
                    principalTable: "memory_sources",
                    principalColumns: new[] { "OwnerId", "AccountAlias" },
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "memories",
            schema: "photos");

        migrationBuilder.DropTable(
            name: "memory_sources",
            schema: "photos");
    }
}
