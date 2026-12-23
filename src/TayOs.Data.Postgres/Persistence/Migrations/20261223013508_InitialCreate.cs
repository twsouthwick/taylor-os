using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations;

/// <inheritdoc />
internal partial class _20261223013508_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "data_protection_keys",
            columns: table => new
            {
                FriendlyName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Xml = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_data_protection_keys", x => x.FriendlyName);
            });

        migrationBuilder.CreateTable(
            name: "owners",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_owners", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "account_connections",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Alias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastUsedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_account_connections", x => new { x.OwnerId, x.Alias });
                table.ForeignKey(
                    name: "FK_account_connections_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "app_users",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Subject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false, collation: "C"),
                Email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_app_users", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_app_users_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "connection_cache_generations",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ConnectionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Generation = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_connection_cache_generations", x => new { x.OwnerId, x.ConnectionId });
                table.ForeignKey(
                    name: "FK_connection_cache_generations_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "connected_accounts",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ProviderAccountId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false, collation: "C"),
                ConnectionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                ProtectedTokens = table.Column<byte[]>(type: "bytea", nullable: false),
                Access = table.Column<int>(type: "integer", nullable: false)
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
            name: "IX_app_users_Issuer_Subject",
            table: "app_users",
            columns: new[] { "Issuer", "Subject" },
            unique: true);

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
            name: "app_users");

        migrationBuilder.DropTable(
            name: "connected_accounts");

        migrationBuilder.DropTable(
            name: "connection_cache_generations");

        migrationBuilder.DropTable(
            name: "data_protection_keys");

        migrationBuilder.DropTable(
            name: "account_connections");

        migrationBuilder.DropTable(
            name: "owners");
    }
}
