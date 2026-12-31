using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.GitHub;

/// <inheritdoc />
internal partial class _20261231042929_AddPersonalAccessTokenAccounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "pat_accounts",
            schema: "github",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Alias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderAccountId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false, collation: "C"),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                Access = table.Column<string[]>(type: "text[]", nullable: false),
                ProtectedCredential = table.Column<byte[]>(type: "bytea", nullable: false),
                CredentialRejected = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_pat_accounts", x => new { x.OwnerId, x.Alias });
                table.ForeignKey(
                    name: "FK_pat_accounts_account_connections_OwnerId_Alias",
                    columns: x => new { x.OwnerId, x.Alias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_pat_accounts_OwnerId_ProviderAccountId",
            schema: "github",
            table: "pat_accounts",
            columns: new[] { "OwnerId", "ProviderAccountId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "pat_accounts",
            schema: "github");
    }
}
