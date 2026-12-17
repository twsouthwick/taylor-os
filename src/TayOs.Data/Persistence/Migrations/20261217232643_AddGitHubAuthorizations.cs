using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261217232643_AddGitHubAuthorizations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "github_authorizations",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                GitHubUserId = table.Column<long>(type: "bigint", nullable: false),
                Login = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                ProtectedTokens = table.Column<byte[]>(type: "bytea", nullable: false),
                ConnectedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ReconnectRequiredAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_github_authorizations", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_github_authorizations_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "github_authorizations");
    }
}
