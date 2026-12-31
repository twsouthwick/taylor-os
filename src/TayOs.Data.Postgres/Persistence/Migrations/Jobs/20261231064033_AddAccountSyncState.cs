using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Jobs;

/// <inheritdoc />
internal partial class _20261231064033_AddAccountSyncState : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "account_sync_state",
            schema: "jobs",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ConnectionAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                GrantRevision = table.Column<Guid>(type: "uuid", nullable: false),
                NotBeforeUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ProtectedCursor = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_account_sync_state", x => new { x.OwnerId, x.ConnectionAlias, x.Kind });
                table.ForeignKey(
                    name: "FK_account_sync_state_account_connections_OwnerId_ConnectionAl~",
                    columns: x => new { x.OwnerId, x.ConnectionAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "account_sync_state",
            schema: "jobs");
    }
}
