using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Calendar;

/// <inheritdoc />
internal partial class _20261223013524_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "calendar");

        migrationBuilder.CreateTable(
            name: "change_plans",
            schema: "calendar",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                PreviewId = table.Column<Guid>(type: "uuid", nullable: false),
                ConnectionAlias = table.Column<string>(type: "character varying(64)", nullable: false),
                Expires = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ProtectedPlan = table.Column<byte[]>(type: "bytea", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_change_plans", x => new { x.OwnerId, x.PreviewId });
                table.ForeignKey(
                    name: "FK_change_plans_account_connections_OwnerId_ConnectionAlias",
                    columns: x => new { x.OwnerId, x.ConnectionAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "settings",
            schema: "calendar",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ConnectionAlias = table.Column<string>(type: "character varying(64)", nullable: false),
                ExcludedCalendarIds = table.Column<string>(type: "jsonb", nullable: true),
                AgentSelectionRevisions = table.Column<string>(type: "jsonb", nullable: true),
                SyncedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_settings", x => new { x.OwnerId, x.ConnectionAlias });
                table.ForeignKey(
                    name: "FK_settings_account_connections_OwnerId_ConnectionAlias",
                    columns: x => new { x.OwnerId, x.ConnectionAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_change_plans_Expires",
            schema: "calendar",
            table: "change_plans",
            column: "Expires");

        migrationBuilder.CreateIndex(
            name: "IX_change_plans_OwnerId_ConnectionAlias",
            schema: "calendar",
            table: "change_plans",
            columns: new[] { "OwnerId", "ConnectionAlias" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "change_plans",
            schema: "calendar");

        migrationBuilder.DropTable(
            name: "settings",
            schema: "calendar");
    }
}
