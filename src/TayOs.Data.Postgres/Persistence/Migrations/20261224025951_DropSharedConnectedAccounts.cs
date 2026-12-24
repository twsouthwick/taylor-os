using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations;

/// <inheritdoc />
internal partial class _20261224025951_DropSharedConnectedAccounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DELETE FROM public.account_connections AS connection_row
            USING public.connected_accounts AS legacy
            WHERE connection_row."OwnerId" = legacy."OwnerId"
              AND connection_row."Alias" = legacy."ConnectionId";
            """);

        migrationBuilder.DropTable(
            name: "connected_accounts");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "connected_accounts",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ProviderAccountId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false, collation: "C"),
                ConnectionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Access = table.Column<int>(type: "integer", nullable: false),
                ProtectedTokens = table.Column<byte[]>(type: "bytea", nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_connected_accounts", x => new { x.OwnerId, x.Provider, x.ProviderAccountId });
                table.ForeignKey(
                    name: "FK_connected_accounts_account_connections_OwnerId_ConnectionId",
                    columns: x => new { x.OwnerId, x.ConnectionId },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_connected_accounts_OwnerId_ConnectionId",
            table: "connected_accounts",
            columns: new[] { "OwnerId", "ConnectionId" },
            unique: true);
    }
}
