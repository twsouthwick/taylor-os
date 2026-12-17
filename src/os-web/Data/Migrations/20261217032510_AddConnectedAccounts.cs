using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261217032510_AddConnectedAccounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "ConnectionRevision",
            table: "prepared_mailbox_operations",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "connected_accounts",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ProviderAccountId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false, collation: "C"),
                ConnectionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                ProtectedTokens = table.Column<byte[]>(type: "bytea", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_connected_accounts", x => new { x.OwnerId, x.Provider, x.ProviderAccountId });
                table.ForeignKey(
                    name: "FK_connected_accounts_mailbox_accounts_OwnerId_ConnectionId",
                    columns: x => new { x.OwnerId, x.ConnectionId },
                    principalTable: "mailbox_accounts",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_connected_accounts_OwnerId_ConnectionId",
            table: "connected_accounts",
            columns: new[] { "OwnerId", "ConnectionId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "connected_accounts");

        migrationBuilder.DropColumn(
            name: "ConnectionRevision",
            table: "prepared_mailbox_operations");
    }
}
